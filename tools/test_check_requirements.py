#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
test_check_requirements.py —— check_drawing 的 requirements 验收（T3）。

判据：
  1. 六种 kind 各有正例与反例
  2. verdict 只有 pass 算通过；unknown / unsupported 必须与 fail 分开
  3. 不传 requirements 时 ok 语义完全不变
  4. coverage 说清 checked 与 not_checked，且「没请求」与「请求了没查成」分开

    python tools/test_check_requirements.py --port <port> --dir _tmp/t3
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
            print("        " + json.dumps(payload, ensure_ascii=False)[:900])


def verdicts(data):
    return [r.get("verdict") for r in (data.get("requirements") or [])]


def main() -> int:
    _init_stdio()
    ap = argparse.ArgumentParser()
    ap.add_argument("--port", type=int, required=True)
    ap.add_argument("--dir", default="_tmp/t3")
    args = ap.parse_args()

    cad = CadAI(args.port, "tool", verbose=False)
    workdir = os.path.abspath(args.dir)
    os.makedirs(workdir, exist_ok=True)
    # 带时间戳：沙箱的 safe-delete 会拦 os.remove，删不掉上一次留下的图
    dwg = os.path.join(workdir, "t3_%d.dwg" % int(time.time()))

    print(f"[实例] port={cad.port}  tool通道={cad.has_tool_channel()}")

    print("\n0) 建图 + 造靶子：3 个圆(半径 10/20/30) + 2 个文字(TK-01/TK-02, 字高 50)")
    # 先丢当前图：有未保存内容时 new_from_template 会弹保存框（模态、自动化点不到）
    cad.call("close_drawing", {"discard": True})
    r = cad.new_from_template(dwg)
    check("建图并打开", r["data"].get("opened") is True, r)

    ents = [{"kind": "circle", "points": [[0, 0]], "radius": float(v)} for v in (10, 20, 30)]
    ents += [{"kind": "text", "points": [[0, 200 + i * 100]], "text": "TK-0%d" % (i + 1), "height": 50.0}
             for i in range(2)]
    r = cad.call("draw_entities", {"layer": "T3", "entities": ents})
    check("画了 5 个", r["data"].get("created") == 5, r["data"])

    print("\n1) 不传 requirements → ok 语义不变，只多 coverage")
    r = cad.call("check_drawing", {})
    d = r["data"]
    check("有 ok 字段", "ok" in d, d)
    check("没有 requirements 键", "requirements" not in d, list(d.keys()))
    cov = d.get("coverage") or {}
    fixed = cov.get("fixed_checks") or {}
    check("coverage.checked 有 10 项", len(fixed.get("checked") or []) == 10, fixed)
    check("coverage.not_checked 为空", len(fixed.get("not_checked") or []) == 0, fixed)

    print("\n2) 只跑部分固定检查 → 其余进 not_checked 并给原因")
    r = cad.call("check_drawing", {"checks": ["units"]})
    fixed = (r["data"].get("coverage") or {}).get("fixed_checks") or {}
    check("checked 只有 units", list(fixed.get("checked") or []) == ["units"], fixed)
    nc = fixed.get("not_checked") or []
    check("not_checked 有 9 条", len(nc) == 9, nc)
    check("每条都带 reason", all(x.get("reason") for x in nc), nc)

    print("\n3) 六种 kind 的正反例")
    reqs = [
        {"id": "r1", "kind": "count", "target": "type:CIRCLE", "min": 3, "max": 3},
        {"id": "r2", "kind": "count", "target": "type:CIRCLE", "min": 5},
        {"id": "r3", "kind": "text_exists", "target": "type:TEXT", "pattern": r"^TK-\d+$", "min": 2},
        {"id": "r4", "kind": "text_exists", "target": "type:LINE", "pattern": "TK"},
        {"id": "r5", "kind": "measure", "target": "type:CIRCLE", "what": "radius", "min": 15, "max": 25},
        {"id": "r6", "kind": "property", "target": "type:TEXT", "attr": "height", "op": "ge", "value": 40},
        {"id": "r7", "kind": "text_value", "target": "type:TEXT", "pattern": "TK", "values": ["TK-01", "TK-02"]},
        {"id": "r8", "kind": "contain", "target": "type:CIRCLE", "in_extents": {"min": [-100, -100], "max": [100, 100]}},
        {"id": "r9", "kind": "bogus_kind", "target": "type:CIRCLE"},
    ]
    r = cad.call("check_drawing", {"requirements": reqs})
    d = r["data"]
    v = verdicts(d)
    print("        verdicts:", v)
    check("9 条都判了", len(v) == 9, d)
    check("r1 count 精确匹配 → pass", v[0] == "pass", v)
    check("r2 count 不足 → fail", v[1] == "fail", v)
    check("r3 文字正则匹配 2 条 → pass", v[2] == "pass", v)
    check("r4 target 空 → unknown（不是 fail）", v[3] == "unknown", v)
    check("r5 半径 10/30 越界 → fail", v[4] == "fail", v)
    check("r6 字高 50 ≥ 40 → pass", v[5] == "pass", v)
    check("r7 取值在集合内 → pass", v[6] == "pass", v)
    check("r8 都在矩形内 → pass", v[7] == "pass", v)
    check("r9 不认识的 kind → unsupported", v[8] == "unsupported", v)

    print("\n4) summary 与 ok 语义")
    cov = d.get("coverage") or {}
    rs = cov.get("requirements") or {}
    check("requirements.total=9", rs.get("total") == 9, rs)
    check("pass 计数对", rs.get("pass") == 5, rs)
    check("not_pass = 4", rs.get("not_pass") == 4, rs)
    check("有非 pass → ok=false", d.get("ok") is False, d.get("ok"))

    print("\n5) 全通过时 ok 应为 true（且固定自检也无 error）")
    r = cad.call("check_drawing", {"requirements": [
        {"kind": "count", "target": "type:CIRCLE", "min": 3, "max": 3},
        {"kind": "text_exists", "target": "type:TEXT", "pattern": "TK", "min": 2},
    ]})
    d = r["data"]
    check("两条都 pass", verdicts(d) == ["pass", "pass"], d)
    check("固定自检无 error 时 ok=true", d.get("ok") is True, {"ok": d.get("ok"), "summary": d.get("summary")})

    print("\n6) 失败项要给出可定位的信息（handles / violations / reason）")
    r = cad.call("check_drawing", {"requirements": [
        {"kind": "measure", "target": "type:CIRCLE", "what": "radius", "min": 15, "max": 25},
    ]})
    item = (r["data"].get("requirements") or [{}])[0]
    check("有 violations 且含 handle", bool((item.get("violations") or [{}])[0].get("handle")), item)
    check("有 range_seen 说明实测范围", bool(item.get("range_seen")), item)

    print("\n7) 超过 50 条要拒，并说清上限")
    r = cad.call("check_drawing", {"requirements": [
        {"kind": "count", "target": "type:CIRCLE", "min": 1} for _ in range(51)]})
    d = r["data"]
    check("被拒", d.get("code") == "TOO_MANY_REQUIREMENTS", d)

    print("\n8) requirements 全 pass 但固定自检有 error 时：ok=false，note 不能自相矛盾")
    # 构造一个 error 级自检项：把图纸单位清成 Undefined（INSUNITS=0）
    cad.call("set_units", {"units": "0"})
    r = cad.call("check_drawing", {
        "checks": ["units"],
        "requirements": [{"kind": "count", "target": "type:CIRCLE", "min": 3}]})
    d = r["data"]
    note = str(d.get("note") or "")
    check("requirements 该项 pass", verdicts(d) == ["pass"], d)
    check("固定自检有 1 个 error", (d.get("summary") or {}).get("error") == 1, d.get("summary"))
    check("ok=false（要求全过也救不了 error）", d.get("ok") is False, {"ok": d.get("ok")})
    check("note 不再写「也没 error 级问题」", "也没 error 级问题" not in note, note)
    check("note 说清还有几个 error", "1 个 error" in note, note)
    cad.call("set_units", {"units": "mm"})   # 复原，别影响后续用例

    print(f"\n{'全部通过' if FAIL == 0 else str(FAIL) + ' 项失败'}")
    return 0 if FAIL == 0 else 4


if __name__ == "__main__":
    raise SystemExit(main())
