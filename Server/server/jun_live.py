"""Live pictures of my glasses → jun's judge (his live.py, POST http://<jun's PC>:8766/frame), ~10 a second.

The glasses send them on a link of their own (ws://<this server>/live, LiveCamera.cs): each binary message is
8 bytes of capture time (Unix ms, big-endian) + a JPEG. jun's reply is JSON:
    {"say": ["301호 문 열림"], "plate": {"number": "301", "x1": ...},
     "events": [{"type": "camera_lock_try", "door": "301호 문", "result": "열림"}]}
"events" (what we asked jun to add) says room and result apart; without it the sentences are read.
A door found locked / open in it checks that room's item of our checklist (jun_feed), and the glasses are
told and shown the card. Two pictures at most are on their way and only the newest waits: a slow judge
skips pictures, it never gets old ones.
"""
from __future__ import annotations

import asyncio
import json
import logging
import re
import time
from datetime import datetime
from typing import Any, Awaitable, Callable, Optional
from urllib.parse import urlsplit

from .jun_feed import JunFeed, Recorded, door_result, room_of
from .protocol import Say

log = logging.getLogger("holo")

LIVE_PORT = 8766
AT_ONCE = 2                 # pictures on their way: one takes ~0.12 s there and back, too slow for 10 a second
PLATE_KEEPS = 10.0          # s a room plate names the door of a sentence without a room
RESULT_STAYS = 3.0          # s a result stays before "확인 중" may replace it (the hand is often still there)
SAME_AGAIN = 30.0           # s in which the same result of the same room is not recorded twice

NOT_LOCKED = re.compile(r"(안|않|못)\s*잠|잠기지\s*않|잠겨\s*있지\s*않|미잠")
LOCKED = re.compile(r"잠김|잠겼|잠겨|잠긴|안\s*열|열리지\s*않")
OPEN = re.compile(r"열림|열렸|열려|열린")
HOLDING = re.compile(r"손잡이\s*잡")
UNSURE = re.compile(r"판단\s*못")


def live_url(jun_url: str) -> str:
    """ws://<jun's PC>:8765 -> http://<jun's PC>:8766/frame"""
    host = urlsplit(jun_url).hostname or ""
    return f"http://{f'[{host}]' if ':' in host else host}:{LIVE_PORT}/frame"


def state_in(text: str) -> Optional[str]:
    """"301호 문 열림" -> "열림"; a sentence with no result (손잡이 잡음, 문 앞) -> None."""
    if NOT_LOCKED.search(text):
        return "열림"
    if LOCKED.search(text):
        return "잠김"
    return "열림" if OPEN.search(text) else None


class JunLive:
    def __init__(self, url: str, feed: JunFeed, records: Callable[[list[Recorded]], Awaitable[None]],
                 tell: Optional[Callable[[list], Awaitable[None]]] = None,
                 clock: Callable[[], float] = time.monotonic):
        self.url, self.feed, self.records, self.tell, self.clock = url, feed, records, tell, clock
        self.note: Optional[str] = None                     # what the wearer is told when nothing was recorded
        self.frame: Optional[tuple[int, bytes]] = None      # the newest picture not sent yet
        self.fresh = asyncio.Event()
        self.result_at = float("-inf")
        self.sent = 0
        self.warned = False
        self.taking = asyncio.Lock()
        self.ok = False                                     # jun's judge answered the last picture
        self.plate: tuple[str, float] = ("", float("-inf"))
        self.last: dict[str, tuple[str, float]] = {}        # room -> result recorded, when

    def offer(self, raw: bytes) -> bool:
        """One message from the glasses; False when it is not a picture."""
        if len(raw) < 12 or raw[8:10] != b"\xff\xd8":
            return False
        self.frame = (int.from_bytes(raw[:8], "big"), raw[8:])
        self.fresh.set()
        return True

    def events(self, reply: Any) -> list[dict]:
        """jun's reply as the door events jun_feed records."""
        self.note = None
        if not isinstance(reply, dict):
            return []
        now = self.clock()
        if any(reply.values()):                              # as it came: his wording and fields
            log.info("jun live reply: %s", json.dumps(reply, ensure_ascii=False))
        plate = reply.get("plate")
        if isinstance(plate, dict) and plate.get("number"):
            m = re.search(r"\d{3}", str(plate["number"]))
            if m:
                self.plate = (f"{m.group()}호", now)
        says = reply.get("say") or []
        says = [t for t in ([says] if isinstance(says, str) else says) if isinstance(t, str) and t]
        for t in says:                                       # the judge watches the door 1-3 s: say so meanwhile
            door = f"{room_of(t)} 문" if room_of(t) else "문"
            if HOLDING.search(t) and now - self.result_at >= RESULT_STAYS:
                self.note = f"{door} 확인 중… 그대로 당겨 주세요"
            elif UNSURE.search(t):
                self.note = f"{door} 손잡이가 잘 안 보여요 · 바라보고 다시 당겨 주세요"
        given = reply.get("events")
        if isinstance(given, list):
            results = [(r.room, r.state, r.said) for r in (door_result(e) for e in given if isinstance(e, dict)) if r]
        else:
            results = [(room_of(t), state_in(t), t) for t in says]
        found = []
        for room, state, text in results:
            if state is None:
                continue
            self.result_at = now
            room = room or (self.plate[0] if now - self.plate[1] <= PLATE_KEEPS else None)
            if room is None:
                log.info("jun live: which room? not recorded: %s", text)
                self.note = f"문 {state} · 어느 방인지 몰라요, 번호판을 봐 주세요"
                continue
            before = self.last.get(room)
            if before and before[0] == state and now - before[1] < SAME_AGAIN:
                self.note = f"{room} 문 {state} · 이미 기록했어요"
                continue
            self.last[room] = (state, now)
            found.append({"type": "camera_lock_try", "door": f"{room} 문", "result": state})
        return found

    async def take(self, reply: Any) -> None:
        recs = self.feed.apply(self.events(reply))
        if recs:
            await self.records(recs)
        elif self.note and self.tell is not None:
            await self.tell([Say(text=self.note)])

    async def run(self) -> None:
        import httpx
        logging.getLogger("httpx").setLevel(logging.WARNING)      # else a line per picture
        log.info("jun live: pictures go to %s", self.url)
        async with httpx.AsyncClient(timeout=3.0, trust_env=False) as http:
            await asyncio.gather(*(self._send(http) for _ in range(AT_ONCE)))

    async def _send(self, http: Any) -> None:
        import httpx
        while True:
            await self.fresh.wait()
            self.fresh.clear()
            if self.frame is None:                           # the other sender took it
                continue
            (ms, jpg), self.frame = self.frame, None
            try:
                when = datetime.fromtimestamp(ms / 1000).astimezone().isoformat(timespec="milliseconds")
                r = await http.post(self.url, content=jpg, headers={"Content-Type": "image/jpeg", "X-Time": when})
                r.raise_for_status()
                reply = r.json()
            except (httpx.HTTPError, OSError, OverflowError, ValueError) as e:
                if self.ok or not self.warned:
                    log.warning("jun live: no answer: %s %s", type(e).__name__, e)
                self.ok, self.warned = False, True
                await asyncio.sleep(0.5)
                continue
            if not self.ok:
                log.info("jun live: judge answers")
            self.ok = True
            self.sent += 1
            try:
                async with self.taking:
                    await self.take(reply)
            except Exception:                                # noqa: BLE001 — never stop sending
                log.exception("jun live: %s", reply)


__all__ = ["JunLive", "live_url", "state_in"]
