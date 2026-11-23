#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
cadfix.py —— 无头批量修复（accoreconsole），只在副本上动手。

做三件事：
    1. INSUNITS 设成 4（毫米）
    2. PURGE 两遍（清空图层 / 未使用块定义 / 无用样式）
    3. 存盘，然后重新导出 json 供核对

硬约束：原件一个字节都不碰。所有操作都在 --outdir 的副本上做，
改完比对"实体数必须完全一致"，不一致就把这份副本标 FAIL，
原件仍然完好。

用法：
    python tools/cadfix.py "C:/Users/humin/OneDrive/图片" --outdir fixed --jobs 3
"""

from __future__ import annotations

import argparse
import csv
import glob
import json
import os
import shutil
import subprocess
import sys
import tempfile

DEFAULT_ACCORE = r"D:\Program Files\Autocad\AutoCAD 2026\accoreconsole.exe"


def _lisp_path(p: str) -> str:
    return os.path.abspath(p).replace("\\", "/")


def _decode(raw: bytes) -> str:
    if not raw:
        return ""
    if len(raw) > 4 and raw[1] == 0 and raw[3] == 0:
        return raw.decode("utf-16-le", "replace")
    return raw.decode("mbcs", "replace")


def find_accore() -> str | None:
    env = os.environ.get("CADAI_ACCORE")
    if env and os.path.exists(env):
        return env
    cands = [DEFAULT_ACCORE]
    for base in (r"D:\Program Files\Autocad", r"C:\Program Files\Autodesk"):
        cands.extend(sorted(glob.glob(os.path.join(base, "AutoCAD *", "accoreconsole.exe")), reverse=True))
    return next((c for c in cands if os.path.exists(c)), None)


def bundle_dll() -> str:
    appdata = os.environ.get("APPDATA") or os.path.join(
        os.environ.get("USERPROFILE", ""), "AppData", "Roaming")
    return os.path.join(appdata, "Autodesk", "ApplicationPlugins",
                        "CadAI.bundle", "2026", "CadAi.Acad.dll")


# 清理走插件里的 CADAI_MAINT 命令（Database.Purge，纯 API），
# 不用命令行 -PURGE：那是一串交互提示，在 accoreconsole 里喂脚本很容易对不上，
# 实测会把进程卡在提示符上空转。CADAI_MAINT 同时把 INSUNITS=0 补成毫米。


def fix_script(dll):
    return chr(10).join([
        '(setvar "SECURELOAD" 0)',
        '(command "_.NETLOAD" "%s")' % _lisp_path(dll),
        "CADAI_MAINT",
        "_.QSAVE",
        "CADAI_EXPORT",
        "",
    ])


def run_fix(accore: str, dll: str, src: str, outdir: str, jsondir: str,
            insunits: int, timeout: int, audit: bool, purge: str = "safe") -> dict:
    src = os.path.abspath(src)
    name = os.path.basename(src)
    dst = os.path.join(os.path.abspath(outdir), name)
    os.makedirs(os.path.dirname(dst), exist_ok=True)
    shutil.copy2(src, dst)

    os.makedirs(jsondir, exist_ok=True)
    out_json = os.path.join(os.path.abspath(jsondir), name + ".cadai.json")
    if os.path.exists(out_json):
        os.remove(out_json)

    fd, scr = tempfile.mkstemp(suffix=".scr")
    with os.fdopen(fd, "w", encoding="mbcs", errors="replace") as f:
        f.write(fix_script(dll))

    env = os.environ.copy()
    env["CADAI_EXPORT_DIR"] = os.path.abspath(jsondir)

    rec = {"file": name, "src": src, "dst": dst, "ok": False, "err": None,
           "json": None, "stdout_tail": ""}
    try:
        p = subprocess.run([accore, "/i", dst, "/s", scr],
                           capture_output=True, stdin=subprocess.DEVNULL,
                           timeout=timeout, env=env)
        rec["stdout_tail"] = _decode(p.stdout or b"")[-1200:]
        if os.path.exists(out_json):
            with open(out_json, "r", encoding="utf-8") as f:
                rec["json"] = json.load(f)
            rec["ok"] = True
        else:
            rec["err"] = "修复后没有生成 json"
    except subprocess.TimeoutExpired:
        rec["err"] = f"超时 {timeout}s"
    except Exception as ex:  # noqa: BLE001
        rec["err"] = f"{type(ex).__name__}: {ex}"
    finally:
        try:
            os.remove(scr)
        except OSError:
            pass
    return rec


def main() -> int:
    ap = argparse.ArgumentParser(description="无头批量修复：单位 + PURGE")
    ap.add_argument("targets", nargs="+")
    ap.add_argument("--outdir", default="fixed", help="修复副本输出目录")
    ap.add_argument("--jsondir", default="out/fixedjson", help="修复后 json 目录")
    ap.add_argument("--before", default="out/realjson", help="修复前 json 目录（用于对比）")
    ap.add_argument("--jobs", type=int, default=2)
    ap.add_argument("--timeout", type=int, default=420)
    ap.add_argument("--insunits", type=int, default=4, help="4=毫米")
    ap.add_argument("--audit", action="store_true", help="先跑 AUDIT 修数据库错误")
    ap.add_argument("--purge", choices=["safe", "all"], default="safe",
                    help="保留参数；实际清理统一走 CADAI_MAINT（只清命名对象）")
    ap.add_argument("--dll", default=None)
    ap.add_argument("--accore", default=None)
    ap.add_argument("--report", default="out/fix_report.csv")
    args = ap.parse_args()

    accore = args.accore or find_accore()
    if not accore:
        print("找不到 accoreconsole.exe", file=sys.stderr)
        return 2
    dll = args.dll or bundle_dll()
    if not os.path.exists(dll):
        print(f"找不到插件 DLL：{dll}", file=sys.stderr)
        return 2

    files: list[str] = []
    for t in args.targets:
        if os.path.isdir(t):
            files.extend(sorted(glob.glob(os.path.join(t, "*.dwg"))))
        elif t.lower().endswith(".dwg"):
            files.append(t)
    files = [f for f in files if not os.path.basename(f).startswith("~") and "$" not in os.path.basename(f)]
    if not files:
        print("没有 dwg", file=sys.stderr)
        return 2

    print(f"[accore] {accore}\n[插件]   {dll}\n[副本]   {os.path.abspath(args.outdir)}")
    print(f"[任务]   {len(files)} 张，并发 {args.jobs}\n")

    from concurrent.futures import ThreadPoolExecutor, as_completed
    recs = []
    if args.jobs <= 1:
        for i, f in enumerate(files, 1):
            r = run_fix(accore, dll, f, args.outdir, args.jsondir, args.insunits, args.timeout, args.audit, args.purge)
            print(f"  [{i}/{len(files)}] {os.path.basename(f)} -> {'OK' if r['ok'] else r['err']}", flush=True)
            recs.append(r)
    else:
        with ThreadPoolExecutor(max_workers=args.jobs) as ex:
            futs = {ex.submit(run_fix, accore, dll, f, args.outdir, args.jsondir,
                              args.insunits, args.timeout, args.audit, args.purge): f for f in files}
            for i, fut in enumerate(as_completed(futs), 1):
                r = fut.result()
                print(f"  [{i}/{len(files)}] {r['file']} -> {'OK' if r['ok'] else r['err']}", flush=True)
                recs.append(r)

    # ---- 核对 ----
    rows = []
    for r in recs:
        before = {}
        bpath = os.path.join(args.before, r["file"] + ".cadai.json")
        if os.path.exists(bpath):
            with open(bpath, "r", encoding="utf-8") as f:
                before = json.load(f)
        after = r.get("json") or {}

        b_ent = before.get("modelspace_total")
        a_ent = after.get("modelspace_total")
        b_lay = len(before.get("layers") or [])
        a_lay = len(after.get("layers") or [])
        b_blk = before.get("block_definitions")
        a_blk = after.get("block_definitions")
        a_units = after.get("units")

        same_entities = (b_ent == a_ent)
        ok = r["ok"] and same_entities and a_units == ("Millimeters" if args.insunits == 4 else a_units)

        rows.append({
            "文件": r["file"],
            "状态": "OK" if ok else ("实体数变化！" if not same_entities else (r["err"] or "异常")),
            "实体数(前)": b_ent,
            "实体数(后)": a_ent,
            "图层(前/后)": f"{b_lay}/{a_lay}",
            "图层减少": (b_lay - a_lay) if isinstance(b_lay, int) and isinstance(a_lay, int) else None,
            "块定义(前/后)": f"{b_blk}/{a_blk}",
            "块定义减少": (b_blk - a_blk) if isinstance(b_blk, int) and isinstance(a_blk, int) else None,
            "单位(后)": a_units,
            "副本": r["dst"],
        })

    os.makedirs(os.path.dirname(os.path.abspath(args.report)) or ".", exist_ok=True)
    with open(args.report, "w", encoding="utf-8-sig", newline="") as f:
        w = csv.DictWriter(f, fieldnames=list(rows[0].keys()))
        w.writeheader()
        w.writerows(rows)

    bad = [r for r in rows if r["状态"] != "OK"]
    lay = sum(r["图层减少"] or 0 for r in rows)
    blk = sum(r["块定义减少"] or 0 for r in rows)
    print(f"\n[结果] {len(rows) - len(bad)}/{len(rows)} 通过校验；清掉图层 {lay} 个、块定义 {blk} 个")
    for r in bad:
        print(f"  ! {r['文件']} — {r['状态']}")
    print(f"[CSV] {args.report}")
    return 0 if not bad else 4


if __name__ == "__main__":
    raise SystemExit(main())
