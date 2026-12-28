"""jun's door round (EvacuationGuide) checks items of our room checklists.

jun's app and its PC tools stay jun's; what they record reaches us as context events (the app's
ContextRecorder sends them to this server, or --jun-db reads the context DB jun's own server keeps).
A door result there ("301호 문 → 잠김", or the round video's "손잡이를 잡았을 때 열림") is the same thing
our checklist asks of that room ("출입문을 잠갔는지"), so it is recorded in today's run of that room's
checklist, graded by our own table, as if the wearer had said it.
"""
from __future__ import annotations

import logging
import re
import sqlite3
from dataclasses import dataclass
from pathlib import Path
from typing import Any, Iterable, Optional

from . import checklist as ck

log = logging.getLogger("holo")

# jun's 3F plan names some rooms by use; our twin by number (307호 = the plan's 휴게실 · 강사대기실)
ROOM_ALIASES = {"휴게실": "307호", "강사대기실": "307호"}
ROOM_RE = re.compile(r"(\d{3})\s*호")


def room_of(door: str) -> Optional[str]:
    """Our room name for one of jun's doors: "301호 문" -> "301호", "휴게실 · 강사대기실 문" -> "307호"."""
    m = ROOM_RE.search(door or "")
    if m:
        return f"{m.group(1)}호"
    return next((room for word, room in ROOM_ALIASES.items() if word in (door or "")), None)


@dataclass
class DoorResult:
    room: str
    state: str          # our checklist state: "잠김" / "열림"
    said: str           # what goes in the record, where it came from


def door_result(e: dict) -> Optional[DoorResult]:
    """A locked / open door in one of jun's events, else None (skips, other events, unknown rooms)."""
    t = e.get("type")
    if t == "check_result":                              # the wearer chose 잠김 / 열림 at the door
        door, how = e.get("title") or "", "jun 문 점검"
    elif t == "camera_lock_try":                         # the round's video: tried the handle
        door, how = e.get("door") or "", "jun 영상 분석"
    else:
        return None
    result = str(e.get("result") or "")
    state = "열림" if "열" in result else "잠김" if "잠" in result else None
    room = room_of(door)
    if state is None or room is None:
        return None
    return DoorResult(room, state, f"{how}: {door} {result}")


@dataclass
class Recorded:
    """One of our items checked from jun's result: what to say, and the room's checklist card now."""
    note: str           # "301호 출입문: 잠김 (정상)"
    room: str
    card: Any           # protocol.Card


class JunFeed:
    """Applies jun's door results to the agent's checklist runs (LangGraphAgent: room_checklist, ck_store)."""

    def __init__(self, agent: Any):
        self.agent = agent

    @property
    def ready(self) -> bool:
        return hasattr(self.agent, "room_checklist") and getattr(self.agent, "ck_store", None) is not None

    def apply(self, events: Iterable[dict]) -> list[Recorded]:
        """Record every door result; one Recorded per item checked."""
        if not self.ready:
            return []
        notes = []
        for e in events:
            r = door_result(e) if isinstance(e, dict) else None
            if r is not None:
                rec = self._record(r)
                if rec:
                    notes.append(rec)
        return notes

    def _record(self, r: DoorResult) -> Optional[Recorded]:
        path = self.agent.room_checklist(r.room)
        if path is None:
            return None
        try:
            cl = ck.Checklist.load(path)
        except (OSError, ValueError, KeyError) as e:
            log.warning("jun feed: %s: %s", path.name, e)
            return None
        item = next((i for i in cl.items if i.state(r.state) is not None), None)   # the item with 잠김 / 열림
        if item is None:
            return None
        store = self.agent.ck_store
        run = store.unfinished(cl.id, since=ck.day_start(), room=r.room) or store.start(cl.id, room=r.room)
        v = ck.judge(item, ck.Reading(item=item.id, states=[r.state], source="jun"),
                     store.history(item.id, before_run=run))
        v.source = "jun"
        store.record(run, v, r.said)
        note = f"{r.room} {item.name}: {r.state} ({v.grade})"
        log.info("jun feed: %s ← %s", note, r.said)
        return Recorded(note, r.room, ck.card(cl, store.results(run), room=r.room))


class JunDb:
    """New events in the context DB jun's own server keeps (read-only), for --jun-db."""

    def __init__(self, path: str):
        self.path = Path(path)
        self.last = None            # rowid read up to; None: start from now, not from old rounds

    def poll(self) -> list[dict]:
        import json
        if not self.path.exists():
            return []
        con = sqlite3.connect(f"{self.path.resolve().as_uri()}?mode=ro", uri=True)
        try:
            if self.last is None:
                self.last = con.execute("SELECT COALESCE(MAX(rowid), 0) FROM events").fetchone()[0]
                return []
            rows = con.execute("SELECT rowid, body FROM events WHERE rowid>? ORDER BY rowid",
                               (self.last,)).fetchall()
        except sqlite3.Error as e:
            log.warning("jun db %s: %s", self.path, e)
            return []
        finally:
            con.close()
        if rows:
            self.last = rows[-1][0]
        return [json.loads(b) for _, b in rows]


async def follow(db: JunDb, feed: JunFeed, every: float = 2.0, then=None) -> None:
    """Keep reading jun's DB and checking our items (a background task of the server); then(recorded)
    tells the glasses."""
    import asyncio
    log.info("jun feed: reading %s every %.0fs", db.path, every)
    while True:
        try:
            events = await asyncio.to_thread(db.poll)
            recs = feed.apply(events) if events else []
            if recs and then is not None:
                await then(recs)
        except Exception as e:                    # noqa: BLE001 — never stop following
            log.warning("jun feed: %s", e)
        await asyncio.sleep(every)


__all__ = ["DoorResult", "JunDb", "JunFeed", "Recorded", "door_result", "follow", "room_of"]
