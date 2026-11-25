#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
regress.py —— 一键回归门。

它防的是「改 A 坏了 B」，不是「模型选错工具」——后者是 routing_bench 的活，
而且历史上那批作废数字（18.0% / 22.2% / 38.9%）是**评测台 mock 造假**造成的，
跟回归门没关系。别把两件事混起来。

    python tools/regress.py                    # 全部（需要 CAD 实例）
    python tools/regress.py --offline          # 只跑不需要 CAD 的
    python tools/regress.py --only batch check # 只跑指定几步
    python tools/regress.py --with-bench       # 外加 routing_bench 对比（烧 token）

退出码：0 全过；1 有失败；2 环境不可用（没实例 / 没 dotnet）。
"""

from __future__ import annotations

import argparse
import json
import os
import subprocess
import sys
import time

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
PY = sys.executable


def run(cmd, timeout=900):
    t0 = time.time()
    try:
        p = subprocess.run(cmd, cwd=ROOT, capture_output=True, text=True,
                           encoding="utf-8", errors="replace", timeout=timeout)
        return p.returncode, (p.stdout or "") + (p.stderr or ""), time.time() - t0
    except subprocess.TimeoutExpired:
        return 124, "TIMEOUT after %ss" % timeout, time.time() - t0


def tail(lines, n=6):
    ls = [x for x in (lines or "").splitlines() if x.strip()]
    return "\n      ".join(ls[-n:])


def discover_port():
    code, out, _ = run([PY, "tools/cadai.py", "status"], timeout=60)
    try:
        d = json.loads(out[out.index("{"):])
    except Exception:
        return None, "cadai.py status 没返回 JSON"
    if not d.get("ok"):
        return None, d.get("reason") or "status.ok=false"
    return d.get("port"), None


def drawing_dir(port):
    code, out, _ = run([PY, "tools/cadai.py", "--port", str(port), "ctx"], timeout=60)
    # ctx 输出形如 {"text":"文件：<path>；单位：..."}
    try:
        d = json.loads(out[out.index("{"):])
        text = str(d.get("text") or "")
    except Exception:
        return ""
    marker = "文件："
    i = text.find(marker)
    if i < 0:
        return ""
    rest = text[i + len(marker):]
    path = rest.split("；")[0].strip()
    if not path or path.startswith("("):
        return ""
    return os.path.dirname(os.path.abspath(path))


def prepare(port, rel_dir, reopen):
    """把图纸目录切到 rel_dir。

    为什么必须：文件类用例要做写/读，CadAI 的 EnsureAllowed 对未授权目录会弹**模态**确认框。
    那个框在用户主桌面上，computer-use 的独立桌面看不到它（主桌面降级被策略禁用），
    也就是说**自动化点不到**。与其让人来点，不如让测试不去触发它：
    图纸目录是默认放行的，所以先把目录变成图纸目录。
    """
    workdir = os.path.abspath(os.path.join(ROOT, rel_dir))
    os.makedirs(workdir, exist_ok=True)

    cur = drawing_dir(port)
    if cur and os.path.normcase(cur) == os.path.normcase(workdir):
        return True, workdir, None

    if not reopen:
        return False, workdir, (
            f"当前图纸目录是 {cur or '(无图)'}，不是 {workdir}。\n"
            "      文件类用例会触发目录授权弹框，而那个框自动化点不到。\n"
            "      加 --reopen 让 regress 自己切过去（**会 discard 当前图**，只在废弃实例上用）。"
        )

    # 带时间戳：沙箱的 safe-delete 会拦 os.remove
    probe = os.path.join(workdir, "_probe_%d.dwg" % int(time.time()))

    def call(tool, payload):
        return run([PY, "tools/cadai.py", "--port", str(port), "tool", tool,
                    "--args", json.dumps(payload)], timeout=180)[0]

    # 必须用 open 打开该目录下的图，doc.Name 才会变成完整路径。
    # save_drawing 只是另存，不改文档名 —— 用它会看起来"建了图但目录没切"。
    call("close_drawing", {"discard": True})
    try:
        sys.path.insert(0, os.path.join(ROOT, "tools"))
        from cadai_orch import CadAI
        opened = bool((CadAI(port, "tool").new_from_template(probe).get("data") or {}).get("opened"))
    except Exception as ex:
        return False, workdir, "建图失败：" + str(ex)

    if not opened:
        return False, workdir, "new_from_template 没返回 opened=true"
    return True, workdir, None


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--offline", action="store_true", help="只跑不需要 CAD 的步骤")
    ap.add_argument("--only", nargs="*", default=None, help="只跑这些步骤（名字见下）")
    ap.add_argument("--with-bench", action="store_true", help="附加 routing_bench 对照")
    ap.add_argument("--bench-baseline", default="HEAD~1")
    ap.add_argument("--reopen", action="store_true",
                    help="把图纸目录切到 --dir（会 discard 当前图，只在废弃实例上用）")
    ap.add_argument("--dir", default="_tmp/regress")
    args = ap.parse_args()

    steps = []   # (name, need_cad, argv)

    steps.append(("selftest", False,
                  ["dotnet", "run", "--project", "src/CadAi.Harness/CadAi.Harness.csproj",
                   "-c", "Release", "--framework", "net8.0", "--", "--selftest"]))

    port = None
    if not args.offline:
        port, why = discover_port()
        if port is None:
            print(f"[环境] 没有可用的 CAD 实例：{why}")
            print("      先打开 AutoCAD 并在命令行敲 AICHAT / AISTATUS，或加 --offline 只跑离线步骤。")
            return 2

        common = ["--port", str(port), "--dir", args.dir]

        ok, _wd, why = prepare(port, args.dir, args.reopen)
        if not ok:
            print(f"[环境] {why}")
            return 2

        steps += [
            # 顺序有讲究：doctools 最后跑 —— 它第 6 步会 discard 当前图，
            # 跑完之后图纸目录就没了，后面的写/读用例会掉回未授权目录而弹框。
            ("writefile", True, [PY, "tools/test_writefile.py"] + common),
            ("readfile", True, [PY, "tools/test_readfile.py"] + common),
            ("batch", True, [PY, "tools/test_batch_atomic.py"] + common),
            ("check", True, [PY, "tools/test_check_requirements.py"] + common),
            ("mirror", True, [PY, "tools/test_mirror_offset.py"] + common),
            # 边界审计：拿畸形输入撞（重复 handle、类型写错、缺约束）。
            # 正常路径的用例再多也覆盖不到这类 —— 11-25 就是靠它测出三个静默错误。
            ("audit", True, [PY, "tools/test_edge_audit.py"] + common),
            ("doctools", True, [PY, "tools/test_doctools.py"] + common),
        ]

    if args.with_bench:
        steps.append(("bench", False,
                      [PY, "tools/routing_bench.py", "run", "--baseline", args.bench_baseline]))

    if args.only:
        want = set(x.lower() for x in args.only)
        steps = [s for s in steps if s[0] in want]
        if not steps:
            print("没有匹配的步骤。可用：" + ", ".join(s[0] for s in steps_all(args)))
            return 2

    print(f"=== regress: {len(steps)} 步 ===")
    if port:
        print(f"    CAD 实例 port={port}")

    failed = []
    for name, need_cad, argv in steps:
        print(f"\n--- {name} ---")
        code, out, sec = run(argv)
        ok = code == 0
        print(f"    {'PASS' if ok else 'FAIL'}  {name}  ({sec:.1f}s, exit={code})")
        if not ok:
            print("      " + tail(out))
            failed.append(name)

    print("\n" + "=" * 60)
    passed = len(steps) - len(failed)
    print(f"fix {passed} / regress {len(failed)}   （{len(steps)} 步，{passed} 过）")
    if failed:
        print("失败：" + ", ".join(failed))
        return 1
    return 0


def steps_all(args):
    """给错误提示用：不实际执行，只列名字。"""
    return [("selftest", False), ("doctools", True), ("writefile", True),
            ("readfile", True), ("batch", True), ("check", True), ("bench", False)]


if __name__ == "__main__":
    raise SystemExit(main())
