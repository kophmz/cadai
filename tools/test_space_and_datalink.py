#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
test_space_and_datalink.py —— find_entities 的 space 参数 + DATALINK（T36 补 / T38）

布局里的实体以前完全够不到（find_entities 只扫模型空间）。
这里用 AutoCAD 自带的 DATALINK 样本图验证：
  1. space=layout + type=TABLE 能抓到布局里的表格，结果带 space 字段
  2. query_entity 那个 handle，datalink 能读回链接名和源路径

    python tools/test_space_and_datalink.py --port <p>
"""

from __future__ import annotations

import argparse
import json
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from cadai import _init_stdio  # noqa: E402
from cadai_orch import CadAI  # noqa: E402

FAIL = 0
SAMPLE = r"D:/Program Files/Autocad/AutoCAD 2026/Sample/Mechanical Sample/Mechanical - Data Links.dwg"


def check(name, cond, payload=None):
    global FAIL
    print(f"  {'PASS' if cond else 'FAIL'}  {name}")
    if not cond:
        FAIL += 1
        if payload is not None:
            print("        " + json.dumps(payload, ensure_ascii=False)[:600])


def main() -> int:
    _init_stdio()
    ap = argparse.ArgumentParser()
    ap.add_argument("--port", type=int, required=True)
    args = ap.parse_args()

    cad = CadAI(args.port, "tool", verbose=False)
    print(f"[实例] port={cad.port}")

    if not os.path.exists(SAMPLE):
        print(f"[跳过] 样本不存在：{SAMPLE}")
        return 0

    print("\n0) 打开 DATALINK 样本（表格在布局里）")
    r = cad.call("open_drawing", {"path": SAMPLE})["data"]
    check("打开成功", r.get("opened") is True or r.get("already_open") is True, r)

    print("\n1) space=model 找不到表格（模型空间是空的）")
    d = cad.call("find_entities", {"space": "model", "type": "TABLE", "limit": 5})["data"]
    check("model 下 0 个", d.get("total_matches") == 0, d.get("total_matches"))

    print("\n2) space=layout 抓到表格")
    d = cad.call("find_entities", {"space": "layout", "type": "TABLE", "limit": 5})["data"]
    ms = d.get("matches") or []
    check("layout 下至少 1 个", len(ms) >= 1, d.get("total_matches"))
    if not ms:
        return 1
    check("返回体标了 space=layout", d.get("space") == "layout", d.get("space"))
    check("每条结果带 space（布局名）", bool(ms[0].get("space")), ms[0])
    h = ms[0]["handle"]

    print("\n3) query_entity 读 DATALINK")
    q = cad.call("query_entity", {"handle": h})["data"]
    dl = q.get("datalink") or {}
    check("有 datalink", bool(dl), list(q.keys())[:10])
    check("有链接名", bool(dl.get("name")), dl)
    check("source 里有 .xls 或 .xlsx", (".xls" in (dl.get("source") or "").lower()), dl)
    print(f"       name={dl.get('name')!r}")
    print(f"       source={dl.get('source')!r}")

    print("\n4) space=all 两边都扫")
    d = cad.call("find_entities", {"space": "all", "type": "TABLE", "limit": 10})["data"]
    check("all 下至少 1 个", (d.get("total_matches") or 0) >= 1, d.get("total_matches"))

    print("\n" + "=" * 60)
    print(f"check: {FAIL} 败")
    print("=" * 60)
    return 1 if FAIL else 0


if __name__ == "__main__":
    sys.exit(main())
