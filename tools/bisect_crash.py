#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
bisect_crash.py —— 逐步跑、每步立即 flush，用来定位 CAD 崩溃在哪一步。

用法：python -u tools/bisect_crash.py --port <p> --dir _tmp/t21

崩溃时日志最后一行就是崩掉的那一步。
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


def step(msg: str):
    print(msg, flush=True)


def main() -> int:
    _init_stdio()
    ap = argparse.ArgumentParser()
    ap.add_argument("--port", type=int, required=True)
    ap.add_argument("--dir", default="_tmp/t21")
    args = ap.parse_args()

    cad = CadAI(args.port, "tool", verbose=False)
    workdir = os.path.abspath(args.dir)
    os.makedirs(workdir, exist_ok=True)
    dwg = os.path.join(workdir, "bisect_%d.dwg" % int(time.time()))

    step("S0 丢弃当前图")
    cad.call("close_drawing", {"discard": True})

    step("S1 new_from_template")
    r = cad.new_from_template(dwg)
    step("    -> " + json.dumps(r.get("data") or r, ensure_ascii=False)[:200])

    step("S2 draw 3 条线")
    r = cad.call("draw_entities", {"layer": "BIS", "entities": [
        {"kind": "line", "points": [[0, i * 100], [500, i * 100]]} for i in range(3)]})
    hs = list((r.get("data") or {}).get("handles") or [])
    step("    -> created=%s handles=%s" % ((r.get("data") or {}).get("created"), hs))

    step("S3 transform move（预检 ForRead + 执行 UpgradeOpen）")
    r = cad.call("transform_entities", {"handles": hs, "op": "move",
                                        "base_point": [0, 0], "target_point": [0, 50]})
    step("    -> " + json.dumps(r.get("data") or r, ensure_ascii=False)[:240])

    step("S4 delete 一个（预检 + UpgradeOpen + Erase）")
    r = cad.call("delete_entity", {"handles": hs[:1], "confirm": True})
    step("    -> " + json.dumps(r.get("data") or r, ensure_ascii=False)[:240])

    step("S5 画 2 个文字")
    r = cad.call("draw_entities", {"layer": "T5", "entities": [
        {"kind": "text", "points": [[0, 3000]], "text": "AAA-1", "height": 30},
        {"kind": "text", "points": [[0, 3100]], "text": "AAA-2", "height": 30}]})
    t5h = list((r.get("data") or {}).get("handles") or [])
    step("    -> handles=%s" % t5h)

    step("S6 replace_text dry_run（这里会调 PlanGuard.Sign）")
    r = cad.call("replace_text", {"find": "AAA", "replace": "BBB", "substring": True,
                                  "layer": "T5", "dry_run": True})
    step("    -> " + json.dumps(r.get("data") or r, ensure_ascii=False)[:260])

    step("S7 移动其中一个文字（让签名变）")
    r = cad.call("transform_entities", {"handles": t5h[:1], "op": "move",
                                        "base_point": [0, 3000], "target_point": [100, 3000]})
    step("    -> " + json.dumps(r.get("data") or r, ensure_ascii=False)[:200])

    step("S8 replace_text apply（这里会调 PlanGuard.Check）")
    r = cad.call("replace_text", {"find": "AAA", "replace": "BBB", "substring": True,
                                  "layer": "T5", "dry_run": False, "confirm": True})
    step("    -> " + json.dumps(r.get("data") or r, ensure_ascii=False)[:300])

    step("S9 再 dry_run（会 Save 覆盖）")
    r = cad.call("replace_text", {"find": "AAA", "replace": "BBB", "substring": True,
                                  "layer": "T5", "dry_run": True})
    step("    -> ok")

    step("S10 再 apply（签名一致 → 走 Clear）")
    r = cad.call("replace_text", {"find": "AAA", "replace": "BBB", "substring": True,
                                  "layer": "T5", "dry_run": False, "confirm": True})
    step("    -> " + json.dumps(r.get("data") or r, ensure_ascii=False)[:300])

    step("S11 annotate_coordinate")
    r = cad.call("annotate_coordinate", {"points": [[10, 10], [20, 20]], "height": 30})
    step("    -> " + json.dumps(r.get("data") or r, ensure_ascii=False)[:200])

    step("S12 check_drawing（含 contain 用例，会碰 GeometricExtents）")
    r = cad.call("check_drawing", {"requirements": [
        {"kind": "contain", "target": "type:CIRCLE", "in_extents": {"min": [-10, -10], "max": [10, 10]}}]})
    step("    -> " + json.dumps(r.get("data") or r, ensure_ascii=False)[:240])

    step("DONE 全部跑完，没崩")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
