#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
test_mirror_offset.py —— transform_entities 的 mirror / offset 验收（T11 / T16）。

关键点：
  · mirror 走 Matrix3d.Mirroring，不走负 scale（负 scale 被拦死，而且文字会真反字）
  · offset 用 Curve.GetOffsetCurves，覆盖全部曲线类型，不只多段线
  · 两者都要在 atomic 语义下工作（失败整批回滚）

    python tools/test_mirror_offset.py --port <p> --dir _tmp/mo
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


def pt(data, key):
    v = (data or {}).get(key)
    return v if isinstance(v, list) else [None, None]


def main() -> int:
    _init_stdio()
    ap = argparse.ArgumentParser()
    ap.add_argument("--port", type=int, required=True)
    ap.add_argument("--dir", default="_tmp/mo")
    args = ap.parse_args()

    cad = CadAI(args.port, "tool", verbose=False)
    workdir = os.path.abspath(args.dir)
    os.makedirs(workdir, exist_ok=True)
    dwg = os.path.join(workdir, "mo_%d.dwg" % int(time.time()))

    print(f"[实例] port={cad.port}")

    print("\n0) 建图")
    cad.call("close_drawing", {"discard": True})
    r = cad.new_from_template(dwg)
    check("建图", r["data"].get("opened") is True, r)

    print("\n1) 画一条线 + 一个文字")
    r = cad.call("draw_entities", {"layer": "MO", "entities": [
        {"kind": "line", "points": [[0, 0], [100, 0]]},
        {"kind": "text", "points": [[10, 10]], "text": "MIRROR", "height": 20},
    ]})
    hs = list(r["data"].get("handles") or [])
    check("画了 2 个", len(hs) == 2, r["data"])
    line_h, text_h = hs[0], hs[1]

    print("\n2) mirror 绕 y 轴（过原点）：线应变成 (0,0)-(-100,0)")
    r = cad.call("transform_entities", {"handles": [line_h, text_h], "op": "mirror",
                                        "base_point": [0, 0], "axis": "y"})
    d = r["data"]
    check("status=ok", d.get("status") == "ok", d)

    q = cad.call("query_entity", {"handle": line_h})["data"]
    s, e = pt(q, "start"), pt(q, "end")
    check("线起点仍在原点", abs(s[0]) < 1e-6 and abs(s[1]) < 1e-6, q)
    check("线终点镜像到 x=-100", abs(e[0] + 100) < 1e-6 and abs(e[1]) < 1e-6, q)

    q = cad.call("query_entity", {"handle": text_h})["data"]
    pos = q.get("position") or q.get("insert") or [None, None]
    check("文字位置镜像到 x=-10", abs(pos[0] + 10) < 1e-6, q)

    print("\n3) mirror 复制（copy=true）：原对象保留，新增一份")
    before = cad.call("get_drawing_info", {})["data"].get("modelspace_total")
    r = cad.call("transform_entities", {"handles": [line_h], "op": "mirror",
                                        "base_point": [0, 0], "axis": "x", "copy": True})
    d = r["data"]
    check("status=ok", d.get("status") == "ok", d)
    check("返回 new_handles", len(d.get("new_handles") or []) == 1, d)
    after = cad.call("get_drawing_info", {})["data"].get("modelspace_total")
    check("实体数 +1", after == before + 1, {"before": before, "after": after})

    print("\n4) mirror 轴线两点重合 → 参数层就拒")
    r = cad.call("transform_entities", {"handles": [line_h], "op": "mirror",
                                        "mirror_line": [[0, 0], [0, 0]]})
    d = r["data"]
    check("INVALID_ARGS", d.get("code") == "INVALID_ARGS", d)

    print("\n5) offset：多段线偏移 10")
    r = cad.call("draw_entities", {"layer": "MO", "entities": [
        {"kind": "polyline", "points": [[0, 200], [100, 200], [100, 300]]},
    ]})
    pl_h = (r["data"].get("handles") or [None])[0]
    check("画了多段线", pl_h is not None, r["data"])

    before = cad.call("get_drawing_info", {})["data"].get("modelspace_total")
    r = cad.call("transform_entities", {"handles": [pl_h], "op": "offset", "distance": 10})
    d = r["data"]
    check("status=ok", d.get("status") == "ok", d)
    nh = d.get("new_handles") or []
    check("产生了新曲线", len(nh) >= 1, d)
    after = cad.call("get_drawing_info", {})["data"].get("modelspace_total")
    check("实体数增加", after > before, {"before": before, "after": after})
    check("原多段线还在", cad.call("query_entity", {"handle": pl_h})["data"].get("handle") == pl_h)

    print("\n6) offset 作用在非曲线上（文字）→ 整批报错")
    r = cad.call("transform_entities", {"handles": [text_h], "op": "offset", "distance": 5})
    d = r["data"]
    # 执行期失败会抛到外层，走统一的 ErrorJson（有 error、没有 status）——
    # 判失败靠 error 字段，StepTitles.Failed() 认的就是它。
    check("被判失败", bool(d.get("error")) or d.get("status") == "error", d)
    check("error 说明不是曲线",
          "曲线" in str(d.get("error", "")) or "曲线" in str((d.get("items") or [{}])[0].get("error", "")), d)
    check("说明整批已回滚", "回滚" in str(d.get("error", "")), d.get("error"))

    print("\n7) offset 距离为 0 → 参数层拒")
    r = cad.call("transform_entities", {"handles": [pl_h], "op": "offset", "distance": 0})
    check("INVALID_ARGS", r["data"].get("code") == "INVALID_ARGS", r["data"])

    print("\n8) 截图留给人工核对文字是否反字")
    r = cad.call("capture_view", {"target": {"handles": [text_h]}, "padding": 3})
    d = r["data"]
    imgs = d.get("_images") or []
    check("截图成功", bool(imgs), {k: v for k, v in d.items() if k != "_images"})
    if imgs:
        import base64
        out = os.path.join(workdir, "mirror_text.png")
        b64 = imgs[0].split(",", 1)[-1]
        with open(out, "wb") as f:
            f.write(base64.b64decode(b64))
        print("        图片：" + out)

    print(f"\n{'全部通过' if FAIL == 0 else str(FAIL) + ' 项失败'}")
    return 0 if FAIL == 0 else 4


if __name__ == "__main__":
    raise SystemExit(main())
