#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
test_find_gaps.py —— find_gaps 的验收（T34 / W17 / B5）。

四张图各测一件事：
  1. 孤立线 → 悬空 2 处
  2. 两段线端点差 0.5、容差 1 → 近失 1 处（另有 3 个悬空）
  3. 四条线首尾相接成矩形 → 0 悬空 0 近失
  4. exclude_layers 生效；max_results 触发 truncated

    python tools/test_find_gaps.py --port <p> --dir _tmp/w17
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


def check(name: str, cond: bool, payload=None):
    global FAIL
    print(f"  {'PASS' if cond else 'FAIL'}  {name}")
    if not cond:
        FAIL += 1
        if payload is not None:
            print("        " + json.dumps(payload, ensure_ascii=False)[:700])


def main() -> int:
    _init_stdio()
    ap = argparse.ArgumentParser()
    ap.add_argument("--port", type=int, required=True)
    ap.add_argument("--dir", default="_tmp/w17")
    args = ap.parse_args()

    cad = CadAI(args.port, "tool", verbose=False)
    workdir = os.path.abspath(args.dir)
    os.makedirs(workdir, exist_ok=True)
    stamp = int(time.time())

    print(f"[实例] port={cad.port}")

    # ---------- 1) 孤立线 ----------
    print("\n1) 孤立线 → 悬空 2")
    cad.call("close_drawing", {"discard": True})
    cad.new_from_template(os.path.join(workdir, "g1_%d.dwg" % stamp))
    cad.call("draw_entities", {"layer": "G", "entities": [
        {"kind": "line", "points": [[0, 0], [100, 0]]}]})
    d = cad.call("find_gaps", {"tolerance": 1.0})["data"]
    c = d.get("counts") or {}
    check("dangling == 2", c.get("dangling") == 2, c)
    check("near_misses == 0", c.get("near_misses") == 0, c)
    check("endpoints == 2", (d.get("scanned") or {}).get("endpoints") == 2, d.get("scanned"))

    # ---------- 2) 近失 ----------
    print("\n2) 端点差 0.5、容差 1 → 近失 1")
    cad.call("close_drawing", {"discard": True})
    cad.new_from_template(os.path.join(workdir, "g2_%d.dwg" % stamp))
    cad.call("draw_entities", {"layer": "G", "entities": [
        {"kind": "line", "points": [[0, 0], [100, 0]]},
        {"kind": "line", "points": [[100.5, 0], [200, 0]]},
    ]})
    d = cad.call("find_gaps", {"tolerance": 1.0})["data"]
    c = d.get("counts") or {}
    check("near_misses == 1", c.get("near_misses") == 1, c)
    check("dangling == 2（100 与 100.5 互为邻居）", c.get("dangling") == 2, c)
    nm = (d.get("near_misses") or [{}])[0]
    check("距离 ≈ 0.5", abs((nm.get("distance") or 0) - 0.5) < 1e-6, nm)

    # 容差 0.4 时不该报近失
    d = cad.call("find_gaps", {"tolerance": 0.4})["data"]
    check("容差 0.4 → 无近失", (d.get("counts") or {}).get("near_misses") == 0, d.get("counts"))

    # ---------- 3) 闭合矩形 ----------
    print("\n3) 四条线首尾相接 → 0 悬空")
    cad.call("close_drawing", {"discard": True})
    cad.new_from_template(os.path.join(workdir, "g3_%d.dwg" % stamp))
    cad.call("draw_entities", {"layer": "G", "entities": [
        {"kind": "line", "points": [[0, 0], [100, 0]]},
        {"kind": "line", "points": [[100, 0], [100, 60]]},
        {"kind": "line", "points": [[100, 60], [0, 60]]},
        {"kind": "line", "points": [[0, 60], [0, 0]]},
    ]})
    d = cad.call("find_gaps", {"tolerance": 1.0})["data"]
    c = d.get("counts") or {}
    check("dangling == 0", c.get("dangling") == 0, c)
    check("near_misses == 0", c.get("near_misses") == 0, c)

    # ---------- 4) 图层排除 + truncated ----------
    print("\n4) exclude_layers 与 max_results")
    cad.call("close_drawing", {"discard": True})
    cad.new_from_template(os.path.join(workdir, "g4_%d.dwg" % stamp))
    cad.call("draw_entities", {"layer": "FRAME", "entities": [
        {"kind": "line", "points": [[0, 0], [500, 0]]},
        {"kind": "line", "points": [[500, 0], [500, 400]]},
    ]})
    cad.call("draw_entities", {"layer": "WIRE", "entities": [
        {"kind": "line", "points": [[0, 100], [200, 100]]},
        {"kind": "line", "points": [[0, 150], [200, 150]]},
    ]})

    d = cad.call("find_gaps", {"tolerance": 1.0})["data"]
    check("不排除时悬空 6（两条 FRAME 线在 500,0 共点）", (d.get("counts") or {}).get("dangling") == 6, d.get("counts"))

    d = cad.call("find_gaps", {"tolerance": 1.0, "exclude_layers": ["FRAME"]})["data"]
    check("排除 FRAME 后悬空 4", (d.get("counts") or {}).get("dangling") == 4, d.get("counts"))
    check("endpoints 只剩 4", (d.get("scanned") or {}).get("endpoints") == 4, d.get("scanned"))

    d = cad.call("find_gaps", {"tolerance": 1.0, "max_results": 2})["data"]
    check("truncated == true", d.get("truncated") is True, d.get("truncated"))
    check("明细被截到 2 条", len(d.get("dangling") or []) == 2, len(d.get("dangling") or []))
    check("计数仍是完整的 6", (d.get("counts") or {}).get("dangling") == 6, d.get("counts"))

    print("\n" + "=" * 60)
    print(f"check: {FAIL} 败")
    print("=" * 60)
    return 1 if FAIL else 0


if __name__ == "__main__":
    sys.exit(main())
