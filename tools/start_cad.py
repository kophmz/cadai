#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
start_cad.py —— 启动 AutoCAD，并自动点掉启动期阻塞的模态对话框。

为什么需要：taskkill 或崩溃之后，AutoCAD 启动会弹「图形修复」
（"在上一个工作任务中，程序意外终止"）。不点掉它，CAD 不继续初始化、
插件不加载，所有工具调用都会超时 —— 看起来像"插件坏了"，其实是框挂在那里。
computer-use 只能进独立桌面，**看不到主桌面上的框**，所以直接发 Win32 消息。

实测（2026-11-25）：
  · 给按钮发 BM_CLICK(0x00F5)        → 无效
  · 给父窗口发 WM_COMMAND(BN_CLICKED) → 有效，窗口立刻消失
  · WM_CLOSE 也能关，但"关闭(C)"按钮走的是前一条

    python tools/start_cad.py                 # 最多等 120 秒
    python tools/start_cad.py --timeout 180
"""

from __future__ import annotations

import argparse
import ctypes
import json
import os
import subprocess
import sys
import time
from ctypes import wintypes

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
ACAD = r"D:\Program Files\Autocad\AutoCAD 2026\acad.exe"

# 会挡住启动的对话框标题关键字（CAD 自己的 + 我们插件的）
BLOCKERS = ["图形修复", "AutoCAD 错误报告", "错误报告", "图形修复管理器"]
# 按钮文字关键字，按优先级匹配
OK_BUTTONS = ["关闭", "确定", "是(&Y)", "否(&N)"]

u = ctypes.windll.user32


def find_windows(keys):
    hits = []
    EnumProc = ctypes.WINFUNCTYPE(ctypes.c_bool, ctypes.c_void_p, ctypes.c_void_p)

    def cb(hwnd, lp):
        buf = ctypes.create_unicode_buffer(512)
        u.GetWindowTextW(hwnd, buf, 512)
        t = buf.value
        if t and any(k in t for k in keys) and u.IsWindowVisible(hwnd):
            hits.append((hwnd, t))
        return True

    u.EnumWindows(EnumProc(cb), 0)
    return hits


def click_button(hwnd, texts):
    """在窗口里找文字匹配的按钮，发 WM_COMMAND(BN_CLICKED)。返回是否点到。"""
    found = [0]
    EnumProc = ctypes.WINFUNCTYPE(ctypes.c_bool, ctypes.c_void_p, ctypes.c_void_p)

    def cb(child, lp):
        buf = ctypes.create_unicode_buffer(256)
        u.GetWindowTextW(child, buf, 256)
        t = buf.value.replace("&", "")
        if t and any(t.startswith(x.replace("&", "")) for x in texts):
            found[0] = child
        return True

    u.EnumChildWindows(hwnd, EnumProc(cb), 0)
    if not found[0]:
        return False

    btn = found[0]
    cid = u.GetDlgCtrlID(btn)
    u.PostMessageW(hwnd, 0x0111, cid & 0xFFFF, btn)   # WM_COMMAND / BN_CLICKED
    return True


def plugin_ready():
    try:
        out = subprocess.run([sys.executable, os.path.join(ROOT, "tools", "cadai.py"), "status"],
                             cwd=ROOT, capture_output=True, text=True, encoding="utf-8",
                             errors="replace", timeout=30).stdout
        d = json.loads(out[out.index("{"):])
        return bool(d.get("ok")), d.get("port")
    except Exception:
        return False, None


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--timeout", type=int, default=120)
    ap.add_argument("--no-launch", action="store_true", help="CAD 已在启动中，只负责点框")
    args = ap.parse_args()

    if not args.no_launch:
        if not os.path.exists(ACAD):
            print(f"[失败] 找不到 {ACAD}")
            return 2
        subprocess.Popen(["explorer.exe", f'"{ACAD}"'])
        print(f"[启动] {ACAD}（经 explorer，直起会被会话回收）")

    deadline = time.time() + args.timeout
    dismissed = 0

    while time.time() < deadline:
        for hwnd, title in find_windows(BLOCKERS):
            if click_button(hwnd, OK_BUTTONS):
                dismissed += 1
                print(f"[点掉] 「{title}」 → 已发送关闭")
                time.sleep(0.8)

        ok, port = plugin_ready()
        if ok:
            print(f"[就绪] 插件已加载，port={port}（点掉 {dismissed} 个阻塞框）")
            return 0

        time.sleep(2)

    print(f"[超时] {args.timeout}s 内插件没就绪（点掉 {dismissed} 个阻塞框）")
    print("       可能还有别的对话框。手动看一眼，或用 taskkill 后重试。")
    return 1


if __name__ == "__main__":
    raise SystemExit(main())
