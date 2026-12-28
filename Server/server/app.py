"""WebSocket server: one connection per headset.

Incoming messages are validated, then each request runs as its own task with a
timeout, so a slow agent answer never blocks a touch. Replies go through a
per-connection outbound queue (mirrors the client's ConcurrentQueue).
Transport heartbeat = WebSocket ping frames (ping_interval); the client
reconnects when they stop.
"""
from __future__ import annotations

import argparse
import asyncio
import base64
import binascii
import json
import logging
import os
import re
import sys
import time
from dataclasses import dataclass
from functools import cached_property
from pathlib import Path
from typing import Optional

from pydantic import BaseModel, ValidationError
from websockets.asyncio.server import Server as WsServer
from websockets.asyncio.server import ServerConnection, serve
from websockets.exceptions import ConnectionClosed

from . import english, fastpath
from .nav import FloorNav, floor_for as nav_floor_for
from .agent import Agent, make_agent
from .camera import Camera, make_camera
from .db import DB
from .ledger import load_ledger
from .context import ContextStore
from .jun_feed import JunDb, JunFeed, Recorded, follow as follow_jun
from .jun_link import JunLink
from .jun_live import JunLive, live_url
from .memo import MEMO_IDLE_S, Memos
from .protocol import (Action, ActionsMsg, AudioEnd, AudioStart, AudioStop, ClientMsg, ConfirmReply,
                       Card, Command, Context, ErrorMsg, Hello, Layout, Near, OfflineLog, Photo, Ping, Pong, Pose, Say, Source, Touch,
                       Utterance,
                       actions_adapter, client_adapter)
from .service import Classroom, Session, known_pos
from .stt import TARGET_RATE, Endpointer, Transcriber, make_transcriber, write_wav
from .vision import ObjectDetector, TagReader

log = logging.getLogger("holoclassroom")

ROOT = Path(__file__).resolve().parent.parent
POSE_FILE = ROOT / "data" / "pose.json"         # the glasses' last pose, for the dashboard and Unity


POSE_HEARTBEAT_S = 2.0                    # rewritten this often even standing still (readers drop it after 5 s)
_last_pose: tuple = ((), 0.0)


def write_pose(p) -> None:
    """Replace data/pose.json with this pose (written whole, then renamed: a reader never sees half).
    The glasses send it every 0.5 s: standing still, only a heartbeat is written."""
    global _last_pose
    key = (p.floor, round(p.x), round(p.y), round(p.heading / 5), p.room)      # 1 px = 5 cm, 5 degrees
    now = time.time()
    if key == _last_pose[0] and now - _last_pose[1] < POSE_HEARTBEAT_S:
        return
    try:
        POSE_FILE.parent.mkdir(exist_ok=True)
        tmp = POSE_FILE.with_suffix(".tmp")
        tmp.write_text(json.dumps({"floor": p.floor, "x": round(p.x, 1), "y": round(p.y, 1),
                                   "heading": round(p.heading), "room": p.room, "t": now},
                                  ensure_ascii=False), encoding="utf-8")
        os.replace(tmp, POSE_FILE)
        _last_pose = (key, now)
    except OSError as e:                         # a reader holding the file on Windows: skip this one
        log.debug("pose not written: %s", e)


MAX_AUDIO_BYTES = 16000 * 2 * 20          # 20 s of 16 kHz PCM16 per utterance


@dataclass
class Config:
    host: str = "0.0.0.0"
    port: int = 8765
    db_path: str = str(ROOT / "data" / "classroom.db")
    objects_json: str = str(ROOT / "fixtures" / "demo.objects.json")   # 37 made-up seats (tests, demo)
    request_timeout: float = 30.0
    agent: str = "mock"
    agent_delay: float = 0.3
    llm: Optional[str] = None             # langgraph agent model: ollama:<model> | fake | None (HC_LLM)
    llm_url: Optional[str] = None         # Ollama address, e.g. http://192.168.0.20:11434 (HC_LLM_URL)
    reset_db: bool = False
    ledger: Optional[str] = None          # 재산 대장 CSV (server/ledger.py); None = demo numbers
    heartbeat: float = 10.0
    stt: str = "small"                    # faster-whisper size, or "none"
    wake: bool = True                     # hands-free: speech counts only after "홀로" ("홀로야" 등, or right after a touch / question)
    camera: str = ""                      # devportal:<url> | folder:<dir> | "" (photos must carry the image)
    tags: bool = True                     # read asset-tag QR stickers from photos (OpenCV)
    save_audio: Optional[str] = None      # keep every utterance heard as wav + what STT made of it (tools.stt_eval)
    vision: str = "yolo11n"               # "이거 확인해줘": YOLO model for screens (loaded on first use), or "none"
    context_db: str = str(ROOT / "data" / "context.db")   # EvacuationGuide glasses' record (server/context.py), or ":memory:"
    jun_db: Optional[str] = None          # jun's own server's context DB: its door results check our checklists
    jun_live: Optional[str] = None        # jun's picture judge; None: port 8766 of jun_url's PC
    jun_url: Optional[str] = None         # jun's server (ws://...): my glasses' doings go there, its answers come back


# Hands-free: the headset streams every utterance it hears, so the server only acts on speech
# that starts with the wake word, or that comes within AWAKE_S of the last thing it acted on
# (a touch, a wake word, an answer, a question it asked). Whisper writes the name a few ways.
WAKE_RE = fastpath.WAKE_RE
AWAKE_S = 10.0
AWAKE_CHECKLIST_S = 30.0       # a checklist open: walking to the next item and looking takes longer
# heard while awake but said to oneself ("오 대박", "신기해"): not worth asking the LLM about
FILLER_RE = re.compile(r"(?:오+|와+|우와|오와|헐|대박|신기(?:해|하다|하네)?|음+|어+|아+|에이|진짜|와우|"
                       r"좋다|멋지다|뭐지|뭐야|ㅋ+|하하+|오케이|감사합니다|고마워|그렇구나|그치"
                       r"|o+h+|wow+|h+m+|u+[hm]+|okay|ok|al+right|cool|nice|great|right|isee|thankyou|thanks|goodjob)+", re.IGNORECASE)
ECHO_S = 20.0                  # what the glasses said this recently may come back through their own mic
# EvacuationGuide (room "EVAC"): its door-lock round by voice, heard without the wake word as that app always did
# ("지금부터 문잠금 점검 시작할거야", "점검 끝").
EVAC_ROOM = "EVAC"
ROUND_START_RE = re.compile(r"점검.{0,12}시작|시작.{0,6}점검")
ROUND_STOP_RE = re.compile(r"점검.{0,12}(?:끝|종료|마쳤|마칠|마침|그만|멈춰)")


# its door answers in Korean while the round is on (that app itself hears only "pass" / "fail" in English).
# "안 잠겼어" holds "잠겼", so fail is looked for before pass.
DOOR_ANSWERS = [
    ("undo", re.compile(r"되돌려|방금\s*(?:거|것)?\s*(?:취소|지워)|잘못\s*(?:눌|했|말|들)")),
    ("fail", re.compile(r"열려\s*있|열렸|열림|안\s*잠겼|안\s*잠겨|안\s*잠김|잠기지\s*않|잠겨\s*있지\s*않")),
    ("pass", re.compile(r"잠겼|잠겨\s*있|잠김|잠가\s*(?:놨|뒀|있)|잠금\s*(?:됐|되어|돼|확인)|이상\s*없")),
    ("skip", re.compile(r"건너\s*뛰|넘어가|나중에|다음\s*(?:거|문)\s*(?:로|으로)?\s*(?:가|넘어)")),
]


def door_answer(text: str) -> Optional[str]:
    """"pass" / "fail" / "skip" / "undo" for an answer about the door in front, else None."""
    for arg, rx in DOOR_ANSWERS:
        if rx.search(text):
            return arg
    return None


def door_round(text: str) -> Optional[str]:
    """"start" / "stop" when the sentence starts or ends the door-lock round, else None."""
    if ROUND_STOP_RE.search(text):
        return "stop"
    if ROUND_START_RE.search(text):
        return "start"
    return None


# "4번 자리", "12번 PC", "PC 7번": call a seat by its number instead of touching it
SEAT_RE = re.compile(r"(?:(?:(?i:pc|computer|seat)(?:\s*(?i:number))?|피씨|컴퓨터)\s*(\d{1,3})\s*번?|(\d{1,3})\s*번\s*(?:자리|PC|pc|피씨|컴퓨터))")


@dataclass
class Result:
    actions: list[Action]
    source: Source
    transcript: Optional[str] = None
    stt_ms: Optional[float] = None
    seen: Optional[str] = None            # what the tag reader saw (shown on the HUD)
    checklist: Optional[str] = None       # hello: the checklist file, for the glasses to keep


def _keep_audio(folder: Path, pcm: bytes, rate: int, tr) -> bool:
    """One utterance for the STT measurement: <label>_<n>.wav (label = the sentence tools.stt_record
    is showing, from folder/label.txt) and a line in heard.jsonl with what Whisper made of it.
    True while a recording round runs (label.txt there): then nothing said is carried out."""
    lf = folder / "label.txt"
    try:
        label = lf.read_text(encoding="utf-8").strip()
    except OSError:
        label = ""
    try:
        folder.mkdir(parents=True, exist_ok=True)
        tag = label or "x"
        name = f"{tag}_{sum(1 for _ in folder.glob(f'{tag}_*.wav')) + 1}.wav"
        write_wav(folder / name, pcm, rate)
        with open(folder / "heard.jsonl", "a", encoding="utf-8") as f:
            f.write(json.dumps({"file": name, "label": tag, "raw": tr.raw, "text": tr.text,
                                "audio_s": tr.audio_s, "ms": tr.ms}, ensure_ascii=False) + "\n")
        log.info("audio kept: %s", name)
    except OSError as e:
        log.warning("audio not kept: %s", e)
    return bool(label)


def is_filler(text: str) -> bool:
    """Said to oneself ("오 대박", "신기해"): not worth asking the LLM about."""
    return bool(FILLER_RE.fullmatch(re.sub(r"[\s,.!?~…]+", "", text)))


class Dispatcher:
    def __init__(self, svc: Classroom, agent: Agent, stt: Optional[Transcriber],
                 reader: Optional[TagReader] = None, camera: Optional[Camera] = None, wake: bool = False,
                 save_audio: Optional[str] = None, detector: Optional[ObjectDetector] = None,
                 context: Optional[ContextStore] = None):
        self.svc, self.agent, self.stt = svc, agent, stt
        self.context = context
        self.jun = JunFeed(agent)                         # jun's door results check our checklist items
        self.push = None                                  # App.push: actions to my (classroom) glasses, unasked
        self.reader, self.camera = reader, camera
        self.detector = detector
        self.wake = wake
        self.save_audio = Path(save_audio) if save_audio else None
        self._memo_timers: dict[str, tuple] = {}        # session -> ((memo, sentences), timer that closes it)
        self._hearing: dict[str, asyncio.Lock] = {}       # session -> its speech, one sentence at a time, in order
        self.open_memos = None                            # App: memos other connected glasses are writing
        self.tell = None                                  # App.tell: actions to one session's glasses, unasked
        self._routing: dict[str, asyncio.Task] = {}      # session -> its heard request now with the LLM

    @cached_property
    def memos(self) -> Memos:                             # "기록해줘" ... "기록 종료"
        return Memos(self.svc.db.conn)

    @staticmethod
    def _wake(s: Session) -> None:
        s.awake_until = time.monotonic() + (AWAKE_CHECKLIST_S if s.checklist is not None else AWAKE_S)

    def _gate(self, text: str, s: Session) -> Optional[str]:
        """Hands-free gate for heard speech: the text to act on, "" for a bare wake word,
        None to ignore (talk that was not meant for the glasses)."""
        m = WAKE_RE.match(text)
        if m:
            self._wake(s)
            return text[m.end():].strip()
        # an open checklist hears its answers without "홀로야": reading a gauge takes longer than AWAKE_S
        if (not self.wake or time.monotonic() < s.awake_until or s.pending
                or (s.checklist is not None and self._claims(text, s, overheard=True))):
            self._wake(s)
            return text
        return None

    def _claims(self, text: str, s: Session, overheard: bool = False) -> bool:
        """The agent's checklist takes this utterance before Fast-Path (its answers name things like
        "비상구 유도등", which the route rules would take for a request)."""
        claims = getattr(self.agent, "claims", None)
        return bool(claims and claims(text, s, overheard))

    def _seat(self, text: str, s: Session) -> None:
        """"4번 자리 뭐야?" -> that seat becomes the one in focus, as if it had been touched."""
        m = SEAT_RE.search(text)
        if not m:
            return
        n = int(m.group(1) or m.group(2))
        for room in dict.fromkeys([s.room, self.svc._room()]):
            sid = f"{room}-PC-{n:03d}"
            if self.svc.db.slot(sid):
                s.last_slot = sid
                return

    async def handle(self, msg: ClientMsg, s: Session, audio: bytes = b"") -> Result:
        r = await (self._speech(msg, audio, s) if isinstance(msg, AudioStart) else self._handle(msg, s))
        if any(isinstance(a, Command) and a.cmd == "lang" for a in r.actions):      # the glasses keep the checklist too
            get = getattr(self.agent, "checklist_json", None)
            r.checklist = get() if get else None
        if s.lang == "en":
            r.actions = await english.actions(r.actions, self._translator())
            r.seen = r.seen and english.line(r.seen)
            r.checklist = r.checklist and english.checklist_file(r.checklist)
        self._watch_memo(s)
        now = time.monotonic()
        s.said = [x for x in s.said if now - x[0] < ECHO_S] + [(now, a.text) for a in r.actions if isinstance(a, Say)]
        return r

    # ---------------------------------------------------------------- voice memo
    def _watch_memo(self, s: Session) -> None:
        """A sentence written down puts the end of an open memo off by MEMO_IDLE_S; noise and other requests do not."""
        now = (s.memo, len(self.memos.lines(s.memo))) if s.memo is not None else None
        had, timer = self._memo_timers.get(s.sid, (None, None))
        if now == had:
            return
        if timer is not None:
            timer.cancel()
        self._memo_timers.pop(s.sid, None)
        if now is not None:
            self._memo_timers[s.sid] = (now, asyncio.get_running_loop().call_later(MEMO_IDLE_S, self._memo_idle, s))

    def _memo_idle(self, s: Session) -> None:
        self._memo_timers.pop(s.sid, None)
        if s.memo is not None:
            log.info("memo %d closed: nothing said for %.0f s", s.memo, MEMO_IDLE_S)
            acts = self.memos.close(s)
            if self.tell is not None:
                self.tell(s, acts)

    def gone(self, s: Session) -> None:
        """The glasses disconnected. An open memo stays open: they may be back in a moment (Memos.resume)."""
        self._hearing.pop(s.sid, None)
        _, timer = self._memo_timers.pop(s.sid, (None, None))
        if timer is not None:
            timer.cancel()

    def _translator(self):
        """Korean -> English by the agent's own LLM, for sentences the table does not know (what the LLM
        wrote itself); None when there is no LLM, or it is down."""
        llm, up = getattr(self.agent, "llm", None), getattr(self.agent, "_llm_up", None)
        if llm is None or not (up and up()):
            return None

        async def run(ko: str) -> Optional[str]:
            try:
                out = await asyncio.wait_for(llm.ainvoke(
                    "Translate this line from a ship inspection assistant into short, plain English. "
                    f"Keep every number. Answer with the translation only.\n\n{ko}"), 6.0)
                return " ".join(str(out.content).split()).strip('"') or None
            except Exception as e:                                        # noqa: BLE001
                log.warning("translation failed: %s: %s", type(e).__name__, e)
                return None
        return run

    @staticmethod
    def _echo(text: str, s: Session) -> Optional[str]:
        """What the glasses just said, heard back through their own mic ("…24m 초록 화살표를 따라가세요"):
        the line it repeats, or None."""
        from difflib import SequenceMatcher
        heard = re.sub(r"[\s,.!?~·]+", "", text)
        now = time.monotonic()
        for t, said in s.said:
            line = re.sub(r"[\s,.!?~·]+", "", said)
            if now - t >= ECHO_S or not line:
                continue
            m = SequenceMatcher(None, heard, line, autojunk=False).find_longest_match(0, len(heard), 0, len(line))
            # most of that line, or its last part (the mic opens late): not words an answer shares with it
            if m.size >= 8 and (m.size * 10 >= len(line) * 7 or m.b + m.size == len(line)):
                return said
        return None

    async def _look(self, s: Session, slot: Optional[str], image_b64: Optional[str]) -> Result:
        """"이거 확인해줘": the seat from the glasses (the twin), the photo to the detector, both
        and the asset tag already read put together by Classroom.look."""
        if self.detector is None:
            return Result([Say(text="비전이 꺼져 있어요 (서버 --vision)")], "system")
        data = await self._image(image_b64, "비전")
        if isinstance(data, Result):
            return data
        try:
            seen = await asyncio.to_thread(self.detector.look, data)
        except Exception as e:                                            # noqa: BLE001
            log.warning("detector failed: %s", e)
            return Result([Say(text="비전 모델을 못 불러왔어요")], "system", seen=f"비전 오류 {type(e).__name__}")
        return Result(self.svc.look(s, slot, seen), "vision", seen=seen.summary())

    async def _image(self, image_b64: Optional[str], what: str) -> bytes | Result:
        """The photo the glasses sent, or else one from the server's camera; a Result saying why not."""
        if image_b64:
            try:
                return base64.b64decode(image_b64, validate=True)
            except (binascii.Error, ValueError):
                return Result([Say(text=f"{what} 사진 데이터가 올바르지 않아요")], "system", seen=f"{what} 실패: 이미지 오류")
        if self.camera is None:
            return Result([Say(text="카메라가 연결되지 않았어요 (서버 --camera)")], "system")
        try:
            return await self.camera.capture()
        except Exception as e:                                            # noqa: BLE001
            log.warning("camera %s failed: %s", self.camera.name, e)
            # a missing cast window says what to do; other failures stay generic
            text = str(e) if "캐스트" in str(e) else "홀로렌즈 카메라에서 사진을 못 받았어요"
            return Result([Say(text=text)], "system", seen=f"{what} 실패: 카메라 오류 {type(e).__name__}")

    async def _photo(self, s: Session, slot: Optional[str], image_b64: Optional[str],
                     decoded: Optional[str]) -> Result:
        """Asset tag at a slot: text already read (test hook) / image sent / photo from the camera."""
        if decoded:
            return Result(self.svc.photo(s, slot, decoded), "fastpath")
        if not slot or not self.svc.db.slot(slot):
            return Result([Say(text="몇 번 자리인지 먼저 말해 주세요")], "fastpath")
        data = await self._image(image_b64, "재산표 판독")
        if isinstance(data, Result):
            return data
        if self.reader is None:
            return Result([Say(text="재산표 판독이 꺼져 있어요")], "system")
        r = await asyncio.to_thread(self.reader.read, data)
        return Result(self.svc.photo(s, slot, r.tag or "", info=r.info), "vision", seen=r.summary())

    def _offline(self, msg: OfflineLog) -> list[Action]:
        """A checklist run the glasses did while the link was down: store it with its own times."""
        from . import checklist as ck
        path = ck.CHECKLISTS / f"{msg.checklist}.json"
        try:                                           # each place has its own checklist: its "room" is where it was done
            room = str(json.loads(path.read_text(encoding="utf-8")).get("room") or "")
            names = {i.id: i.name for i in ck.Checklist.load(path).items}
        except (OSError, ValueError, KeyError):
            room, names = "", {}
        run = ck.Store(self.svc.db.conn).import_run(
            msg.checklist, msg.started, msg.finished or None, [(r.item, r.grade, r.ts, r.said) for r in msg.readings],
            room=room)
        if run is None:
            return []                                  # already stored: the glasses only needed the ack
        log.info("offline run %s (%s): %d reading(s) -> run %d", msg.runId, room or "-", len(msg.readings), run)
        bad = [f"{names.get(r.item, r.item)}: {r.grade}" for r in msg.readings if r.grade in ("주의", "위험")]
        acts: list[Action] = [Say(text=f"끊긴 동안 한 점검 {len(msg.readings)}개 항목을 서버에 저장했어요")]
        if bad:
            acts.append(Card(title="끊긴 동안 점검: 조치할 것", lines=bad))
        return acts

    async def _speech(self, start: AudioStart, pcm: bytes, s: Session) -> Result:
        if self.stt is None:
            return Result([Say(text="음성 인식이 꺼져 있어요")], "system")
        # in the order it was said: a memo is written down sentence by sentence, "기록 종료" last
        async with self._hearing.setdefault(s.sid, asyncio.Lock()):
            tr = await asyncio.to_thread(self.stt.transcribe, pcm, start.sampleRate, s.lang, fastpath.wake_lang)
            done = await self._heard(tr, start, pcm, s)
        if done is not None:
            return done
        return await self._spoken(tr, start, s)

    async def _heard(self, tr, start: AudioStart, pcm: bytes, s: Session) -> Optional[Result]:
        """What needs no answer (noise, its own voice) or goes into the open memo; None = a request."""
        log.info("stt %.1fs audio -> %s %r (%.0f ms)", tr.audio_s, tr.lang, tr.text, tr.ms)
        if self.save_audio is not None and pcm and await asyncio.to_thread(
                _keep_audio, self.save_audio, pcm, start.sampleRate, tr):
            return Result([], "system", tr.text, tr.ms)     # a recording round: keep it, act on nothing
        if not tr.text:
            # nothing intelligible: almost always noise that opened the mic, so stay quiet
            # instead of asking the user to repeat something they never said
            # (a memo tells: with serverEnd a voice was heard for sure, and a gap in it must not go unnoticed)
            missed = s.memo is not None and start.serverEnd and pcm
            return Result([self.memos.card(s, missed=True)] if missed else [], "system", "", tr.ms)
        echo = self._echo(tr.text, s)
        if echo is not None:
            log.info("ignored (its own voice, %r): %r", echo, tr.text)
            return Result([], "system", tr.text, tr.ms)
        wake = WAKE_RE.match(tr.text)
        text = tr.text[wake.end():].strip() if wake else tr.text
        if s.memo is not None and not wake:                 # "홀로야, …" is still a request while writing down
            return Result(self.memos.hear(text, s), "fastpath", tr.text, tr.ms)
        if s.evac is None and (wake or self._gate(text, s) is not None):
            acts = self.memos.command(text, s)              # opened here, so the next sentence already goes in
            if acts is not None:
                self._wake(s)
                return Result(acts, "fastpath", tr.text, tr.ms)
        return None

    async def _spoken(self, tr, start: AudioStart, s: Session) -> Result:
        if s.evac is not None:                              # EvacuationGuide: its round needs no wake word
            arg = door_round(tr.text)
            if arg is not None:
                return Result([Command(cmd="door_round", arg=arg)], "fastpath", tr.text, tr.ms)
            arg = door_answer(tr.text)
            if arg is not None and await self._round_on(s):
                return Result([Command(cmd="door_answer", arg=arg)], "fastpath", tr.text, tr.ms)
        switched = tr.lang != s.lang                        # "Hey Holo" / "홀로야": it goes on in that language
        s.lang = tr.lang
        text = self._gate(english.digits(tr.text) if s.lang == "en" else tr.text, s)
        if text is None:
            log.info("ignored (no wake word): %r", tr.text)
            return Result([], "system", tr.text, tr.ms)
        # a bare wake word goes on as it was heard: the agent answers it ("네, 무엇을 도와드릴까요?")
        utt = Utterance(type="utterance", reqId=start.reqId, text=text or tr.text,
                        gazeId=start.gazeId, userPos=start.userPos)
        r = await self._handle(utt, s, heard=True)
        if switched and not any(isinstance(a, Command) and a.cmd == "lang" for a in r.actions):
            r.actions.insert(0, Command(cmd="lang", arg=s.lang))
        r.transcript, r.stt_ms = tr.text, tr.ms
        return r

    async def told(self, recs: list[Recorded]) -> None:
        """Items checked from jun's results: said and the room's card shown on my glasses."""
        if self.push is None:
            return
        for r in recs:
            await self.push([Say(text=f"jun 점검 결과를 점검표에 기록했어요 · {r.note}"), r.card])

    async def _round_on(self, s: Session) -> bool:
        """Is the EvacuationGuide glasses' door round on (their last snapshot says so)?"""
        if self.context is None:
            return False
        snap = await asyncio.to_thread(self.context.snapshot, s.evac or None) or {}
        return bool((snap.get("checklist") or {}).get("active"))

    async def _ask_agent(self, text: str, s: Session, heard: bool) -> Optional[list]:
        """The agent's answer. Speech that is still waiting for the LLM when the next utterance is
        heard is dropped (None): the LLM answers one request at a time, so answering talk already
        moved past only makes the next answer wait (6-9 s after a run of "오 대박")."""
        if not heard:
            return await self.agent.run(text, s)
        prev = self._routing.get(s.sid)
        if prev is not None and not prev.done():
            prev.cancel()
        task = asyncio.ensure_future(self.agent.run(text, s))
        self._routing[s.sid] = task
        try:
            return await task
        except asyncio.CancelledError:
            if asyncio.current_task().cancelling():        # the request itself was cancelled: pass it on
                raise
            log.info("dropped (newer speech came in): %r", text)
            return None
        finally:
            if self._routing.get(s.sid) is task:
                del self._routing[s.sid]

    async def _handle(self, msg: ClientMsg, s: Session, heard: bool = False) -> Result:
        svc = self.svc
        if isinstance(msg, Context):                 # EvacuationGuide: store what the glasses did and saw
            s.evac = msg.session or s.evac or ""
            if self.context is not None:
                await asyncio.to_thread(self.context.add, s.evac, msg.snapshot, msg.events)
            recs = self.jun.apply(msg.events)                # e.g. "301호 출입문: 잠김 (정상)"
            for r in recs:
                if self.context is not None:                 # told to jun's glasses as a notice
                    self.context.add_notice(f"점검표에 기록했어요 · {r.note}", s.evac or None)
            await self.told(recs)
            return Result([], "system")
        if isinstance(msg, Hello):
            s.room, s.lang = msg.room, msg.lang or s.lang
            if msg.room == EVAC_ROOM:                # the evacuation app: no classroom seats to restore
                s.evac = s.evac or ""
                return Result([], "system")
            fits = svc.fits()
            if fits:
                log.info("hello: restoring %d fitted slot(s)", len(fits))
            text = f"서버에 연결됐어요 · 저장된 자리 {len(fits)}개를 불러왔어요" if fits else "서버에 연결됐어요"
            get = getattr(self.agent, "checklist_json", None)
            if s.memo is None:
                fits = [*fits, *self.memos.resume(s, self.open_memos(s) if self.open_memos else set())]
            return Result([Say(text=text), *fits], "system", checklist=get() if get else None)
        if isinstance(msg, Layout):
            return Result(svc.set_layout(msg.slots), "system")
        if isinstance(msg, Touch):
            self._wake(s)                      # a touch is a question about that seat: listen
            return Result(svc.touch(s, msg.objectId, msg.userPos), "fastpath")
        if isinstance(msg, Photo):
            if msg.mode == "look":
                return await self._look(s, msg.objectId, msg.image)
            return await self._photo(s, msg.objectId, msg.image, msg.decoded)
        if isinstance(msg, OfflineLog):
            return Result(self._offline(msg), "system")
        if isinstance(msg, Near):                    # walked into a room / a checklist spot
            near, enter = getattr(self.agent, "near", None), getattr(self.agent, "enter", None)
            if near is None:
                s.spot = msg.spot or None
                return Result([], "system")
            acts, sent = enter(s, msg.room) if enter and msg.room else ([], None)
            return Result([*acts, *near(s, msg.spot)], "system", checklist=sent)
        if isinstance(msg, ConfirmReply):
            acts = svc.accept(s, msg.confirmId) if msg.accept else svc.cancel(s)
            return Result(acts, "fastpath")
        if isinstance(msg, Utterance):
            if known_pos(msg.userPos):
                s.user_pos = msg.userPos
            svc.focus(s, msg.gazeId)
            if WAKE_RE.match(msg.text):        # typed / button "홀로야 …": listen for the follow-up too
                self._wake(s)
            self._seat(msg.text, s)
            s.last_text = msg.text
            if not heard and s.evac is None:                  # typed (speech was looked at in _heard)
                said = WAKE_RE.sub("", msg.text, count=1).strip()
                acts = (self.memos.hear(said, s) if s.memo is not None and not WAKE_RE.match(msg.text)
                        else self.memos.command(said, s))
                if acts is not None:
                    return Result(acts, "fastpath")
            if self._claims(msg.text, s):                     # 점검표: start it, or an answer while it is open
                acts = await self.agent.run(msg.text, s)
                return Result(actions_adapter.validate_python(acts), "agent")
            hit = fastpath.match(msg.text)
            if hit and hit[0] == "read_tag":                  # "재산표 읽어줘": the glasses send for the photo
                if not s.last_slot or not svc.db.slot(s.last_slot):
                    return Result([Say(text="몇 번 자리인지 먼저 말해 주세요")], "fastpath")
                # no subtitle yet: the server camera may be the cast view, where text covers the tag
                return Result([Command(cmd="read_tag", arg=s.last_slot)], "fastpath")
            if hit:
                acts = hit[1](svc, s)
                if hit[0] == "stop_all" and s.memo is not None:      # "홀로야, 그만": what was said is kept
                    acts = [*acts, *self.memos.close(s)]
                return Result(acts, "fastpath")
            if heard and is_filler(msg.text):
                log.info("ignored (said to oneself): %r", msg.text)
                return Result([], "system")
            acts = await self._ask_agent(msg.text, s, heard)
            if acts is None:
                return Result([], "system")
            return Result(actions_adapter.validate_python(acts), "agent")   # schema gate
        raise TypeError(type(msg).__name__)


class App:
    def __init__(self, cfg: Config):
        self.cfg = cfg
        rows = load_ledger(cfg.ledger) if cfg.ledger else None
        self.db = DB(cfg.db_path, cfg.objects_json, reset=cfg.reset_db, ledger=rows)
        if rows is not None:
            n = sum(1 for r in rows if r.slot)
            log.info("ledger %s: %d PCs at seats, %d without a seat", Path(cfg.ledger).name, n, len(rows) - n)
            diff = [] if self.db.seeded else self.db.ledger_differences(rows)
            if diff:
                log.warning("ledger differs from the DB at %d seat(s) (moved on site, or the file changed; "
                            "--reset rebuilds the DB from it and drops the inspection records): %s",
                            len(diff), "; ".join(diff[:5]))
        self.svc = Classroom(self.db)
        self.svc.glasses_nav = True               # 길 안내 runs on the glasses, on the digital twin
        codes = ROOT / "ledger" / "item_codes.json"
        if codes.exists():                        # 품목 코드: what a shared tag number means
            self.svc.item_codes = {k: v for k, v in json.loads(codes.read_text(encoding="utf-8")).items()
                                   if not k.startswith("_")}
            log.info("item codes: %s", ", ".join(f"{k} = {v.get('name')}" for k, v in self.svc.item_codes.items()))
        floor = nav_floor_for(cfg.objects_json or DEFAULT_ROOM)
        if floor is not None:                     # 길 안내: the room is part of a measured floor
            self.svc.nav = FloorNav.load(floor).use_file(ROOT / "data" / f"{floor.name.split('.')[0]}.places.json")
            log.info("wayfinding on %s: %s", floor.name, ", ".join(self.svc.nav.names()))
        self.stt = make_transcriber(cfg.stt)
        self.reader = TagReader() if cfg.tags else None
        self.camera = make_camera(cfg.camera)
        if cfg.context_db != ":memory:":
            Path(cfg.context_db).parent.mkdir(parents=True, exist_ok=True)
        self.context = ContextStore(cfg.context_db)
        self.svc.context = self.context           # the agent reads it as "안경 상황" (lg_agent)
        self.dispatch = Dispatcher(self.svc, make_agent(cfg.agent, self.svc, cfg.agent_delay, cfg.llm, cfg.llm_url), self.stt,
                                   self.reader, self.camera, wake=cfg.wake, save_audio=cfg.save_audio,
                                   detector=None if cfg.vision == "none" else ObjectDetector(cfg.vision),
                                   context=self.context)
        self.links: dict[str, tuple[Session, asyncio.Queue]] = {}     # connected glasses
        self.pushed = 0
        self.dispatch.push = self.push
        self.dispatch.tell = self.tell
        self.dispatch.open_memos = self.open_memos
        self.jun_link: Optional[JunLink] = None
        if cfg.jun_url:
            self.jun_link = JunLink(cfg.jun_url, self.dispatch.jun, self.push, self.dispatch.told)
        self.jun_live: Optional[JunLive] = None           # my glasses' live pictures -> jun's judge -> our checklist
        if cfg.jun_live or cfg.jun_url:
            self.jun_live = JunLive(cfg.jun_live or live_url(cfg.jun_url), self.dispatch.jun, self.dispatch.told, self.push)

    async def push(self, actions: list) -> None:
        """Actions sent to every connected classroom app (not jun's) without being asked ("push-<n>")."""
        for s, out in list(self.links.values()):
            if s.evac is None:
                self.pushed += 1
                await out.put(ActionsMsg(reqId=f"push-{self.pushed}", source="system", ms=0.0, actions=actions))

    def open_memos(self, s: Session) -> set[int]:
        """Memos other glasses are writing. A link from the same address is these glasses' own dead one
        (noticed only at the next heartbeat): it lets go of its memo."""
        out = set()
        for other, _ in self.links.values():
            if other is s or other.memo is None:
                continue
            if other.host == s.host:
                other.memo = None
            else:
                out.add(other.memo)
        return out

    def tell(self, s: Session, actions: list) -> None:
        """Actions sent to one session's glasses without being asked."""
        link = self.links.get(s.sid)
        if link is not None:
            self.pushed += 1
            link[1].put_nowait(ActionsMsg(reqId=f"push-{self.pushed}", source="system", ms=0.0, actions=actions))

    async def start(self) -> WsServer:
        return await serve(self._connection, self.cfg.host, self.cfg.port,
                           ping_interval=self.cfg.heartbeat, ping_timeout=self.cfg.heartbeat,
                           max_size=8 * 1024 * 1024)

    async def _live(self, ws: ServerConnection) -> None:
        """The glasses' picture link (/live). They open the camera only after the first status here."""
        if self.jun_live is None:
            await ws.close(1000, "no judge")
            return
        live = self.jun_live
        log.info("live pictures from %s", ws.remote_address)

        async def status() -> None:
            while True:
                await ws.send(json.dumps({"jun": live.ok, "sent": live.sent}))
                await asyncio.sleep(1.0)

        task = asyncio.create_task(status())
        try:
            async for raw in ws:
                if isinstance(raw, bytes):
                    live.offer(raw)
        except ConnectionClosed:
            pass
        finally:
            task.cancel()
            log.info("live pictures ended")

    async def _connection(self, ws: ServerConnection) -> None:
        if ws.request is not None and ws.request.path.split("?")[0].rstrip("/") == "/live":
            await self._live(ws)
            return
        peer = ws.remote_address
        log.info("connected %s", peer)
        session = Session(room=self.db.room, host=str(peer[0]) if peer else "")
        out: asyncio.Queue[BaseModel] = asyncio.Queue()
        self.links[session.sid] = (session, out)
        tasks: set[asyncio.Task] = set()

        async def sender() -> None:
            while True:
                m = await out.get()
                await ws.send(m.model_dump_json(exclude_none=True))

        send_task = asyncio.create_task(sender())
        audio: Optional[tuple[AudioStart, bytearray]] = None     # utterance being streamed
        ends: Optional[Endpointer] = None                        # finds its end, for glasses that take audio_stop
        stopped = ""                                             # last one ended here: its audio_end may still come

        def request(msg: ClientMsg, pcm: bytes = b"") -> None:
            t = asyncio.create_task(self._request(msg, session, out, pcm))
            tasks.add(t)
            t.add_done_callback(tasks.discard)

        try:
            async for raw in ws:
                if isinstance(raw, bytes):                          # PCM chunk
                    if audio is None:
                        continue
                    if ends is None:
                        if len(audio[1]) + len(raw) <= MAX_AUDIO_BYTES:
                            audio[1].extend(raw)
                        continue
                    heard = ends.feed(raw)
                    if heard is not None:
                        start, audio, stopped = audio[0], None, audio[0].reqId
                        await out.put(AudioStop(reqId=stopped, cancel=heard == "idle"))
                        if heard == "end":
                            request(start, ends.audio())
                    continue
                try:
                    msg = client_adapter.validate_json(raw)
                except ValidationError as e:
                    err = e.errors()[0]
                    where = ".".join(str(p) for p in err["loc"])
                    await out.put(ErrorMsg(code="bad_request", message=f"{where}: {err['msg']}"))
                    continue
                if isinstance(msg, Ping):
                    await out.put(Pong(t=msg.t))
                    continue
                if isinstance(msg, Pose):
                    write_pose(msg)
                    continue
                if isinstance(msg, AudioStart):
                    audio = (msg, bytearray())
                    ends = Endpointer() if (msg.serverEnd and msg.sampleRate == TARGET_RATE
                                            and self.dispatch.stt is not None) else None
                    continue
                pcm = b""
                if isinstance(msg, AudioEnd):
                    if msg.reqId == stopped:                        # crossed with our audio_stop
                        continue
                    if audio is None or audio[0].reqId != msg.reqId:
                        await out.put(ErrorMsg(reqId=msg.reqId, code="bad_request",
                                               message="audio_end without audio_start"))
                        continue
                    (start, buf), audio = audio, None
                    if msg.cancel:
                        continue
                    msg, pcm = start, ends.audio() if ends is not None else bytes(buf)                    # answered under the audio_start reqId
                request(msg, pcm)
        except ConnectionClosed:
            pass
        finally:
            self.links.pop(session.sid, None)
            self.dispatch.gone(session)
            for t in [*tasks, send_task]:
                t.cancel()
            log.info("disconnected %s", peer)

    async def _request(self, msg: ClientMsg, s: Session, out: asyncio.Queue, pcm: bytes = b"") -> None:
        t0 = time.perf_counter()
        source = "-"
        try:
            r = await asyncio.wait_for(self.dispatch.handle(msg, s, pcm), self.cfg.request_timeout)
            source = r.source
            reply: BaseModel = ActionsMsg(reqId=msg.reqId, source=r.source,
                                          ms=round((time.perf_counter() - t0) * 1000, 1),
                                          actions=r.actions, transcript=r.transcript, sttMs=r.stt_ms,
                                          seen=r.seen, checklist=r.checklist)
            if self.jun_link is not None and s.evac is None and not isinstance(msg, Context):
                self.jun_link.send(f"holo-{s.sid[:8]}", msg, list(r.actions), r.transcript, r.seen, s.place)
        except TimeoutError:
            reply = ErrorMsg(reqId=msg.reqId, code="timeout",
                             message=f"no answer within {self.cfg.request_timeout:g}s")
        except Exception as e:                      # never kill the connection
            log.exception("request %s failed", msg.reqId)
            reply = ErrorMsg(reqId=msg.reqId, code="internal", message=type(e).__name__)
        target = getattr(msg, "objectId", None) or ""
        if not isinstance(msg, Context):
            log.info("%-13s %-10s %-8s %6.1f ms  %s", msg.type, msg.reqId, source,
                     (time.perf_counter() - t0) * 1000, target)
        await out.put(reply)
        if isinstance(msg, Context):
            await self._notices(s, out)

    async def _notices(self, s: Session, out: asyncio.Queue) -> None:
        """PC results waiting for these glasses (tools write them into the context DB): sent once, as
        "notice-<id>" (ContextRecorder shows and says them)."""
        for n in await asyncio.to_thread(self.context.pending_notices):
            if n.get("session") not in (None, "", s.evac):
                continue
            await out.put(ActionsMsg(reqId=f"notice-{n['id']}", source="system", ms=0.0,
                                     actions=[Say(text=n["text"])]))
            await asyncio.to_thread(self.context.mark_sent, n["id"])


DEFAULT_ROOM = str(ROOT.parent / "Assets" / "Classroom" / "Data" / "Rooms" / "301.objects.json")


def db_path_for(objects: Optional[str], ledger: Optional[str]) -> str:
    """One registry per room model and per ledger: never mix them (tools.report finds it the same way)."""
    path = str(ROOT / "data" / f"{Path(objects).stem}.db") if objects else Config.db_path
    return path[:-3] + f"__{Path(ledger).stem}.db" if ledger else path


def main() -> None:
    p = argparse.ArgumentParser(description="HoloClassroom server")
    p.add_argument("--host", default=os.getenv("HC_HOST", "0.0.0.0"))
    p.add_argument("--port", type=int, default=int(os.getenv("HC_PORT", "8765")))
    p.add_argument("--agent", default=os.getenv("HC_AGENT", "mock"), help="mock | langgraph")
    p.add_argument("--llm", default=os.getenv("HC_LLM"),
                   help="langgraph model, e.g. ollama:exaone3.5:7.8b (none = template answers)")
    p.add_argument("--llm-url", default=os.getenv("HC_LLM_URL"),
                   help="Ollama address, default http://localhost:11434; desktop: http://<ip>:11434")
    p.add_argument("--agent-delay", type=float, default=0.3)
    p.add_argument("--timeout", type=float, default=30.0)
    p.add_argument("--reset", action="store_true", help="rebuild the DB from the objects file")
    p.add_argument("--objects", default=None,
                   help="twin object list (default: Rooms/301.objects.json); "
                        "desk test: fixtures/desk_test.json")
    p.add_argument("--db", default=None, help="SQLite path (default: data/<objects name>.db)")
    p.add_argument("--ledger", default=os.getenv("HC_LEDGER"),
                   help="재산 대장 CSV (tools.ledger template makes one); its own DB: data/<objects>__<ledger>.db")
    p.add_argument("--stt", default=os.getenv("HC_STT", "small"),
                   help="faster-whisper model: tiny/base/small/medium, or none")
    p.add_argument("--camera", default=os.getenv("HC_CAMERA", "screen"),
                   help="asset-tag photos: screen (default: HoloLens cast window, no login), "
                        "folder:<dir>, devportal:https://<hololens-ip> (HC_DP_USER/HC_DP_PASS), "
                        "or none")
    p.add_argument("--no-tags", action="store_true", help="do not read asset-tag QR stickers from photos")
    p.add_argument("--vision", default=os.getenv("HC_VISION", "yolo11n"),
                   help="\"이거 확인해줘\" screen check: YOLO model (yolo11n, yolo26n, yolo11s, … or models/<file>), or none")
    p.add_argument("--save-audio", default=None, metavar="DIR",
                   help="keep each utterance heard as DIR/<label>_<n>.wav + DIR/heard.jsonl (tools.stt_record / stt_eval)")
    p.add_argument("--context-db", default=os.getenv("HC_CONTEXT_DB", Config.context_db),
                   help="EvacuationGuide glasses' record (SQLite; tools.context_dashboard --db reads it)")
    p.add_argument("--jun-db", default=os.getenv("HC_JUN_DB"),
                   help="jun's server's context.db (a path, or a shared folder): his door results check our checklists")
    p.add_argument("--jun-live", default=os.getenv("HC_JUN_LIVE"),
                   help="jun's picture judge, default http://<--jun-url's PC>:8766/frame")
    p.add_argument("--jun-url", default=os.getenv("HC_JUN_URL"),
                   help="jun's server, ws://<jun's PC>:<port>: my glasses' doings go there, its answers come back")
    p.add_argument("--no-wake", action="store_true",
                   help="act on every utterance heard (default: only after calling \"홀로\", a touch or a question)")
    a = p.parse_args()
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
        sys.stderr.reconfigure(encoding="utf-8")
    logging.basicConfig(level=logging.INFO, format="%(asctime)s %(message)s", datefmt="%H:%M:%S")
    for noisy in ("faster_whisper", "httpx", "huggingface_hub", "ollama"):
        logging.getLogger(noisy).setLevel(logging.WARNING)
    cfg = Config(host=a.host, port=a.port, agent=a.agent, agent_delay=a.agent_delay,
                 request_timeout=a.timeout, reset_db=a.reset, stt=a.stt,
                 camera="" if a.camera == "none" else a.camera, tags=not a.no_tags, llm=a.llm, llm_url=a.llm_url, ledger=a.ledger,
                 wake=not a.no_wake, save_audio=a.save_audio, vision=a.vision, context_db=a.context_db,
                 jun_db=a.jun_db, jun_url=a.jun_url, jun_live=a.jun_live)
    if a.llm and a.agent == "mock":
        cfg.agent = "langgraph"                # asking for a model means the LangGraph agent
    a.objects = a.objects or DEFAULT_ROOM        # the server runs the measured room unless told otherwise
    cfg.objects_json = str(Path(a.objects).resolve())
    # never mix registries; the real ledger gets its own, the demo DB (made-up numbers) stays as it is
    cfg.db_path = db_path_for(a.objects, a.ledger)
    if a.db:
        cfg.db_path = a.db

    async def run() -> None:
        app = App(cfg)
        if app.stt is not None:
            log.info("loading whisper '%s' (first run downloads the model)…", cfg.stt)
            await asyncio.to_thread(app.stt.load)
            await asyncio.to_thread(Endpointer.load)
        if app.reader is not None:
            try:
                await asyncio.to_thread(app.reader.load)
            except ImportError:
                log.warning("tag reading off: pip install opencv-python Pillow")
                app.reader = app.dispatch.reader = None
        log.info("asset-tag camera: %s", app.camera.name if app.camera else "none (photos must carry an image)")
        agent = app.dispatch.agent
        warmup = None
        if hasattr(agent, "warmup"):
            log.info("agent: langgraph, LLM %s", agent.llm_name)
            # background: started before connections are accepted, but never holds the server up
            warmup = asyncio.create_task(agent.warmup())
        if app.dispatch.detector is not None:
            # also in the background: torch and the model take seconds, the first "이거 확인해줘" none
            vision = asyncio.create_task(asyncio.to_thread(app.dispatch.detector.load))
            vision.add_done_callback(lambda t: t.exception() and log.warning(
                "vision off until fixed: %s", t.exception()))
        if cfg.jun_db:
            jun_task = asyncio.create_task(follow_jun(JunDb(cfg.jun_db), app.dispatch.jun,      # noqa: F841
                                                      then=app.dispatch.told))
        if app.jun_live is not None:
            live_task = asyncio.create_task(app.jun_live.run())                                 # noqa: F841
        if app.jun_link is not None:
            link_task = asyncio.create_task(app.jun_link.run())                                 # noqa: F841
        server = await app.start()
        log.info("listening on ws://%s:%d  (agent=%s, db=%s)", cfg.host, cfg.port,
                 cfg.agent, cfg.db_path)
        await server.serve_forever()

    try:
        asyncio.run(run())
    except KeyboardInterrupt:
        pass


if __name__ == "__main__":
    main()
