"""This server ↔ jun's server (--jun-url ws://<jun's PC>:<port>).

What my glasses do (heard, the room walked into, a photo read, a seat touched) goes on to jun's server in
the form his app already sends it (ContextRecorder.cs: "context" batches of events after a "hello" for
room EVAC). What jun's server sends back is passed on to my glasses: its notices are said and shown, and
door results in it check items of our checklists (jun_feed) and show the room's card.

The glasses keep one link (to this server); this one link to jun's is kept here and comes back by itself.
"""
from __future__ import annotations

import asyncio
import json
import logging
from datetime import datetime
from typing import Any, Awaitable, Callable, Optional

from .jun_feed import JunFeed, Recorded
from .protocol import AudioStart, Near, Photo, Say, Touch, Utterance

log = logging.getLogger("holo")

Tell = Callable[[list], Awaitable[None]]         # actions -> my glasses
Records = Callable[[list[Recorded]], Awaitable[None]]


def events_for(msg: Any, actions: list, transcript: Optional[str], seen: Optional[str], place: Optional[str]) -> list[dict]:
    """My glasses' request and its answer as jun's event types (without seq / t / session)."""
    said = " ".join(a.text for a in actions if isinstance(a, Say) and a.text)
    if isinstance(msg, (Utterance, AudioStart)):
        text = transcript if transcript is not None else getattr(msg, "text", "")
        if not text:
            return []
        return [{"type": "speech_ko", "text": text, "answer": said or None, "room": place}]
    if isinstance(msg, Near) and (msg.room or msg.spot):
        return [{"type": "room_enter", "room": msg.room or place, "spot": msg.spot or None}]
    if isinstance(msg, Photo):
        return [{"type": "photo_result", "seat": msg.objectId, "mode": msg.mode or "tag", "seen": seen,
                 "answer": said or None, "room": place}]
    if isinstance(msg, Touch):
        return [{"type": "touch", "seat": msg.objectId, "room": place}]
    return []


class JunLink:
    def __init__(self, url: str, feed: JunFeed, tell: Tell, records: Records, retry: float = 5.0):
        self.url, self.feed, self.tell, self.records, self.retry = url, feed, tell, records, retry
        self.queue: asyncio.Queue[str] = asyncio.Queue(maxsize=500)
        self.seq = 0
        self.connected = False

    # ------------------------------------------------------------ to jun
    def send(self, session: str, msg: Any, actions: list, transcript: Optional[str] = None,
             seen: Optional[str] = None, place: Optional[str] = None) -> None:
        """Queue what my glasses just did for jun's server (dropped, oldest first, while it is down long)."""
        evs = events_for(msg, actions, transcript, seen, place)
        if not evs:
            return
        now = datetime.now().astimezone().isoformat(timespec="milliseconds")
        for e in evs:
            self.seq += 1
            e.update(seq=self.seq, t=now, session=session)
        batch = {"type": "context", "reqId": f"fwd-{self.seq}", "session": session,
                 "snapshot": {"t": now, "aligned": False, "room": place, "app": "HoloClassroom"},
                 "events": [{k: v for k, v in e.items() if v is not None} for e in evs]}
        if self.queue.full():
            self.queue.get_nowait()
        self.queue.put_nowait(json.dumps(batch, ensure_ascii=False))

    # ------------------------------------------------------------ from jun
    async def take(self, raw: str) -> None:
        """One message from jun's server."""
        try:
            m = json.loads(raw)
        except ValueError:
            return
        if not isinstance(m, dict) or str(m.get("reqId", "")).startswith("fwd"):
            return                                       # the answer to a batch we sent: stored there
        says = [a.get("text") for a in m.get("actions") or [] if isinstance(a, dict) and a.get("kind") == "say"
                and a.get("text")]
        if says:
            await self.tell([Say(text=f"jun: {t}") for t in says])
        if isinstance(m.get("events"), list):            # door results jun's server passes on
            recs = self.feed.apply(m["events"])
            if recs:
                await self.records(recs)

    async def run(self) -> None:
        from websockets.asyncio.client import connect
        log.info("jun link: %s", self.url)
        while True:
            try:
                async with connect(self.url, open_timeout=5, ping_interval=10, ping_timeout=10) as ws:
                    await ws.send(json.dumps({"type": "hello", "reqId": "fwd-hello", "device": "hololens2",
                                              "room": "EVAC"}))
                    self.connected = True
                    log.info("jun link: connected")

                    async def out():
                        while True:
                            await ws.send(await self.queue.get())

                    sender = asyncio.create_task(out())
                    try:
                        async for raw in ws:
                            if isinstance(raw, str):
                                await self.take(raw)
                    finally:
                        sender.cancel()
            except asyncio.CancelledError:
                raise
            except Exception as e:                       # noqa: BLE001 — jun's PC off, wrong address, ...
                if self.connected:
                    log.warning("jun link lost: %s", e)
            self.connected = False
            await asyncio.sleep(self.retry)
