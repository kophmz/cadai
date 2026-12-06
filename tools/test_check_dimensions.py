#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
test_check_dimensions.py —— 两条标注文字规则（T27 / W09 / A2-2）。

正反例：
  正常  Ø150 / R50 / 100          → 不报
  重复  ØØ150 / %%c%%c150 / R R50 → DIMENSION_DOUBLE_PREFIX
  控制符 100^2                     → TEXT_CARET_CODE

还要验：
  · 两条都是 warning（不让以前能过的图突然 ok=false）
  · checks=["dimensions"] 时 coverage.checked 只有它，其余 8 条进 not_checked

    python tools/test_check_dimensions.py --port <p> --dir _tmp/w09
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
ALL_RULES = ["empty_text", "zero_length", "dimensions", "layers", "blocks",
             "xrefs", "proxy", "fonts", "units"]


def check(name: str, cond: bool, payload=None):
    global FAIL
    print(f"  {'PASS' if cond else 'FAIL'}  {name}")
    if not cond:
        FAIL += 1
        if payload is not None:
            print("        " + json.dumps(payload, ensure_ascii=False)[:700])


def com_set_texts(pairs, retries=4):
    """CAD 刚启动或刚跑完上一个脚本时，Documents 会短暂拿不到，必须重试。"""
    import time
    import win32com.client
    last = None
    for _ in range(retries):
        try:
            acad = win32com.client.GetActiveObject("AutoCAD.Application")
            try:
                doc = acad.ActiveDocument
            except Exception:
                doc = acad.Documents.Item(0)
            for h, t in pairs:
                doc.HandleToObject(h).TextOverride = t
            return
        except Exception as e:
            last = e
            time.sleep(2)
    raise last


def main() -> int:
    _init_stdio()
    ap = argparse.ArgumentParser()
    ap.add_argument("--port", type=int, required=True)
    ap.add_argument("--dir", default="_tmp/w09")
    args = ap.parse_args()

    cad = CadAI(args.port, "tool", verbose=False)
    workdir = os.path.abspath(args.dir)
    os.makedirs(workdir, exist_ok=True)
    dwg = os.path.join(workdir, "dimrules_%d.dwg" % int(time.time()))

    print(f"[实例] port={cad.port}")

    print("\n0) 建图 + 画 5 个标注")
    cad.call("close_drawing", {"discard": True})
    r = cad.new_from_template(dwg)
    check("建图", r["data"].get("opened") is True, r)

    pts = [[[0, 0], [100, 0], [50, 20]],
           [[0, 40], [100, 40], [50, 60]],
           [[0, 80], [100, 80], [50, 100]],
           [[0, 120], [100, 120], [50, 140]],
           [[0, 160], [100, 160], [50, 180]]]
    pts = pts + [[[0, 200], [100, 200], [50, 220]],   # 5：带 <>，不脱钩
                   [[0, 250], [1, 250], [0.5, 270]]]  # 6：1mm 短标注
    r = cad.call("draw_entities", {"layer": "DIMR",
                                   "entities": [{"kind": "dimension", "points": p} for p in pts]})
    hs = list(r["data"].get("handles") or [])
    check("画了 7 个标注", len(hs) == 7, r["data"])
    if len(hs) < 7:
        return 1

    # 0=正常Ø150 1=重复ØØ 2=重复R R 3=含^ 4=正常R50 5=带<>（不脱钩）
    try:
        com_set_texts([(hs[0], "Ø150"), (hs[1], "ØØ150"), (hs[2], "R R50"),
                       (hs[3], "100^2"), (hs[4], "R50"), (hs[5], "<>±0.1")])
        # hs[6] 保持默认文字（1mm 短标注），不用改
        print("   [COM] 文字已写入")
    except Exception as e:
        print(f"   [COM 失败] {e} → 标未实测")
        return 1

    print("\n1) 只跑 dimensions")
    d = cad.call("check_drawing", {"checks": ["dimensions"]})["data"]
    cov = d.get("coverage") or {}
    fixed = cov.get("fixed_checks") or {}
    check("coverage.checked 只有 dimensions", fixed.get("checked") == ["dimensions"], fixed)
    check("not_checked 有 9 条", len(fixed.get("not_checked") or []) == 9, fixed.get("not_checked"))

    fs = d.get("findings") or []
    by_code = {}
    for f in fs:
        by_code.setdefault(f.get("code"), []).append(f)

    dp = by_code.get("DIMENSION_DOUBLE_PREFIX") or []
    ct = by_code.get("TEXT_CARET_CODE") or []

    dp_handles = []
    for f in dp:
        dp_handles += ((f.get("detail") or {}).get("handles") or [])
    ct_handles = []
    for f in ct:
        ct_handles += ((f.get("detail") or {}).get("handles") or [])

    check("DIMENSION_DOUBLE_PREFIX 报出", len(dp) >= 1, fs)
    check("重复 ØØ 命中", hs[1] in dp_handles, {"want": hs[1], "got": dp_handles})
    check("重复 R R 命中", hs[2] in dp_handles, {"want": hs[2], "got": dp_handles})
    check("正常 Ø150 不报", hs[0] not in dp_handles, dp_handles)
    check("正常 R50 不报", hs[4] not in dp_handles, dp_handles)

    check("TEXT_CARET_CODE 报出", len(ct) >= 1, fs)
    check("含 ^ 命中", hs[3] in ct_handles, {"want": hs[3], "got": ct_handles})

    st = by_code.get("DIMENSION_STALE") or []
    st_handles = []
    for f in st:
        st_handles += ((f.get("detail") or {}).get("handles") or [])
    check("DIMENSION_STALE 报出", len(st) >= 1, fs)
    check("手改 Ø150 被列为脱钩", hs[0] in st_handles, st_handles)
    check("带 <> 的不算脱钩", hs[5] not in st_handles, {"want_not": hs[5], "got": st_handles})
    check("脱钩是 info 级", all(f.get("severity") == "info" for f in st), [f.get("severity") for f in st])

    ts = by_code.get("ANNOTATION_TOO_SMALL") or []
    ts_handles = []
    for f in ts:
        ts_handles += ((f.get("detail") or {}).get("handles") or [])
    check("ANNOTATION_TOO_SMALL 报出", len(ts) >= 1, fs)
    check("1mm 短标注命中", hs[6] in ts_handles, {"want": hs[6], "got": ts_handles})
    check("100mm 正常标注不报", hs[0] not in ts_handles, ts_handles)

    print("\n2) 两条规则都是 warning（不让 ok 变 false）")
    sev = [f.get("severity") for f in fs if f.get("code") in
           ("DIMENSION_DOUBLE_PREFIX", "TEXT_CARET_CODE", "ANNOTATION_TOO_SMALL")]
    check("severity 全为 warning", sev and all(s == "warning" for s in sev), sev)
    check("ok 仍为 true", d.get("ok") is True, d.get("ok"))

    print("\n3) 不传 checks 时 9 条全查")
    d2 = cad.call("check_drawing", {})["data"]
    fixed2 = (d2.get("coverage") or {}).get("fixed_checks") or {}
    check("checked 有 10 项", len(fixed2.get("checked") or []) == 10, fixed2.get("checked"))

    print("\n" + "=" * 60)
    print(f"check: {FAIL} 败")
    print("=" * 60)
    return 1 if FAIL else 0


if __name__ == "__main__":
    sys.exit(main())
