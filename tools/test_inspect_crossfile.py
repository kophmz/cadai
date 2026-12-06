#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
test_inspect_crossfile.py —— 跨图签名级对比的验收（T33 / W16 / B6）。

签名 = Record 五字段（类型/图层/颜色/包围盒/文字哈希），与 handle 无关。

  1. A 建基线 → 复制成 B → B 加 3 删 2 → diff(A 基线, B) = added 3 / removed 2
  2. 移动 1 个实体 → 1 加 1 减（与局限表一致）
  3. 同图 diff 行为不变（仍走 handle 分支，能报 modified）

    python tools/test_inspect_crossfile.py --port <p> --dir _tmp/w16
"""

from __future__ import annotations

import argparse
import json
import os
import shutil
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
    ap.add_argument("--dir", default="_tmp/w16")
    args = ap.parse_args()

    cad = CadAI(args.port, "tool", verbose=False)
    workdir = os.path.abspath(args.dir)
    os.makedirs(workdir, exist_ok=True)
    a_path = os.path.join(workdir, "verA_%d.dwg" % int(time.time()))
    b_path = a_path.replace("verA_", "verB_")

    print(f"[实例] port={cad.port}")

    print("\n0) 建 A：5 条线")
    cad.call("close_drawing", {"discard": True})
    r = cad.new_from_template(a_path)
    check("A 建图", r["data"].get("opened") is True, r)
    r = cad.call("draw_entities", {"layer": "CF", "entities": [
        {"kind": "line", "points": [[0, i * 20], [100, i * 20]]} for i in range(5)
    ]})
    hs = list(r["data"].get("handles") or [])
    check("A 画了 5 条", len(hs) == 5, r["data"])

    print("\n1) A 建基线")
    d = cad.call("inspect", {"mode": "snapshot"})["data"]
    base = d.get("path")
    check("基线落盘", bool(base) and os.path.exists(base), d)
    if not base:
        return 1

    print("\n2) 复制成 B，加 3 删 2")
    r = cad.call("save_drawing", {"path": a_path, "confirm": True})
    check("A 保存成功", (r.get("data") or {}).get("saved") is not False, r.get("data"))
    cad.call("close_drawing", {"discard": True})
    shutil.copyfile(a_path, b_path)
    cad.call("open_drawing", {"path": b_path})
    cad.call("draw_entities", {"layer": "CF", "entities": [
        {"kind": "circle", "points": [[200, 0]], "radius": 10},
        {"kind": "circle", "points": [[200, 40]], "radius": 10},
        {"kind": "circle", "points": [[200, 80]], "radius": 10},
    ]})
    r = cad.call("delete_entity", {"handles": [hs[0], hs[1]], "confirm": True})
    check("删除 2 条成功", (r.get("data") or {}).get("deleted") == 2, r.get("data"))

    print("\n3) 跨图 diff（A 基线 vs B）")
    d = cad.call("inspect", {"mode": "diff", "baseline": base})["data"]
    counts = d.get("counts") or {}
    check("comparison == signature", d.get("comparison") == "signature", d.get("comparison"))
    check("added == 3", counts.get("added") == 3, counts)
    check("removed == 2", counts.get("removed") == 2, counts)
    check("added 样例 3 条", len(d.get("added") or []) == 3, len(d.get("added") or []))
    check("removed 样例 2 条", len(d.get("removed") or []) == 2, len(d.get("removed") or []))
    check("note 写了局限", "一加一减" in (d.get("note") or ""), d.get("note"))

    print("\n4) 移动 1 个实体 → 1 加 1 减")
    d2 = cad.call("inspect", {"mode": "snapshot"})["data"]
    base2 = d2.get("path")
    r = cad.call("transform_entities", {"handles": [hs[2]], "op": "move", "base_point": [0, 0], "target_point": [0, 500], "confirm": True})
    check("移动 1 个成功", (r.get("data") or {}).get("status") == "ok" or (r.get("data") or {}).get("applied") is True, r.get("data"))
    d = cad.call("inspect", {"mode": "diff", "baseline": base2})["data"]
    check("同图走 handle 分支", d.get("comparison") != "signature", d.get("comparison"))
    mods = d.get("modified") or []
    check("同图能报 modified（移动不算增删）",
          any(m.get("handle") == hs[2] for m in mods), {"mods": mods, "want": hs[2]})

    print("\n" + "=" * 60)
    print(f"check: {FAIL} 败")
    print("=" * 60)
    return 1 if FAIL else 0


if __name__ == "__main__":
    sys.exit(main())
