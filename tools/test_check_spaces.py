#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
test_check_spaces.py —— W05 / T24：check_drawing 的 coverage.spaces（A3）。

验的是「按需求验收通过时，仍提醒布局没查」：
  1. 没有非空布局：spaces.not_checked 为空，note 与改造前逐字节一致
  2. 布局里有实体：not_checked 列出该布局 + entity_count，note 追加提醒
  3. 传 requirements 且全通过：note 里仍有布局未检查的提醒（不被覆盖）
  4. 视口不算「布局里有内容」：默认布局天生带视口，不该被报成未检查

布局实体用 COM 放（CadAI 没有往布局画的工具）。

    python tools/test_check_spaces.py --port <p> --dir _tmp/w05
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
BASE_NOTE = "只检查模型空间；改完再跑一次本检查，ok=true 才算收工。"


def check(name: str, cond: bool, payload=None):
    global FAIL
    print(f"  {'PASS' if cond else 'FAIL'}  {name}")
    if not cond:
        FAIL += 1
        if payload is not None:
            print("        " + json.dumps(payload, ensure_ascii=False)[:800])


def com_add_to_layout(workdir):
    """用 COM 往第一个非模型布局里放一条线 + 一个圆，返回布局名。

    点坐标必须包成 VARIANT(VT_ARRAY|VT_R8)，直接传 tuple 会 E_INVALIDARG。
    """
    import pythoncom
    import win32com.client
    from win32com.client import VARIANT

    acad = win32com.client.GetActiveObject("AutoCAD.Application")
    doc = acad.ActiveDocument

    target = None
    for i in range(doc.Layouts.Count):
        lo = doc.Layouts.Item(i)
        if not lo.ModelType:
            target = lo
            break
    if target is None:
        raise RuntimeError("没有非模型布局")

    def pt(x, y):
        return VARIANT(pythoncom.VT_ARRAY | pythoncom.VT_R8, (float(x), float(y), 0.0))

    target.Block.AddLine(pt(0, 0), pt(100, 0))
    target.Block.AddCircle(pt(50, 20), 10.0)
    return target.Name


def main() -> int:
    _init_stdio()
    ap = argparse.ArgumentParser()
    ap.add_argument("--port", type=int, required=True)
    ap.add_argument("--dir", default="_tmp/w05")
    args = ap.parse_args()

    cad = CadAI(args.port, "tool", verbose=False)
    workdir = os.path.abspath(args.dir)
    os.makedirs(workdir, exist_ok=True)
    dwg = os.path.join(workdir, "spaces_%d.dwg" % int(time.time()))

    print(f"[实例] port={cad.port}")

    print("\n0) 建图")
    cad.call("close_drawing", {"discard": True})
    r = cad.new_from_template(dwg)
    check("建图", r["data"].get("opened") is True, r)

    # ---------------- 1) 空布局：不追加 ----------------
    print("\n1) 只有视口、没有实体的布局 → 不报未检查")
    d = cad.call("check_drawing", {})["data"]
    cov = d.get("coverage") or {}
    sp = cov.get("spaces") or {}
    nc = sp.get("not_checked") or []
    check("spaces.checked == ['modelspace']", sp.get("checked") == ["modelspace"], sp)
    check("not_checked 为空（视口不算内容）", len(nc) == 0, nc)
    check("note 与改造前逐字节一致", d.get("note") == BASE_NOTE, d.get("note"))

    # ---------------- 2) 布局有实体：追加提醒 ----------------
    print("\n2) 往布局里放 1 条线 + 1 个圆")
    try:
        layout_name = com_add_to_layout(workdir)
        print(f"   [COM] 已写入布局「{layout_name}」")
    except Exception as e:
        print(f"   [COM 失败] {e}")
        print("   → 验收 2/3 标未实测")
        print("\n" + "=" * 60)
        print(f"check: {FAIL} 败（验收 2/3 未实测）")
        print("=" * 60)
        return 1 if FAIL else 0

    d = cad.call("check_drawing", {})["data"]
    cov = d.get("coverage") or {}
    nc = (cov.get("spaces") or {}).get("not_checked") or []
    check("not_checked 有 1 项", len(nc) == 1, nc)
    if nc:
        item = nc[0]
        check("space 名对得上", item.get("space") == layout_name, item)
        check("entity_count == 2（线+圆，视口不计）", item.get("entity_count") == 2, item)
        check("带 reason", "模型空间" in (item.get("reason") or ""), item)
    note = d.get("note") or ""
    check("note 含『布局未检查』", "布局未检查" in note, note)
    check("note 含布局名", layout_name in note, note)
    check("note 仍含『只检查模型空间』", "只检查模型空间" in note, note)

    # ---------------- 3) 传 requirements 全通过：提醒不被覆盖 ----------------
    print("\n3) 传 requirements（modelspace 里 0 条线，min=0 必过）→ note 仍提醒布局")
    d = cad.call("check_drawing", {
        "requirements": [{"kind": "count", "target": "type:LINE", "min": 0}]
    })["data"]
    note = d.get("note") or ""
    check("requirements 全通过", (d.get("coverage") or {}).get("requirements", {}).get("not_pass") == 0, d.get("coverage"))
    check("note 仍是 requirements 口径（不是原句）", "requirements" in note, note)
    check("note 仍含『布局未检查』", "布局未检查" in note, note)

    print("\n" + "=" * 60)
    print(f"check: {FAIL} 败")
    print("=" * 60)
    return 1 if FAIL else 0


if __name__ == "__main__":
    sys.exit(main())
