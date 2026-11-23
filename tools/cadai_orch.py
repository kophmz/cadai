#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
cadai_orch.py —— 主代理（DSH）侧的 CadAI 编排层。

比 cadai.py 高一层：这里不吃"一段自然语言 + 一段自然语言回"，而是把 CAD 侧
当成**可编程数据源**，统一返回 dict，方便上层直接算、直接出表。

两条通道，自动选择：

  tool  通道   POST /api/tool        → 工具 JSON 原样返回，无子模型，最快（需 bridge 补丁 + CAD 重启）
  agent 通道   POST /api/chat        → 子代理自己跑一轮；提示词里要求它把工具输出原样吐成 JSON

上层代码不用关心当前走哪条：CadAI.call() 会探测一次并缓存。

用法：
    from cadai_orch import CadAI
    cad = CadAI()               # 自动找实例
    info = cad.info()["data"]
    hits = cad.find(layer="植被")["data"]
    st   = cad.stats(type="CIRCLE")["data"]

命令行：
    python cadai_orch.py info
    python cadai_orch.py sel
    python cadai_orch.py find --layer 植被 --limit 20
    python cadai_orch.py stats --type CIRCLE
    python cadai_orch.py call query_entity --args '{"handle":"2F"}'   # 中文参数走 --args-file
    python cadai_orch.py ask --prompt-file task.txt
"""

from __future__ import annotations

import argparse
import json
import re
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from cadai import ask, call_tool, http_get, log, pick_port  # noqa: E402

JSON_RULE = (
    "\n\n【输出契约】只输出一个 JSON 值，不要 markdown 代码块，不要解释、不要前后缀。"
    "工具返回什么就原样输出什么，不要改写字段名、不要四舍五入、不要补字段。"
)


def _home() -> str:
    return os.environ.get("USERPROFILE") or os.path.expanduser("~") or ""


def _local_appdata() -> str:
    # 注意：Git Bash 的 timeout 会清空环境变量，所以不能只依赖 LOCALAPPDATA
    return os.environ.get("LOCALAPPDATA") or os.path.join(_home(), "AppData", "Local")


def _program_data() -> str:
    return os.environ.get("PROGRAMDATA") or os.path.join(
        os.environ.get("SystemDrive", "C:") + os.sep, "ProgramData")


def find_template() -> str | None:
    """找一个可用的 acadiso.dwt。优先环境变量 CADAI_TEMPLATE。"""
    env = os.environ.get("CADAI_TEMPLATE")
    if env and os.path.exists(env):
        return env

    import glob
    local, pd = _local_appdata(), _program_data()
    patterns = [
        os.path.join(local, "Autodesk", "AutoCAD *", "*", "*", "Template", "acadiso.dwt"),
        os.path.join(local, "Autodesk", "AutoCAD *", "*", "Template", "acadiso.dwt"),
        os.path.join(pd, "Autodesk", "AutoCAD *", "*", "*", "Template", "acadiso.dwt"),
    ]
    hits: list[str] = []
    for p in patterns:
        hits.extend(glob.glob(p))
    hits = [h for h in hits if os.path.isfile(h)]
    if not hits:
        return None
    hits.sort(key=lambda p: os.path.getmtime(p), reverse=True)
    return hits[0]


def _extract_json(text: str):
    """从模型回复里抠出第一个完整 JSON 值。"""
    if not text:
        return None
    s = text.strip()
    s = re.sub(r"^```(?:json)?\s*|\s*```$", "", s, flags=re.I | re.S).strip()
    try:
        return json.loads(s)
    except Exception:
        pass
    for opener, closer in (("{", "}"), ("[", "]")):
        start = s.find(opener)
        if start < 0:
            continue
        depth = 0
        in_str = False
        esc = False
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
            elif ch == opener:
                depth += 1
            elif ch == closer:
                depth -= 1
                if depth == 0:
                    try:
                        return json.loads(s[start:i + 1])
                    except Exception:
                        break
    return None


class CadAI:
    """一个 CadAI 实例的句柄。port=None 时自动发现。"""

    def __init__(self, port: int | None = None, mode: str = "auto", verbose: bool = False):
        self.port = pick_port(port)
        self.mode = mode
        self.verbose = verbose
        self._tool_ok: bool | None = None

    # ---------------- 通道 ----------------
    def has_tool_channel(self) -> bool:
        if self._tool_ok is None:
            self._tool_ok = http_get(self.port, "/api/tools", timeout=8) is not None
            if self.verbose:
                log(f"[chan] port={self.port} tool 通道 "
                    f"{'可用' if self._tool_ok else '不可用（未装补丁/未重启 CAD）→ 走 agent 通道'}")
        return self._tool_ok

    def context(self) -> str:
        return (http_get(self.port, "/api/context", timeout=10) or {}).get("text", "")

    def call(self, tool: str, args: dict | None = None, timeout: float = 120.0) -> dict:
        """调一个工具，返回 {data, mode, ms, tools}。"""
        args = args or {}
        use_tool = self.mode == "tool" or (self.mode == "auto" and self.has_tool_channel())

        if use_tool:
            out = call_tool(self.port, tool, args, timeout, trace=self.verbose)
            return {"data": out, "mode": "tool", "ms": None, "tools": [tool]}

        prompt = (
            f"调用工具 {tool}，参数如下：\n{json.dumps(args, ensure_ascii=False)}\n"
            "然后把该工具返回的 JSON 原样输出，不做任何加工。" + JSON_RULE
        )
        res = ask(self.port, prompt, timeout=timeout, trace=self.verbose)
        data = _extract_json(res["text"])
        if data is None:
            data = {"error": "agent 通道未返回可解析 JSON", "raw": res["text"][:2000]}
        return {
            "data": data,
            "mode": "agent",
            "ms": res.get("elapsed_ms"),
            "tools": [t["name"] for t in res["tools"]],
            "trace": res["tools"],
        }

    # ---------------- 语义化封装 ----------------
    def info(self) -> dict:
        return self.call("get_drawing_info")
    def selection(self) -> dict:
        return self.call("get_selected_entities")

    def find(self, **kw) -> dict:
        return self.call("find_entities", {k: v for k, v in kw.items() if v is not None})

    def stats(self, **kw) -> dict:
        return self.call("get_entities_stats", {k: v for k, v in kw.items() if v is not None})

    def measure(self, handles: list[str]) -> dict:
        return self.call("measure", {"handles": handles})

    def query(self, handle: str) -> dict:
        return self.call("query_entity", {"handle": handle})

    # ---------------- 新建：复制模板 + 打开 ----------------
    def new_from_template(self, path: str, template: str | None = None) -> dict:
        """
        批量新建的安全路径。

        不走 CAD 的 DocumentManager.Add（它建出的图一关就让 CAD 抛未处理异常），
        改成在文件系统里复制一份模板（.dwt 与 .dwg 同格式），再 open_drawing 打开。
        全程只有 Open/Close，已压测 15 轮稳定。
        """
        import shutil

        tpl = template or find_template()
        if not tpl or not os.path.exists(tpl):
            return {"data": {"error": "找不到模板 dwt，可用 template= 指定路径"}, "mode": "client"}

        path = os.path.abspath(path)
        os.makedirs(os.path.dirname(path) or ".", exist_ok=True)
        if os.path.exists(path):
            return {"data": {"error": "目标已存在：" + path}, "mode": "client"}

        shutil.copy2(tpl, path)
        opened = self.call("open_drawing", {"path": path})
        opened["template_copied_from"] = tpl
        return opened


# ----------------------------------------------------------------------
# CLI
# ----------------------------------------------------------------------
def _dump(obj, compact: bool = False) -> None:
    print(json.dumps(obj, ensure_ascii=False, indent=None if compact else 2))


def main(argv=None) -> int:
    p = argparse.ArgumentParser(prog="cadai_orch", description="CadAI 编排层")
    p.add_argument("--port", type=int, default=None)
    p.add_argument("--mode", choices=["auto", "tool", "agent"], default="auto")
    p.add_argument("--verbose", action="store_true")
    sub = p.add_subparsers(dest="cmd", required=True)

    sub.add_parser("info", help="图纸概览")
    sub.add_parser("sel", help="当前选择集")
    sub.add_parser("ctx", help="一句话摘要")

    for name, helptext in (("find", "搜实体"), ("stats", "统计")):
        sp = sub.add_parser(name, help=helptext)
        sp.add_argument("--layer")
        sp.add_argument("--type")
        sp.add_argument("--color", type=int)
        sp.add_argument("--text-contains")
        sp.add_argument("--block-name")
        sp.add_argument("--xdata-app")
        sp.add_argument("--xdata-contains")
        if name == "find":
            sp.add_argument("--limit", type=int)

    sp = sub.add_parser("query", help="按 handle 查单体")
    sp.add_argument("handle")

    sp = sub.add_parser("new", help="新建图纸（复制模板 + 打开，批量安全路径）")
    sp.add_argument("path")
    sp.add_argument("--template", default=None)

    sp = sub.add_parser("measure", help="量长度/面积")
    sp.add_argument("handles", nargs="+")

    sp = sub.add_parser("call", help="任意工具")
    sp.add_argument("name")
    sp.add_argument("--args", default=None)
    sp.add_argument("--args-file", default=None)

    sp = sub.add_parser("ask", help="自由任务交给子代理")
    sp.add_argument("message", nargs="?", default=None)
    sp.add_argument("--prompt-file")
    sp.add_argument("--json", action="store_true", help="要求子代理输出 JSON 并解析")

    args = p.parse_args(argv)
    cad = CadAI(args.port, args.mode, args.verbose)

    if args.cmd == "ctx":
        print(cad.context())
        return 0
    if args.cmd == "info":
        _dump(cad.info()); return 0
    if args.cmd == "sel":
        _dump(cad.selection()); return 0
    if args.cmd in ("find", "stats"):
        kw = dict(layer=args.layer, type=args.type, color=args.color,
                  text_contains=args.text_contains, block_name=args.block_name,
                  xdata_app=args.xdata_app, xdata_contains=args.xdata_contains)
        if args.cmd == "find":
            kw["limit"] = args.limit
            _dump(cad.find(**kw))
        else:
            _dump(cad.stats(**kw))
        return 0
    if args.cmd == "query":
        _dump(cad.query(args.handle)); return 0
    if args.cmd == "new":
        _dump(cad.new_from_template(args.path, args.template)); return 0
    if args.cmd == "measure":
        _dump(cad.measure(args.handles)); return 0
    if args.cmd == "call":
        if args.args_file:
            with open(args.args_file, "r", encoding="utf-8-sig") as f:
                a = json.load(f)
        else:
            a = json.loads(args.args) if args.args else {}
        _dump(cad.call(args.name, a)); return 0
    if args.cmd == "ask":
        if args.prompt_file:
            with open(args.prompt_file, "r", encoding="utf-8-sig") as f:
                msg = f.read().strip()
        else:
            msg = args.message or ""
        if args.json:
            msg += JSON_RULE
        res = ask(cad.port, msg, trace=args.verbose)
        if args.json:
            _dump(_extract_json(res["text"]) or {"error": "无法解析", "raw": res["text"]})
        else:
            print(res["text"])
        return 0 if not res["errors"] else 3
    return 0


if __name__ == "__main__":
    sys.exit(main())
