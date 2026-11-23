#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
test_doctools.py —— 图纸级工具（new / open / save / close）的功能验证。

在废弃实例上跑，会真的建图、存盘、关图、再打开。
    python tools/test_doctools.py --port <port> --dir scratch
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
    ap.add_argument("--dir", default="scratch")
    args = ap.parse_args()

    cad = CadAI(args.port, "tool", verbose=False)
    workdir = os.path.abspath(args.dir)
    os.makedirs(workdir, exist_ok=True)
    target = os.path.join(workdir, "batch_01.dwg")
    if os.path.exists(target):
        os.remove(target)

    print(f"[实例] port={cad.port}  tool通道={cad.has_tool_channel()}")
    print(f"[路径] {target}")

    print("\n1) new_drawing（走 CADAI_DOCOP 命令通道，默认模板应给毫米图）")
    r = cad.call("new_drawing", {})
    check("created=true", r["data"].get("created") is True, r)
    check("单位 Millimeters", str(r["data"].get("units", "")).lower() == "millimeters", r)

    print("\n1b) new_from_template（复制模板 + 打开）")
    first = os.path.join(workdir, "tpl_01.dwg")
    if os.path.exists(first):
        os.remove(first)
    r = cad.new_from_template(first)
    check("复制并打开成功", r["data"].get("opened") is True, r)
    check("模板来源已记录", bool(r.get("template_copied_from")), r)

    print("\n2) draw_entities（5 个圆）")
    r = cad.call("draw_entities", {"layer": "BATCH-TEST", "entities": [
        {"kind": "circle", "points": [[i * 100.0, 0.0]], "radius": float(10 * (i + 1))} for i in range(5)
    ]})
    ok = r["data"].get("created") == 5
    check("draw_entities created=5", ok, r)

    print("\n3) save_drawing 不带 confirm → 只应预览")
    r = cad.call("save_drawing", {"path": target})
    check("预览不写盘", r["data"].get("will_save") is False and not os.path.exists(target), r)

    print("\n4) save_drawing confirm=true → 真落盘")
    r = cad.call("save_drawing", {"path": target, "confirm": True})
    check("saved=true", r["data"].get("saved") is True, r)
    check("文件真的存在", os.path.exists(target), r)
    size = os.path.getsize(target) if os.path.exists(target) else 0
    check("文件大小 > 10KB", size > 10_000, {"size": size})

    print("\n5) close_drawing 不给参数 → 应报错（防止模态框）")
    r = cad.call("close_drawing", {})
    check("缺参数被拒", "error" in r["data"], r)

    print("\n6) close_drawing discard=true → 关掉")
    r = cad.call("close_drawing", {"discard": True})
    check("closed=true", r["data"].get("closed") is True, r)

    print("\n7) open_drawing 重新打开")
    r = cad.call("open_drawing", {"path": target})
    check("opened=true", r["data"].get("opened") is True, r)
    check("回传文件名正确", os.path.basename(str(r["data"].get("file", ""))).lower() == "batch_01.dwg", r)

    print("\n8) 打开后读图，应是 5 个圆 + BATCH-TEST 图层")
    r = cad.call("get_drawing_info", {})
    info = r["data"]
    check("modelspace_total=5", info.get("modelspace_total") == 5, info)
    layers = [l["name"] for l in info.get("layers", [])]
    check("图层 BATCH-TEST 在", "BATCH-TEST" in layers, layers)

    print("\n9) 重复 open 同一张图 → 不重复开")
    r = cad.call("open_drawing", {"path": target})
    check("already_open=true", r["data"].get("already_open") is True, r)

    print("\n10) close_drawing 带 path 另存再关")
    target2 = os.path.join(workdir, "batch_02.dwg")
    if os.path.exists(target2):
        os.remove(target2)
    r = cad.call("close_drawing", {"path": target2, "confirm": True})
    check("closed=true", r["data"].get("closed") is True, r)
    check("另存文件存在", os.path.exists(target2), r)

    print("\n11) open 不存在的路径 → 明确报错")
    r = cad.call("open_drawing", {"path": os.path.join(workdir, "nope.dwg")})
    check("报错", "error" in r["data"], r)

    print("\n12) 批量循环：3 张图 建 → 画 → 存盘关图 → 再统一读回")
    made = []
    for i in range(3):
        p = os.path.join(workdir, f"batch_{i + 10:02d}.dwg")
        if os.path.exists(p):
            os.remove(p)
        n = cad.new_from_template(p, args.template if hasattr(args, "template") else None)
        ok_new = n["data"].get("opened") is True
        d = cad.call("draw_entities", {"layer": f"LOT-{i}", "entities": [
            {"kind": "circle", "points": [[0.0, j * 50.0]], "radius": float(5 * (i + 1))} for j in range(i + 2)
        ]})
        ok_draw = d["data"].get("created") == i + 2
        c = cad.call("close_drawing", {"path": p, "confirm": True})
        ok_close = c["data"].get("closed") is True
        made.append((p, i + 2, ok_new and ok_draw and ok_close))
        check(f"batch_{i + 10:02d} 建/画/存/关", ok_new and ok_draw and ok_close,
              {"new": n["data"], "draw": d["data"], "close": c["data"]})

    for p, expect, _ in made:
        r = cad.call("open_drawing", {"path": p})
        info = cad.call("get_drawing_info", {})["data"]
        check(f"{os.path.basename(p)} 读回 {expect} 个实体", info.get("modelspace_total") == expect, info)
        cad.call("close_drawing", {"discard": True})

    print(f"\n{'全部通过' if FAIL == 0 else str(FAIL) + ' 项失败'}")
    return 0 if FAIL == 0 else 4


if __name__ == "__main__":
    raise SystemExit(main())
