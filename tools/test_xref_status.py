#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
test_xref_status.py —— xref 状态补全的验收（T31 / W13 / B4）。

三条验收：
  1. 正常附着：is_resolved=true、file_exists=true、无 XREF_UNRESOLVED finding
  2. 把被参照文件改名后重载：is_resolved=false、file_exists=false、finding 恰好一条
  3. 不带 xref 的图：返回体里根本没有 xref_status 字段（逐字节不变）

附着动作在脚本里经 COM 做。

    python tools/test_xref_status.py --port <p> --dir _tmp/w13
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


def com(retries=5):
    """CAD 的 COM 对象有时拿得到但调用不通（Documents 抛 <unknown>），必须重试。"""
    import time
    import win32com.client
    last = None
    for _ in range(retries):
        try:
            acad = win32com.client.GetActiveObject("AutoCAD.Application")
            try:
                doc = acad.ActiveDocument
            except Exception:
                doc = acad.Documents.Item(0)
            _ = doc.Name   # 触发一次真实调用，确认对象可用
            return acad, doc
        except Exception as e:
            last = e
            time.sleep(2)
    raise last


def pt(x, y, z=0.0):
    import pythoncom
    from win32com.client import VARIANT
    return VARIANT(pythoncom.VT_ARRAY | pythoncom.VT_R8, (float(x), float(y), float(z)))


def main() -> int:
    _init_stdio()
    ap = argparse.ArgumentParser()
    ap.add_argument("--port", type=int, required=True)
    ap.add_argument("--dir", default="_tmp/w13")
    args = ap.parse_args()

    cad = CadAI(args.port, "tool", verbose=False)
    workdir = os.path.abspath(args.dir)
    os.makedirs(workdir, exist_ok=True)
    b_path = os.path.join(workdir, "XREF_B_%d.dwg" % int(time.time()))
    b_renamed = b_path + ".renamed"
    a_path = os.path.join(workdir, "XREF_A_%d.dwg" % int(time.time()))

    print(f"[实例] port={cad.port}")

    print("\n0) 建 B.dwg（被参照）")
    cad.call("close_drawing", {"discard": True})
    r = cad.new_from_template(b_path)
    check("B 建图", r["data"].get("opened") is True, r)
    cad.call("draw_entities", {"layer": "XB", "entities": [
        {"kind": "line", "points": [[0, 0], [500, 0]]}]})
    cad.call("save_drawing", {"path": b_path})

    print("\n1) 建 A.dwg 并附着 B")
    cad.call("close_drawing", {"discard": True})
    r = cad.new_from_template(a_path)
    check("A 建图", r["data"].get("opened") is True, r)
    try:
        acad, doc = com()
        doc.ModelSpace.AttachExternalReference(b_path, "XB", pt(0, 0), 1.0, 1.0, 1.0, 0.0, False, "")
        print("   [COM] 已附着")
    except Exception as e:
        print(f"   [COM 失败] {e} → 标未实测")
        return 1

    print("\n2) 正常附着时的状态")
    d = cad.call("check_drawing", {"checks": ["xrefs"]})["data"]
    xs = d.get("xref_status") or []
    check("xref_status 有 1 项", len(xs) == 1, xs)
    if xs:
        x = xs[0]
        check("is_resolved == true", x.get("is_resolved") is True, x)
        check("file_exists == true", x.get("file_exists") is True, x)
        check("path 是原始路径", b_path.split("\\")[-1] in (x.get("path") or ""), x.get("path"))
        check("nested_depth 有值", isinstance(x.get("nested_depth"), int), x.get("nested_depth"))
    fs = [f for f in (d.get("findings") or []) if f.get("code") == "XREF_UNRESOLVED"]
    check("无 XREF_UNRESOLVED", len(fs) == 0, fs)

    print("\n3) 把 B 改名后重载")
    try:
        doc.SaveAs(a_path)
        doc.Close(False)
        os.rename(b_path, b_renamed)

        # Documents.Open 同样会偶发 <unknown>，单独重试
        last = None
        for _ in range(5):
            try:
                acad.Documents.Open(a_path)
                break
            except Exception as ex:
                last = ex
                time.sleep(2)
        else:
            raise last
        time.sleep(2)   # 打开时 CAD 会自己尝试解析，文件不在就标未解析
    except Exception as e:
        print(f"   [重载失败] {e} → 验收 2 标未实测")
        if os.path.exists(b_renamed):
            try:
                os.rename(b_renamed, b_path)
            except Exception:
                pass
        return 1

    d = cad.call("check_drawing", {"checks": ["xrefs"]})["data"]
    xs = d.get("xref_status") or []
    if xs:
        x = xs[0]
        check("is_resolved == false", x.get("is_resolved") is False, x)
        check("file_exists == false", x.get("file_exists") is False, x)
    else:
        check("xref_status 仍存在", False, d)
    fs = [f for f in (d.get("findings") or []) if f.get("code") == "XREF_UNRESOLVED"]
    check("finding 恰好一条", len(fs) == 1, fs)

    # 还原
    try:
        if os.path.exists(b_renamed):
            acad.ActiveDocument.Close(False)
            os.rename(b_renamed, b_path)
    except Exception:
        pass

    print("\n4) 不带 xref 的图：不该有 xref_status 字段")
    cad.call("close_drawing", {"discard": True})
    r = cad.new_from_template(os.path.join(workdir, "NOXREF_%d.dwg" % int(time.time())))
    check("无 xref 建图", r["data"].get("opened") is True, r)
    d = cad.call("check_drawing", {"checks": ["xrefs"]})["data"]
    check("没有 xref_status 字段", "xref_status" not in d, list(d.keys()))
    check("ok 仍为 true", d.get("ok") is True, d.get("ok"))

    print("\n" + "=" * 60)
    print(f"check: {FAIL} 败")
    print("=" * 60)
    return 1 if FAIL else 0


if __name__ == "__main__":
    sys.exit(main())
