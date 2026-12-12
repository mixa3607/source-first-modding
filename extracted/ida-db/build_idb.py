#!/usr/bin/env python3
"""Drive the running IDA Pro 9.5 MCP server to build an analyzed .i64 database."""

from __future__ import annotations

import argparse
import json
import os
import re
import sys
import time
import urllib.error
import urllib.request
from pathlib import Path

DEFAULT_MCP_URL = "http://127.0.0.1:8737/mcp"
METHOD_BATCH_SIZE = 25000


class McpClient:
    def __init__(self, url: str) -> None:
        self.url = url
        self.session_id: str | None = None
        self._next_id = 1

    def _post(self, payload: dict, timeout: float = 60.0) -> dict | None:
        headers = {
            "Content-Type": "application/json",
            "Accept": "application/json, text/event-stream",
        }
        if self.session_id:
            headers["Mcp-Session-Id"] = self.session_id

        req = urllib.request.Request(
            self.url,
            data=json.dumps(payload).encode("utf-8"),
            headers=headers,
            method="POST",
        )
        try:
            with urllib.request.urlopen(req, timeout=timeout) as resp:
                sid = resp.headers.get("Mcp-Session-Id")
                if sid:
                    self.session_id = sid
                raw = resp.read().decode("utf-8")
                ctype = resp.headers.get("Content-Type", "")
        except urllib.error.HTTPError as e:
            body = e.read().decode("utf-8", errors="replace")
            raise RuntimeError(f"MCP HTTP {e.code}: {body}") from e

        if not raw.strip():
            return None

        if "text/event-stream" in ctype:
            last_msg = None
            for line in raw.splitlines():
                if line.startswith("data:"):
                    chunk = line[5:].strip()
                    if chunk:
                        last_msg = json.loads(chunk)
            if last_msg is None:
                raise RuntimeError(f"Empty SSE response from MCP: {raw[:400]}")
            return last_msg

        return json.loads(raw)

    def initialize(self) -> None:
        resp = self._post(
            {
                "jsonrpc": "2.0",
                "id": self._next_id,
                "method": "initialize",
                "params": {
                    "protocolVersion": "2025-03-26",
                    "capabilities": {},
                    "clientInfo": {"name": "sfm-ida-db-builder", "version": "1.0"},
                },
            }
        )
        self._next_id += 1
        if not resp or "error" in resp:
            raise RuntimeError(f"MCP initialize failed: {resp}")
        self._post({"jsonrpc": "2.0", "method": "notifications/initialized", "params": {}})

    def call_tool(self, name: str, arguments: dict, timeout: float = 1800.0) -> dict:
        req_id = self._next_id
        self._next_id += 1
        resp = self._post(
            {
                "jsonrpc": "2.0",
                "id": req_id,
                "method": "tools/call",
                "params": {"name": name, "arguments": arguments},
            },
            timeout=timeout,
        )
        if not resp:
            raise RuntimeError(f"Empty response from tool {name}")
        if "error" in resp:
            raise RuntimeError(f"MCP error in {name}: {resp['error']}")
        result = resp["result"]
        if result.get("isError"):
            raise RuntimeError(f"Tool {name} returned error: {result}")
        if "structuredContent" in result and result["structuredContent"] is not None:
            return result["structuredContent"]
        for item in result.get("content", []):
            if item.get("type") == "text":
                text = item.get("text", "")
                try:
                    return json.loads(text)
                except json.JSONDecodeError:
                    return {"text": text}
        return result


def run_py(client: McpClient, instance_id: str, code: str, timeout: int = 600, http_timeout: float | None = None) -> object:
    sock_timeout = http_timeout if http_timeout is not None else max(1800.0, float(timeout + 300))
    res = client.call_tool(
        "execute_python",
        {"instance_id": instance_id, "code": code, "timeout": timeout},
        timeout=sock_timeout,
    )
    stderr = res.get("stderr") or ""
    stdout = res.get("stdout") or ""
    if stdout.strip():
        print(stdout.rstrip(), flush=True)
    if stderr.strip():
        print(stderr.rstrip(), file=sys.stderr, flush=True)
    if "Traceback (most recent call last):" in stderr or re.search(r"^[A-Za-z_][A-Za-z0-9_]*Error:", stderr, re.M):
        raise RuntimeError(f"IDAPython error:\n{stderr}")
    return res.get("result")


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("binary", type=Path, help="Copied GameAssembly.dll inside work dir")
    parser.add_argument("script_json", type=Path, help="Path to Il2CppDumper script.json")
    parser.add_argument("il2cpp_h", type=Path, help="Path to Il2CppDumper il2cpp.h")
    parser.add_argument("dump_cs", type=Path, nargs="?", default=None, help="Path to Il2CppDumper dump.cs")
    parser.add_argument("--mcp-url", default=os.environ.get("IDA_MCP_URL", DEFAULT_MCP_URL))
    args = parser.parse_args()

    binary = args.binary.resolve()
    script_json = args.script_json.resolve()
    il2cpp_h = args.il2cpp_h.resolve()
    dump_cs = (args.dump_cs or (script_json.parent / "dump.cs")).resolve()
    helper_dir = Path(__file__).resolve().parent

    for p in (binary, script_json, il2cpp_h, dump_cs, helper_dir / "apply_il2cpp.py"):
        if not p.is_file():
            raise FileNotFoundError(f"Missing required file: {p}")

    client = McpClient(args.mcp_url)
    client.initialize()

    t_total = time.monotonic()
    print(f"Opening {binary} in IDA Pro 9.5 MCP ({args.mcp_url})...", flush=True)
    opened = client.call_tool(
        "open_database",
        {"path": str(binary), "set_current": False},
        timeout=1800.0,
    )
    instance_id = opened["instance_id"]
    print(f"Opened instance {instance_id} (backend={opened.get('backend')})", flush=True)

    try:
        setup_code = f"""
import importlib, sys
if {str(helper_dir)!r} not in sys.path:
    sys.path.insert(0, {str(helper_dir)!r})
import apply_il2cpp
importlib.reload(apply_il2cpp)
apply_il2cpp.phase_begin()
"""
        begin_res = run_py(client, instance_id, setup_code, timeout=120)
        print(f"Phase begin: {begin_res}", flush=True)

        hdr_res = run_py(
            client,
            instance_id,
            f"apply_il2cpp.phase_parse_headers({str(il2cpp_h)!r})",
            timeout=900,
        )
        print(f"Phase parse_headers: {hdr_res}", flush=True)

        enum_res = run_py(
            client,
            instance_id,
            f"apply_il2cpp.phase_enums({str(dump_cs)!r})",
            timeout=600,
        )
        print(f"Phase enums: {enum_res}", flush=True)

        addr_res = run_py(
            client,
            instance_id,
            f"apply_il2cpp.phase_addresses({str(script_json)!r})",
            timeout=600,
        )
        print(f"Phase addresses: {addr_res}", flush=True)

        with script_json.open("rb") as f:
            total_methods = len(json.loads(f.read().decode("utf-8")).get("ScriptMethod", []))

        for start in range(0, total_methods, METHOD_BATCH_SIZE):
            end = min(start + METHOD_BATCH_SIZE, total_methods)
            m_res = run_py(
                client,
                instance_id,
                f"apply_il2cpp.phase_methods({str(script_json)!r}, {start}, {end})",
                timeout=600,
            )
            print(f"Phase methods [{start}:{end}]: {m_res}", flush=True)

        meta_res = run_py(
            client,
            instance_id,
            f"apply_il2cpp.phase_strings_and_metadata({str(script_json)!r})",
            timeout=600,
        )
        print(f"Phase strings_and_metadata: {meta_res}", flush=True)

        pdata_res = run_py(
            client,
            instance_id,
            "apply_il2cpp.phase_pdata_functions()",
            timeout=600,
        )
        print(f"Phase pdata_functions: {pdata_res}", flush=True)

        fin_res = run_py(client, instance_id, "apply_il2cpp.phase_finish()", timeout=1200)
        print(f"Phase finish (auto_wait): {fin_res}", flush=True)

        saved = client.call_tool("save_database", {"instance_id": instance_id}, timeout=600.0)
        print(f"Saved database: {saved}", flush=True)
    finally:
        try:
            run_py(
                client,
                instance_id,
                "import sys\nif 'apply_il2cpp' in sys.modules:\n    sys.modules['apply_il2cpp']._STATE.clear()\n",
                timeout=30,
            )
        except Exception:
            pass
        try:
            closed = client.call_tool("close_database", {"instance_id": instance_id}, timeout=300.0)
            print(f"Closed database: {closed}", flush=True)
        except Exception as exc:
            print(f"Warning: close_database failed: {exc}", file=sys.stderr, flush=True)

    print(f"Total IDA build time: {time.monotonic() - t_total:.1f}s", flush=True)


if __name__ == "__main__":
    main()
