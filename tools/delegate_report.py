#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
delegate_report.py —— 对账：子代理报的结果 vs 我独立测到的基线。

子代理说它清理了多少、改了什么，不能全信；这里拿之前只读导出（我独立跑的）
逐条比对实体数、图层数、单位，对不上的标红。

用法：
    python tools/delegate_report.py out/delegate_results.json --baseline out/realjson --xlsx out/delegate_report.xlsx
"""

from __future__ import annotations

import argparse
import json
import os


def load_baseline(folder: str) -> dict:
    base = {}
    for f in os.listdir(folder):
        if not f.endswith(".cadai.json"):
            continue
        with open(os.path.join(folder, f), "r", encoding="utf-8") as fh:
            d = json.load(fh)
        name = os.path.basename(d.get("file", f))
        base[name] = d
    return base


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("results")
    ap.add_argument("--baseline", default="out/realjson")
    ap.add_argument("--xlsx", default="out/delegate_report.xlsx")
    args = ap.parse_args()

    with open(args.results, "r", encoding="utf-8") as f:
        recs = json.load(f)
    base = load_baseline(args.baseline)

    rows = []
    for r in recs:
        name = r["file"]
        d = r.get("data") or {}
        b = base.get(name) or {}
        b_ent = b.get("modelspace_total")
        b_lay = len(b.get("layers") or [])
        b_off = sum(1 for ln in (b.get("layers") or []) if ln.get("on") is False)
        b_frz = sum(1 for ln in (b.get("layers") or []) if ln.get("frozen"))
        b_lck = sum(1 for ln in (b.get("layers") or []) if ln.get("locked"))

        claims_ent = d.get("entities_before")
        ent_ok = (b_ent is None) or (claims_ent == b_ent)
        units_ok = str(d.get("units_after", "")).lower() in ("mm", "millimeters", "4")
        done_ok = bool(d.get("saved")) and bool(d.get("closed"))

        rows.append({
            "文件": name,
            "子代理成功": "是" if r.get("ok") else "否",
            "工具调用": len(r.get("trace") or []),
            "耗时s": round((r.get("ms") or 0) / 1000, 1),
            "实体(基线)": b_ent,
            "实体(它报)": claims_ent,
            "实体数一致": "是" if ent_ok else "否",
            "图层(基线)": b_lay,
            "基线关闭层": b_off,
            "基线冻结层": b_frz,
            "基线锁定层": b_lck,
            "它开层": d.get("turned_on"),
            "它解冻": d.get("thawed"),
            "它解锁": d.get("unlocked"),
            "清理数": d.get("purged"),
            "单位": d.get("units_after"),
            "已存盘": "是" if d.get("saved") else "否",
            "已关闭": "是" if d.get("closed") else "否",
            "核对": "通过" if (r.get("ok") and ent_ok and units_ok and done_ok) else "异常",
        })

    try:
        from openpyxl import Workbook
        from openpyxl.styles import Alignment, Font, PatternFill

        wb = Workbook()
        ws = wb.active
        ws.title = "委派执行"
        heads = list(rows[0].keys())
        ws.append(heads)
        for r in rows:
            ws.append([r[h] for h in heads])
        for c in ws[1]:
            c.fill = PatternFill("solid", fgColor="1F3864")
            c.font = Font(color="FFFFFF", bold=True)
        for i in range(1, len(heads) + 1):
            ws.column_dimensions[chr(64 + i)].width = 14 if i > 4 else 40
        ws.freeze_panes = "B2"
        for row in ws.iter_rows(min_row=2):
            bad = row[-1].value != "通过"
            for c in row:
                if bad:
                    c.fill = PatternFill("solid", fgColor="FDE9E9")
                c.alignment = Alignment(vertical="center")

        ws2 = wb.create_sheet("汇总")
        ws2.append(["指标", "值"])
        ws2["A1"].font = ws2["B1"].font = Font(bold=True)
        ws2.append(["图纸数", len(rows)])
        ws2.append(["子代理全部成功", sum(1 for r in rows if r["子代理成功"] == "是")])
        ws2.append(["核对通过", sum(1 for r in rows if r["核对"] == "通过")])
        ws2.append(["开层合计", sum(r["它开层"] or 0 for r in rows)])
        ws2.append(["解冻合计", sum(r["它解冻"] or 0 for r in rows)])
        ws2.append(["解锁合计", sum(r["它解锁"] or 0 for r in rows)])
        ws2.append(["清理命名对象合计", sum(r["清理数"] or 0 for r in rows)])
        ws2.append(["总耗时分钟", round(sum(r["耗时s"] for r in rows) / 60, 1)])
        for i in (1, 2):
            ws2.column_dimensions[chr(64 + i)].width = 26 if i == 1 else 14

        os.makedirs(os.path.dirname(os.path.abspath(args.xlsx)) or ".", exist_ok=True)
        wb.save(args.xlsx)
        print(f"[XLSX] {args.xlsx}")
    except ImportError:
        print("缺 openpyxl，跳过 xlsx")

    ok = sum(1 for r in rows if r["核对"] == "通过")
    print(f"[核对] {ok}/{len(rows)} 通过")
    for r in rows:
        if r["核对"] != "通过":
            print(f"  ! {r['文件']}: 成功={r['子代理成功']} 实体一致={r['实体数一致']} "
                  f"单位={r['单位']} 存盘={r['已存盘']} 关闭={r['已关闭']}")
    print(f"  开层 {sum(r['它开层'] or 0 for r in rows)} / 解冻 {sum(r['它解冻'] or 0 for r in rows)}"
          f" / 解锁 {sum(r['它解锁'] or 0 for r in rows)} / 清理 {sum(r['清理数'] or 0 for r in rows)}")
    return 0 if ok == len(rows) else 4


if __name__ == "__main__":
    raise SystemExit(main())
