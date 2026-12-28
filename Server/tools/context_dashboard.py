"""안경이 보낸 상황 기록을 보는 대시보드 (이 PC에서만 열려요).

    python -m tools.context_dashboard --db data/context.db      ->  http://127.0.0.1:8770

Reads the same SQLite file the server writes (server/context.py); it changes nothing in it and can run
with or without the server. Listens on 127.0.0.1 only: the records show where the wearer went.

data/floors.json holds the app's floor plans in map px (exported from FloorPlanData.cs). Without it
the page still works, only the map has no walls.
"""
from __future__ import annotations

import argparse
import json
import sqlite3
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import parse_qs, urlparse

from server.context import ContextStore, say

ROOT = Path(__file__).resolve().parent.parent
PAGE = Path(__file__).with_name("context_dashboard.html")


class Reader:
    def __init__(self, db: str, floors: str):
        self.db, self.floors_path = db, Path(floors)
        self.store = ContextStore(db)

    def floors(self) -> list:
        try:
            return json.loads(self.floors_path.read_text(encoding="utf-8"))
        except (OSError, ValueError):
            return []

    def session(self, session: str | None, after: int) -> dict:
        """State of one session plus the events stored since row `after`.

        Rows, not seq: after a dropped link older events can arrive later than newer ones.
        """
        session = session or self.store.latest_session()
        if session is None:
            return {"session": None, "now": time.time()}
        con = sqlite3.connect(f"{Path(self.db).resolve().as_uri()}?mode=ro", uri=True)
        try:
            rows = con.execute("SELECT rowid, body FROM events WHERE session=? AND rowid>? ORDER BY rowid",
                               (session, after)).fetchall()
            count, top = con.execute("SELECT COUNT(*), MAX(seq) FROM events WHERE session=?", (session,)).fetchone()
            snap = con.execute("SELECT received, body FROM snapshots WHERE session=?", (session,)).fetchone()
        finally:
            con.close()
        return {"session": session, "now": time.time(), "received": snap[0] if snap else None,
                "snapshot": json.loads(snap[1]) if snap else None,
                "count": count, "missing": (top or 0) - count,
                "events": [{"row": r, "say": say(e), **e} for r, e in ((r, json.loads(b)) for r, b in rows)],
                "describe": self.store.describe(session)}


def handler(reader: Reader, port: int):
    hosts = {f"127.0.0.1:{port}", f"localhost:{port}"}

    class H(BaseHTTPRequestHandler):
        def do_GET(self):
            # Another site must not reach this through a name that points at 127.0.0.1.
            if self.headers.get("Host") not in hosts:
                return self._send(403, "text/plain", b"forbidden")
            u = urlparse(self.path)
            q = {k: v[0] for k, v in parse_qs(u.query).items()}
            try:
                if u.path == "/":
                    return self._send(200, "text/html; charset=utf-8", PAGE.read_bytes())
                if u.path == "/api/floors":
                    return self._json(reader.floors())
                if u.path == "/api/sessions":
                    return self._json(reader.store.sessions())
                if u.path == "/api/session":
                    return self._json(reader.session(q.get("id"), int(q.get("after", 0))))
            except Exception as e:                      # noqa: BLE001 - the page shows it
                return self._json({"error": f"{type(e).__name__}: {e}"}, 500)
            self._send(404, "text/plain", b"not found")

        def _json(self, data, code=200):
            self._send(code, "application/json; charset=utf-8", json.dumps(data, ensure_ascii=False).encode())

        def _send(self, code, kind, body):
            self.send_response(code)
            self.send_header("Content-Type", kind)
            self.send_header("Content-Length", str(len(body)))
            self.send_header("Cache-Control", "no-store")
            self.end_headers()
            self.wfile.write(body)

        def log_message(self, *a):
            pass

    return H


def main() -> None:
    p = argparse.ArgumentParser(description="안경 상황 기록 대시보드")
    p.add_argument("--db", default=str(ROOT / "data" / "context.db"))
    p.add_argument("--floors", default=str(ROOT / "data" / "floors.json"))
    p.add_argument("--port", type=int, default=8770)
    a = p.parse_args()
    if not Path(a.db).exists():
        p.error(f"기록 파일이 없어요: {a.db}")
    server = ThreadingHTTPServer(("127.0.0.1", a.port), handler(Reader(a.db, a.floors), a.port))
    print(f"대시보드: http://127.0.0.1:{a.port}  (기록: {a.db})", flush=True)
    server.serve_forever()


if __name__ == "__main__":
    main()
