#!/usr/bin/env python3
# -*- coding: utf-8 -*-
r"""
start_cad.py —— 启动 AutoCAD，并自动点掉启动期阻塞的模态对话框。

为什么需要：taskkill 或崩溃之后，AutoCAD 启动会弹两类框，不点掉就永远卡着，
插件不加载、所有工具调用超时 —— 看起来像"插件坏了"，其实是框挂在那里。
computer-use 只能进独立桌面，**看不到主桌面上的框**，所以直接发 Win32 消息。

关于「图形修复」框（2026-12-06 结论，两条根治路都不成立）：
  · RECOVERYMODE 是**图纸级**变量（0=不记录不弹 / 1=记录但不自动弹 / 2=记录并自动弹，出厂 2）
  · 写注册表 Variables\RECOVERYMODE=1 → 无效，新图仍是 2
  · 改模板 acadiso.dwt / acad.dwt 后 SaveAs → 打开时读得到 1，但新建图仍是 2，
    说明 CAD 启动建图不认模板里这个值（或 SaveAs 未真正持久化）。模板已回退原状（*.bak-20261206）
  · 插件里 SetSystemVariable 会让每张图变 dirty，正常关闭会弹保存框，副作用更大，不做
→ 最终方案：**点框走 0.4 秒快轮询**，框几乎瞬间消失；就绪检测另走慢轮询。

两类框（实测 2026-12-06）：
  1. 「图形修复」/「意外终止」  → 点「关闭」或「确定」
     注意这四个字在**窗口标题**里，子控件只有「关闭(&C)」，所以 blob 必须拼上 title。
  2. 「DrawingN.dwg 已经修改，是否保存修改？」→ 点「否」
     这个框的窗口标题就叫 "AutoCAD"，**按标题匹配不到**，
     必须按「进程 pid + 窗口类 #32770 + 子控件里有『保存』和『否』」识别。

点按钮的实测结论（2026-11-25）：
  · 给按钮发 BM_CLICK(0x00F5)        → 无效
  · 给父窗口发 WM_COMMAND(BN_CLICKED) → 有效，窗口立刻消失
  · WM_CLOSE 也能关，但"关闭(C)"按钮走的是前一条

    python tools/start_cad.py                 # 最多等 120 秒
    python tools/start_cad.py --timeout 180
    python tools/start_cad.py --no-launch     # CAD 已在启动中，只负责点框
"""

from __future__ import annotations

import argparse
import ctypes
import glob
import json
import os
import subprocess
import sys
import time
from ctypes import wintypes

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))

# 不写死具体盘符与版本 —— 按环境变量 → 常见安装根 glob 扫描的顺序找。
# 找不到时设 CADAI_ACAD 指向 acad.exe 即可。
ACAD_NAME = "acad.exe"
INSTALL_ROOTS = (
    r"D:\Program Files\Autocad",
    r"D:\Program Files\Autodesk",
    r"C:\Program Files\Autocad",
    r"C:\Program Files\Autodesk",
)


def find_acad() -> str | None:
    env = os.environ.get("CADAI_ACAD")
    if env and os.path.exists(env):
        return env
    cands = []
    for base in INSTALL_ROOTS:
        # reverse=True：多个版本时装新的优先
        cands.extend(sorted(glob.glob(os.path.join(base, "AutoCAD *", ACAD_NAME)), reverse=True))
    return next((c for c in cands if os.path.exists(c)), None)

u = ctypes.windll.user32
EnumProc = ctypes.WINFUNCTYPE(ctypes.c_bool, ctypes.c_void_p, ctypes.c_void_p)


# ---------------------------------------------------------------- 进程与窗口

def acad_pids():
    """当前 acad.exe 的 pid 集合。对话框只认这些进程，避免误点别的程序。"""
    try:
        out = subprocess.run(["tasklist", "/FI", "IMAGENAME eq acad.exe", "/NH"],
                             capture_output=True, text=True, errors="ignore", timeout=10).stdout
    except Exception:
        return set()
    pids = set()
    for line in out.splitlines():
        parts = line.split()
        if len(parts) >= 2 and parts[1].isdigit():
            pids.add(int(parts[1]))
    return pids


def dialogs_of(pids):
    """属于这些进程的、可见的 #32770 对话框。"""
    hits = []

    def cb(hwnd, lp):
        cls = ctypes.create_unicode_buffer(64)
        u.GetClassNameW(hwnd, cls, 64)
        if cls.value != "#32770" or not u.IsWindowVisible(hwnd):
            return True
        pid = wintypes.DWORD()
        u.GetWindowThreadProcessId(hwnd, ctypes.byref(pid))
        if pid.value in pids:
            t = ctypes.create_unicode_buffer(512)
            u.GetWindowTextW(hwnd, t, 512)
            hits.append((hwnd, t.value))
        return True

    u.EnumWindows(EnumProc(cb), 0)
    return hits


def child_controls(hwnd):
    """[(hwnd, class, text), ...]"""
    out = []

    def cb(child, lp):
        cls = ctypes.create_unicode_buffer(64)
        u.GetClassNameW(child, cls, 64)
        t = ctypes.create_unicode_buffer(1024)
        u.GetWindowTextW(child, t, 1024)
        out.append((child, cls.value, t.value))
        return True

    u.EnumChildWindows(hwnd, EnumProc(cb), 0)
    return out


def click_button(hwnd, texts):
    """在窗口里找文字匹配的按钮，发 WM_COMMAND(BN_CLICKED)。返回是否点到。"""
    for child, cls, text in child_controls(hwnd):
        if cls.lower() != "button":
            continue
        t = text.replace("&", "")
        if any(t.startswith(x.replace("&", "")) for x in texts):
            cid = u.GetDlgCtrlID(child)
            u.PostMessageW(hwnd, 0x0111, cid & 0xFFFF, child)   # WM_COMMAND / BN_CLICKED
            return True
    return False


# ---------------------------------------------------------------- 框的分类

def handle_dialog(hwnd, title):
    """
    返回 (处理方式, 点到的按钮文字)；没处理返回 (None, None)。
    判断顺序很重要：图形修复优先，其次保存框，最后通用关闭。

    注意：标题必须拼进 blob。「图形修复」这四个字在窗口标题里，
    子控件里只有「关闭(&C)」——只看子控件会永远认不出来。
    """
    texts = [t for _, _, t in child_controls(hwnd) if t]
    blob = (title or "") + " " + " ".join(texts)

    # 1) 图形修复 / 意外终止：点「关闭」或「确定」
    if any(k in blob for k in ("图形修复", "意外终止", "错误报告", "恢复")):
        for label in ("关闭", "确定", "是"):
            if click_button(hwnd, [label]):
                return "图形修复", label
        return None, None

    # 2) 是否保存修改：点「否」（调试期一律丢弃，不落盘）
    if "保存" in blob and ("已经修改" in blob or "是否保存" in blob or "Save" in blob):
        for label in ("否", "No"):
            if click_button(hwnd, [label]):
                return "丢弃保存", label
        return None, None

    # 3) 兜底：只处理标题含 AutoCAD 的框，点「确定 / 关闭」
    if "AutoCAD" in (title or ""):
        for label in ("确定", "关闭"):
            if click_button(hwnd, [label]):
                return "兜底关闭", label
    return None, None


# ---------------------------------------------------------------- 就绪检测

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
        acad = find_acad()
        if not acad:
            print("[失败] 找不到 acad.exe（已扫 %s）" % " / ".join(INSTALL_ROOTS))
            print("       设环境变量 CADAI_ACAD 指向 acad.exe 后重试。")
            return 2
        # 注意：这里不能再手动加引号。Popen 的列表参数会自己按需加引号，
        # 手动再加一层会变成 ""D:\...\acad.exe""，explorer 找不到文件、CAD 根本不启动。
        subprocess.Popen(["explorer.exe", acad])
        print(f"[启动] {acad}（经 explorer，直起会被会话回收）")

    deadline = time.time() + args.timeout
    dismissed = 0

    while time.time() < deadline:
        # 点框走快轮询（0.4 秒），让框几乎瞬间消失；就绪检测走慢轮询，
        # 因为 plugin_ready() 要起一个 python 子进程，约 0.5~1 秒。
        for _ in range(4):
            pids = acad_pids()
            if pids:
                for hwnd, title in dialogs_of(pids):
                    kind, label = handle_dialog(hwnd, title)
                    if kind:
                        dismissed += 1
                        print(f"[点掉] {kind}（标题「{title}」）→ 「{label}」")
                        time.sleep(0.2)
            if time.time() >= deadline:
                break
            time.sleep(0.4)

        ok, port = plugin_ready()
        if ok:
            print(f"[就绪] 插件已加载，port={port}（点掉 {dismissed} 个阻塞框）")
            return 0

    print(f"[超时] {args.timeout}s 内插件没就绪（点掉 {dismissed} 个阻塞框）")
    print("       可能还有别的对话框。手动看一眼，或先 taskkill 再重试。")
    return 1


if __name__ == "__main__":
    raise SystemExit(main())
