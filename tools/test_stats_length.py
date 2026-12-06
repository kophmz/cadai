#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
test_stats_length.py —— get_entities_stats 的长度汇总（T22 / W03 / B9）。

验的是「提示词第 3 条要求长度统计调它，它就得真能算长度」：
  1. 少量实体层：length_sum == 同层全部 handle 喂 measure 的 total_length
  2. 大量实体层（>200）：length_count == find_entities 的 total_matches
  3. 非曲线实体（文字）不计入 length_count
  4. 面积/数量字段不受影响

    python tools/test_stats_length.py --port <p> --dir _tmp/w03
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
            print("        " + json.dumps(payload, ensure_ascii=False)[:900])


def group_of(data, key, value):
    for g in (data or {}).get(key) or []:
        if str(g.get("type") or g.get("value")) == value:
            return g
    return None


def main() -> int:
    _init_stdio()
    ap = argparse.ArgumentParser()
    ap.add_argument("--port", type=int, required=True)
    ap.add_argument("--dir", default="_tmp/w03")
    args = ap.parse_args()

    cad = CadAI(args.port, "tool", verbose=False)
    workdir = os.path.abspath(args.dir)
    os.makedirs(workdir, exist_ok=True)
    dwg = os.path.join(workdir, "stats_%d.dwg" % int(time.time()))

    print(f"[实例] port={cad.port}")

    print("\n0) 建图")
    cad.call("close_drawing", {"discard": True})
    r = cad.new_from_template(dwg)
    check("建图", r["data"].get("opened") is True, r)

    # ---------------- 小层：5 线 + 1 圆 + 1 文字 ----------------
    print("\n1) 画 LEN_SMALL：5 条线（100..500）+ 圆 r=10 + 文字")
    ents = [{"kind": "line", "points": [[0, i * 10], [(i + 1) * 100, i * 10]]} for i in range(5)]
    ents.append({"kind": "circle", "points": [[600, 0]], "radius": 10})
    ents.append({"kind": "text", "points": [[0, 60]], "text": "标注文字", "height": 5})
    r = cad.call("draw_entities", {"layer": "LEN_SMALL", "entities": ents})
    check("画了 7 个", len(r["data"].get("handles") or []) == 7, r["data"])

    print("\n2) get_entities_stats(layer=LEN_SMALL)")
    r = cad.call("get_entities_stats", {"layer": "LEN_SMALL"})
    d = r["data"]
    line_g = group_of(d, "by_type", "LINE")
    circ_g = group_of(d, "by_type", "CIRCLE")
    text_g = group_of(d, "by_type", "TEXT")

    check("LINE count=5", (line_g or {}).get("count") == 5, line_g)
    check("LINE length_count=5", (line_g or {}).get("length_count") == 5, line_g)
    check("LINE length_sum=1500", abs(((line_g or {}).get("length_sum") or 0) - 1500.0) < 1e-6, line_g)

    check("CIRCLE length_count=1", (circ_g or {}).get("length_count") == 1, circ_g)
    check("CIRCLE length_sum≈周长 62.8319",
          abs(((circ_g or {}).get("length_sum") or 0) - 62.831853) < 0.01, circ_g)

    check("TEXT 不计长度", (text_g or {}).get("length_count") in (None, 0), text_g)

    print("\n3) 面积字段回归：CIRCLE area_sum≈314.1593")
    check("CIRCLE area_sum≈πr²",
          abs(((circ_g or {}).get("area_sum") or 0) - 314.159265) < 0.01, circ_g)

    # ---------------- 与 measure 对账 ----------------
    print("\n4) 同层 LINE 全部 handle 喂 measure，对账 length_sum")
    r = cad.call("find_entities", {"layer": "LEN_SMALL", "type": "LINE", "limit": 200})
    handles = [x["handle"] for x in (r["data"].get("matches") or [])]
    check("拿到 5 个 LINE handle", len(handles) == 5, r["data"])
    if handles:
        rm = cad.call("measure", {"handles": handles})
        md = rm["data"]
        check("measure.total_length == stats.length_sum",
              abs((md.get("total_length") or 0) - ((line_g or {}).get("length_sum") or 0)) < 1e-6,
              {"measure": md.get("total_length"), "stats": (line_g or {}).get("length_sum")})

    # ---------------- 大层：250 条线 ----------------
    print("\n5) 画 LEN_BIG：250 条长度 1 的线")
    big = [{"kind": "line", "points": [[0, i], [1, i]]} for i in range(250)]
    r = cad.call("draw_entities", {"layer": "LEN_BIG", "entities": big})
    check("画了 250 个", len(r["data"].get("handles") or []) == 250, {"n": len(r["data"].get("handles") or [])})

    print("\n6) get_entities_stats(layer=LEN_BIG)")
    r = cad.call("get_entities_stats", {"layer": "LEN_BIG"})
    d = r["data"]
    g = group_of(d, "by_type", "LINE")
    check("length_count=250", (g or {}).get("length_count") == 250, g)
    check("length_sum=250", abs(((g or {}).get("length_sum") or 0) - 250.0) < 1e-6, g)
    check("total_entities=250", d.get("total_entities") == 250, d.get("total_entities"))

    print("\n7) find_entities 截断：total_matches=250、truncated=true")
    r = cad.call("find_entities", {"layer": "LEN_BIG", "type": "LINE", "limit": 200})
    fd = r["data"]
    check("total_matches=250", fd.get("total_matches") == 250, fd.get("total_matches"))
    check("truncated=true", fd.get("truncated") is True, fd.get("truncated"))
    check("length_count == total_matches",
          (g or {}).get("length_count") == fd.get("total_matches"),
          {"stats": (g or {}).get("length_count"), "total_matches": fd.get("total_matches")})

    print("\n" + "=" * 60)
    print(f"check: {FAIL} 败")
    print("=" * 60)
    return 1 if FAIL else 0


if __name__ == "__main__":
    sys.exit(main())
