#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
test_printed_text.py —— PRINTED_TEXT_TOO_SMALL 的验收（T32 / W15-3）。

算法：遍历布局视口 → 用 ViewCenter/ViewHeight 算模型空间可见矩形 →
文字落在哪个视口就按 Height/ViewHeight 换算纸面字高 → 多视口取最小。

  1. 1:100 视口里，100mm 文字 → 纸面 1mm（< 2）→ 报出
  2. 同一视口里，500mm 文字 → 纸面 5mm（> 2）→ 不报
  3. 没有浮动视口的图 → coverage.fixed_checks.not_applicable 里有 printed_text

    python tools/test_printed_text.py --port <p> --dir _tmp/w15c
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


def com_add_viewport(scale, retries=4):
    """往第一个非模型布局加一个 1:100 之类的浮动视口，返回视口 handle。"""
    import pythoncom
    import win32com.client
    from win32com.client import VARIANT

    last = None
    for _ in range(retries):
        try:
            acad = win32com.client.GetActiveObject("AutoCAD.Application")
            try:
                doc = acad.ActiveDocument
            except Exception:
                doc = acad.Documents.Item(0)

            def pt(x, y, z=0.0):
                return VARIANT(pythoncom.VT_ARRAY | pythoncom.VT_R8, (float(x), float(y), float(z)))

            lo = None
            for i in range(doc.Layouts.Count):
                lay = doc.Layouts.Item(i)
                if not lay.ModelType:
                    lo = lay
                    break
            if lo is None:
                raise RuntimeError("没有非模型布局")

            try:
                doc.ActiveLayout = lo
            except Exception:
                pass
            vp = doc.PaperSpace.AddPViewport(pt(150, 100), 200.0, 150.0)
            # 只设比例；ViewCenter 在新建视口上是只读的，默认就指向 0,0 附近
            try:
                vp.CustomScale = scale
            except Exception:
                pass
            vp.Display(True)
            try:
                print("   [vp] scale=", vp.CustomScale, "viewHeight=", vp.ViewHeight)
            except Exception:
                pass
            return vp.Handle
        except Exception as e:
            last = e
            time.sleep(2)
    raise last


def main() -> int:
    _init_stdio()
    ap = argparse.ArgumentParser()
    ap.add_argument("--port", type=int, required=True)
    ap.add_argument("--dir", default="_tmp/w15c")
    args = ap.parse_args()

    cad = CadAI(args.port, "tool", verbose=False)
    workdir = os.path.abspath(args.dir)
    os.makedirs(workdir, exist_ok=True)
    dwg = os.path.join(workdir, "printed_%d.dwg" % int(time.time()))

    print(f"[实例] port={cad.port}")

    print("\n0) 建图 + 两段文字（100mm / 500mm）")
    cad.call("close_drawing", {"discard": True})
    r = cad.new_from_template(dwg)
    check("建图", r["data"].get("opened") is True, r)

    r = cad.call("draw_entities", {"layer": "PT", "entities": [
        {"kind": "text", "points": [[0, 0]], "text": "小字", "height": 100},
        {"kind": "text", "points": [[0, 300]], "text": "大字", "height": 500},
        {"kind": "text", "points": [[0, 600]], "text": "中字", "height": 150},
    ]})
    hs = list(r["data"].get("handles") or [])
    check("画了 3 段文字", len(hs) == 3, r["data"])
    if len(hs) < 3:
        return 1
    small_handle, big_handle, mid_handle = hs[0], hs[1], hs[2]

    print("\n1) 没有浮动视口 → not_applicable")
    d = cad.call("check_drawing", {"checks": ["printed_text"]})["data"]
    cov = d.get("coverage") or {}
    na = (cov.get("fixed_checks") or {}).get("not_applicable") or []
    check("not_applicable 里有 printed_text",
          any(x.get("rule") == "printed_text" for x in na), na)
    check("没产生 PRINTED_TEXT_TOO_SMALL",
          not any(f.get("code") == "PRINTED_TEXT_TOO_SMALL" for f in (d.get("findings") or [])),
          d.get("findings"))

    print("\n2) 加 1:100 和 1:50 两个视口")
    try:
        vh1 = com_add_viewport(0.01)
        print(f"   [COM] 视口 {vh1}，比例 1:100")
        vh2 = com_add_viewport(0.02)
        print(f"   [COM] 视口 {vh2}，比例 1:50")
    except Exception as e:
        print(f"   [COM 失败] {e} → 标未实测")
        return 1

    print("\n3) 换算后：100mm→1mm 报出，500mm→5mm 不报")
    d = cad.call("check_drawing", {"checks": ["printed_text"]})["data"]
    fs = [f for f in (d.get("findings") or []) if f.get("code") == "PRINTED_TEXT_TOO_SMALL"]
    handles = []
    for f in fs:
        handles += ((f.get("detail") or {}).get("handles") or [])
    check("PRINTED_TEXT_TOO_SMALL 报出", len(fs) >= 1, d.get("findings"))
    check("100mm 文字命中", small_handle in handles, {"want": small_handle, "got": handles})
    check("500mm 文字不报", big_handle not in handles, handles)
    # 150mm：1:100 → 1.5mm（报），1:50 → 3mm（不报）。取最小才报，取最大就不报。
    check("150mm 文字报出（证明多视口取最小）", mid_handle in handles,
          {"want": mid_handle, "got": handles})

    cov = d.get("coverage") or {}
    na = (cov.get("fixed_checks") or {}).get("not_applicable") or []
    check("有视口时不再报 not_applicable",
          not any(x.get("rule") == "printed_text" for x in na), na)

    print("\n" + "=" * 60)
    print(f"check: {FAIL} 败")
    print("=" * 60)
    print("\n未实测：两个不同比例视口取最小（需造两个视口，脚本只造了一个）")
    return 1 if FAIL else 0


if __name__ == "__main__":
    sys.exit(main())
