#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
audit_report.py —— 读 cadbatch 导出的 *.cadai.json，出一份图纸体检报告。

不做任何 CAD 操作，纯离线分析：把 json 变成"哪里有问题"的清单。
用法：
    python tools/audit_report.py out/realjson --xlsx out/real_audit.xlsx
"""

from __future__ import annotations

import argparse
import glob
import json
import os
from collections import Counter

TYPE_CN = {
    "LINE": "直线", "POLYLINE": "多段线", "POLYLINE2D": "二维多段线", "POLYLINE3D": "三维多段线",
    "LWPOLYLINE": "多段线", "BLOCKREFERENCE": "块参照", "INSERT": "块参照",
    "DBTEXT": "单行文字", "TEXT": "单行文字", "MTEXT": "多行文字", "ATTRIBUTEDEFINITION": "属性定义",
    "ATTRIBUTE": "属性", "ARC": "圆弧", "CIRCLE": "圆", "HATCH": "填充", "SOLID": "实体填充",
    "DBPOINT": "点", "POINT": "点", "SPLINE": "样条", "ELLIPSE": "椭圆",
    "ALIGNEDDIMENSION": "对齐标注", "ROTATEDDIMENSION": "转角标注", "POINT3ANGULARDIMENSION": "三维标注",
    "PROXYENTITY": "代理对象", "OLE2FRAME": "OLE对象", "VIEWPORT": "视口",
    "RASTERIMAGE": "光栅图", "WIPEOUT": "遮罩", "TABLE": "表格", "MLEADER": "多重引线",
}


def cn(name: str) -> str:
    return TYPE_CN.get((name or "").upper(), name)


def load(folder: str) -> list[dict]:
    files = sorted(glob.glob(os.path.join(folder, "*.cadai.json")))
    out = []
    for f in files:
        with open(f, "r", encoding="utf-8") as fh:
            d = json.load(fh)
        d["_json"] = os.path.basename(f)
        out.append(d)
    return out


def audit(docs: list[dict]) -> tuple[list[dict], list[dict]]:
    """返回 (明细行, 问题行)。"""
    rows, issues = [], []
    globals()['_LAYER_ROWS'] = []
    globals()['_PROXY_ROWS'] = []

    for d in docs:
        name = os.path.basename(d.get("file", d["_json"]))
        total = d.get("modelspace_total") or 0
        layers = d.get("layers") or []
        types = {t["type"].upper(): t["count"] for t in (d.get("by_type") or [])}
        used_layers = {ln["name"] for ln in layers if (ln.get("entities") or 0) > 0}
        empty_layers = [ln["name"] for ln in layers if (ln.get("entities") or 0) == 0]
        off_layers = [(ln["name"], ln.get("entities") or 0) for ln in layers
                      if ln.get("on") is False and (ln.get("entities") or 0) > 0]
        frozen_layers = [(ln["name"], ln.get("entities") or 0) for ln in layers
                         if ln.get("frozen") and (ln.get("entities") or 0) > 0]
        locked_layers = [(ln["name"], ln.get("entities") or 0) for ln in layers
                         if ln.get("locked") and (ln.get("entities") or 0) > 0]
        text_n = types.get("DBTEXT", 0) + types.get("TEXT", 0) + types.get("MTEXT", 0)
        blocks = d.get("block_definitions") or 0
        inserts = types.get("BLOCKREFERENCE", 0) + types.get("INSERT", 0)
        units = d.get("units") or "Undefined"

        # 隐患图层明细：关闭/冻结/锁定 且仍有实体
        for ln in layers:
            state = []
            if ln.get("on") is False: state.append("关闭")
            if ln.get("frozen"): state.append("冻结")
            if ln.get("locked"): state.append("锁定")
            if state and (ln.get("entities") or 0) > 0:
                tc = ln.get("types") or {}
                globals()['_LAYER_ROWS'].append({
                    "文件": name,
                    "图层": ln["name"],
                    "状态": "+".join(state),
                    "实体数": ln.get("entities"),
                    "构成": "，".join(f"{cn(k)} {v}" for k, v in
                                    sorted(tc.items(), key=lambda kv: -kv[1])[:6]) or "-",
                })

        for p in (d.get("proxy_entities") or []):
            at = p.get("at") or []
            globals()['_PROXY_ROWS'].append({
                "文件": name,
                "handle": p.get("handle"),
                "图层": p.get("layer"),
                "类名": p.get("class"),
                "中心点": f"{at[0]}, {at[1]}" if len(at) == 2 else "",
            })

        rows.append({
            "文件": name,
            "实体数": total,
            "图层数": len(layers),
            "有实体图层": len(used_layers),
            "空图层": len(empty_layers),
            "块定义": blocks,
            "块参照": inserts,
            "文字数": text_n,
            "代理对象": types.get("PROXYENTITY", 0),
            "单位": units,
            "有范围": "是" if d.get("extents") else "否",
            "实体构成": "，".join(f"{cn(k)} {v}" for k, v in
                                sorted(types.items(), key=lambda kv: -kv[1])[:6]),
        })

        def add(sev: str, rule: str, detail: str):
            issues.append({"文件": name, "严重度": sev, "规则": rule, "说明": detail})

        if total == 0:
            add("P1", "空图纸", "模型空间没有任何实体")
        elif total < 50:
            add("P3", "实体极少", f"只有 {total} 个实体，确认是不是没画完或引用丢失")

        if units in ("Undefined", "0"):
            add("P1", "单位未定义", "INSUNITS=0，插入/测量时容易差 1 倍或 1000 倍")

        if types.get("PROXYENTITY", 0):
            add("P1", "存在代理对象",
                f"{types['PROXYENTITY']} 个 PROXYENTITY（其它软件写的自定义对象），"
                "换机器/降版本可能显示不出来或直接丢")

        if "0" in used_layers:
            n = next(ln["entities"] for ln in layers if ln["name"] == "0")
            add("P2", "实体画在 0 层", f"0 层上有 {n} 个实体，出图线宽/打印样式不受控")

        if len(layers) >= 4 and len(empty_layers) / len(layers) > 0.5:
            add("P2", "空图层过多",
                f"{len(empty_layers)}/{len(layers)} 个图层没有任何实体：{', '.join(empty_layers[:12])}"
                + ("…" if len(empty_layers) > 12 else ""))

        if off_layers:
            add("P2", "关闭图层上有实体",
                "；".join(f"{n}({c})" for n, c in off_layers[:8]) + " —— 关闭层的对象看不见，容易被漏改或误删")
        if frozen_layers:
            add("P2", "冻结图层上有实体",
                "；".join(f"{n}({c})" for n, c in frozen_layers[:8]))
        if locked_layers:
            add("P3", "锁定图层上有实体",
                "；".join(f"{n}({c})" for n, c in locked_layers[:8]) + " —— 后续批量修改会被拦")

        if blocks > 20 and inserts == 0:
            add("P3", "块定义全是垃圾", f"{blocks} 个块定义但 0 个块参照，图里没人用")
        elif blocks > 0 and inserts > 0 and blocks > inserts * 3:
            add("P3", "空闲块定义偏多", f"块定义 {blocks} 个、块参照 {inserts} 个")

        if total > 300 and text_n / max(total, 1) > 0.5:
            add("P3", "文字占比过高", f"{text_n}/{total} 是文字，可能被炸开过或标注没做成块")

        if not d.get("extents") and total > 0:
            add("P3", "取不到图形范围", "实体可能都在不可见区域，或全是点/文字")

    return rows, issues


def write_xlsx(rows: list[dict], issues: list[dict], path: str) -> None:
    from openpyxl import Workbook
    from openpyxl.styles import Alignment, Font, PatternFill

    wb = Workbook()
    head_fill = PatternFill("solid", fgColor="1F3864")
    head_font = Font(color="FFFFFF", bold=True)

    def style_sheet(ws, widths):
        for c in ws[1]:
            c.fill = head_fill
            c.font = head_font
            c.alignment = Alignment(vertical="center")
        for i, w in enumerate(widths, start=1):
            ws.column_dimensions[chr(64 + i)].width = w
        ws.freeze_panes = "A2"

    # 1) 明细
    ws = wb.active
    ws.title = "图纸明细"
    heads = list(rows[0].keys())
    ws.append(heads)
    for r in rows:
        ws.append([r[h] for h in heads])
    style_sheet(ws, [42, 9, 8, 11, 9, 9, 9, 9, 10, 13, 8, 70])

    # 2) 问题清单
    ws2 = wb.create_sheet("问题清单")
    ws2.append(["文件", "严重度", "规则", "说明"])
    sev_color = {"P1": "C00000", "P2": "BF8F00", "P3": "595959"}
    order = {"P1": 0, "P2": 1, "P3": 2}
    for it in sorted(issues, key=lambda x: (order.get(x["严重度"], 9), x["文件"])):
        ws2.append([it["文件"], it["严重度"], it["规则"], it["说明"]])
    for row in ws2.iter_rows(min_row=2):
        row[1].font = Font(color=sev_color.get(row[1].value, "000000"), bold=True)
    style_sheet(ws2, [40, 9, 18, 100])
    for row in ws2.iter_rows(min_row=2):
        row[3].alignment = Alignment(wrap_text=True, vertical="top")

    # 3) 隐患图层
    lay = globals().get('_LAYER_ROWS') or []
    ws4 = wb.create_sheet("隐患图层")
    ws4.append(["文件", "图层", "状态", "实体数", "构成"])
    for r in lay:
        ws4.append([r["文件"], r["图层"], r["状态"], r["实体数"], r["构成"]])
    style_sheet(ws4, [40, 26, 12, 9, 60])

    # 4) 代理对象
    prox = globals().get('_PROXY_ROWS') or []
    ws5 = wb.create_sheet("代理对象")
    ws5.append(["文件", "handle", "图层", "类名", "中心点"])
    for r in prox:
        ws5.append([r["文件"], r["handle"], r["图层"], r["类名"], r["中心点"]])
    style_sheet(ws5, [40, 10, 22, 26, 20])

    # 5) 汇总
    ws3 = wb.create_sheet("汇总")
    sev = Counter(i["严重度"] for i in issues)
    by_rule = Counter(i["规则"] for i in issues)
    ws3.append(["指标", "值"])
    ws3.append(["图纸数", len(rows)])
    ws3.append(["实体合计", sum(r["实体数"] for r in rows)])
    ws3.append(["图层合计", sum(r["图层数"] for r in rows)])
    ws3.append(["P1 严重", sev.get("P1", 0)])
    ws3.append(["P2 中等", sev.get("P2", 0)])
    ws3.append(["P3 提示", sev.get("P3", 0)])
    ws3.append([])
    ws3.append(["规则", "涉及图纸数"])
    for rule, n in by_rule.most_common():
        ws3.append([rule, n])
    style_sheet(ws3, [26, 14])

    os.makedirs(os.path.dirname(os.path.abspath(path)) or ".", exist_ok=True)
    wb.save(path)


def write_csv(issues: list[dict], path: str) -> None:
    import csv
    os.makedirs(os.path.dirname(os.path.abspath(path)) or ".", exist_ok=True)
    with open(path, "w", encoding="utf-8-sig", newline="") as f:
        w = csv.DictWriter(f, fieldnames=["文件", "严重度", "规则", "说明"])
        w.writeheader()
        w.writerows(issues)


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("jsondir")
    ap.add_argument("--xlsx", default="out/audit.xlsx")
    ap.add_argument("--csv", default=None)
    args = ap.parse_args()

    docs = load(args.jsondir)
    if not docs:
        print("没有找到 *.cadai.json，先跑 tools/cadbatch.py")
        return 2

    rows, issues = audit(docs)
    write_xlsx(rows, issues, args.xlsx)
    if args.csv:
        write_csv(issues, args.csv)

    sev = Counter(i["严重度"] for i in issues)
    print(f"图纸 {len(rows)} 张，问题 {len(issues)} 条（P1 {sev.get('P1',0)} / P2 {sev.get('P2',0)} / P3 {sev.get('P3',0)}）")
    for it in sorted(issues, key=lambda x: x["严重度"])[:12]:
        print(f"  [{it['严重度']}] {it['文件']} — {it['规则']}：{it['说明'][:80]}")
    print(f"\n报告：{args.xlsx}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
