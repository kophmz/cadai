#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
test_table_datalink.py —— 表格截断规则与 DATALINK（T36 / W19 / B8）。

  1. 600 行表格 → query_entity 带 cells_truncated=true，cells 只有 500 行
  2. 描述里能读到「500 行 × 40 列」这条规则
  3. 没链接外部数据的表格不出现 datalink 字段

验收 2 的「链接 Excel 的表格读回链接名」未实测：DATALINK 源路径属性在这个
API 版本上试不出（Source / SourceFileName 都不存在），只保留了 name。

    python tools/test_table_datalink.py --port <p> --dir _tmp/w19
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


def check(name, cond, payload=None):
    global FAIL
    print(f"  {'PASS' if cond else 'FAIL'}  {name}")
    if not cond:
        FAIL += 1
        if payload is not None:
            print("        " + json.dumps(payload, ensure_ascii=False)[:600])


def com_add_table(rows, cols, retries=4):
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

            t = doc.ModelSpace.AddTable(pt(0, 0), rows, cols, 5.0, 30.0)
            t.SetText(0, 0, "HEAD")
            return t.Handle
        except Exception as e:
            last = e
            time.sleep(2)
    raise last


def main() -> int:
    _init_stdio()
    ap = argparse.ArgumentParser()
    ap.add_argument("--port", type=int, required=True)
    ap.add_argument("--dir", default="_tmp/w19")
    args = ap.parse_args()

    cad = CadAI(args.port, "tool", verbose=False)
    workdir = os.path.abspath(args.dir)
    os.makedirs(workdir, exist_ok=True)
    dwg = os.path.join(workdir, "tbl_%d.dwg" % int(time.time()))

    print(f"[实例] port={cad.port}")

    print("\n0) 建图 + 600 行表格")
    cad.call("close_drawing", {"discard": True})
    cad.new_from_template(dwg)
    try:
        h = com_add_table(600, 3)
        print(f"   [COM] 表格 {h}")
    except Exception as e:
        print(f"   [COM 失败] {e} → 标未实测")
        return 1

    print("\n1) query_entity 的截断行为")
    d = cad.call("query_entity", {"handle": h})["data"]
    check("rows == 600", d.get("rows") == 600, d.get("rows"))
    check("cells_truncated == true", d.get("cells_truncated") is True, d.get("cells_truncated"))
    check("cells 只有 500 行", len(d.get("cells") or []) == 500, len(d.get("cells") or []))

    print("\n2) 描述里有截断规则")
    tools = cad.tools() if hasattr(cad, "tools") else None
    desc = ""
    try:
        import subprocess
        out = subprocess.run([sys.executable, os.path.join(os.path.dirname(os.path.dirname(
            os.path.abspath(__file__))), "tools", "cadai.py"), "--port", str(args.port), "tools"],
            capture_output=True, text=True, encoding="utf-8", errors="replace", timeout=30).stdout
        arr = json.loads(out[out.index("["):])
        for t in arr:
            if t["function"]["name"] == "query_entity":
                desc = t["function"]["description"]
                break
    except Exception as e:
        print(f"   [读取工具清单失败] {e}")

    check("描述提到 500 行 × 40 列", "500 行" in desc and "40 列" in desc, desc[:200])
    check("描述提到 cells_truncated", "cells_truncated" in desc, desc[:200])

    print("\n3) 没链接外部数据的表格不出现 datalink")
    check("无 datalink 字段", "datalink" not in d, list(d.keys())[:12])

    print("\n" + "=" * 60)
    print(f"check: {FAIL} 败")
    print("=" * 60)
    print("\n未实测：链接 Excel 的表格读回链接名（DATALINK 源路径属性在此 API 版本试不出）")
    return 1 if FAIL else 0


if __name__ == "__main__":
    sys.exit(main())
