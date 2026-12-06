#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
test_outcome.py —— outcome 三态的验收（T28 / W10 / A1-2）。

验证序 2（2026-12-06 真机，超时临时改 8 秒）：
  · pick 单独执行卡住 → DISPATCH_TIMEOUT + Started=true + outcome=unknown
  · 主线程被占时发写工具 → Started=false + outcome=not_applied
两个已手工验证；本脚本测正常路径的三个状态。

  1. 写工具成功 → outcome=applied
  2. 批量失败（整批回滚）→ outcome=not_applied
  3. 事务内异常 → outcome=not_applied
  4. 读工具成功 → 不带 outcome（不制造噪音）
  5. 错误体不因 outcome 改变原有 code/error/suggestion

    python tools/test_outcome.py --port <p> --dir _tmp/w10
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


def main() -> int:
    _init_stdio()
    ap = argparse.ArgumentParser()
    ap.add_argument("--port", type=int, required=True)
    ap.add_argument("--dir", default="_tmp/w10")
    args = ap.parse_args()

    cad = CadAI(args.port, "tool", verbose=False)
    workdir = os.path.abspath(args.dir)
    os.makedirs(workdir, exist_ok=True)
    dwg = os.path.join(workdir, "outcome_%d.dwg" % int(time.time()))

    print(f"[实例] port={cad.port}")

    print("\n0) 建图")
    cad.call("close_drawing", {"discard": True})
    r = cad.new_from_template(dwg)
    check("建图", r["data"].get("opened") is True, r)

    print("\n1) 写工具成功 → outcome=applied")
    d = cad.call("draw_entities", {"layer": "OC", "entities": [
        {"kind": "line", "points": [[0, 0], [100, 0]]}
    ]})["data"]
    check("outcome == applied", d.get("outcome") == "applied", d.get("outcome"))
    check("status == ok", d.get("status") == "ok", d.get("status"))

    print("\n2) 批量失败 → outcome=not_applied")
    d = cad.call("draw_entities", {"layer": "OC", "entities": [
        {"kind": "ellipse", "points": [[0, 0]], "major_radius": 5, "minor_radius": 10}
    ]})["data"]
    check("code == BATCH_FAILED", d.get("code") == "BATCH_FAILED", d.get("code"))
    check("outcome == not_applied", d.get("outcome") == "not_applied", d.get("outcome"))

    print("\n3) 事务内异常 → outcome=not_applied")
    d = cad.call("find_entities", {"limit": "abc"})["data"]
    check("code == TOOL_FAILED_ROLLED_BACK", d.get("code") == "TOOL_FAILED_ROLLED_BACK", d.get("code"))
    check("outcome == not_applied", d.get("outcome") == "not_applied", d.get("outcome"))

    print("\n4) 读工具成功 → 不带 outcome")
    d = cad.call("get_drawing_info", {})["data"]
    check("无 outcome 字段", "outcome" not in d, list(d.keys())[:8])

    print("\n5) 错误体原有字段不受影响")
    d = cad.call("query_entity", {"handle": "ZZZZ"})["data"]
    check("code 仍是 HANDLE_NOT_FOUND", d.get("code") == "HANDLE_NOT_FOUND", d.get("code"))
    check("有 error 与 suggestion", bool(d.get("error")) and bool(d.get("suggestion")), d)

    print("\n" + "=" * 60)
    print(f"check: {FAIL} 败")
    print("=" * 60)
    print("\n超时两态（unknown / not_applied）已在验证序 2 手工验证，本脚本不重复：")
    print("  pick 单独卡住 → Started=true → unknown")
    print("  主线程被占时发写工具 → Started=false → not_applied")
    return 1 if FAIL else 0


if __name__ == "__main__":
    sys.exit(main())
