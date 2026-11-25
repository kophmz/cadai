#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
test_batch_atomic.py —— 批量写工具的 atomic 语义验证（T21）。

判据（改前会 FAIL 的那几条，正是这次要修的问题）：
  1. 任何一项失败 → 整批不改：实体数、包围盒都不变
  2. 返回体必须带 status / summary / items，且 StepTitles 能判出失败
  3. items 里 failed 是"根因"，skipped 是"没尝试"，两者不能混
  4. 全成功时 status=ok

在废弃实例上跑，会建图、画图、删图。
    python tools/test_batch_atomic.py --port <port> --dir _tmp/t21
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
BAD_HANDLE = "FFFFF"          # 16 进制、有效格式，但几乎不可能存在


def check(name: str, cond: bool, payload=None):
    global FAIL
    print(f"  {'PASS' if cond else 'FAIL'}  {name}")
    if not cond:
        FAIL += 1
        if payload is not None:
            print("        " + json.dumps(payload, ensure_ascii=False)[:800])


def total(cad) -> int:
    return cad.call("get_drawing_info", {})["data"].get("modelspace_total")


def bbox(cad):
    r = cad.call("find_entities", {"limit": 1, "include_bbox": True})
    # 用 stats 更稳：取所有实体包围盒的并集不方便，这里只取数量 + 第一条线的长度
    return r


def main() -> int:
    _init_stdio()
    ap = argparse.ArgumentParser()
    ap.add_argument("--port", type=int, required=True)
    ap.add_argument("--dir", default="_tmp/t21")
    args = ap.parse_args()

    cad = CadAI(args.port, "tool", verbose=False)
    workdir = os.path.abspath(args.dir)
    os.makedirs(workdir, exist_ok=True)

    # 带时间戳：沙箱的 safe-delete 会拦 os.remove，删不掉上一次留下的图
    dwg = os.path.join(workdir, "t21_%d.dwg" % int(time.time()))

    print(f"[实例] port={cad.port}  tool通道={cad.has_tool_channel()}")
    print(f"[路径] {dwg}")

    print("\n0) 建图（同时把图纸目录切到测试目录）")
    # 先丢掉当前图：有未保存内容时 new_from_template 会弹「是否保存」框，
    # 那个框是模态的、在用户主桌面上，自动化点不到（独立桌面与主桌面隔离），
    # 结果就是测试卡死。无图时这一步返回 error，无害。
    cad.call("close_drawing", {"discard": True})
    r = cad.new_from_template(dwg)
    check("建图并打开", r["data"].get("opened") is True, r)

    print("\n1) 画 3 条线当靶子")
    r = cad.call("draw_entities", {"layer": "T21", "entities": [
        {"kind": "line", "points": [[0, i * 100], [500, i * 100]]} for i in range(3)
    ]})
    d = r["data"]
    check("created=3", d.get("created") == 3, d)
    check("返回带 status=ok", d.get("status") == "ok", d)
    check("返回带 summary", (d.get("summary") or {}).get("succeeded") == 3, d)
    handles = list(d.get("handles") or [])
    check("拿到 3 个 handle", len(handles) == 3, handles)
    base = total(cad)
    check("图上有 3 个实体", base == 3, {"total": base})

    print("\n2) draw_entities 里混一个非法定义 → 一个都不该画")
    r = cad.call("draw_entities", {"layer": "T21", "entities": [
        {"kind": "line", "points": [[0, 500], [500, 500]]},
        {"kind": "circle", "points": [[0, 600]], "radius": -5},   # 非法半径
        {"kind": "line", "points": [[0, 700], [500, 700]]},
    ]})
    d = r["data"]
    check("status=error", d.get("status") == "error", d)
    check("created=0", d.get("created") == 0, d)
    check("图上仍是 3 个（一条都没画）", total(cad) == 3, {"total": total(cad)})
    items = d.get("items") or []
    check("items 有 3 项", len(items) == 3, items)
    st = [i.get("status") for i in items]
    check("第 2 项 failed", len(st) == 3 and st[1] == "failed", items)
    check("另两项 skipped（不是 failed）", st.count("skipped") == 2, items)
    check("summary.failed=1", (d.get("summary") or {}).get("failed") == 1, d)

    print("\n3) transform_entities 混一个坏 handle → 一个都不该动")
    r = cad.call("transform_entities", {
        "handles": handles + [BAD_HANDLE], "op": "move",
        "base_point": [0, 0], "target_point": [0, 1000],
    })
    d = r["data"]
    check("status=error", d.get("status") == "error", d)
    check("succeeded=0", d.get("succeeded") == 0, d)
    check("图上仍是 3 个", total(cad) == 3, {"total": total(cad)})
    # 位置没动：查第一条线的 y 应还是 0（query_entity 的坐标直接在 data.start）
    q = cad.call("query_entity", {"handle": handles[0]})
    start = (q.get("data") or {}).get("start") or [None, None, None]
    y = start[1]
    check("第一条线没被移动（y 仍为 0）", y == 0, q.get("data"))

    print("\n4) 参数层预检：scale_factor<=0 只报一条，不该刷 4 条同样的错")
    r = cad.call("transform_entities", {
        "handles": handles, "op": "scale", "base_point": [0, 0], "scale_factor": -2,
    })
    d = r["data"]
    check("INVALID_ARGS", d.get("code") == "INVALID_ARGS", d)
    check("没有 items（参数错不进目标层）", "items" not in d, d)

    print("\n5) 正常路径：3 个好 handle 全成功")
    r = cad.call("transform_entities", {
        "handles": handles, "op": "move", "base_point": [0, 0], "target_point": [0, 1000],
    })
    d = r["data"]
    check("status=ok", d.get("status") == "ok", d)
    check("succeeded=3", d.get("succeeded") == 3, d)
    check("summary.succeeded=3", (d.get("summary") or {}).get("succeeded") == 3, d)

    print("\n6) delete_entity 混坏 handle → 一个都不删")
    r = cad.call("delete_entity", {"handles": [BAD_HANDLE] + handles[:1], "confirm": True})
    d = r["data"]
    check("status=error", d.get("status") == "error", d)
    check("deleted=0", d.get("deleted") == 0, d)
    check("图上仍是 3 个", total(cad) == 3, {"total": total(cad)})

    print("\n7) delete_entity 全成功 → 删 1 个")
    r = cad.call("delete_entity", {"handles": handles[:1], "confirm": True})
    d = r["data"]
    check("status=ok", d.get("status") == "ok", d)
    check("deleted=1", d.get("deleted") == 1, d)
    check("图上剩 2 个", total(cad) == 2, {"total": total(cad)})

    print("\n8) replace_text 正常路径 + 状态字段")
    r = cad.call("draw_entities", {"layer": "T21", "entities": [
        {"kind": "text", "points": [[0, 2000]], "text": "OLD-1", "height": 50},
        {"kind": "text", "points": [[0, 2100]], "text": "OLD-2", "height": 50},
    ]})
    check("画了两处文字", (r["data"].get("created") == 2), r["data"])
    r = cad.call("replace_text", {"find": "OLD", "replace": "NEW",
                                  "substring": True, "layer": "T21", "confirm": True})
    d = r["data"]
    check("status=ok", d.get("status") == "ok", d)
    check("changed_texts=2", d.get("changed_texts") == 2, d)

    print("\n9) annotate_coordinate 正常路径 + 状态字段")
    r = cad.call("annotate_coordinate", {"points": [[10, 10], [20, 20]], "height": 30})
    d = r["data"]
    check("status=ok", d.get("status") == "ok", d)
    check("created=2", d.get("created") == 2, d)

    print("\n9b) T5：预览之后图纸被改 → apply 必须拒（STALE_PLAN）")
    r = cad.call("draw_entities", {"layer": "T5", "entities": [
        {"kind": "text", "points": [[0, 3000]], "text": "AAA-1", "height": 30},
        {"kind": "text", "points": [[0, 3100]], "text": "AAA-2", "height": 30},
    ]})
    t5h = list(r["data"].get("handles") or [])
    check("画了两个文字", len(t5h) == 2, r["data"])

    r = cad.call("replace_text", {"find": "AAA", "replace": "BBB", "substring": True,
                                  "layer": "T5", "dry_run": True})
    check("预览命中 2 处", r["data"].get("changed_texts") == 2, r["data"])

    # 模拟「用户看完预览，自己动了一下图」
    r = cad.call("transform_entities", {"handles": [t5h[0]], "op": "move",
                                        "base_point": [0, 3000], "target_point": [100, 3000]})
    check("移动了其中一个文字", r["data"].get("status") == "ok", r["data"])

    r = cad.call("replace_text", {"find": "AAA", "replace": "BBB", "substring": True,
                                  "layer": "T5", "dry_run": False, "confirm": True})
    d = r["data"]
    check("拒：STALE_PLAN", d.get("code") == "STALE_PLAN", d)
    q = cad.call("query_entity", {"handle": t5h[1]})
    check("图纸确实一处都没改", "AAA-2" in str((q.get("data") or {}).get("text", "")), q.get("data"))

    print("\n9c) 重新预览后同一操作应当放行")
    cad.call("replace_text", {"find": "AAA", "replace": "BBB", "substring": True,
                              "layer": "T5", "dry_run": True})
    r = cad.call("replace_text", {"find": "AAA", "replace": "BBB", "substring": True,
                                  "layer": "T5", "dry_run": False, "confirm": True})
    d = r["data"]
    check("status=ok 且改了 2 处", d.get("status") == "ok" and d.get("changed_texts") == 2, d)

    print("\n9d) T9：图层状态与字体也能撤销")
    r = cad.call("draw_entities", {"layer": "L-T9", "entities": [
        {"kind": "line", "points": [[0, 4000], [10, 4000]]}]})
    check("建了 L-T9 图层", r["data"].get("created") == 1, r["data"])

    def layer_state(name):
        info = cad.call("get_drawing_info", {})["data"]
        for l in info.get("layers") or []:
            if l.get("name") == name:
                return l
        return {}

    before = layer_state("L-T9")
    check("初始是开着的", before.get("on") is True, before)

    r = cad.call("set_layer_state", {"layers": ["L-T9"], "on": False})
    check("关层成功", (r["data"].get("layers_changed") or []) == ["L-T9"], r["data"])
    check("现在关着", layer_state("L-T9").get("on") is False, layer_state("L-T9"))

    r = cad.call("undo", {"steps": 1})
    d = r["data"]
    check("undo 成功", d.get("undone") == 1, d)
    check("图层回到打开状态", layer_state("L-T9").get("on") is True, layer_state("L-T9"))

    print("\n10) 收尾：check_drawing 不该因为这次改造误报")
    r = cad.call("check_drawing", {})
    check("check 能跑完", "ok" in (r["data"] or {}), r["data"])

    print(f"\n{'全部通过' if FAIL == 0 else str(FAIL) + ' 项失败'}")
    return 0 if FAIL == 0 else 4


if __name__ == "__main__":
    raise SystemExit(main())
