#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
test_error_codes.py —— W04 / T23：把 UNKNOWN 拆成 7 个码的验收。

可构造的 5 个：
  1. INVALID_ARGS            参数预检（check_drawing requirements 传字符串）
  2. HANDLE_NOT_FOUND        读工具找不到 handle
  3. BATCH_FAILED            批量写失败（ellipse 长短轴反了）
  4. TOOL_FAILED_ROLLED_BACK 事务内异常（find_entities limit="abc"）
  5. 成功路径                 不得出现 code 字段

未实测的 4 个（需要特殊环境，脚本只打印清单，不判失败）：
  · DISPATCH_TIMEOUT   要占满主线程 180 秒
  · DOC_TOOL_TIMEOUT   同上，且走文档队列
  · DOC_TOOL_FAILED    文档工具异常在 DocJobQueue 被转成 JSON，触发条件苛刻
  · DOC_TOOLS_DISABLED 需要设 CADAI_DOC_TOOLS=0 后重启 CAD

    python tools/test_error_codes.py --port <p> --dir _tmp/w04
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
UNVERIFIED = []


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
    ap.add_argument("--dir", default="_tmp/w04")
    args = ap.parse_args()

    cad = CadAI(args.port, "tool", verbose=False)
    workdir = os.path.abspath(args.dir)
    os.makedirs(workdir, exist_ok=True)
    dwg = os.path.join(workdir, "codes_%d.dwg" % int(time.time()))

    print(f"[实例] port={cad.port}")

    print("\n0) 建图")
    cad.call("close_drawing", {"discard": True})
    r = cad.new_from_template(dwg)
    check("建图", r["data"].get("opened") is True, r)

    print("\n1) INVALID_ARGS —— check_drawing requirements 传字符串")
    d = cad.call("check_drawing", {"requirements": "x"})["data"]
    check("code == INVALID_ARGS", d.get("code") == "INVALID_ARGS", d)
    check("带 suggestion", bool(d.get("suggestion")), d)

    print("\n2) HANDLE_NOT_FOUND —— query_entity 查不存在的 handle")
    d = cad.call("query_entity", {"handle": "ZZZZ"})["data"]
    check("code == HANDLE_NOT_FOUND", d.get("code") == "HANDLE_NOT_FOUND", d)
    check("带 suggestion", bool(d.get("suggestion")), d)

    print("\n3) BATCH_FAILED —— ellipse 长短轴反了")
    d = cad.call("draw_entities", {"layer": "ERR", "entities": [
        {"kind": "ellipse", "points": [[0, 0]], "major_radius": 5, "minor_radius": 10}
    ]})["data"]
    check("code == BATCH_FAILED", d.get("code") == "BATCH_FAILED", d)
    check("status == error", d.get("status") == "error", d)
    check("rolled_back 或整批未提交",
          d.get("rolled_back") is True or d.get("ok") is False, d)

    print("\n4) TOOL_FAILED_ROLLED_BACK —— find_entities limit=\"abc\"（事务内异常）")
    d = cad.call("find_entities", {"limit": "abc"})["data"]
    check("code == TOOL_FAILED_ROLLED_BACK", d.get("code") == "TOOL_FAILED_ROLLED_BACK", d)
    check("suggestion 说明已回滚", "回滚" in (d.get("suggestion") or ""), d)

    print("\n5) 成功路径不得出现 code 字段")
    d = cad.call("get_drawing_info", {})["data"]
    check("get_drawing_info 无 code", "code" not in d, d)
    d = cad.call("draw_entities", {"layer": "ERR", "entities": [
        {"kind": "line", "points": [[0, 0], [10, 0]]}
    ]})["data"]
    check("draw_entities 成功无 code", "code" not in d and d.get("status") == "ok", d)

    print("\n6) 回滚后图仍然可用（事务 Abort 没留下半截状态）")
    d = cad.call("get_drawing_info", {})["data"]
    check("模型空间实体数 = 1（只有第 5 步那条线）",
          d.get("modelspace_total") == 1, d.get("modelspace_total"))

    print("\n" + "=" * 60)
    print(f"check: {FAIL} 败")
    print("=" * 60)
    print("\n未实测（需特殊环境，见脚本头注释）：")
    for x in ("DISPATCH_TIMEOUT", "DOC_TOOL_TIMEOUT", "DOC_TOOL_FAILED", "DOC_TOOLS_DISABLED"):
        print("  · " + x)
    return 1 if FAIL else 0


if __name__ == "__main__":
    sys.exit(main())
