#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
test_layer_inventory.py —— get_layer_inventory 的验收（T29 / W11 / B1）。

与 get_entities_stats 的分工：那个算数量/面积/长度，这个看图层构成。
计数口径必须一致，所以逐个对账：
  1. 每层实体数 == get_drawing_info 的 layers[].entities
  2. 每层类型分布 == get_entities_stats(layer=X) 的 by_type
  3. total_entities == modelspace_total
  4. 显式线型覆盖计数正确（一个实体单独指定 CONTINUOUS）

    python tools/test_layer_inventory.py --port <p> --dir _tmp/w11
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
    ap.add_argument("--dir", default="_tmp/w11")
    args = ap.parse_args()

    cad = CadAI(args.port, "tool", verbose=False)
    workdir = os.path.abspath(args.dir)
    os.makedirs(workdir, exist_ok=True)
    dwg = os.path.join(workdir, "layerinv_%d.dwg" % int(time.time()))

    print(f"[实例] port={cad.port}")

    print("\n0) 建图 + 造两层")
    cad.call("close_drawing", {"discard": True})
    r = cad.new_from_template(dwg)
    check("建图", r["data"].get("opened") is True, r)

    r = cad.call("draw_entities", {"layer": "LI_A", "entities": [
        {"kind": "line", "points": [[0, 0], [100, 0]]},
        {"kind": "line", "points": [[0, 10], [100, 10]]},
        {"kind": "line", "points": [[0, 20], [100, 20]], "linetype": "CONTINUOUS"},
    ]})
    check("LI_A 画了 3 个", len(r["data"].get("handles") or []) == 3, r["data"])

    r = cad.call("draw_entities", {"layer": "LI_B", "entities": [
        {"kind": "circle", "points": [[200, 0]], "radius": 10},
        {"kind": "text", "points": [[200, 30]], "text": "LI", "height": 5},
    ]})
    check("LI_B 画了 2 个", len(r["data"].get("handles") or []) == 2, r["data"])

    print("\n1) get_layer_inventory 基本结构")
    d = cad.call("get_layer_inventory", {})["data"]
    layers = {x["name"]: x for x in (d.get("layers") or [])}
    check("total_layers == 2", d.get("total_layers") == 2, d.get("total_layers"))
    check("total_entities == 5", d.get("total_entities") == 5, d.get("total_entities"))
    check("LI_A 有 3 个", (layers.get("LI_A") or {}).get("entities") == 3, layers.get("LI_A"))
    check("LI_B 有 2 个", (layers.get("LI_B") or {}).get("entities") == 2, layers.get("LI_B"))

    print("\n2) 与 get_drawing_info 对账")
    info = cad.call("get_drawing_info", {})["data"]
    info_layers = {x["name"]: x["entities"] for x in (info.get("layers") or [])}
    check("total_entities == modelspace_total",
          d.get("total_entities") == info.get("modelspace_total"),
          {"inv": d.get("total_entities"), "info": info.get("modelspace_total")})
    for name, x in layers.items():
        check(f"{name} 实体数 == get_drawing_info", info_layers.get(name) == x.get("entities"),
              {"inv": x.get("entities"), "info": info_layers.get(name)})

    print("\n3) 与 get_entities_stats 对账（类型分布）")
    for name, x in layers.items():
        st = cad.call("get_entities_stats", {"layer": name})["data"]
        stat_types = {g["type"]: g["count"] for g in (st.get("by_type") or [])}
        inv_types = dict(x.get("types") or {})
        check(f"{name} 类型分布一致", stat_types == inv_types,
              {"inv": inv_types, "stats": stat_types})

    print("\n4) 显式线型覆盖计数")
    check("LI_A linetype_override == 1", (layers.get("LI_A") or {}).get("linetype_override") == 1,
          layers.get("LI_A"))
    check("LI_B linetype_override == 0", (layers.get("LI_B") or {}).get("linetype_override") == 0,
          layers.get("LI_B"))

    print("\n" + "=" * 60)
    print(f"check: {FAIL} 败")
    print("=" * 60)
    return 1 if FAIL else 0


if __name__ == "__main__":
    sys.exit(main())
