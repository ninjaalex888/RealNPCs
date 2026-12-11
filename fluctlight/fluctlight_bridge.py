#!/usr/bin/env python3
"""RealNPCs <-> FluctlightDB memory bridge (optional, local only).

A tiny HTTP server on 127.0.0.1 that keeps an archive of what RealNPCs' people
remember in a FluctlightDB brain (https://github.com/voxmastery/FluctlightDB,
MIT / Apache-2.0, runs in-process, no cloud, no model download).

RealNPCs keeps twelve memories per person and drops the weakest. With this
bridge on ([Mind] FluctlightMemory = true) the dropped ones are still here, and
when someone's thought is worded by the AI model, the memory that best matches
the moment (who is in sight, where they are, what they feel) is looked up and
added to what they remember.

Nothing leaves the PC: the server binds to loopback only and refuses requests
that carry a browser Origin header.

    python fluctlight_bridge.py                # listens on 127.0.0.1:8793
    python fluctlight_bridge.py --port 8793 --data "D:\\RealNPCs\\fluctlight-brain"

API (JSON in, JSON out):
    GET  /health
    POST /remember  {"items": [{"person", "text", "kind", "at", "strength", "h"}]}
    POST /recall    {"person", "cue", "limit"}  -> {"memories": [{"text","kind","at","h","score"}]}
    POST /sleep     {}                          -> consolidation (FluctlightDB sleep())
"""
from __future__ import annotations

import argparse
import json
import os
import sys
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from typing import Any, Dict, List, Optional

MAX_BODY = 1 << 20          # 1 MiB per request
MAX_ITEMS = 200             # per /remember call
MAX_TEXT = 600              # characters kept per memory
CONTEXT_PREFIX = "realnpcs"


def default_data_dir() -> str:
    home = os.path.expanduser("~")
    docs = os.path.join(home, "Documents", "Rockstar Games", "Red Dead Redemption 2", "RealNPCs")
    base = docs if os.path.isdir(os.path.dirname(docs)) else os.path.join(home, ".realnpcs")
    return os.path.join(base, "fluctlight-brain")


def make_context(kind: str, at: int, h: int) -> str:
    """The metadata a memory carries beside its text: realnpcs|kind|game-minute|hash."""
    kind = (kind or "memory").replace("|", "/")[:40]
    return "%s|%s|%d|%d" % (CONTEXT_PREFIX, kind, int(at), int(h))


def parse_context(ctx: Optional[str]) -> Optional[Dict[str, Any]]:
    parts = (ctx or "").split("|")
    if len(parts) != 4 or parts[0] != CONTEXT_PREFIX:
        return None
    try:
        return {"kind": parts[1], "at": int(parts[2]), "h": int(parts[3])}
    except ValueError:
        return None


class Archive:
    """One FluctlightDB brain; every RealNPCs person is an agent_id inside it."""

    def __init__(self, brain: Any) -> None:
        self._brain = brain
        self._lock = threading.Lock()   # the embedded brain is single-writer
        self.remembered = 0
        self.deduplicated = 0
        self._seen: set = set()          # (person, h) already stored this run

    @classmethod
    def open(cls, path: str) -> "Archive":
        try:
            from fluctlightdb.brain import FluctlightBrain
        except Exception as exc:  # pragma: no cover - install hint
            raise SystemExit(
                "FluctlightDB isn't installed: run  pip install fluctlightdb fluctlightdb-native  (%s)" % exc
            )
        os.makedirs(path, exist_ok=True)
        # retain_days=None: a game's memories are kept for good (the SDK default expires them after 30 days)
        return cls(FluctlightBrain.connect_embedded(path, retain_days=None))

    def remember(self, items: List[Dict[str, Any]]) -> Dict[str, int]:
        stored = dup = bad = 0
        with self._lock:
            for it in items[:MAX_ITEMS]:
                person = str(it.get("person") or "").strip()
                text = str(it.get("text") or "").strip()[:MAX_TEXT]
                if not person or not text:
                    bad += 1
                    continue
                strength = it.get("strength", 50)
                try:
                    salience = max(0.05, min(1.0, float(strength) / 100.0))
                except (TypeError, ValueError):
                    salience = 0.5
                h = it.get("h", 0)
                if h and self._already(person, text, h):
                    dup += 1
                    continue
                self._brain.experience(
                    text,
                    context=make_context(it.get("kind"), it.get("at", 0), h),
                    salience=salience,
                    agent_id=person,
                )
                if h:
                    self._seen.add((person, h))
                    if len(self._seen) > 200000:
                        self._seen.clear()
                stored += 1
            self.remembered += stored
            self.deduplicated += dup
        return {"stored": stored, "duplicates": dup, "rejected": bad}

    def _already(self, person: str, text: str, h: int) -> bool:
        """RealNPCs sends everything it holds each session; a memory stored before must not be stored again.
        The brain keeps repeated identical text as separate engrams, so the memory's own hash is checked:
        in this run's set first, else by looking the text up and reading the hashes of what comes back."""
        if (person, h) in self._seen:
            return True
        res = self._brain.activate(text, agent_id=person, limit=8)
        for r in res.get("recalls", []):
            ep = r.get("episode") or {}
            meta = parse_context(ep.get("context"))
            if meta and meta["h"] == h and ep.get("content") == text and ep.get("agent_id") in (None, person):
                self._seen.add((person, h))
                return True
        return False

    def recall(self, person: str, cue: str, limit: int) -> List[Dict[str, Any]]:
        person = (person or "").strip()
        cue = (cue or "").strip()
        if not person or not cue:
            return []
        limit = max(1, min(8, int(limit or 3)))
        with self._lock:
            res = self._brain.activate(cue, agent_id=person, limit=limit)
        out: List[Dict[str, Any]] = []
        for r in res.get("recalls", []):
            ep = r.get("episode") or {}
            # activate() filters by agent_id on the engine side; check again, one person must never read another's mind
            if ep.get("agent_id") not in (None, person):
                continue
            meta = parse_context(ep.get("context")) or {}
            out.append(
                {
                    "text": ep.get("content", ""),
                    "kind": meta.get("kind", ""),
                    "at": meta.get("at", 0),
                    "h": meta.get("h", 0),
                    "score": round(float(r.get("activation", 0.0)), 4),
                }
            )
        return out

    def sleep(self) -> Dict[str, Any]:
        with self._lock:
            rep = self._brain.sleep()
        return rep if isinstance(rep, dict) else {"ok": True}

    def checkpoint(self) -> None:
        with self._lock:
            try:
                self._brain.checkpoint()
            except Exception:
                pass


def make_handler(archive: Archive, quiet: bool = False):
    class Handler(BaseHTTPRequestHandler):
        server_version = "RealNPCsFluctlightBridge/1"

        def log_message(self, fmt: str, *args: Any) -> None:
            if not quiet:
                sys.stderr.write("[bridge] " + (fmt % args) + "\n")

        def _send(self, code: int, obj: Dict[str, Any]) -> None:
            body = json.dumps(obj).encode("utf-8")
            self.send_response(code)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)

        def _refuse_browser(self) -> bool:
            # a web page can POST to localhost; the game never sends Origin, a browser always does
            if self.headers.get("Origin") is not None:
                self._send(403, {"error": "browser requests are refused"})
                return True
            return False

        def do_GET(self) -> None:
            if self._refuse_browser():
                return
            if self.path == "/health":
                self._send(200, {"ok": True, "remembered": archive.remembered, "duplicates": archive.deduplicated})
            else:
                self._send(404, {"error": "not found"})

        def do_POST(self) -> None:
            if self._refuse_browser():
                return
            try:
                n = int(self.headers.get("Content-Length") or 0)
            except ValueError:
                n = -1
            if n < 0 or n > MAX_BODY:
                self._send(413, {"error": "body too large"})
                return
            try:
                data = json.loads(self.rfile.read(n).decode("utf-8") or "{}")
                if not isinstance(data, dict):
                    raise ValueError("object expected")
            except (ValueError, UnicodeDecodeError):
                self._send(400, {"error": "bad json"})
                return
            try:
                if self.path == "/remember":
                    items = data.get("items")
                    if not isinstance(items, list):
                        self._send(400, {"error": "items must be a list"})
                        return
                    self._send(200, archive.remember([i for i in items if isinstance(i, dict)]))
                elif self.path == "/recall":
                    mem = archive.recall(str(data.get("person") or ""), str(data.get("cue") or ""), data.get("limit", 3))
                    self._send(200, {"memories": mem})
                elif self.path == "/sleep":
                    self._send(200, archive.sleep())
                else:
                    self._send(404, {"error": "not found"})
            except Exception as exc:  # the game must never be told a traceback
                self._send(500, {"error": type(exc).__name__})
                sys.stderr.write("[bridge] %s %s failed: %r\n" % (self.command, self.path, exc))

    return Handler


def serve(archive: Archive, host: str, port: int, quiet: bool = False) -> ThreadingHTTPServer:
    if host not in ("127.0.0.1", "localhost", "::1"):
        raise SystemExit("refusing to listen on %r: this bridge is local only" % host)
    return ThreadingHTTPServer((host, port), make_handler(archive, quiet))


def main(argv: Optional[List[str]] = None) -> int:
    ap = argparse.ArgumentParser(description="RealNPCs <-> FluctlightDB memory bridge (local only)")
    ap.add_argument("--host", default="127.0.0.1")
    ap.add_argument("--port", type=int, default=8793)
    ap.add_argument("--data", default=default_data_dir(), help="the brain's folder (kept between sessions)")
    args = ap.parse_args(argv)
    archive = Archive.open(args.data)
    httpd = serve(archive, args.host, args.port)
    print("RealNPCs <-> FluctlightDB bridge listening on http://%s:%d  (brain: %s)" % (args.host, httpd.server_address[1], args.data), flush=True)
    print("Leave this window open while you play. Ctrl+C to stop.", flush=True)
    try:
        httpd.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        httpd.server_close()
        archive.checkpoint()
    return 0


if __name__ == "__main__":
    sys.exit(main())
