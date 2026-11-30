#!/usr/bin/env python3
"""Minimal standard-library client for the Modelib loopback TCP server (protocol modelib/1).

Requests are one JSON object per line. Replies are int32 little-endian length + payload; the payload's first byte is
its kind: 0 JSON, 1 decision frame (int32 header length, JSON header with decision and candidate descriptors, then the
observation adapter's bytes), 2 error (UTF-8 message). Every connection says hello before any op except status/close.
"""
from __future__ import annotations

import argparse
import json
import os
import socket
import struct
import sys
import time


class ModelibError(RuntimeError):
    """Protocol-level error returned by Modelib (int32 -1 prefix inside frame)."""


def legacy_env_replacement(name: str) -> str | None:
    """New name for a pre-rename (LiveBridge, 2026-11-28..29) variable, or None (mirrors LegacyEnvGuard.cs)."""
    if name == "ADPORT_LIVE_CATALOG_DIR":
        return "MODELIB_AD_CATALOG_DIR"
    if name == "ADPORT_PUBLIC_ENGINE":
        return "(none: unset it, the encoder is vendored)"
    if name.startswith("ADPORT_LIVE_") and len(name) > len("ADPORT_LIVE_"):
        return "MODELIB_" + name[len("ADPORT_LIVE_"):]
    return None


def reject_legacy_env(environ: dict[str, str] | None = None) -> None:
    """Exit with an error naming every pre-rename variable that is set; a silently ignored one could drop competition mode."""
    env = os.environ if environ is None else environ
    found = sorted(f"{k} -> {r}" for k in env if (r := legacy_env_replacement(k)) is not None)
    if found:
        raise SystemExit(
            "pre-rename environment variables are set (LiveBridge is now Modelib); use the new names: " + "; ".join(found)
        )


def _recv_exact(sock: socket.socket, n: int) -> bytes:
    chunks: list[bytes] = []
    got = 0
    while got < n:
        data = sock.recv(n - got)
        if not data:
            raise ConnectionError(f"Socket closed early ({got}/{n} bytes received)")
        chunks.append(data)
        got += len(data)
    return b"".join(chunks)


PROTOCOL = "modelib/1"
KIND_JSON, KIND_FRAME, KIND_ERROR = 0, 1, 2


def hello_request(adapter: dict[str, object], capabilities: list[str] | None = None) -> dict[str, object]:
    return {"op": "hello", "protocol": PROTOCOL, "adapter": adapter, "capabilities": list(capabilities or [])}


def read_reply(sock: socket.socket) -> tuple[int, bytes]:
    """(kind, body without the kind byte); raises ModelibError on an error reply."""
    (n,) = struct.unpack("<i", _recv_exact(sock, 4))
    if n < 1:
        raise ModelibError(f"Invalid reply length: {n}")
    payload = _recv_exact(sock, n)
    kind, body = payload[0], payload[1:]
    if kind == KIND_ERROR:
        raise ModelibError(body.decode("utf-8", errors="replace"))
    if kind not in (KIND_JSON, KIND_FRAME):
        raise ModelibError(f"Unknown reply kind {kind}")
    return kind, body


def decode_frame(body: bytes) -> tuple[dict[str, object], bytes]:
    """Split a decision frame (kind byte already stripped) into its JSON header and the adapter bytes."""
    if len(body) < 4:
        raise ModelibError("Truncated decision frame")
    (hlen,) = struct.unpack_from("<i", body, 0)
    if hlen < 0 or 4 + hlen > len(body):
        raise ModelibError(f"Decision frame header length out of range: {hlen}")
    return json.loads(body[4 : 4 + hlen].decode("utf-8")), body[4 + hlen :]


def send_request(sock: socket.socket, req: dict[str, object]) -> tuple[int, bytes]:
    sock.sendall((json.dumps(req, ensure_ascii=False) + "\n").encode("utf-8"))
    return read_reply(sock)


def request_once(host: str, port: int, req: dict[str, object], timeout: float) -> bytes:
    """One request on a fresh connection; ops other than status/hello are preceded by a hello with adapter "none"."""
    with socket.create_connection((host, port), timeout=timeout) as sock:
        sock.settimeout(timeout)
        op = str(req.get("op"))
        if op not in ("status", "hello"):
            caps = [op] if op in ("unlock_all", "abort_run") else []
            send_request(sock, hello_request({"id": "none"}, caps))
        _, body = send_request(sock, req)
        try:
            sock.sendall(b'{"op":"close"}\n')
        except OSError:
            pass
    return body


def main() -> int:
    reject_legacy_env()
    sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
    from modelib_client import find_port  # MODELIB_PORT, else the port the running game published, else 8765
    default_port = find_port()
    parser = argparse.ArgumentParser(description="Send status / unlock_all request to Modelib.")
    parser.add_argument("--host", default="127.0.0.1", help="Loopback host (default: 127.0.0.1)")
    parser.add_argument("--port", type=int, default=default_port, help="TCP port (default: MODELIB_PORT, else the running game's bridge.json, else 8765)")
    parser.add_argument("--op", default="status", help="Operation name (default: status)")
    parser.add_argument("--seq", type=int, default=1, help="Sequence number for mutating ops (default: 1)")
    parser.add_argument("--timeout", type=float, default=30.0, help="Per-request socket timeout in seconds")
    parser.add_argument(
        "--wait-menu",
        type=float,
        default=0.0,
        help="Wait up to N seconds for port + startup_complete + non-empty top_screen_type before returning",
    )
    parser.add_argument("--pretty", action="store_true", help="Pretty-print JSON output")
    args = parser.parse_args()

    req: dict[str, object] = {"op": args.op}
    if args.op in ("unlock_all", "reset", "step"):
        req["seq"] = args.seq

    if args.wait_menu > 0:
        deadline = time.monotonic() + args.wait_menu
        last_err: Exception | None = None
        while time.monotonic() < deadline:
            try:
                raw_status = request_once(args.host, args.port, {"op": "status"}, min(args.timeout, 5.0))
                status_obj = json.loads(raw_status.decode("utf-8"))
                if status_obj.get("startup_complete") and status_obj.get("top_screen_type"):
                    if args.op == "status":
                        out = json.dumps(status_obj, ensure_ascii=False, indent=2) if args.pretty else raw_status.decode("utf-8")
                        print(out)
                        return 0
                    break
            except (OSError, ConnectionError, ModelibError, json.JSONDecodeError) as exc:
                last_err = exc
            time.sleep(0.5)
        else:
            print(f"Timed out waiting for Modelib main menu readiness (last_err={last_err})", file=sys.stderr)
            return 2

    try:
        raw = request_once(args.host, args.port, req, args.timeout)
    except ModelibError as exc:
        print(f"ModelibError: {exc}", file=sys.stderr)
        return 1

    text = raw.decode("utf-8")
    if args.pretty:
        text = json.dumps(json.loads(text), ensure_ascii=False, indent=2)
    print(text)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
