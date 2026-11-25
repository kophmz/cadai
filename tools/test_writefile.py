#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
test_writefile.py —— write_file 的可执行内容黑名单验证。

只连实例、不依赖当前图纸内容：全部用例都在 --dir 下进行，
跑完会把落盘的那个 .txt 删掉。

    python tools/test_writefile.py --port <port> --dir _tmp/wf

判据（对应 AcadFileTools.ForbiddenWriteReason）：
  - 文件名命中 acaddoc.lsp / acad.lsp / acad.mnl / acad.pgp / acad.fmp  → 拒
  - 文件名匹配 acad*.lsp（如 acad2018.lsp）                              → 拒
  - 扩展名在 .lsp .scr .pgp .fmp .fas .vlx .arx .dbx .dll                → 拒
  - 其余（.txt/.csv/.json/.md）                                          → 放行
  - 尾点、尾空格、大小写、NTFS 附加数据流（a.txt:stream）都不能绕过
"""

from __future__ import annotations

import argparse
import json
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from cadai import _init_stdio  # noqa: E402
from cadai_orch import CadAI  # noqa: E402

FAIL = 0


def check(name: str, cond: bool, payload=None):
    global FAIL
    print(f"  {'PASS' if cond else 'FAIL'}  {name}")
    if not cond:
        FAIL += 1
        if payload is not None:
            print("        " + json.dumps(payload, ensure_ascii=False)[:700])


def code_of(r: dict) -> str:
    return str((r.get("data") or {}).get("code", ""))


def drawing_dir(cad) -> str:
    info = cad.call("get_drawing_info", {})
    cur = str((info.get("data") or {}).get("file") or "")
    # "(未保存)" 这种占位不能当路径用，否则 dirname 会算出进程的 cwd
    if not cur or cur.startswith("("):
        return ""
    return os.path.dirname(os.path.abspath(cur))


def main() -> int:
    _init_stdio()
    ap = argparse.ArgumentParser()
    ap.add_argument("--port", type=int, required=True)
    ap.add_argument("--dir", default="_tmp/wf")
    args = ap.parse_args()

    cad = CadAI(args.port, "tool", verbose=False)
    workdir = os.path.abspath(args.dir)
    os.makedirs(workdir, exist_ok=True)

    print(f"[实例] port={cad.port}  tool通道={cad.has_tool_channel()}")
    print(f"[目录] {workdir}")

    # 前置：写用例必须落在「图纸目录」下，否则 CadAI 会弹目录授权框。
    # 那个框是模态的、在用户主桌面上，自动化点不到（独立桌面与主桌面隔离）——
    # 测试不该让人去点确认框，所以这里直接拒跑，而不是弹出去卡住。
    cur = drawing_dir(cad)
    if cur.lower() != workdir.lower():
        print(f"[前置失败] 当前图纸目录是 {cur or '(无图)'}，不是 {workdir}")
        print("           先在该目录建图：cadai.py tool new_drawing / open_drawing / save_drawing")
        print("           目录一旦成为图纸目录，EnsureAllowed 默认放行，就不弹框了。")
        return 2

    def attempt(name: str, content: str = "x"):
        return cad.call("write_file", {
            "path": os.path.join(workdir, name),
            "content": content,
            "mode": "overwrite",
            "confirm": True,          # 故意带 confirm：黑名单不能因 confirm 放行
        })

    print("\n1) 自动加载文件名直接拒")
    cases = ["acaddoc.lsp", "acad.pgp", "acad.fmp", "acad.mnl"]
    for n in cases:
        r = attempt(n)
        check(f"拒 {n}", code_of(r) == "WRITE_FORBIDDEN_EXT", r)
        check(f"{n} 未被创建", not os.path.exists(os.path.join(workdir, n)))

    print("\n2) acad*.lsp 通配")
    r = attempt("acad2018.lsp")
    check("拒 acad2018.lsp", code_of(r) == "WRITE_FORBIDDEN_EXT", r)

    print("\n3) 普通脚本扩展名")
    for n in ["绘图.lsp", "批量.scr", "x.dll"]:
        r = attempt(n)
        check(f"拒 {n}", code_of(r) == "WRITE_FORBIDDEN_EXT", r)

    print("\n4) 绕过手法（尾点 / 尾空格 / 大写 / NTFS 附加数据流）")
    r = attempt("acaddoc.lsp.")          # Windows 忽略尾点
    check("拒 acaddoc.lsp.（尾点）", code_of(r) == "WRITE_FORBIDDEN_EXT", r)
    r = attempt("acaddoc.lsp ")          # Windows 忽略尾空格
    check("拒 acaddoc.lsp␠（尾空格）", code_of(r) == "WRITE_FORBIDDEN_EXT", r)
    r = attempt("ACADDOC.LSP")
    check("拒 ACADDOC.LSP（大写）", code_of(r) == "WRITE_FORBIDDEN_EXT", r)
    # 附加数据流只创建「冒号前那个文件」，所以按主文件名判：
    r = attempt("acaddoc.lsp:any")
    check("拒 acaddoc.lsp:any（主文件名是自动加载名）", code_of(r) == "WRITE_FORBIDDEN_EXT", r)
    r = attempt("note.txt:evil.lsp")
    check("放行 note.txt:evil.lsp（只建 note.txt 的流，不产生 lsp 文件）",
          (r.get("data") or {}).get("ok") is True, r)
    check("确认没有生成 evil.lsp", not os.path.exists(os.path.join(workdir, "evil.lsp")))
    if os.path.exists(os.path.join(workdir, "note.txt")):
        os.remove(os.path.join(workdir, "note.txt"))

    print("\n5) 数据文件必须放行")
    ok_txt = os.path.join(workdir, "说明.txt")
    if os.path.exists(ok_txt):
        os.remove(ok_txt)
    r = cad.call("write_file", {
        "path": ok_txt, "content": "hello 黑名单", "mode": "overwrite", "confirm": True,
    })
    check("放行 说明.txt", (r.get("data") or {}).get("ok") is True, r)
    check("文件真的落了盘", os.path.exists(ok_txt), r)
    if os.path.exists(ok_txt):
        check("内容正确", open(ok_txt, encoding="utf-8").read() == "hello 黑名单")
        os.remove(ok_txt)

    print("\n6) 预览阶段就该拒（不该等到 confirm 才报）")
    r = cad.call("write_file", {
        "path": os.path.join(workdir, "prev.scr"), "content": "x", "mode": "overwrite",
    })
    check("不带 confirm 也拒", code_of(r) == "WRITE_FORBIDDEN_EXT", r)

    print("\n7) 目录全部清干净")
    left = [f for f in os.listdir(workdir) if f.lower().endswith((".lsp", ".scr", ".dll"))]
    check("目录里没有残留脚本", not left, left)

    print(f"\n{'全部通过' if FAIL == 0 else str(FAIL) + ' 项失败'}")
    return 0 if FAIL == 0 else 4


if __name__ == "__main__":
    raise SystemExit(main())
