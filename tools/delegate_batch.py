#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
delegate_batch.py —— 主代理把活交给 CadAI 子代理，自己只做编排和汇总。

分工（这是测试的重点）：
    我：决定做什么、把文件摆好、发任务、收 JSON、对账、出表
    CadAI：开图、读图、清理、改单位、存盘、关图 —— 全部由它自己的工具循环完成

每个文件一条任务，子代理自己决定调用顺序。我在 SSE 里记录它的每一步工具调用，
所以既能拿到结果，也能看出它到底干了什么、有没有偷懒。

用法：
    python tools/delegate_batch.py --port 7397 --src "C:/Users/humin/OneDrive/图片" --work delegated
"""

from __future__ import annotations

import argparse
import json
import os
import shutil
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from cadai import _init_stdio, ask  # noqa: E402

PROMPT = """打开图纸 {path}（用 open_drawing，不要猜路径）。

然后按顺序做这五件事：
1. get_drawing_info 读一次，记下 modelspace_total、layers 数量、block_definitions，
   以及有多少图层是关闭/冻结/锁定的；
2. set_layer_state，参数 on=true、frozen=false、locked=false，把图层全部打开、解冻、解锁；
   记下 turned_on / thawed / unlocked 三个数；
3. purge_unused 先不带 confirm 看预览，再带 confirm=true 真正清理；记下清掉多少；
4. set_units，units 传 "mm"，把图纸单位设成毫米；
5. save_drawing，path 传 {save_path}，confirm=true 存盘；然后 close_drawing，discard=true 关掉。

全部做完后只输出一个 JSON 对象，不要解释、不要 markdown：
{{"file":"{name}","entities_before":<int>,"layers_before":<int>,"blocks_before":<int>,
"turned_on":<int>,"thawed":<int>,"unlocked":<int>,"purged":<int>,
"units_after":"<字符串>","entities_after":<int>,"saved":<true/false>,"closed":<true/false>,"ok":<true/false>}}
"""


def parse_json(text: str):
    """从子代理回复里抠 JSON（它爱加解释和代码块）。"""
    if not text:
        return None
    s = text.strip()
    if s.startswith("```"):
        s = s.split("\n", 1)[-1].rsplit("```", 1)[0]
    start = s.find("{")
    while start >= 0:
        depth, in_str, esc = 0, False, False
        for i in range(start, len(s)):
            ch = s[i]
            if in_str:
                if esc:
                    esc = False
                elif ch == "\\":
                    esc = True
                elif ch == '"':
                    in_str = False
                continue
            if ch == '"':
                in_str = True
            elif ch == "{":
                depth += 1
            elif ch == "}":
                depth -= 1
                if depth == 0:
                    try:
                        return json.loads(s[start:i + 1])
                    except Exception:
                        break
        start = s.find("{", start + 1)
    return None


def main() -> int:
    _init_stdio()
    ap = argparse.ArgumentParser()
    ap.add_argument("--port", type=int, required=True)
    ap.add_argument("--src", required=True, help="原始图纸目录")
    ap.add_argument("--work", default="delegated", help="交给子代理操作的工作目录（副本）")
    ap.add_argument("--out", default="out/delegate_results.json")
    ap.add_argument("--timeout", type=float, default=300)
    ap.add_argument("--limit", type=int, default=0)
    args = ap.parse_args()

    src = os.path.abspath(args.src)
    work = os.path.abspath(args.work)
    os.makedirs(work, exist_ok=True)

    files = sorted(f for f in os.listdir(src)
                   if f.lower().endswith(".dwg") and not f.startswith("~") and "$" not in f)
    if args.limit:
        files = files[:args.limit]

    print(f"[主代理] 源目录 {src}\n[主代理] 工作副本 {work}\n[子代理] 端口 {args.port}，共 {len(files)} 张\n")

    results = []
    for i, name in enumerate(files, 1):
        src_path = os.path.join(src, name)
        dst_path = os.path.join(work, name)
        shutil.copy2(src_path, dst_path)

        prompt = PROMPT.format(path=dst_path.replace("\\", "/"),
                               save_path=dst_path.replace("\\", "/"),
                               name=name)
        t0 = time.time()
        rec = {"file": name, "path": dst_path, "ok": False, "error": None,
               "text": "", "data": None, "trace": [], "ms": 0}
        try:
            res = ask(args.port, prompt, timeout=args.timeout, trace=False)
            rec["text"] = res.get("text") or ""
            rec["trace"] = res.get("tools") or []
            rec["ms"] = res.get("elapsed_ms") or int((time.time() - t0) * 1000)
            if res.get("errors"):
                rec["error"] = "; ".join(res["errors"])
            rec["data"] = parse_json(rec["text"])
            rec["ok"] = bool(rec["data"]) and rec["error"] is None
        except Exception as ex:  # noqa: BLE001
            rec["error"] = f"{type(ex).__name__}: {ex}"
            rec["ms"] = int((time.time() - t0) * 1000)

        d = rec["data"] or {}
        print(f"  [{i}/{len(files)}] {name[:34]:<34} "
              f"{'OK' if rec['ok'] else 'FAIL'} "
              f"工具 {len(rec['trace'])} 次 {rec['ms']/1000:.1f}s "
              f"层 开{d.get('turned_on')}/解冻{d.get('thawed')}/解锁{d.get('unlocked')} "
              f"purged={d.get('purged')} units={d.get('units_after')}", flush=True)
        results.append(rec)

    os.makedirs(os.path.dirname(os.path.abspath(args.out)) or ".", exist_ok=True)
    with open(args.out, "w", encoding="utf-8") as f:
        json.dump(results, f, ensure_ascii=False, indent=2)

    ok = sum(1 for r in results if r["ok"])
    print(f"\n[汇总] {ok}/{len(results)} 张子代理报告成功；明细 {args.out}")
    return 0 if ok == len(results) else 4


if __name__ == "__main__":
    raise SystemExit(main())
