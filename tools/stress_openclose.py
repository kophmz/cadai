#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
stress_openclose.py —— 只做"开图/关图"循环，用来分离崩溃来源。

用法：python -u tools/stress_openclose.py --port <port> --n 6
"""

from __future__ import annotations

import argparse
import os
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from cadai import _init_stdio  # noqa: E402
from cadai_orch import CadAI  # noqa: E402


def main() -> int:
    _init_stdio()
    ap = argparse.ArgumentParser()
    ap.add_argument("--port", type=int, required=True)
    ap.add_argument("--n", type=int, default=6)
    ap.add_argument("--dir", default="scratch")
    args = ap.parse_args()

    cad = CadAI(args.port, "tool")
    workdir = os.path.abspath(args.dir)
    files = [os.path.join(workdir, f"batch_{i + 10:02d}.dwg") for i in range(3)]
    files = [f for f in files if os.path.exists(f)]
    print(f"[实例] port={cad.port}  样本 {len(files)} 张  轮次 {args.n}", flush=True)

    t0 = time.time()
    for k in range(args.n):
        for f in files:
            r1 = cad.call("open_drawing", {"path": f}, timeout=60)
            ok1 = r1["data"].get("opened") is True or r1["data"].get("already_open") is True
            r2 = cad.call("close_drawing", {"discard": True}, timeout=60)
            ok2 = r2["data"].get("closed") is True
            print(f"  [{k + 1}/{args.n}] {os.path.basename(f)} open={ok1} close={ok2}", flush=True)
            if not (ok1 and ok2):
                print("    ", r1["data"], r2["data"], flush=True)
    print(f"完成，用时 {time.time() - t0:.1f}s", flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
