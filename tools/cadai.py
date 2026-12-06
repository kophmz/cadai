#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
cadai.py —— CadAI（AutoCAD 插件）桥接客户端。

定位：DSH 主代理（我）侧的命令行入口，把 CadAI 当成子代理/工具服务来调。
所有请求体一律 UTF-8 编码，中文不要经过 Windows 控制台代码页。

子命令
    ports                    列出正在跑 CadAI 的 AutoCAD 实例（PID / 端口 / 图纸）
    ctx                      读当前图纸一句话摘要（GET /api/context，最轻）
    tools                    列出子代理可用的工具清单（GET /api/tools，需打过 bridge 补丁）
    tool NAME [--args JSON]  直接调一个工具，不走子 LLM（POST /api/tool，需补丁）
    ask                       交给子代理跑一整轮：它自己选工具、自己读图，回最终结论
    raw PATH [--data JSON]   直接打任意接口，调试用

中文入参：用 --prompt-file / --args-file / --stdin，不要写在命令行里
（Windows 控制台会把 UTF-8 转成 GBK，落进插件就是乱码）。

示例
    python cadai.py ports
    python cadai.py ask --prompt-file task.txt --trace
    echo 当前选中了多少个对象 | python cadai.py ask --stdin
    python cadai.py tool get_drawing_info
    python cadai.py tool find_entities --args-file q.json
"""

from __future__ import annotations

import argparse
import json
import os
import subprocess
import sys
import time
import urllib.error
import urllib.request

DEFAULT_TIMEOUT = 300.0
PROBE_TIMEOUT = 2.0


# ----------------------------------------------------------------------
# 控制台
# ----------------------------------------------------------------------
def _init_stdio() -> None:
    for stream in (sys.stdout, sys.stderr):
        try:
            stream.reconfigure(encoding="utf-8", errors="replace")
        except Exception:
            pass


def log(msg: str) -> None:
    sys.stderr.write(msg + "\n")
    sys.stderr.flush()


# ----------------------------------------------------------------------
# 实例发现：acad.exe 持有的 127.0.0.1 监听端口 + /api/context 自证
# ----------------------------------------------------------------------
def _listening_ports() -> dict[int, int]:
    """port -> pid，只取 127.0.0.1 上的 LISTENING。"""
    out: dict[int, int] = {}
    try:
        raw = subprocess.run(
            ["netstat", "-ano", "-p", "TCP"],
            capture_output=True, text=True, errors="replace", timeout=20,
        ).stdout
    except Exception:
        return out
    for line in raw.splitlines():
        parts = line.split()
        if len(parts) < 5 or parts[0].upper() != "TCP":
            continue
        if parts[3].upper() != "LISTENING":
            continue
        local, pid = parts[1], parts[4]
        if not local.startswith("127.0.0.1:"):
            continue
        try:
            out[int(local.rsplit(":", 1)[1])] = int(pid)
        except ValueError:
            continue
    return out


def _proc_name(pid: int) -> str:
    try:
        raw = subprocess.run(
            ["tasklist", "/FI", f"PID eq {pid}", "/FO", "CSV", "/NH"],
            capture_output=True, text=True, errors="replace", timeout=20,
        ).stdout.strip().splitlines()
        if raw and raw[0].startswith('"'):
            return raw[0].split('","')[0].strip('"')
    except Exception:
        pass
    return ""


# ----------------------------------------------------------------------
# 运行时描述文件：端口 + 工具通道令牌（<数据根>\runtime.json）
#
# 数据根现在是包内的 users\ 目录，但外部工具不知道用户的包放在哪个盘，
# 所以插件还在 %LOCALAPPDATA%\CadAI\runtime.json 留一份纯发现用的镜像。
# 不再有 %APPDATA%\CadAI\runtime.json —— 那个目录已从数据链路上摘掉。
# ----------------------------------------------------------------------
def _runtime_candidates() -> list[str]:
    """runtime.json 的候选位置，跟插件写入的顺序一致。

    顺序：CADAI_DATA_DIR（环境变量指定）→ %LOCALAPPDATA% → %TEMP%。
    """
    paths = []

    data_dir = os.environ.get("CADAI_DATA_DIR")
    if data_dir:
        paths.append(os.path.join(data_dir.strip().strip('"'), "runtime.json"))

    roots = []
    for env in ("LOCALAPPDATA",):
        v = os.environ.get(env)
        if v:
            roots.append(v)
    home = os.environ.get("USERPROFILE") or os.path.expanduser("~")
    if home:
        roots.append(os.path.join(home, "AppData", "Local"))

    paths += [os.path.join(r, "CadAI", "runtime.json") for r in roots]

    # 插件的最后一个落点是进程的 TEMP。注意：如果本脚本跑在沙箱里，
    # os.environ["TEMP"] 可能被改写成沙箱专用目录，看不到 CAD 进程写的文件，
    # 所以把"用户真实的 Local\Temp"也加上。
    temps = []
    for env in ("TEMP", "TMP"):
        v = os.environ.get(env)
        if v:
            temps.append(v)
    if home:
        temps.append(os.path.join(home, "AppData", "Local", "Temp"))
    for t in temps:
        paths.append(os.path.join(t, "cadai_runtime.json"))

    seen = set()
    out = []
    for p in paths:
        k = os.path.normcase(os.path.abspath(p))
        if k in seen:
            continue
        seen.add(k)
        out.append(p)
    return out


def runtime_info() -> dict:
    """插件启动时写的端口/令牌。按候选顺序找，读不到就返回 {}。"""
    for path in _runtime_candidates():
        try:
            with open(path, "r", encoding="utf-8-sig") as f:
                info = json.load(f)
            if isinstance(info, dict) and info.get("port"):
                info["_path"] = path
                return info
        except Exception:
            continue
    return {}


def resolve_token(port: int | None = None) -> str:
    """令牌来源：CADAI_TOKEN 环境变量 > runtime.json（端口匹配优先）。"""
    env = os.environ.get("CADAI_TOKEN")
    if env and env.strip():
        return env.strip()

    info = runtime_info()
    token = info.get("token")
    if not token:
        return ""
    try:
        same = port is None or int(info.get("port")) == int(port)
    except Exception:
        same = True
    return str(token) if same else ""


def http_get(port: int, path: str, timeout: float = PROBE_TIMEOUT) -> dict | None:
    headers = {}
    # 服务端对所有 /api/* 都校验令牌（health 除外），探测类请求也得带，
    # 否则 401 会被当成「没有实例」——status 就是这么误判过。
    if path.startswith("/api/") and path != "/api/health":
        token = resolve_token(port)
        if token:
            headers["X-CadAI-Token"] = token
    try:
        req = urllib.request.Request(f"http://127.0.0.1:{port}{path}", headers=headers)
        with urllib.request.urlopen(req, timeout=timeout) as r:
            body = r.read().decode("utf-8", "replace")
        return json.loads(body)
    except Exception:
        return None


def discover(verbose: bool = False) -> list[dict]:
    """返回 [{port, pid, context}]，只保留能应答 /api/context 的端口。"""
    found: list[dict] = []
    seen_pid: set[int] = set()
    for port, pid in sorted(_listening_ports().items()):
        name = _proc_name(pid).lower()
        if name not in ("acad.exe",):
            continue
        ctx = http_get(port, "/api/context")
        if ctx is None or "text" not in ctx:
            if verbose:
                log(f"[skip] {port} pid={pid} 不是 CadAI（无 /api/context）")
            continue
        found.append({"port": port, "pid": pid, "context": ctx["text"],
                      "version": ctx.get("version", "")})
        seen_pid.add(pid)
    return found


def pick_port(explicit: int | None) -> int:
    if explicit:
        return explicit

    # 先信 runtime.json：省掉 netstat + tasklist 的一次全量扫描
    info = runtime_info()
    try:
        p = int(info.get("port") or 0)
    except Exception:
        p = 0
    if p:
        ctx = http_get(p, "/api/context")
        if ctx and "text" in ctx:
            return p

    inst = discover()
    if not inst:
        log("没有找到正在运行的 CadAI 实例。先打开 AutoCAD，命令行输入 AICHAT 或 AISTATUS。")
        raise SystemExit(2)
    if len(inst) > 1:
        log(f"发现 {len(inst)} 个 CadAI 实例，默认用端口最大的那个（新开的窗口）：")
        for i in inst:
            log(f"  pid={i['pid']:>6}  port={i['port']:<6}  {i['context']}")
        log("要多开就显式加 --port。")
    return inst[-1]["port"]


# ----------------------------------------------------------------------
# 子代理通道：POST /api/chat，解析 SSE
# ----------------------------------------------------------------------
def _read_json_arg(args_file: str | None, args_json: str | None) -> dict:
    if args_file:
        with open(args_file, "r", encoding="utf-8-sig") as f:
            return json.load(f)
    if not args_json:
        return {}
    if args_json.startswith("@"):
        with open(args_json[1:], "r", encoding="utf-8-sig") as f:
            return json.load(f)
    return json.loads(args_json)


def read_prompt(args) -> str:
    if args.prompt_file:
        with open(args.prompt_file, "r", encoding="utf-8-sig") as f:
            return f.read().strip()
    if args.stdin:
        return sys.stdin.read().strip()
    if args.message:
        return args.message.strip()
    log("缺少任务描述：用 --prompt-file / --stdin / 位置参数（中文建议前两者）。")
    raise SystemExit(2)


def ask(
    port: int,
    message: str,
    timeout: float = DEFAULT_TIMEOUT,
    trace: bool = False,
    images: list[str] | None = None,
) -> dict:
    payload = {"message": message}
    if images:
        payload["images"] = images
    data = json.dumps(payload, ensure_ascii=False).encode("utf-8")
    req = urllib.request.Request(
        f"http://127.0.0.1:{port}/api/chat",
        data=data,
        headers={"Content-Type": "application/json; charset=utf-8"},
        method="POST",
    )

    result = {"text": "", "tools": [], "errors": [], "status": [], "port": port}
    t0 = time.time()
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        for raw in resp:
            line = raw.decode("utf-8", "replace").strip()
            if not line.startswith("data:"):
                continue
            try:
                ev = json.loads(line[5:].strip())
            except json.JSONDecodeError:
                continue
            kind = ev.get("type")
            if kind == "delta":
                result["text"] = ev.get("text") or result["text"]
            elif kind == "done":
                result["text"] = ev.get("text") or result["text"]
            elif kind == "tool":
                result["tools"].append(
                    {"name": ev.get("name"), "args": ev.get("args"), "ok": None, "ms": None}
                )
                if trace:
                    log(f"[tool ] {ev.get('name')} {json.dumps(ev.get('args'), ensure_ascii=False)}")
            elif kind == "tool_result":
                if result["tools"]:
                    result["tools"][-1]["ok"] = ev.get("ok")
                    result["tools"][-1]["ms"] = ev.get("ms")
                    result["tools"][-1]["preview"] = ev.get("preview")
                if trace:
                    log(
                        f"[  ok ] {ev.get('name')} {ev.get('ms')}ms "
                        f"{'OK' if ev.get('ok') else 'FAIL'} "
                        f"{(ev.get('preview') or '')[:400]}"
                    )
            elif kind == "status":
                result["status"].append(ev.get("text"))
                if trace:
                    log(f"[state] {ev.get('text')}")
            elif kind == "error":
                result["errors"].append(ev.get("message"))
                if trace:
                    log(f"[ err ] {ev.get('message')}")
            elif kind == "image" and trace:
                log(f"[image] {ev.get('count')} 张图进入上下文")
            elif kind == "start" and trace:
                log(f"[start] port={port}")
    result["elapsed_ms"] = int((time.time() - t0) * 1000)
    if trace:
        log(f"[ done] {result['elapsed_ms']}ms, {len(result['tools'])} 次工具调用")
    return result


# ----------------------------------------------------------------------
# 工具通道：POST /api/tool（bridge 补丁后可用）
# ----------------------------------------------------------------------
def call_tool(port: int, name: str, args: dict, timeout: float, trace: bool = False) -> dict:
    data = json.dumps({"name": name, "args": args or {}}, ensure_ascii=False).encode("utf-8")
    headers = {"Content-Type": "application/json; charset=utf-8"}
    token = resolve_token(port)
    if token:
        headers["X-CadAI-Token"] = token
    req = urllib.request.Request(
        f"http://127.0.0.1:{port}/api/tool",
        data=data,
        headers=headers,
        method="POST",
    )
    t0 = time.time()
    try:
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            body = resp.read().decode("utf-8", "replace")
    except urllib.error.HTTPError as ex:
        body = ex.read().decode("utf-8", "replace")
        if ex.code == 404:
            log("这个实例还没装 bridge 补丁（/api/tool 不存在）。要么用 ask 走子代理，要么装补丁后重启 CAD。")
        elif ex.code == 401:
            log("工具通道需要令牌：读 %APPDATA%\\CadAI\\runtime.json 里的 token，"
                "或设 CADAI_TOKEN 环境变量后重试。")
    except Exception as ex:  # noqa: BLE001
        return {"error": f"请求失败：{ex}"}
    ms = int((time.time() - t0) * 1000)
    try:
        out = json.loads(body)
    except json.JSONDecodeError:
        out = {"raw": body}
    if trace:
        log(f"[tool ] {name} {ms}ms")
    return out


# ----------------------------------------------------------------------
# main
# ----------------------------------------------------------------------
def cmd_status(args) -> int:
    """一条命令看清能不能干活：描述文件、端口、令牌、构建、工具通道。"""
    info = runtime_info()
    port = None
    try:
        port = int(info.get("port")) if info else None
    except Exception:
        port = None

    ctx = http_get(port, "/api/context", timeout=3) if port else None
    source = "runtime.json"

    if ctx is None:
        # runtime.json 可能是上次崩溃/被关掉留下的：端口已经没人监听。
        # 这时退回扫进程，别把"过期文件"误报成"旧构建"。
        try:
            port = pick_port(args.port)
            source = "process-scan"
            ctx = http_get(port, "/api/context", timeout=5) or {}
        except SystemExit:
            out = {
                "ok": False,
                "reason": "没有在运行的 CadAI 实例",
                "stale_runtime": bool(info),
                "stale_runtime_file": (info or {}).get("_path"),
                "next": ("runtime.json 是上次留下的（端口已关）：重新打开 AutoCAD 即可。"
                         if info else "打开 AutoCAD，然后在命令行输入 AICHAT。"),
            }
            print(json.dumps(out, ensure_ascii=False, indent=2))
            return 3

    tools = http_get(port, "/api/tools", timeout=8)

    out = {
        "ok": bool(tools),
        "port": port,
        "port_source": source,
        "runtime_file": info.get("_path") if info else None,
        "token_present": bool(resolve_token(port)),
        "version": ctx.get("version", ""),
        "pid": ctx.get("pid"),
        "context": ctx.get("text", ""),
        "tool_channel": bool(tools),
        "tool_count": len(tools) if isinstance(tools, list) else 0,
    }
    if not tools:
        if not ctx.get("version"):
            out["next"] = ("这个实例是旧构建（/api/context 没有 version 字段）："
                           "装新包后重启 CAD；重启后本命令应显示 version 和 tool_count=27")
        else:
            out["next"] = ("令牌不匹配：runtime.json 与实例对不上。"
                           "CAD 重启会重写该文件，再跑一次 status。")

    print(json.dumps(out, ensure_ascii=False, indent=2))
    return 0 if out["ok"] else 3


def cmd_ports(args) -> int:
    inst = discover(verbose=True)
    if not inst:
        log("没有在运行的 CadAI 实例（acad.exe 的 127.0.0.1 端口都探不到 /api/context）。")
        return 2
    for i in inst:
        i["tool_token"] = bool(resolve_token(i["port"]))
    print(json.dumps(inst, ensure_ascii=False, indent=2))
    return 0


def cmd_ctx(args) -> int:
    port = pick_port(args.port)
    ctx = http_get(port, "/api/context", timeout=10)
    print(json.dumps(ctx, ensure_ascii=False, indent=2))
    return 0 if ctx else 3


def cmd_tools(args) -> int:
    port = pick_port(args.port)
    data = http_get(port, "/api/tools", timeout=10)
    if not data:
        log("拿不到工具清单：实例可能没装 bridge 补丁。")
        return 3
    if args.names:
        names = [f["function"]["name"] for f in data]
        print("\n".join(names))
    else:
        print(json.dumps(data, ensure_ascii=False, indent=2))
    return 0


def cmd_tool(args) -> int:
    port = pick_port(args.port)
    out = call_tool(port, args.name, _read_json_arg(args.args_file, args.args),
                    args.timeout, trace=args.trace)
    print(json.dumps(out, ensure_ascii=False, indent=2))
    return 0 if "error" not in out else 3


def cmd_ask(args) -> int:
    port = pick_port(args.port)
    msg = read_prompt(args)
    images = []
    for p in args.image or []:
        with open(p, "rb") as f:
            import base64
            images.append("data:image/png;base64," + base64.b64encode(f.read()).decode())
    res = ask(port, msg, timeout=args.timeout, trace=args.trace, images=images)
    if args.json:
        print(json.dumps(res, ensure_ascii=False, indent=2))
    else:
        print(res["text"] or "(子代理没有返回文本)")
    if res["errors"]:
        for e in res["errors"]:
            log(f"[err] {e}")
        return 3
    return 0


def cmd_raw(args) -> int:
    port = pick_port(args.port)
    path = args.path if args.path.startswith("/") else "/" + args.path
    url = f"http://127.0.0.1:{port}{path}"

    headers = {"Content-Type": "application/json; charset=utf-8"}
    if path.startswith("/api/tool"):
        token = resolve_token(port)
        if token:
            headers["X-CadAI-Token"] = token

    if args.data is not None:
        body = _read_json_arg(args.data_file, args.data)
        data = json.dumps(body, ensure_ascii=False).encode("utf-8")
        req = urllib.request.Request(url, data=data, headers=headers, method="POST")
    else:
        req = urllib.request.Request(url, headers=headers)

    try:
        with urllib.request.urlopen(req, timeout=args.timeout) as r:
            print(r.read().decode("utf-8", "replace"))
    except urllib.error.HTTPError as ex:
        log(f"HTTP {ex.code}")
        print(ex.read().decode("utf-8", "replace"))
        return 3
    return 0


def build_parser() -> argparse.ArgumentParser:
    p = argparse.ArgumentParser(prog="cadai", description="CadAI 子代理桥接客户端")
    p.add_argument("--port", type=int, default=None, help="指定实例端口，多开 CAD 时用")
    sub = p.add_subparsers(dest="cmd", required=True)

    sp = sub.add_parser("ports", help="列出 CadAI 实例")
    sp.set_defaults(func=cmd_ports)

    sp = sub.add_parser("status", help="连接诊断：端口/令牌/构建/工具通道")
    sp.set_defaults(func=cmd_status)

    sp = sub.add_parser("ctx", help="当前图纸摘要")
    sp.set_defaults(func=cmd_ctx)

    sp = sub.add_parser("tools", help="工具清单")
    sp.add_argument("--names", action="store_true", help="只列名字")
    sp.set_defaults(func=cmd_tools)

    sp = sub.add_parser("tool", help="直接调工具（需补丁）")
    sp.add_argument("name")
    sp.add_argument("--args", default=None, help="JSON 字符串，或 @file.json")
    sp.add_argument("--args-file", default=None, help="JSON 文件路径")
    sp.add_argument("--timeout", type=float, default=120.0)
    sp.add_argument("--trace", action="store_true")
    sp.set_defaults(func=cmd_tool)

    sp = sub.add_parser("ask", help="整轮交给子代理")
    sp.add_argument("message", nargs="?", default=None, help="任务文本（中文别走这里）")
    sp.add_argument("--prompt-file", default=None, help="任务文本文件（UTF-8，推荐）")
    sp.add_argument("--stdin", action="store_true", help="从标准输入读任务")
    sp.add_argument("--image", action="append", default=None, help="附带图片路径，可多次")
    sp.add_argument("--json", action="store_true", help="输出结构化结果（含工具轨迹）")
    sp.add_argument("--trace", action="store_true", help="stderr 打工具轨迹")
    sp.add_argument("--timeout", type=float, default=DEFAULT_TIMEOUT)
    sp.set_defaults(func=cmd_ask)

    sp = sub.add_parser("raw", help="打任意接口")
    sp.add_argument("path")
    sp.add_argument("--data", default=None, help="JSON 字符串")
    sp.add_argument("--data-file", default=None)
    sp.add_argument("--timeout", type=float, default=120.0)
    sp.set_defaults(func=cmd_raw)

    return p


def main(argv=None) -> int:
    _init_stdio()
    args = build_parser().parse_args(argv)
    return args.func(args)


if __name__ == "__main__":
    raise SystemExit(main())
