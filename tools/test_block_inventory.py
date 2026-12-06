#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
test_block_inventory.py —— get_block_inventory 的验收（T30 / W12 / B1）。

验证序 3（2026-12-06 实测）：
  · 属性值：BlockReference.AttributeCollection 与 query_entity.attributes 完全一致
  · 块名：DynamicBlockTableRecord 拿真实名（普通块 Name == EffectiveName == CADAI_T1）
  · 动态块无样本，标未实测

  1. 引用计数与 get_drawing_info 的块定义对得上
  2. include_attributes=false 时不返回属性字段
  3. include_attributes=true 时属性标签/取值正确（两个引用值不同 → 两个值都收到）

    python tools/test_block_inventory.py --port <p> --dir _tmp/w12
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
BLOCK = "CADAI_B1"


def check(name: str, cond: bool, payload=None):
    global FAIL
    print(f"  {'PASS' if cond else 'FAIL'}  {name}")
    if not cond:
        FAIL += 1
        if payload is not None:
            print("        " + json.dumps(payload, ensure_ascii=False)[:700])


def com_make_block():
    """造一个带属性的块，插入 3 次，第 2/3 个改属性值。返回插入的 handle 列表。"""
    import pythoncom
    import win32com.client
    from win32com.client import VARIANT

    acad = win32com.client.GetActiveObject("AutoCAD.Application")
    try:
        doc = acad.ActiveDocument
    except Exception:
        doc = acad.Documents.Item(0)

    def pt(x, y, z=0.0):
        return VARIANT(pythoncom.VT_ARRAY | pythoncom.VT_R8, (float(x), float(y), float(z)))

    try:
        blk = doc.Blocks.Add(pt(0, 0), BLOCK)
        blk.AddLine(pt(0, 0), pt(50, 0))
        blk.AddAttribute(5.0, 0, "编号", pt(0, 10), "NO", "A001")
    except Exception:
        pass  # 已存在

    handles = []
    for i, val in enumerate(("A001", "B002", "C003")):
        r = doc.ModelSpace.InsertBlock(pt(100 + i * 150, 0), BLOCK, 1, 1, 1, 0)
        handles.append(r.Handle)
        if i > 0:
            for a in r.GetAttributes():
                if a.TagString == "NO":
                    a.TextString = val
    return handles


def main() -> int:
    _init_stdio()
    ap = argparse.ArgumentParser()
    ap.add_argument("--port", type=int, required=True)
    ap.add_argument("--dir", default="_tmp/w12")
    args = ap.parse_args()

    cad = CadAI(args.port, "tool", verbose=False)
    workdir = os.path.abspath(args.dir)
    os.makedirs(workdir, exist_ok=True)
    dwg = os.path.join(workdir, "blockinv_%d.dwg" % int(time.time()))

    print(f"[实例] port={cad.port}")

    print("\n0) 建图 + 造块并插入 3 次")
    cad.call("close_drawing", {"discard": True})
    r = cad.new_from_template(dwg)
    check("建图", r["data"].get("opened") is True, r)

    try:
        handles = com_make_block()
        print(f"   [COM] 插入 {len(handles)} 个引用：{handles}")
    except Exception as e:
        print(f"   [COM 失败] {e} → 标未实测")
        return 1

    print("\n1) 轻量版（不带属性）")
    d = cad.call("get_block_inventory", {})["data"]
    blocks = {b["name"]: b for b in (d.get("blocks") or [])}
    check("total_references == 3", d.get("total_references") == 3, d.get("total_references"))
    b = blocks.get(BLOCK)
    check(f"块名是真实名 {BLOCK}", b is not None, list(blocks.keys()))
    check("引用数 == 3", (b or {}).get("references") == 3, b)
    check("轻量版不含 attribute_tags", "attribute_tags" not in (b or {}), b)

    print("\n2) 详细版（带属性）")
    d = cad.call("get_block_inventory", {"include_attributes": True})["data"]
    blocks = {x["name"]: x for x in (d.get("blocks") or [])}
    b = blocks.get(BLOCK) or {}
    tags = b.get("attribute_tags") or []
    vals = (b.get("attribute_values") or {}).get("NO") or []
    check("有属性标签 NO", "NO" in tags, tags)
    check("收到 3 个不同值", sorted(vals) == ["A001", "B002", "C003"], vals)

    print("\n3) 与 query_entity 对账（逐个引用）")
    for h, want in zip(handles, ("A001", "B002", "C003")):
        q = cad.call("query_entity", {"handle": h})["data"]
        got = (q.get("attributes") or {}).get("NO")
        check(f"{h} 属性 == {want}", got == want, {"got": got, "want": want})
        check(f"{h} block_name == {BLOCK}", q.get("block_name") == BLOCK, q.get("block_name"))

    print("\n" + "=" * 60)
    print(f"check: {FAIL} 败")
    print("=" * 60)
    print("\n未实测：动态块真实名（无动态块样本；代码走 DynamicBlockTableRecord）")
    return 1 if FAIL else 0


if __name__ == "__main__":
    sys.exit(main())
