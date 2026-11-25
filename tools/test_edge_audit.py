#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
test_edge_audit.py —— 边界与健壮性审计（回归门不覆盖的部分）。

目的不是验证"正常路径能跑"（那是 regress.py 的活），而是拿**畸形输入**去撞：
  - 重复 handle          → 会不会位移叠加 / 整批回滚
  - 空数组 / 空对象      → 会不会报成功但什么都没做（假成功）
  - 参数类型错（"true"）  → 会不会抛裸异常
  - requirements 边界    → 超 50 条、非法 kind、非数组
  - 文件边界             → 伪造后缀、空文件、0 字节 zip

判据分两种：
  check(...)  明确对错
  observe(...) 行为待判断，只打印，不计入失败

  python tools/test_edge_audit.py --port <port> --dir _tmp/audit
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
PASS = 0
OBS = 0


def check(name: str, cond: bool, payload=None):
    global FAIL, PASS
    print(f"  {'PASS' if cond else 'FAIL'}  {name}")
    if cond:
        PASS += 1
    else:
        FAIL += 1
        if payload is not None:
            print("        " + json.dumps(payload, ensure_ascii=False)[:900])


def observe(name: str, data):
    global OBS
    OBS += 1
    print(f"  [观察] {name}")
    print("        " + json.dumps(data, ensure_ascii=False)[:700])


def code_of(r):
    d = r.get("data") or {}
    return d.get("code") or ""


def why(r):
    d = r.get("data") or {}
    return str(d.get("error") or d.get("message") or "")[:200]


def total(cad) -> int:
    return cad.call("get_drawing_info", {})["data"].get("modelspace_total")


def start_of(cad, h):
    d = cad.call("query_entity", {"handle": h})["data"]
    return d.get("start")


def main() -> int:
    _init_stdio()
    ap = argparse.ArgumentParser()
    ap.add_argument("--port", type=int, required=True)
    ap.add_argument("--dir", default="_tmp/audit")
    args = ap.parse_args()

    cad = CadAI(args.port, "tool", verbose=False)
    workdir = os.path.abspath(args.dir)
    os.makedirs(workdir, exist_ok=True)
    dwg = os.path.join(workdir, "audit_%d.dwg" % int(time.time()))

    print(f"[实例] port={cad.port}  tool通道={cad.has_tool_channel()}")
    print(f"[路径] {dwg}")

    cad.call("close_drawing", {"discard": True})
    r = cad.new_from_template(dwg)
    check("建图", r["data"].get("opened") is True, r)

    # ---------------------------------------------------------------- A
    print("\nA) 重复 handle：同一 handle 在数组里出现两次")
    r = cad.call("draw_entities", {"layer": "AUD", "entities": [
        {"kind": "line", "points": [[0, 0], [100, 0]]},
    ]})
    h1 = (r["data"].get("handles") or [None])[0]
    check("拿到 1 条线", bool(h1), r["data"])

    r = cad.call("transform_entities", {
        "handles": [h1, h1], "op": "move",
        "base_point": [0, 0], "target_point": [0, 50]})
    d = r["data"]
    st = start_of(cad, h1)
    # 语义争议：重复 handle 应当**去重**（移动一次），而不是叠加（y=100）
    check("重复 handle 位移不叠加（y 应为 50 而不是 100）",
          bool(st) and abs(float(st[1]) - 50.0) < 1e-6, {"start": st, "resp": d})

    print("\nA2) 重复 handle + delete")
    r = cad.call("delete_entity", {"handles": [h1, h1], "confirm": True})
    d = r["data"]
    observe("delete 传重复 handle 的结果", {"status": d.get("status"),
                                            "deleted": d.get("deleted"),
                                            "dup": d.get("duplicates_removed"),
                                            "error": d.get("error")})
    # 正确行为：去重后删 1 个、status=ok。若整批回滚（deleted=0 + error）就是 bug。
    check("重复 handle 去重后能删掉（deleted=1）",
          d.get("deleted") == 1, {"deleted": d.get("deleted"), "error": d.get("error")})

    # ---------------------------------------------------------------- B
    print("\nB) 空数组：handles=[] 必须报参数错，不能报成功")
    r = cad.call("transform_entities", {"handles": [], "op": "move",
                                        "base_point": [0, 0], "target_point": [1, 1]})
    d = r["data"]
    observe("transform handles=[] 的返回", {"status": d.get("status"),
                                            "ok": d.get("ok"),
                                            "code": d.get("code"),
                                            "error": d.get("error"),
                                            "succeeded": d.get("succeeded")})
    check("空 handles 不算成功（ok 不是 true，或 code 非空）",
          d.get("ok") is not True or bool(d.get("code")),
          {"ok": d.get("ok"), "code": d.get("code"), "status": d.get("status")})

    r = cad.call("delete_entity", {"handles": []})
    observe("delete handles=[] 的返回", r["data"])
    r = cad.call("draw_entities", {"entities": []})
    check("draw 空 entities 被拒", bool(r["data"].get("error")), r["data"])

    # ---------------------------------------------------------------- C
    print("\nC) requirements 边界")
    big = [{"kind": "count", "target": "type:LINE", "min": 0} for _ in range(51)]
    r = cad.call("check_drawing", {"requirements": big})
    d = r["data"]
    check("51 条被拒（超 50 上限）", bool(d.get("error")) and "50" in str(d.get("error")), d)

    r = cad.call("check_drawing", {"requirements": [{"kind": "不存在的kind"}]})
    d = r["data"]
    v = ((d.get("requirements") or [{}])[0] or {}).get("verdict")
    check("非法 kind → unsupported（不算通过）", v == "unsupported", {"verdict": v, "d": d})

    r = cad.call("check_drawing", {"requirements": {"kind": "count"}})
    d = r["data"]
    check("requirements 传对象（非数组）被拒，不能静默忽略",
          d.get("code") == "INVALID_ARGS" and bool(d.get("error")),
          {"code": d.get("code"), "ok": d.get("ok"), "error": d.get("error")})

    r = cad.call("check_drawing", {})
    d = r["data"]
    check("不传 requirements：ok 语义不变（本次无图问题应 ok=true）",
          d.get("ok") is True, {"ok": d.get("ok")})
    check("不传 requirements：仍给 coverage", isinstance(d.get("coverage"), dict), d.get("coverage"))

    # ---------------------------------------------------------------- D
    print("\nD) 参数类型错（模型实际会这么传）")
    r = cad.call("draw_entities", {"entities": [{"kind": "line", "points": [[0, 0], [10, 10]]}]})
    h2 = (r["data"].get("handles") or [None])[0]
    r = cad.call("transform_entities", {"handles": [h2], "op": "mirror",
                                        "base_point": [0, 0], "axis": "y", "copy": "true"})
    d = r["data"]
    check("copy 传字符串 \"true\" 不炸（有条目化错误或正常工作）",
          not (d.get("error") and "Exception" in str(d.get("error"))), d)
    observe("copy=\"true\" 的实际返回", {"status": d.get("status"), "error": d.get("error"),
                                        "new_handles": d.get("new_handles")})

    r = cad.call("transform_entities", {"handles": [h2], "op": "offset", "distance": 1e9})
    d = r["data"]
    observe("offset distance=1e9", {"status": d.get("status"), "error": d.get("error")})

    r = cad.call("transform_entities", {"handles": [h2], "op": "explode"})
    d = r["data"]
    check("未知 op → INVALID_ARGS", d.get("code") == "INVALID_ARGS", d)

    r = cad.call("annotate_coordinate", {"points": []})
    d = r["data"]
    observe("annotate points=[] 的返回", {"status": d.get("status"), "ok": d.get("ok"),
                                          "code": d.get("code"), "error": d.get("error")})

    # ---------------------------------------------------------------- E
    print("\nE) 文件边界")
    p = os.path.join(workdir, "fake.xlsx")
    with open(p, "w", encoding="utf-8") as f:
        f.write("这不是 zip")
    r = cad.call("read_file", {"path": p})
    d = r["data"]
    check("伪 xlsx（纯文本内容）不炸、给出可读错误",
          bool(d.get("error")) and "Exception" not in str(d.get("error")), d)

    p2 = os.path.join(workdir, "empty.xlsx")
    open(p2, "wb").close()
    r = cad.call("read_file", {"path": p2})
    d = r["data"]
    check("0 字节 xlsx 不炸", bool(d.get("error")) and "Exception" not in str(d.get("error")), d)

    p3 = os.path.join(workdir, "empty.txt")
    open(p3, "wb").close()
    r = cad.call("read_file", {"path": p3})
    d = r["data"]
    check("0 字节 txt 正常返回空内容", not d.get("error") and (d.get("content") == "" or d.get("content") is None), d)

    # ---------------------------------------------------------------- F
    print("\nF) 已失效 handle（两次删除）")
    r = cad.call("draw_entities", {"entities": [{"kind": "line", "points": [[0, 0], [1, 1]]}]})
    h3 = (r["data"].get("handles") or [None])[0]
    r1 = cad.call("delete_entity", {"handles": [h3]})
    r2 = cad.call("delete_entity", {"handles": [h3]})
    d = r2["data"]
    check("删已删的 handle → 明确失败（不崩、不静默说成功）",
          d.get("ok") is not True and bool(d.get("error")), d)
    observe("第一次/第二次删除", {"first": r1["data"].get("deleted"),
                                  "second_status": d.get("status"),
                                  "second_error": str(d.get("error"))[:120]})

    print("\nG) requirements 的语义陷阱（后四档一律不能算通过）")
    r = cad.call("check_drawing", {"requirements": []})
    d = r["data"]
    check("空数组等于没传（ok 语义不变）", d.get("ok") is True and not d.get("requirements"), d)

    r = cad.call("check_drawing", {"requirements": [
        {"id": "无上下限", "kind": "count", "target": "type:LINE"}]})
    v = ((r["data"].get("requirements") or [{}])[0] or {}).get("verdict")
    check("count 不给 min/max → 不能判 pass", v != "pass", {"verdict": v, "d": r["data"]})

    r = cad.call("check_drawing", {"requirements": [
        {"id": "缺容器", "kind": "contain", "target": "type:LINE"}]})
    v = ((r["data"].get("requirements") or [{}])[0] or {}).get("verdict")
    check("contain 不给 in_extents → 不能判 pass", v != "pass", {"verdict": v})

    r = cad.call("check_drawing", {"requirements": [
        {"id": "面积要量线", "kind": "measure", "what": "area", "target": "type:LINE", "min": 0}]})
    v = ((r["data"].get("requirements") or [{}])[0] or {}).get("verdict")
    check("对 LINE 量面积 → unsupported（不说成不合格）", v == "unsupported", {"verdict": v})

    r = cad.call("check_drawing", {"requirements": [
        {"id": "属性写错", "kind": "property", "attr": "不存在的属性", "target": "type:LINE"}]})
    v = ((r["data"].get("requirements") or [{}])[0] or {}).get("verdict")
    check("property 属性名非法 → 不能判 pass", v != "pass", {"verdict": v})

    print("\nH) 参数形状错")
    r = cad.call("transform_entities", {"handles": "ABC", "op": "move",
                                        "base_point": [0, 0], "target_point": [1, 1]})
    d = r["data"]
    check("handles 传字符串不假成功", d.get("ok") is not True or bool(d.get("code")), d)

    r = cad.call("draw_entities", {"entities": [{"kind": "line", "points": [[0, 0], [1, 1]], "color": 999}]})
    d = r["data"]
    check("color=999 越界 → 整批不画", d.get("created") == 0 and d.get("status") == "error", d)

    r = cad.call("draw_entities", {"entities": [{"kind": "line", "points": [[0, 0], [2, 2]]}]})
    hn = (r["data"].get("handles") or [None])[0]
    r = cad.call("transform_entities", {"handles": ["", hn], "op": "move",
                                        "base_point": [0, 0], "target_point": [0, 1]})
    d = r["data"]
    check("混入空串 handle → 明确失败而不是静默跳过", d.get("status") == "error", d)

    r = cad.call("read_file", {"path": workdir})
    d = r["data"]
    check("read_file 读目录 → 可读错误而不炸", bool(d.get("error")) and "Exception" not in str(d.get("error")), d)

    print("\n" + "=" * 60)
    print(f"check: {PASS} 过 / {FAIL} 败    另有 {OBS} 项观察（需人工判断）")
    print("=" * 60)
    return 0 if FAIL == 0 else 1


if __name__ == "__main__":
    sys.exit(main())
