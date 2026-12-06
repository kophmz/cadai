#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
test_dimension_text.py —— Dxf.TextOf 认标注的验收（T26 / W08 / A2-1）。

验证序 1 的实测结论（2026-12-06）：
  · 默认标注 DimensionText 是空串，只读它搜不到默认文字 → 用 Measurement 兜底
  · 手改过才有值（如「手改 Ø150」）
  · Measurement 是图形单位原始值，未乘 DIMLFAC

验四件事：
  1. find_entities text_contains 能搜到手改文字的标注
  2. find_entities text_contains 能搜到默认标注（靠 Measurement 兜底）
  3. query_entity 读回 dimension_text / measurement
  4. replace_text 跳过标注并报 dimensions_skipped

    python tools/test_dimension_text.py --port <p> --dir _tmp/w08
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


def com_set_dim_text(handle, text):
    import win32com.client
    acad = win32com.client.GetActiveObject("AutoCAD.Application")
    # CAD 刚启动时 ActiveDocument 偶尔拿不到，退到 Documents.Item(0)
    try:
        doc = acad.ActiveDocument
    except Exception:
        doc = acad.Documents.Item(0)
    e = doc.HandleToObject(handle)
    e.TextOverride = text
    return e.TextOverride


def main() -> int:
    _init_stdio()
    ap = argparse.ArgumentParser()
    ap.add_argument("--port", type=int, required=True)
    ap.add_argument("--dir", default="_tmp/w08")
    args = ap.parse_args()

    cad = CadAI(args.port, "tool", verbose=False)
    workdir = os.path.abspath(args.dir)
    os.makedirs(workdir, exist_ok=True)
    dwg = os.path.join(workdir, "dimtext_%d.dwg" % int(time.time()))

    print(f"[实例] port={cad.port}")

    print("\n0) 建图 + 画两个标注")
    cad.call("close_drawing", {"discard": True})
    r = cad.new_from_template(dwg)
    check("建图", r["data"].get("opened") is True, r)

    r = cad.call("draw_entities", {"layer": "DIMT", "entities": [
        {"kind": "dimension", "points": [[0, 0], [100, 0], [50, 20]]},
        {"kind": "dimension", "points": [[0, 60], [150, 60], [75, 80]]},
    ]})
    hs = list(r["data"].get("handles") or [])
    check("画了 2 个标注", len(hs) == 2, r["data"])
    if len(hs) < 2:
        print("\n[中止] 标注没画出来")
        return 1
    dim_default, dim_manual = hs[0], hs[1]

    print("\n1) 手改第二个标注的文字")
    try:
        got = com_set_dim_text(dim_manual, "手改 Ø150")
        check("COM 写入成功", got == "手改 Ø150", got)
    except Exception as e:
        print(f"   [COM 失败] {e} → 后续标未实测")
        return 1

    print("\n2) find_entities text_contains 搜手改文字")
    d = cad.call("find_entities", {"text_contains": "手改"})["data"]
    hits = [x["handle"] for x in (d.get("matches") or [])]
    check("命中手改标注", dim_manual in hits, {"want": dim_manual, "hits": hits})

    print("\n3) find_entities text_contains 搜默认值（Measurement 兜底）")
    d = cad.call("find_entities", {"text_contains": "100"})["data"]
    hits = [x["handle"] for x in (d.get("matches") or [])]
    check("命中默认标注（100）", dim_default in hits, {"want": dim_default, "hits": hits})

    print("\n4) query_entity 读回两个字段")
    d = cad.call("query_entity", {"handle": dim_manual})["data"]
    check("dimension_text == 手改 Ø150", d.get("dimension_text") == "手改 Ø150", d.get("dimension_text"))
    check("measurement ≈ 150", abs((d.get("measurement") or 0) - 150.0) < 1e-6, d.get("measurement"))

    d = cad.call("query_entity", {"handle": dim_default})["data"]
    check("默认标注 dimension_text 为空串", d.get("dimension_text") == "", d.get("dimension_text"))
    check("默认标注 measurement ≈ 100", abs((d.get("measurement") or 0) - 100.0) < 1e-6, d.get("measurement"))

    print("\n5) replace_text 跳过标注并报数")
    d = cad.call("replace_text", {"find": "Ø", "replace": "%%c", "substring": True,
                                  "text_contains": "Ø"})["data"]
    check("dimensions_skipped >= 1", (d.get("dimensions_skipped") or 0) >= 1, d.get("dimensions_skipped"))
    check("带 dimensions_note", bool(d.get("dimensions_note")), d.get("dimensions_note"))
    # 确认标注文字真的没被改
    d2 = cad.call("query_entity", {"handle": dim_manual})["data"]
    check("标注文字未被改", d2.get("dimension_text") == "手改 Ø150", d2.get("dimension_text"))

    print("\n" + "=" * 60)
    print(f"check: {FAIL} 败")
    print("=" * 60)
    print("\n未实测：旧版本 snapshot 被 diff 拒绝（需构造 v1 基线文件，代码路径见 AcadInspect 版本检查）")
    return 1 if FAIL else 0


if __name__ == "__main__":
    sys.exit(main())
