#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
test_readfile.py —— read_file 解压炸弹防护验证（T18）。

判据：
  1. 压缩比超 100:1 的 xlsx → ARCHIVE_TOO_LARGE（改前是照读不误）
  2. 单条解压超 100MB → ARCHIVE_TOO_LARGE
  3. 正常 xlsx → 放行且内容正确
  4. 正常 docx → 放行且内容正确
  5. 拒绝时 detail 必须给出压缩比相关的数字（否则用户不知道为什么被拒）

    python tools/test_readfile.py --port <port> --dir _tmp/wf
"""

from __future__ import annotations

import argparse
import json
import os
import sys
import zipfile

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from cadai import _init_stdio  # noqa: E402
from cadai_orch import CadAI  # noqa: E402

FAIL = 0
SST_NS = "http://schemas.openxmlformats.org/spreadsheetml/2006/main"
W_NS = "http://schemas.openxmlformats.org/wordprocessingml/2006/main"

XLSX_HEAD = {
    "[Content_Types].xml":
        '<?xml version="1.0"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">'
        '<Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>'
        '<Default Extension="xml" ContentType="application/xml"/></Types>',
    "_rels/.rels":
        '<?xml version="1.0"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">'
        '<Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/>'
        '</Relationships>',
    "xl/workbook.xml":
        '<workbook xmlns="%s" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">'
        '<sheets><sheet name="S1" sheetId="1" r:id="rId1"/></sheets></workbook>' % SST_NS,
    "xl/_rels/workbook.xml.rels":
        '<?xml version="1.0"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">'
        '<Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/>'
        '</Relationships>',
}


def check(name: str, cond: bool, payload=None):
    global FAIL
    print(f"  {'PASS' if cond else 'FAIL'}  {name}")
    if not cond:
        FAIL += 1
        if payload is not None:
            print("        " + json.dumps(payload, ensure_ascii=False)[:700])


def make_xlsx(path: str, rows: int, cell: str):
    """rows 条共享字符串，每条 200 字符。rows 大 = 炸弹。"""
    si = '<si><t>%s</t></si>' % ("A" * 200)
    big = '<?xml version="1.0"?><sst xmlns="%s" count="%d" uniqueCount="%d">%s</sst>' % (
        SST_NS, rows, rows, si * rows)
    files = dict(XLSX_HEAD)
    files["xl/sharedStrings.xml"] = big
    files["xl/worksheets/sheet1.xml"] = (
        '<worksheet xmlns="%s"><sheetData><row r="1">'
        '<c r="A1" t="s"><v>0</v></c></row></sheetData></worksheet>' % SST_NS)
    with zipfile.ZipFile(path, "w", zipfile.ZIP_DEFLATED) as z:
        for k, v in files.items():
            z.writestr(k, v)
    return os.path.getsize(path), sum(len(v.encode()) for v in files.values())


def make_docx(path: str, text: str):
    files = {
        "[Content_Types].xml":
            '<?xml version="1.0"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">'
            '<Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>'
            '<Default Extension="xml" ContentType="application/xml"/></Types>',
        "_rels/.rels":
            '<?xml version="1.0"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">'
            '<Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/>'
            '</Relationships>',
        "word/document.xml":
            '<w:document xmlns:w="%s"><w:body><w:p><w:r><w:t>%s</w:t></w:r></w:p></w:body></w:document>'
            % (W_NS, text),
    }
    with zipfile.ZipFile(path, "w", zipfile.ZIP_DEFLATED) as z:
        for k, v in files.items():
            z.writestr(k, v)
    return os.path.getsize(path)


def main() -> int:
    _init_stdio()
    ap = argparse.ArgumentParser()
    ap.add_argument("--port", type=int, required=True)
    ap.add_argument("--dir", default="_tmp/wf")
    args = ap.parse_args()

    cad = CadAI(args.port, "tool", verbose=False)
    workdir = os.path.abspath(args.dir)
    os.makedirs(workdir, exist_ok=True)

    # 前置：读也会走 EnsureAllowed，未授权目录会弹模态框，自动化点不到。
    info = cad.call("get_drawing_info", {})
    cur = str((info.get("data") or {}).get("file") or "")
    if cur.startswith("("):     # "(未保存)" 不是路径
        cur = ""
    cur_dir = os.path.dirname(os.path.abspath(cur)) if cur else ""
    if cur_dir.lower() != workdir.lower():
        print(f"[前置失败] 当前图纸目录是 {cur_dir or '(无图)'}，不是 {workdir}")
        print("           先在该目录建图（用 open 打开，不要用 save_drawing —— 它不改文档名）。")
        return 2

    bomb = os.path.join(workdir, "bomb.xlsx")
    small = os.path.join(workdir, "ok.xlsx")
    docx = os.path.join(workdir, "ok.docx")
    huge = os.path.join(workdir, "huge.xlsx")

    comp, raw = make_xlsx(bomb, 150000, "A")
    ratio = raw / comp
    print(f"[炸弹] 压缩 {comp/1024:.1f} KB / 解压 {raw/1048576:.1f} MB / 比率 {ratio:.0f}:1")

    make_xlsx(small, 3, "A")
    make_docx(docx, "这是一份正常的 Word 文档，用于验证 docx 通道没被误伤。")

    # 单条 entry 解压 > 100MB：只写一条超大 sheet，压缩比也高，但会先命中单条上限
    with zipfile.ZipFile(huge, "w", zipfile.ZIP_DEFLATED) as z:
        for k, v in XLSX_HEAD.items():
            z.writestr(k, v)
        z.writestr("xl/sharedStrings.xml",
                   '<?xml version="1.0"?><sst xmlns="%s">%s</sst>'
                   % (SST_NS, ('<si><t>' + "B" * 400 + '</t></si>') * 300000))
        z.writestr("xl/worksheets/sheet1.xml",
                   '<worksheet xmlns="%s"><sheetData/></worksheet>' % SST_NS)

    print("\n1) 压缩比 212:1 的 xlsx（改前照读不误）")
    r = cad.call("read_file", {"path": bomb})
    d = r["data"]
    check("被拒", d.get("code") == "ARCHIVE_TOO_LARGE", d)
    det = d.get("detail") or {}
    check("detail 给出声明解压量", (det.get("declared_total_bytes") or 0) > 0, det)
    check("detail 给出上限配置", bool(det.get("limits")), det)
    check("error 里提到压缩比", "压缩比" in str(d.get("error", "")), d.get("error"))

    print("\n2) 单条 entry 解压 > 100MB（这一条会先命中单条上限，不是比率）")
    r = cad.call("read_file", {"path": huge})
    d = r["data"]
    check("被拒", d.get("code") == "ARCHIVE_TOO_LARGE", d)
    det2 = d.get("detail") or {}
    check("error 提到单条上限", "单条" in str(d.get("error", "")), d.get("error"))
    check("largest_entry_bytes > 100MB", (det2.get("largest_entry_bytes") or 0) > 100 * 1024 * 1024, det2)

    print("\n3) 正常 xlsx 必须放行")
    r = cad.call("read_file", {"path": small})
    d = r["data"]
    check("kind=xlsx", d.get("kind") == "xlsx", d)
    check("没被误杀", d.get("code") != "ARCHIVE_TOO_LARGE", d)

    print("\n4) 正常 docx 必须放行")
    r = cad.call("read_file", {"path": docx})
    d = r["data"]
    check("kind=docx", d.get("kind") == "docx", d)
    check("正文读到了", "正常的 Word 文档" in str(d.get("content", "")), d)

    for p in (bomb, small, docx, huge):
        try:
            os.remove(p)
        except OSError:
            pass

    print(f"\n{'全部通过' if FAIL == 0 else str(FAIL) + ' 项失败'}")
    return 0 if FAIL == 0 else 4


if __name__ == "__main__":
    raise SystemExit(main())
