#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
demo_roundtrip.py —— 主代理 / 子代理 分工的最小闭环验证。

分工：
    子代理（CadAI）只干"手脚"：落图、读数、聚合，全在 CAD 进程内完成。
    主代理（DSH）干"脑子"：自己生成数据、自己算一遍、按 handle 逐条对账、出明细表。

流程（幂等，可反复跑）：
    1. 清掉测试图层里的旧圆
    2. 按 3 个图层落 24 个已知半径的圆，记下每个 handle 应对应的半径
    3. 让 CAD 回传 find_entities + get_entities_stats
    4. 主代理独立算面积，逐条比对，再比对聚合值
    5. 写出 CSV 审计表

跑法（只在废弃的 Drawing1 上跑）：
    python tools/demo_roundtrip.py --port 5298
"""

from __future__ import annotations

import argparse
import csv
import json
import math
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from cadai import _init_stdio  # noqa: E402
from cadai_orch import CadAI  # noqa: E402

LAYERS = ["DL-CIRCLE-A", "DL-CIRCLE-B", "DL-CIRCLE-C"]
RADII = [10, 20, 30, 40, 50, 60, 70, 80, 90, 100, 110, 120,
         130, 140, 150, 160, 170, 180, 190, 200, 210, 220, 230, 240]


def plan() -> list[dict]:
    """主代理侧的施工计划：每条都带 handle=None，落图后回填。"""
    items = []
    for i, r in enumerate(RADII):
        items.append({
            "layer": LAYERS[i % len(LAYERS)],
            "radius": float(r),
            "cx": float((i % 6) * 600),
            "cy": float((i // 6) * 600),
            "expect_area": round(math.pi * r * r, 4),
            "handle": None,
        })
    return items


def cleanup(cad: CadAI) -> int:
    found = cad.call("find_entities", {"type": "CIRCLE", "limit": 200})["data"]
    handles = [m["handle"] for m in found.get("matches", [])]
    if not handles:
        return 0
    res = cad.call("delete_entity", {"handles": handles, "confirm": True})["data"]
    return len(handles)


def draw(cad: CadAI, items: list[dict]) -> None:
    for layer in LAYERS:
        batch = [it for it in items if it["layer"] == layer]
        payload = [{"kind": "circle", "points": [[it["cx"], it["cy"]]], "radius": it["radius"]}
                   for it in batch]
        res = cad.call("draw_entities", {"layer": layer, "entities": payload})["data"]
        for it, h in zip(batch, res.get("handles", [])):
            it["handle"] = h


def main() -> int:
    _init_stdio()
    ap = argparse.ArgumentParser()
    ap.add_argument("--port", type=int, default=None)
    ap.add_argument("--mode", choices=["auto", "tool", "agent"], default="auto")
    ap.add_argument("--out", default="out/circle_audit.csv")
    args = ap.parse_args()

    cad = CadAI(args.port, args.mode, verbose=False)
    print(f"[实例] port={cad.port}   通道={'tool（直连，无子模型）' if cad.has_tool_channel() else 'agent（子代理代跑）'}")

    items = plan()
    print(f"[清理] 删掉旧圆 {cleanup(cad)} 个")

    draw(cad, items)
    missing = [it for it in items if not it["handle"]]
    print(f"[落图] 24 个圆完成，handle 回填 {24 - len(missing)}/24")

    # ---- 子代理只负责把数据交回来 ----
    found = cad.call("find_entities", {"type": "CIRCLE", "limit": 200})["data"]
    stats = cad.call("get_entities_stats", {"type": "CIRCLE"})["data"]

    by_handle = {m["handle"]: m for m in found.get("matches", [])}
    print(f"[读数] CAD 回传 {len(by_handle)} 个圆（total_matches={found.get('total_matches')}）")

    # ---- 主代理逐条对账 ----
    rows, bad = [], 0
    for it in items:
        m = by_handle.get(it["handle"])
        if not m:
            rows.append({**it, "cad_area": None, "delta": None, "ok": False})
            bad += 1
            continue
        cad_area = float(m.get("area") or 0.0)
        delta = round(cad_area - it["expect_area"], 4)
        ok = abs(delta) <= 0.01
        rows.append({**it, "cad_area": cad_area, "cad_layer": m.get("layer"),
                     "delta": delta, "ok": ok})
        bad += 0 if ok else 1

    agg_ok = True
    bt = (stats.get("by_type") or [{}])[0] if stats else {}
    expect_sum = round(sum(it["expect_area"] for it in items), 4)
    checks = [
        ("圆数量", 24, stats.get("total_entities")),
        ("面积合计", expect_sum, bt.get("area_sum")),
        ("最大面积", round(max(it["expect_area"] for it in items), 4), bt.get("area_max")),
        ("最小面积", round(min(it["expect_area"] for it in items), 4), bt.get("area_min")),
    ]
    print("\n[主代理] 聚合对账")
    for name, exp, got in checks:
        try:
            ok = abs(float(got) - float(exp)) <= 0.02
        except Exception:
            ok = False
        agg_ok &= ok
        print(f"  {name:<6} 期望={exp:<14} CAD={str(got):<14} {'OK' if ok else 'MISMATCH'}")

    print(f"\n[主代理] 逐条对账：{len(rows) - bad}/{len(rows)} 条面积一致（容差 0.01）")
    if bad:
        for r in rows:
            if not r["ok"]:
                print(f"  ! handle={r['handle']} r={r['radius']} 期望={r['expect_area']} CAD={r['cad_area']} δ={r['delta']}")

    os.makedirs(os.path.dirname(args.out) or ".", exist_ok=True)
    with open(args.out, "w", encoding="utf-8-sig", newline="") as f:
        w = csv.DictWriter(f, fieldnames=["handle", "layer", "radius", "cx", "cy",
                                          "expect_area", "cad_area", "delta", "ok"])
        w.writeheader()
        for r in rows:
            w.writerow({k: r.get(k) for k in w.fieldnames})
    print(f"[产出] 审计明细：{args.out}")

    all_ok = (bad == 0) and agg_ok
    print("\n结论：" + ("CAD 回传数据与主代理独立计算完全一致" if all_ok
                       else "存在偏差，见上面的明细"))
    return 0 if all_ok else 4


if __name__ == "__main__":
    raise SystemExit(main())
