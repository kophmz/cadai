#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
cadbatch.py —— 方案 3：accoreconsole 无头批处理。

一张图一个 accoreconsole 进程：加载插件 → 跑 CADAI_EXPORT → 落 <dwg>.cadai.json，
全程没有 UI、没有 HTTP、没有 Idle 回调，跟正在用的 CAD 完全隔离。

用法：
    python tools/cadbatch.py scratch                    # 处理目录下所有 dwg
    python tools/cadbatch.py a.dwg b.dwg --jobs 3       # 指定文件、并发 3
    python tools/cadbatch.py scratch --xlsx out/batch.xlsx
"""

from __future__ import annotations

import argparse
import csv
import glob
import json
import os
import subprocess
import sys
import tempfile
from concurrent.futures import ThreadPoolExecutor, as_completed

DEFAULT_ACCORE = r"D:\Program Files\Autocad\AutoCAD 2026\accoreconsole.exe"


def _bundle_dll() -> str:
    appdata = os.environ.get("APPDATA") or os.path.join(
        os.environ.get("USERPROFILE", ""), "AppData", "Roaming")
    return os.path.join(appdata, "Autodesk", "ApplicationPlugins",
                        "CadAI.bundle", "2026", "CadAi.Acad.dll")


def find_accore() -> str | None:
    env = os.environ.get("CADAI_ACCORE")
    if env and os.path.exists(env):
        return env
    cands = [DEFAULT_ACCORE]
    for base in (r"D:\Program Files\Autocad", r"C:\Program Files\Autodesk"):
        cands.extend(sorted(glob.glob(os.path.join(base, "AutoCAD *", "accoreconsole.exe")), reverse=True))
    for c in cands:
        if os.path.exists(c):
            return c
    return None


def _lisp_path(p: str) -> str:
    """
    LISP 字符串里的 \\ 是转义符：(command "_.NETLOAD" "C:\\Users\\...") 里的
    \\U \\h \\A 会被吃掉，路径直接变成 C:UsershuminAppData... 然后 NETLOAD 失败。
    所以一律换成正斜杠 —— AutoCAD 全系列都认。
    """
    return os.path.abspath(p).replace("\\", "/")


def _decode(raw: bytes) -> str:
    """accoreconsole 的输出编码随控制台代码页变，先按 UTF-16 试，再退回 mbcs。"""
    if not raw:
        return ""
    if len(raw) > 2 and raw[0:2] in (b"\xff\xfe", b"\xfe\xff"):
        return raw.decode("utf-16", "replace")
    if len(raw) > 4 and raw[1] == 0 and raw[3] == 0:
        return raw.decode("utf-16-le", "replace")
    return raw.decode("mbcs", "replace")


def run_one(accore: str, dll: str, dwg: str, timeout: int, keep_scr: bool,
            outdir: str | None = None) -> dict:
    dwg = os.path.abspath(dwg)
    if outdir:
        os.makedirs(outdir, exist_ok=True)
        out_json = os.path.join(os.path.abspath(outdir), os.path.basename(dwg) + ".cadai.json")
    else:
        out_json = dwg + ".cadai.json"
    if os.path.exists(out_json):
        os.remove(out_json)

    scr_body = "\n".join([
        '(setvar "SECURELOAD" 0)',
        '(command "_.NETLOAD" "%s")' % _lisp_path(dll),
        "CADAI_EXPORT",
        "",
    ])

    scr_dir = os.path.dirname(dwg)
    fd, scr = tempfile.mkstemp(suffix=".scr", dir=scr_dir if os.path.isdir(scr_dir) else None)
    with os.fdopen(fd, "w", encoding="mbcs", errors="replace") as f:
        f.write(scr_body)

    cmd = [accore, "/i", dwg, "/s", scr]
    env = os.environ.copy()
    if outdir:
        env["CADAI_EXPORT_DIR"] = os.path.abspath(outdir)

    rec = {"file": dwg, "ok": False, "err": None, "json": None, "stdout_tail": ""}
    try:
        # stdin 必须断开：脚本跑完后 accoreconsole 会停在"命令:"提示符等输入，
        # 继承终端就会一直挂着。
        p = subprocess.run(cmd, capture_output=True, stdin=subprocess.DEVNULL,
                           timeout=timeout, env=env)
        out = _decode(p.stdout or b"")
        rec["stdout_tail"] = out[-1500:]
        if os.path.exists(out_json):
            with open(out_json, "r", encoding="utf-8") as f:
                rec["json"] = json.load(f)
            rec["ok"] = True
        else:
            rec["err"] = "没有生成 cadai.json（插件可能没加载成功）"
    except subprocess.TimeoutExpired:
        rec["err"] = f"超时 {timeout}s"
    except Exception as ex:  # noqa: BLE001
        rec["err"] = f"{type(ex).__name__}: {ex}"
    finally:
        if not keep_scr:
            try:
                os.remove(scr)
            except OSError:
                pass
    return rec


# CAD 导出的类型名是 .NET 类名（POLYLINE / BLOCKREFERENCE / DBTEXT …），
# 不是 DWG 里的 DXF 名（LWPOLYLINE / INSERT / TEXT），这里统一归一。
TYPE_ALIAS = {
    "POLYLINE": "POLYLINE", "LWPOLYLINE": "POLYLINE", "POLYLINE2D": "POLYLINE",
    "POLYLINE3D": "POLYLINE", "LINE": "LINE", "CIRCLE": "CIRCLE", "ARC": "ARC",
    "BLOCKREFERENCE": "INSERT", "INSERT": "INSERT",
    "DBTEXT": "TEXT", "TEXT": "TEXT", "MTEXT": "MTEXT",
    "HATCH": "HATCH", "PROXYENTITY": "PROXY", "DBPOINT": "POINT", "POINT": "POINT",
}


def summarize(recs: list[dict]) -> list[dict]:
    rows = []
    for r in recs:
        j = r.get("json") or {}
        types: dict[str, int] = {}
        for t in (j.get("by_type") or []):
            key = TYPE_ALIAS.get((t.get("type") or "").upper(), "OTHER")
            types[key] = types.get(key, 0) + t.get("count", 0)
        rows.append({
            "文件": os.path.basename(r["file"]),
            "实体数": j.get("modelspace_total"),
            "多段线": types.get("POLYLINE", 0),
            "直线": types.get("LINE", 0),
            "圆": types.get("CIRCLE", 0),
            "圆弧": types.get("ARC", 0),
            "块参照": types.get("INSERT", 0),
            "文字": types.get("TEXT", 0) + types.get("MTEXT", 0),
            "填充": types.get("HATCH", 0),
            "代理对象": types.get("PROXY", 0),
            "其他": types.get("OTHER", 0),
            "图层数": len(j.get("layers") or []),
            "块定义": j.get("block_definitions"),
            "单位": j.get("units"),
            "状态": "OK" if r["ok"] else (r["err"] or "失败"),
        })
    return rows


def write_csv(rows: list[dict], path: str) -> None:
    os.makedirs(os.path.dirname(os.path.abspath(path)) or ".", exist_ok=True)
    with open(path, "w", encoding="utf-8-sig", newline="") as f:
        w = csv.DictWriter(f, fieldnames=list(rows[0].keys()))
        w.writeheader()
        w.writerows(rows)


def write_xlsx(rows: list[dict], path: str) -> None:
    from openpyxl import Workbook
    from openpyxl.styles import Font

    wb = Workbook()
    ws = wb.active
    ws.title = "图纸清单"
    headers = list(rows[0].keys())
    ws.append(headers)
    for c in ws[1]:
        c.font = Font(bold=True)
    for r in rows:
        ws.append([r[h] for h in headers])
    for i, h in enumerate(headers, start=1):
        width = max(10, min(28, max(len(str(h)) + 4,
                                    max(len(str(r[h])) for r in rows) + 2)))
        ws.column_dimensions[chr(64 + i)].width = width
    ws.freeze_panes = "A2"

    ws2 = wb.create_sheet("汇总")
    ws2.append(["指标", "值"])
    ws2["A1"].font = ws2["B1"].font = Font(bold=True)
    ws2.append(["文件数", len(rows)])
    ws2.append(["实体总数", sum(r["实体数"] or 0 for r in rows)])
    ws2.append(["圆总数", sum(r["CIRCLE"] or 0 for r in rows)])
    ws2.append(["图层去重数", len({ln for r in rows for ln in []}) or "见明细"])
    ws2.append(["导出时间", __import__("datetime").datetime.now().strftime("%Y-%m-%d %H:%M:%S")])

    os.makedirs(os.path.dirname(os.path.abspath(path)) or ".", exist_ok=True)
    wb.save(path)


def main() -> int:
    ap = argparse.ArgumentParser(description="accoreconsole 无头批量导出图纸信息")
    ap.add_argument("targets", nargs="+", help="dwg 文件或目录")
    ap.add_argument("--jobs", type=int, default=1, help="并发进程数，默认 1")
    ap.add_argument("--timeout", type=int, default=180, help="单张图超时秒数")
    ap.add_argument("--dll", default=None, help="插件 DLL，默认取已安装 bundle")
    ap.add_argument("--accore", default=None)
    ap.add_argument("--csv", default="out/batch_summary.csv")
    ap.add_argument("--xlsx", default=None)
    ap.add_argument("--keep-scr", action="store_true")
    ap.add_argument("--outdir", default=None, help="json 输出目录；默认写在图纸旁边")
    args = ap.parse_args()

    accore = args.accore or find_accore()
    if not accore:
        print("找不到 accoreconsole.exe，可用 --accore 指定", file=sys.stderr)
        return 2
    dll = args.dll or _bundle_dll()
    if not os.path.exists(dll):
        print(f"找不到插件 DLL：{dll}", file=sys.stderr)
        return 2

    files: list[str] = []
    for t in args.targets:
        if os.path.isdir(t):
            files.extend(sorted(glob.glob(os.path.join(t, "*.dwg"))))
        elif t.lower().endswith(".dwg"):
            files.append(t)
    files = [f for f in files if not os.path.basename(f).startswith("~")]
    if not files:
        print("没有找到 dwg", file=sys.stderr)
        return 2

    print(f"[accore] {accore}")
    print(f"[插件]   {dll}")
    print(f"[任务]   {len(files)} 张图，并发 {args.jobs}")

    recs = []
    if args.jobs <= 1:
        for i, f in enumerate(files, 1):
            r = run_one(accore, dll, f, args.timeout, args.keep_scr, args.outdir)
            print(f"  [{i}/{len(files)}] {os.path.basename(f)} -> {'OK' if r['ok'] else r['err']}", flush=True)
            recs.append(r)
    else:
        with ThreadPoolExecutor(max_workers=args.jobs) as ex:
            futs = {ex.submit(run_one, accore, dll, f, args.timeout, args.keep_scr, args.outdir): f for f in files}
            for i, fut in enumerate(as_completed(futs), 1):
                r = fut.result()
                print(f"  [{i}/{len(files)}] {os.path.basename(r['file'])} -> {'OK' if r['ok'] else r['err']}", flush=True)
                recs.append(r)

    ok = [r for r in recs if r["ok"]]
    if not ok:
        print("全部失败，看上面每条的报错", file=sys.stderr)
        for r in recs:
            if r.get("stdout_tail"):
                print("--- " + os.path.basename(r["file"]) + " stdout ---", file=sys.stderr)
                print(r["stdout_tail"], file=sys.stderr)
        return 4

    rows = summarize(recs)
    write_csv(rows, args.csv)
    print(f"\n[CSV] {args.csv}")

    if args.xlsx:
        write_xlsx(rows, args.xlsx)
        print(f"[XLSX] {args.xlsx}")

    # 主代理侧的汇总：这批图里到底有什么
    total = sum(r["实体数"] or 0 for r in rows)
    types = {}
    for r in ok:
        for t in (r["json"].get("by_type") or []):
            types[t["type"]] = types.get(t["type"], 0) + t["count"]
    print(f"\n[汇总] {len(ok)}/{len(recs)} 张成功，实体合计 {total}")
    for k, v in sorted(types.items(), key=lambda kv: -kv[1]):
        print(f"  {k:<14} {v}")

    return 0 if len(ok) == len(recs) else 4


if __name__ == "__main__":
    raise SystemExit(main())
