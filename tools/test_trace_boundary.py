#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
test_trace_boundary.py —— trace_boundary 的验收（T35 / W18）。

验证序 4 结论：Editor.TraceBoundary 不弹框（0.36 秒），但只扫可见范围，必须先缩放。

  1. 闭合矩形 → 只读模式 found=1，不写图
  2. write=true → 多出 1 个实体，返回 written=true
  3. 删掉一条边（不闭合）→ BOUNDARY_NOT_FOUND，且不写图

    python tools/test_trace_boundary.py --port <p> --dir _tmp/w18
"""

from __future__ import annotations

import argparse
import json
import os
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from cadai import _init_stdio  # noqa: E402
from cadai_orch import CadAI  # noqa: E402

FAIL = 0


def check(name, cond, payload=None):
    global FAIL
    print(f"  {'PASS' if cond else 'FAIL'}  {name}")
    if not cond:
        FAIL += 1
        if payload is not None:
            print("        " + json.dumps(payload, ensure_ascii=False)[:600])


def main() -> int:
    _init_stdio()
    ap = argparse.ArgumentParser()
    ap.add_argument("--port", type=int, required=True)
    ap.add_argument("--dir", default="_tmp/w18")
    args = ap.parse_args()

    cad = CadAI(args.port, "tool", verbose=False)
    workdir = os.path.abspath(args.dir)
    os.makedirs(workdir, exist_ok=True)
    dwg = os.path.join(workdir, "bd_%d.dwg" % int(time.time()))

    print(f"[实例] port={cad.port}")

    print("\n0) 建图 + 闭合矩形")
    cad.call("close_drawing", {"discard": True})
    cad.new_from_template(dwg)
    r = cad.call("draw_entities", {"layer": "BD", "entities": [
        {"kind": "line", "points": [[0, 0], [100, 0]]},
        {"kind": "line", "points": [[100, 0], [100, 60]]},
        {"kind": "line", "points": [[100, 60], [0, 60]]},
        {"kind": "line", "points": [[0, 60], [0, 0]]},
    ]})
    hs = list(r["data"].get("handles") or [])
    check("画了 4 条边", len(hs) == 4, r["data"])

    print("\n1) 只读模式")
    d = cad.call("trace_boundary", {"point": [50, 30]})["data"]
    check("found == 1", d.get("found") == 1, d)
    check("written == false", d.get("written") is False, d)
    info = cad.call("get_drawing_info", {})["data"]
    check("实体数仍是 4", info.get("modelspace_total") == 4, info.get("modelspace_total"))

    print("\n2) write=true")
    d = cad.call("trace_boundary", {"point": [50, 30], "write": True, "layer": "BDOUT"})["data"]
    check("written == true", d.get("written") is True, d)
    check("返回 1 个 handle", len(d.get("handles") or []) == 1, d.get("handles"))
    written = (d.get("handles") or [None])[0]
    info = cad.call("get_drawing_info", {})["data"]
    check("实体数变成 5", info.get("modelspace_total") == 5, info.get("modelspace_total"))

    print("\n3) 不闭合 → 报错且不写")
    # 必须把第 2 步写入的闭合 polyline 一起删掉：它里面也含底边，
    # 只删原来的 Line 的话，边匹配仍能从那条 polyline 里找到底边。
    cad.call("delete_entity", {"handles": [hs[0], written], "confirm": True})
    before = cad.call("get_drawing_info", {})["data"].get("modelspace_total")
    d = cad.call("trace_boundary", {"point": [50, 30], "write": True})["data"]
    check("code == BOUNDARY_NOT_FOUND", d.get("code") == "BOUNDARY_NOT_FOUND", d)
    after = cad.call("get_drawing_info", {})["data"].get("modelspace_total")
    check("实体数没变", before == after, {"before": before, "after": after})

    print("\n" + "=" * 60)
    print(f"check: {FAIL} 败")
    print("=" * 60)
    return 1 if FAIL else 0


if __name__ == "__main__":
    sys.exit(main())
