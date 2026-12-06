#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
test_sysvars.py —— list_system_variables 的验收（T25 / W06 / B2）。

验四件事：
  1. 默认组 7 个变量，值与 COM 侧 ActiveDocument.GetVariable 一致
  2. names 传子集 → 只返回子集
  3. names 出现白名单外的变量 → INVALID_ARGS，suggestion 列出支持的变量
  4. 工具清单里能看到（cadai.py tools）

    python tools/test_sysvars.py --port <p> --dir _tmp/w06
"""

from __future__ import annotations

import argparse
import json
import os
import subprocess
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from cadai import _init_stdio  # noqa: E402
from cadai_orch import CadAI  # noqa: E402

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
DEFAULTS = ["LTSCALE", "DIMSCALE", "PSLTSCALE", "MSLTSCALE", "CANNOSCALE", "LWDISPLAY", "PDMODE"]

FAIL = 0


def check(name: str, cond: bool, payload=None):
    global FAIL
    print(f"  {'PASS' if cond else 'FAIL'}  {name}")
    if not cond:
        FAIL += 1
        if payload is not None:
            print("        " + json.dumps(payload, ensure_ascii=False)[:700])


def same(a, b):
    """数值按 1e-4 容差，其余按字符串/相等。"""
    if isinstance(a, bool) or isinstance(b, bool):
        return bool(a) == bool(b)
    if isinstance(a, (int, float)) and isinstance(b, (int, float)):
        return abs(float(a) - float(b)) < 1e-4
    return str(a).strip().upper() == str(b).strip().upper()


def main() -> int:
    _init_stdio()
    ap = argparse.ArgumentParser()
    ap.add_argument("--port", type=int, required=True)
    ap.add_argument("--dir", default="_tmp/w06")
    args = ap.parse_args()

    cad = CadAI(args.port, "tool", verbose=False)
    workdir = os.path.abspath(args.dir)
    os.makedirs(workdir, exist_ok=True)
    dwg = os.path.join(workdir, "sysvars_%d.dwg" % int(time.time()))

    print(f"[实例] port={cad.port}")

    print("\n0) 建图")
    cad.call("close_drawing", {"discard": True})
    r = cad.new_from_template(dwg)
    check("建图", r["data"].get("opened") is True, r)

    # ---------------- 1) 默认组 + COM 对账 ----------------
    print("\n1) 默认组 7 个变量，逐个与 COM GetVariable 对账")
    d = cad.call("list_system_variables", {})["data"]
    items = d.get("variables") or []
    check("count == 7", d.get("count") == 7, d)
    names = [x.get("name") for x in items]
    check("变量名齐全", sorted(names) == sorted(DEFAULTS), names)
    check("不带建议值", "建议" not in json.dumps(d, ensure_ascii=False) or "不附建议值" in json.dumps(d, ensure_ascii=False), d.get("note"))

    try:
        import win32com.client
        acad = win32com.client.GetActiveObject("AutoCAD.Application")
        doc = acad.ActiveDocument
        for x in items:
            n = x.get("name")
            want = doc.GetVariable(n)
            got = x.get("value")
            check(f"{n}: 与 COM 一致（{want!r}）", same(got, want), {"tool": got, "com": want})
    except Exception as e:
        print(f"   [COM 不可用] {e} → 对账标未实测")

    # ---------------- 2) 子集 ----------------
    print("\n2) names 传子集")
    d = cad.call("list_system_variables", {"names": ["LTSCALE", "DIMSCALE"]})["data"]
    items = d.get("variables") or []
    check("只返回 2 个", len(items) == 2, items)
    check("名字对得上", sorted(x.get("name") for x in items) == ["DIMSCALE", "LTSCALE"], items)

    # ---------------- 3) 白名单外 ----------------
    print("\n3) names 出现白名单外的变量")
    d = cad.call("list_system_variables", {"names": ["SOMETHING_ELSE"]})["data"]
    check("code == INVALID_ARGS", d.get("code") == "INVALID_ARGS", d)
    sug = d.get("suggestion") or ""
    check("suggestion 列出全部 7 个", all(k in sug for k in DEFAULTS), sug)

    # ---------------- 4) 工具清单 ----------------
    print("\n4) cadai.py tools 里能看到")
    try:
        out = subprocess.run([sys.executable, os.path.join(ROOT, "tools", "cadai.py"),
                              "--port", str(args.port), "tools"],
                             cwd=ROOT, capture_output=True, text=True, encoding="utf-8",
                             errors="replace", timeout=30).stdout
        check("工具清单含 list_system_variables", "list_system_variables" in out, out[:300])
    except Exception as e:
        print(f"   [跳过] {e}")

    print("\n" + "=" * 60)
    print(f"check: {FAIL} 败")
    print("=" * 60)
    return 1 if FAIL else 0


if __name__ == "__main__":
    sys.exit(main())
