"""The glasses' memory on the server: what the wearer did and saw, as sent by the headset.

The evacuation/door-check app (EvacuationGuide, ContextRecorder.cs) sends a "context" message every
couple of seconds: the events since the last one plus a snapshot of the current state (where the
wearer is, how the checklist stands). They are kept here in their own SQLite file, apart from the
classroom registry, so an agent can later read "what is going on" and decide what to tell the wearer.

Events are stored as sent (one JSON object each) and keyed by (session, seq): a batch sent twice
after a reconnect is stored once.
"""
from __future__ import annotations

import json
import sqlite3
import threading
import time
from datetime import datetime
from typing import Any, Iterable, Optional

SCHEMA = """
CREATE TABLE IF NOT EXISTS events (
    session TEXT NOT NULL,
    seq     INTEGER NOT NULL,
    t       TEXT,
    type    TEXT NOT NULL,
    floor   TEXT,
    room    TEXT,
    body    TEXT NOT NULL,
    PRIMARY KEY (session, seq)
);
CREATE INDEX IF NOT EXISTS events_type ON events(session, type);
CREATE TABLE IF NOT EXISTS notices (
    id      INTEGER PRIMARY KEY AUTOINCREMENT,
    made    REAL NOT NULL,
    session TEXT,
    text    TEXT NOT NULL,
    sent    REAL
);
CREATE TABLE IF NOT EXISTS snapshots (
    session  TEXT PRIMARY KEY,
    t        TEXT,
    received REAL NOT NULL,
    body     TEXT NOT NULL
);
"""

# Events that say something about the work; position samples are left out of summaries.
_QUIET = {"pose", "session_start", "session_end", "voice_heard", "door_miss", "checklist",
          "tracking_lost", "tracking_back", "position_check"}


class ContextStore:
    def __init__(self, path: str = ":memory:"):
        self._db = sqlite3.connect(path, check_same_thread=False)
        self._db.row_factory = sqlite3.Row
        self._lock = threading.Lock()
        with self._lock:
            self._db.executescript(SCHEMA)
            self._db.commit()

    # ---------------------------------------------------------------- writing
    def add(self, session: str, snapshot: Optional[dict], events: Iterable[dict]) -> int:
        """Store one batch. Returns how many events were new."""
        rows = []
        for e in events:
            if not isinstance(e, dict) or "seq" not in e or "type" not in e:
                continue
            rows.append((e.get("session") or session, int(e["seq"]), e.get("t"), str(e["type"]),
                         e.get("floor"), e.get("room"), json.dumps(e, ensure_ascii=False)))
        with self._lock:
            before = self._db.total_changes
            self._db.executemany(
                "INSERT OR IGNORE INTO events(session, seq, t, type, floor, room, body) VALUES (?,?,?,?,?,?,?)",
                rows)
            new = self._db.total_changes - before
            if snapshot:
                self._db.execute(
                    "INSERT INTO snapshots(session, t, received, body) VALUES (?,?,?,?) "
                    "ON CONFLICT(session) DO UPDATE SET t=excluded.t, received=excluded.received, body=excluded.body",
                    (session, snapshot.get("t"), time.time(), json.dumps(snapshot, ensure_ascii=False)))
            self._db.commit()
        return new

    # ---------------------------------------------------------------- notices: PC results for the wearer
    # Written by tools on this PC (yolo/round.py, straight into the SQLite file); the server hands each one
    # to the glasses once they are connected, then marks it sent.
    def add_notice(self, text: str, session: Optional[str] = None) -> int:
        with self._lock:
            cur = self._db.execute("INSERT INTO notices(made, session, text) VALUES (?,?,?)",
                                   (time.time(), session, text))
            self._db.commit()
            return int(cur.lastrowid)

    def pending_notices(self) -> list[dict[str, Any]]:
        with self._lock:
            rows = self._db.execute("SELECT id, session, text FROM notices WHERE sent IS NULL ORDER BY id").fetchall()
        return [dict(r) for r in rows]

    def mark_sent(self, notice_id: int) -> None:
        with self._lock:
            self._db.execute("UPDATE notices SET sent=? WHERE id=?", (time.time(), notice_id))
            self._db.commit()

    # ---------------------------------------------------------------- reading
    def sessions(self) -> list[dict[str, Any]]:
        """Every session, newest first: id, event count, first/last event time."""
        with self._lock:
            rows = self._db.execute(
                "SELECT session, COUNT(*) n, MIN(t) first, MAX(t) last FROM events "
                "GROUP BY session ORDER BY last DESC").fetchall()
        return [dict(r) for r in rows]

    def latest_session(self) -> Optional[str]:
        """The session heard from most recently (by snapshot, else by event time)."""
        with self._lock:
            r = self._db.execute("SELECT session FROM snapshots ORDER BY received DESC LIMIT 1").fetchone()
            if r is None:
                r = self._db.execute("SELECT session FROM events ORDER BY t DESC LIMIT 1").fetchone()
        return r["session"] if r else None

    def snapshot(self, session: Optional[str] = None) -> Optional[dict]:
        session = session or self.latest_session()
        if session is None:
            return None
        with self._lock:
            r = self._db.execute("SELECT body FROM snapshots WHERE session=?", (session,)).fetchone()
        return json.loads(r["body"]) if r else None

    def recent(self, session: Optional[str] = None, n: int = 20,
               types: Optional[Iterable[str]] = None, skip: Iterable[str] = ()) -> list[dict]:
        """The last n events of a session, oldest first; only `types` if given, never `skip`."""
        session = session or self.latest_session()
        if session is None:
            return []
        sql, args = "SELECT body FROM events WHERE session=?", [session]
        types, skip = list(types or []), list(skip)
        if types:
            sql += f" AND type IN ({','.join('?' * len(types))})"
            args += types
        if skip:
            sql += f" AND type NOT IN ({','.join('?' * len(skip))})"
            args += skip
        # by time: camera events added later from the round's video (seq 1,000,000+) fall in where they happened
        sql += " ORDER BY t DESC, seq DESC LIMIT ?"
        args.append(n)
        with self._lock:
            rows = self._db.execute(sql, args).fetchall()
        return [json.loads(r["body"]) for r in reversed(rows)]

    # ---------------------------------------------------------------- for an agent / the HUD
    def describe(self, session: Optional[str] = None, recent: int = 6) -> list[str]:
        """The situation in a few Korean lines (what an LLM gets as "현재 상황")."""
        session = session or self.latest_session()
        snap = self.snapshot(session) or {}
        lines: list[str] = []
        if not snap and session is None:
            return ["아직 안경에서 받은 기록이 없어요."]

        if snap.get("aligned"):
            where = " ".join(x for x in (snap.get("floor"), snap.get("room")) if x)
            lines.append(f"위치: {where or '도면 위'} (도면 좌표 {_xy(snap.get('map'))}, 방향 {snap.get('heading', 0)}°)")
            if snap.get("slipM"):
                lines.append(f"주의: 위치가 약 {snap['slipM']:.0f}m 어긋났을 수 있어요. 문 스티커나 기준점으로 확인이 필요해요 (위 위치를 믿지 말 것)")
            elif snap.get("placed") is False:
                lines.append("주의: 위치 보정 전이라 위 위치는 시작 추정값이에요 (믿지 말 것)")
            elif snap.get("autoFixed"):
                lines.append("참고: 위치가 튀어 자동으로 맞춘 상태예요. 문 스티커나 기준점으로 확인하기 전이에요")
        else:
            lines.append("위치: 아직 도면에 위치를 맞추지 않았어요")
        if snap.get("nearDoor"):
            lines.append(f"지금 서 있는 문: {snap['nearDoor']}")

        c = snap.get("checklist")
        if c:
            ok, bad = c.get("passLabel") or "정상", c.get("failLabel") or "이상"
            state = "진행 중" if c.get("active") else "시작 전"
            lines.append(f"점검표: {c.get('title', '')} {state} · {c.get('total', 0)}개 중 {ok} {c.get('pass', 0)} · "
                         f"{bad} {c.get('fail', 0)} · 건너뜀 {c.get('skipped', 0)} · 남음 {c.get('pending', 0)}")
            items = c.get("items") or []
            pending = sorted((i for i in items if i.get("status") == "pending"),
                             key=lambda i: i.get("distM", 1e9))
            if pending:
                lines.append("남은 항목(가까운 순): " + ", ".join(
                    i["title"] + (f"({i['distM']:.1f}m)" if "distM" in i else "") for i in pending[:5])
                    + (f" 외 {len(pending) - 5}개" if len(pending) > 5 else ""))
            failed = [i["title"] for i in items if i.get("status") == "fail"]
            if failed:
                lines.append(f"{bad}(으)로 기록된 항목: " + ", ".join(failed))
            if c.get("next"):
                lines.append(f"안내 중인 다음 항목: {c['next']}")

        ev = self.recent(session, n=recent, skip=_QUIET)
        if ev:
            lines.append("최근 기록:")
            lines += [f"  {_clock(e.get('t'))} {say(e)}" for e in ev]
        return lines


def say(e: dict) -> str:
    """One event in plain Korean."""
    t, door = e.get("type"), e.get("door") or e.get("title") or ""
    if t == "door_seen":
        return f"{door} 스티커 인식" + (" (새 문)" if e.get("new") else "")
    if t == "door_near":
        return f"{door} 앞 도착" + (f" · 현재 {e['result']}" if e.get("result") else "")
    if t == "door_left":
        return f"{door}에서 떠남 ({float(e.get('seconds', 0)):.0f}초 머묾" + (f", {e['result']}" if e.get("result") else "") + ")"
    if t == "door_look":
        return f"{door} 바라봄"
    if t == "check_result":
        return f"{door} → {e.get('result', '')}" + (f" ({e['how']})" if e.get("how") not in (None, "", "음성/키") else "")
    if t == "checklist_start":
        return f"점검 시작: {e.get('checklist', '')} ({e.get('items', 0)}개)"
    if t == "checklist_done":
        return f"점검 완료: {e.get('summary', '')}"
    if t == "checklist_stop":
        return f"점검 중단: {e.get('summary', '')}"
    if t == "voice_command":
        return f"명령 \"{e.get('phrase', '')}\""          # spoken, or pressed on the hand menu
    if t == "voice_heard":
        return f"들은 말 \"{e.get('text', '')}\"" + ("" if e.get("used") else " (실행 안 함)")
    # added afterwards from the round's video on the PC (action_test/yolo/round.py)
    if t == "camera_door":
        return f"카메라: {door or '문'} 보임 ({float(e.get('seconds') or 0):.0f}초)"
    if t == "camera_hold":
        return f"카메라: {door or '문'} 손잡이 잡음 ({float(e.get('seconds') or 0):.1f}초)"
    if t == "camera_lock_try":
        return f"카메라: {door or '문'} 손잡이를 잡았을 때 {e.get('result', '')}"
    if t == "speech_ko":
        return f"들은 말 \"{e.get('text', '')}\""
    if t == "door_miss":
        return "스티커를 봤지만 문 위치를 못 정함"
    if t == "pose":
        return f"이동 {float(e.get('movedM') or 0):.1f} m"
    if t == "session_start":
        return "앱 시작"
    if t == "session_end":
        return "앱 종료"
    if t == "server_connected":
        return "서버 연결됨"
    if t == "server_lost":
        return "서버 연결 끊김"
    if t == "floor_changed":
        return f"층 이동 {e.get('from', '')} → {e.get('to', '')}"
    if t == "aligned":
        return "도면 위치 맞춤"
    if t == "placed":
        return "위치 보정 완료"
    if t == "place_lost":
        return "위치 보정 풀림"
    if t == "position_jump":
        blind = float(e.get("blindS") or 0)
        return f"위치가 약 {float(e.get('meters') or 0):.0f} m 튐" + (f" (카메라가 {blind:.0f}초 가려진 뒤)" if blind else "")
    if t == "position_fixed":
        how = {"sticker": f"{e.get('door') or '문'} 스티커로 위치 확인", "walls": "걸어온 길로 위치 자동 보정",
               "anchors": "공간 앵커로 위치 자동 보정", "wall shape": "주변 벽 모양으로 위치 자동 보정",
               "anchors+walls": "공간 앵커와 벽 모양으로 위치 자동 보정"}.get(e.get("by"), "위치 자동 보정")
        return how + (f" ({float(e['meters']):.1f} m 이동)" if float(e.get("meters") or 0) >= 0.4 else "")
    if t == "position_check":
        return (f"위치 점검: 앵커 {int(e.get('agree') or 0)}/{int(e.get('tracked') or 0)}개 일치 ({float(e.get('anchorOffM') or 0):.1f} m 차이)"
                f" · 벽 일치 {float(e.get('drawnFit') or 0) * 100:.0f}%")
    if t == "check_refused":
        return f"어느 문인지 몰라 '{e.get('result', '')}'을(를) 기록하지 않음"
    if t == "tracking_back":
        return "위치 추적 다시 잡음"
    if t == "position_returned":
        return "튀었던 위치가 돌아옴"
    if t == "position_confirmed":
        return "착용자가 위치가 맞다고 확인"
    if t == "tracking_lost":
        return "위치 추적 놓침"
    if t == "tracking_gap":
        return f"위치 추적 {float(e.get('seconds') or 0):.0f}초 끊겼다가 다시 잡음"
    if t == "align_lost":
        return "도면 위치 놓침"
    return t or "?"


def _xy(p: Any) -> str:
    return f"{p[0]:.0f}, {p[1]:.0f}" if isinstance(p, (list, tuple)) and len(p) >= 2 else "?"


def _clock(t: Optional[str]) -> str:
    """HH:MM:SS on this machine's clock (the headset may be set to another time zone)."""
    try:
        return datetime.fromisoformat(t).astimezone().strftime("%H:%M:%S") if t else ""
    except ValueError:
        return t[11:19]
