"""LangGraph agent for the agent slot (server.app --agent langgraph).

Same shape as the team's skeleton (graph.py: State -> nodes -> conditional edge ->
checkpointer memory, one get_llm() to swap the model), fitted to this server:

  * STT is not a node: the server already transcribed the audio before this runs
    (Fast-Path has to see the text first to answer "여기로 바꿔" in milliseconds).
  * Detection is not a node: the asset-tag photo goes through Classroom.photo
    (Fast-Path). What the agent gets is the text plus the session (the slot last
    touched = what the user is looking at).
  * Output is not free text: the graph ends in protocol actions (card, highlight,
    say), which app.py validates before anything reaches the headset.

    START -> classify -+-> lookup -> llm -+-> guard -> tools -> emit -> END
                       +----------> llm --+-------------------> emit
                       +-> checklist ---------------------------> emit   (점검표: start, status, skip, finish)
                       +-> extract -> judge -> explain ----------> emit   (점검표: an answer, judged)
                       +-------------------------------------------> emit   (bare wake word)

  llm      picks a tool or answers by filling a JSON schema (Ollama enforces it), which any model
           can do: exaone3.5 has no tool calling in Ollama, and models that have it called tools on noise.
  guard    a tool runs only if the words support it (server/lg_guard.py).
  extract  reads a checklist answer by the rule table (server/checklist.py); the LLM only picks
           one of the item's own states for words the rules do not know.
  judge    code decides 정상/주의/위험 (and 확인 필요): ranges, states, danger words, a steady
           drift over past checks. The LLM never decides a grade.
  explain  the LLM says why and what to do, for anything not 정상; an answer that contradicts
           the grade or brings numbers of its own is replaced by the rule's own words.

Memory: MemorySaver keyed by the connection's session id, capped at MAX_HISTORY_MESSAGES
(last 4 turns), so follow-ups work without unbounded memory growth.
"""
from __future__ import annotations

import asyncio
import datetime as dt
import json
import logging
import os
import re
import time
from pathlib import Path
from typing import Annotated, Optional, TypedDict

from langchain_core.messages import AIMessage, BaseMessage, HumanMessage, SystemMessage
from langchain_core.runnables import RunnableConfig
from langgraph.checkpoint.memory import MemorySaver
from langgraph.graph import END, START, StateGraph

from . import checklist as ck
from . import fastpath
from .lg_guard import (
    COMMAND_RE,
    INTENTS,
    LOOKUP_INTENTS,
    REFERS_BACK,
    TOOL_CUES,
    TOOL_INTENTS,
    check_tool_call,
)
from .lg_prompts import (
    EXPLAIN,
    EXTRACT,
    FALLBACK_SAY,
    ROUTER,
    SYSTEM,
    THINK_RE,
    json_object,
    subtitle,
)
from .protocol import Action, Arrow, Card, Highlight, Say
from .service import STATUS_KO, Classroom, Session
from .tools import make_classroom_tools

log = logging.getLogger(__name__)

DEFAULT_TRACE_PATH = Path(__file__).resolve().parents[1] / "data" / "agent_trace.jsonl"
WAKE_RE = fastpath.WAKE_RE
_today_start = ck.day_start

__all__ = [
    "AgentState",
    "COMMAND_RE",
    "EXPLAIN",
    "EXTRACT",
    "FALLBACK_SAY",
    "INTENTS",
    "LangGraphAgent",
    "MAX_HISTORY_MESSAGES",
    "REFERS_BACK",
    "ROUTER",
    "SYSTEM",
    "THINK_RE",
    "TOOL_CUES",
    "get_llm",
    "json_object",
    "subtitle",
]


def _db_is_memory(db) -> bool:
    try:
        row = db.conn.execute("PRAGMA database_list").fetchone()
        return not row or not row[2]
    except Exception:                                                            # noqa: BLE001
        return True


# ---------------------------------------------------------------- 1. state
MAX_HISTORY_MESSAGES = 8   # last 4 turns: matches what llm_node and guard read


def _keep_recent_messages(existing: list[BaseMessage], new: list[BaseMessage]) -> list[BaseMessage]:
    """Keep only the recent turns so MemorySaver checkpoints stay bounded over long sessions."""
    return ((existing or []) + (new or []))[-MAX_HISTORY_MESSAGES:]


class AgentState(TypedDict, total=False):
    text: str                    # what the user said (STT already done)
    focus: Optional[str]         # slot last touched / looked at
    intent: str                  # changes | check_needed | room_summary | slot_info | command | wake | chat
                                 # | checklist (ck says which) | reading (an answer to the 점검표)
    ck: Optional[str]            # checklist control: start | status | skip | finish
    facts: dict                  # DB lookup result, handed to the LLM
    actions: list[dict]          # cards / highlights / tool actions
    tool_calls: list[dict]       # tool calls chosen by the LLM
    readings: list[dict]         # checklist answers read (checklist.Reading as dicts)
    asks: list[str]              # checklist items named with nothing said about them
    verdicts: list[dict]         # judged readings (checklist.Verdict as dicts)
    answer: Optional[str]        # one or two sentences to say (None when tools already produced actions)
    quiet: bool                  # say nothing: talk that was not for the glasses
    messages: Annotated[list[BaseMessage], _keep_recent_messages]   # bounded conversation memory


# ---------------------------------------------------------------- 2. swappable LLM
def get_llm(spec: Optional[str] = None, url: Optional[str] = None):
    """The one place to change the model. None = no LLM (answers from templates).

    spec (--llm / HC_LLM):  ollama:<model>   e.g. ollama:exaone3.5:7.8b (the one we use)
                            fake             canned replies, for tests
    url  (--llm-url / HC_LLM_URL / OLLAMA_HOST): where Ollama runs, default this PC.
         Ollama on the desktop, server on the laptop: http://<desktop-ip>:11434
    """
    spec = spec if spec is not None else os.getenv("HC_LLM", "")
    if not spec:
        return None
    if spec == "fake":
        from langchain_core.language_models.fake_chat_models import FakeListChatModel
        return FakeListChatModel(responses=["[가짜 LLM] 확인했어요."])
    if spec.startswith("ollama:"):
        import httpx
        from langchain_ollama import ChatOllama          # optional dependency
        url = url or os.getenv("HC_LLM_URL") or os.getenv("OLLAMA_HOST") or "http://localhost:11434"
        if not url.startswith("http"):
            url = "http://" + url
        return ChatOllama(
            model=spec.split(":", 1)[1], base_url=url,
            temperature=0.2,
            num_predict=160,            # a subtitle, not an essay
            num_ctx=4096,
            keep_alive="30m",           # stay loaded between questions (first load takes seconds)
            reasoning=False,            # thinking models: answer only
            # desktop switched off = no reply to SYN at all: give up after 3 s, not the OS's 20 s
            client_kwargs={"timeout": httpx.Timeout(120.0, connect=3.0)},
        )
    raise ValueError(f"unknown llm '{spec}' (use ollama:<model>, fake, or leave empty)")


# ---------------------------------------------------------------- 3. agent
ROOM_SAID_RE = re.compile(r"(30[17])\s*호|(복도)")


def room_said(text: str) -> Optional[str]:
    """The room named in a 점검표 start ("307호 점검표 띄워줘" -> 307호, "복도 점검" -> 3층 복도)."""
    m = ROOM_SAID_RE.search(text or "")
    if not m:
        return None
    return f"{m.group(1)}호" if m.group(1) else "3층 복도"


class LangGraphAgent:
    def __init__(self, svc: Classroom, llm=None, llm_timeout: float = 20.0,
                 trace_path: Optional[str | Path] = None,
                 checklist: Optional[str | Path] = None):
        self.svc = svc
        self.llm = llm
        self.llm_timeout = llm_timeout     # past this the template answer is used (the demo never hangs)
        self.retry_after = 60.0            # after a failure, templates only for this long, then try again
        self._down_until = 0.0
        self.trace_path = self._resolve_trace_path(trace_path)
        self.tools = make_classroom_tools(svc)
        self._tool_map = {t.name: t for t in self.tools}
        self._tool_args = {t.name: [a for a in t.args if a != "config"] for t in self.tools}
        self._router = self._bind_format(llm, self._route_schema())
        self._tool_menu = "\n".join(
            f"- {t.name}({', '.join(self._tool_args[t.name])}): {t.description}" for t in self.tools)
        self.checklist: Optional[ck.Checklist] = None
        self.ck_path = Path(checklist or os.getenv("HC_CHECKLIST") or ck.DEFAULT)
        self.ck_default = self.ck_path
        self._ck_mtime = 0.0
        self._ck_fresh()
        self.ck_store = ck.Store(svc.db.conn)
        self.graph = self._build()

    # ------------------------------------------------------------ trace & LLM helpers
    def _resolve_trace_path(self, explicit: Optional[str | Path]) -> Optional[Path]:
        if explicit is not None:
            return Path(explicit) if str(explicit) else None
        env = os.getenv("HC_AGENT_TRACE")
        if env is not None:
            return Path(env) if env.strip() else None
        return None if _db_is_memory(self.svc.db) else DEFAULT_TRACE_PATH

    def _write_trace(self, entry: dict) -> None:
        if self.trace_path is None:
            return
        try:
            self.trace_path.parent.mkdir(parents=True, exist_ok=True)
            with self.trace_path.open("a", encoding="utf-8") as f:
                f.write(json.dumps(entry, ensure_ascii=False) + "\n")
        except OSError as e:
            log.warning("agent trace write failed: %s", e)

    @staticmethod
    def _trace(config: Optional[RunnableConfig]) -> Optional[dict]:
        return (config or {}).get("configurable", {}).get("trace")

    @classmethod
    def _mark(cls, config: Optional[RunnableConfig], node: str) -> Optional[dict]:
        tr = cls._trace(config)
        if tr is not None:
            tr["path"].append(node)
        return tr

    @staticmethod
    def _session(config: Optional[RunnableConfig]) -> Optional[Session]:
        return ((config or {}).get("configurable") or {}).get("session")

    @staticmethod
    def _is_ollama(llm) -> bool:
        return type(llm).__name__ == "ChatOllama"

    def _bind_format(self, llm, schema: dict):
        """Ollama fills the JSON schema exactly (constrained decoding); other models are only asked to."""
        if llm is None:
            return None
        return llm.bind(format=schema) if self._is_ollama(llm) else llm

    def _route_schema(self) -> dict:
        props: dict = {"for_me": {"type": "boolean"},
                       "tool": {"type": "string", "enum": [t.name for t in self.tools] + ["none"]}}
        for a in sorted({a for args in self._tool_args.values() for a in args}):
            props[a] = {"type": "string"}
        props["reply"] = {"type": "string"}
        return {"type": "object", "properties": props, "required": list(props)}

    @property
    def llm_name(self) -> str:
        if self.llm is None:
            return "none (template answers)"
        return f"{getattr(self.llm, 'model', type(self.llm).__name__)} @ {getattr(self.llm, 'base_url', '-')}"

    def _llm_up(self) -> bool:
        return self.llm is not None and time.monotonic() >= self._down_until

    def _llm_failed(self, e: Exception, tr: Optional[dict], t0: float) -> None:
        if tr is not None:
            tr["llm_ms"] = round((time.perf_counter() - t0) * 1000, 1)
            tr["status"] = "error"
            tr["error"] = (
                f"TimeoutError (>{self.llm_timeout}s)"
                if isinstance(e, asyncio.TimeoutError)
                else f"{type(e).__name__}: {e}"
            )
        if isinstance(e, asyncio.TimeoutError):            # slow, not down: try again next question
            log.warning("llm slower than %.1fs: fallback answer", self.llm_timeout)
            return
        # down (desktop off, Ollama quit): don't make every question wait for it
        self._down_until = time.monotonic() + self.retry_after
        log.warning("llm failed (%s: %s): fallback answers for %.0fs", type(e).__name__, e, self.retry_after)

    async def _invoke_llm(self, model, messages: list[BaseMessage], tr: Optional[dict],
                          record_ms: bool = True) -> tuple[Optional[str], float]:
        """Single timeout/error-guarded LLM invocation shared by routing, extract, and explain."""
        t0 = time.perf_counter()
        try:
            reply = await asyncio.wait_for(model.ainvoke(messages), self.llm_timeout)
        except Exception as e:                                                   # noqa: BLE001
            self._llm_failed(e, tr, t0)
            return None, 0.0
        elapsed_ms = round((time.perf_counter() - t0) * 1000, 1)
        if record_ms and tr is not None:
            tr["llm_ms"] = elapsed_ms
        return str(reply.content), elapsed_ms

    async def warmup(self) -> bool:
        """Load the model into VRAM once at server start, so the first question is not the slow one."""
        if self.llm is None:
            return False
        t0 = time.perf_counter()
        try:
            await asyncio.wait_for(self.llm.ainvoke([HumanMessage(content="안녕")]), 120)
        except Exception as e:                                                   # noqa: BLE001
            log.warning("LLM warmup failed after %.1fs (%s: %s): template answers, retrying every %.0fs",
                        time.perf_counter() - t0, type(e).__name__, e, self.retry_after)
            self._down_until = time.monotonic() + self.retry_after
            return False
        log.info("LLM warmup: %.1fs", time.perf_counter() - t0)
        return True

    # ------------------------------------------------------------ checklist lifecycle & rooms
    def _ck_fresh(self) -> None:
        """(Re)load the checklist when its file changed (the 점검표 등록 page saves it while we run)."""
        try:
            m = self.ck_path.stat().st_mtime
            if m == self._ck_mtime:
                return
            self.checklist = ck.Checklist.load(self.ck_path)
            if self._ck_mtime:
                log.info("점검표 다시 읽음: %s", self.ck_path.name)
            self._ck_mtime = m
        except (OSError, ValueError, KeyError) as e:
            if self.checklist is None or self._ck_mtime:
                log.warning("점검표 %s: %s (kept the last good one)", self.ck_path, e)
            self._ck_mtime = self._ck_mtime or -1.0

    @staticmethod
    def _starts(text: str) -> bool:
        return fastpath.checklist_start(text) is not None

    def _use(self, s: Optional[Session]) -> None:
        """The checklist of the room this session is in (one pair of glasses at a time, as in the demo)."""
        path = Path(s.ck_path) if s is not None and s.ck_path else self.ck_default
        if path != self.ck_path:
            self.ck_path, self._ck_mtime = path, 0.0
        self._ck_fresh()

    def _switch(self, s: Session, p: Path) -> None:
        """This session uses checklist file p from now on."""
        s.ck_path = None if p == self.ck_default else str(p)
        self._use(s)

    @staticmethod
    def room_checklist(room: str) -> Optional[Path]:
        """The checklist file whose "room" is this room (점검표 등록 sets it), or None."""
        for p in sorted(ck.CHECKLISTS.glob("*.json")):
            try:
                if json.loads(p.read_text(encoding="utf-8")).get("room") == room:
                    return p
            except (OSError, ValueError):
                continue
        return None

    def checklist_json(self) -> Optional[str]:
        """The checklist file as it is, for the glasses (their copy for spots and 끊김 점검)."""
        self._ck_fresh()
        try:
            return self.ck_path.read_text(encoding="utf-8") if self.checklist is not None else None
        except OSError:
            return None

    def enter(self, s: Session, room: str) -> tuple[list[Action], Optional[str]]:
        """Walked into a room: its checklist from now on (not in the middle of a run). -> (what to say, file)."""
        if not room or room == s.place:
            return [], None
        s.place = room
        if s.touring:
            return self._enter_touring(s, room)
        if s.checklist is not None:                 # finish (or stop) the open run first
            return [], None
        p = self.room_checklist(room)
        now = Path(s.ck_path) if s.ck_path else self.ck_default
        if p is None or p == now:                   # a room with none keeps the one you had
            return [], None
        self._switch(s, p)
        if self.checklist is None:
            return [], None
        say = f"{room}예요 · '점검표 시작'이라고 하면 {self.checklist.title}을 해요"
        return [Say(text=say)], self.checklist_json()

    def _enter_touring(self, s: Session, room: str) -> tuple[list[Action], Optional[str]]:
        """In a 점검 round, walked into another room: its own run of the checklist (the same items,
        recorded apart), shown now. The last room's run stays open for today (walk back to go on)."""
        p = self.room_checklist(room)
        s.checklist = None
        if p is not None:
            self._switch(s, p)
        else:
            self._use(s)
        if self.checklist is None:
            return [], None
        today = _today_start()
        if (self.ck_store.unfinished(self.checklist.id, since=today, room=room) is None
                and self.ck_store.finished_since(self.checklist.id, since=today, room=room) is not None):
            return [Say(text=f"{room}는 오늘 점검을 끝냈어요")], None
        say, acts = self._open_run(s)
        return [Say(text=say), *acts], self.checklist_json()

    def _open_run(self, s: Session, new: bool = False) -> tuple[str, list[Action]]:
        """Open (or go on with today's) run of the checklist in the room you are in."""
        cl, store, room = self.checklist, self.ck_store, s.place or ""
        run = None if new else store.unfinished(cl.id, since=_today_start(), room=room)
        s.checklist = run or store.start(cl.id, room=room)
        s.touring = True                                 # from now on a room you walk into opens its own
        res = store.results(s.checklist)
        cur = ck.next_item(cl, res, s.spot)
        done = sum(1 for i in cl.items if i.id in res)
        say = (f"{ck.head(cl, room)} 이어서 할게요 ({done}/{len(cl.items)})." if run
               else f"{ck.head(cl, room)} 시작: {len(cl.items)}개 항목.")
        acts: list[Action] = [ck.card(cl, res, room=room)]
        if cur:
            arrows: list[dict] = []
            say += f" {cur.name}부터 봐 주세요. {cur.ask}." + self._lead(s, cur, arrows)
            acts += [Arrow(**a) for a in arrows]
        return say, acts

    def _current(self, s: Optional[Session]) -> Optional[ck.Item]:
        if self.checklist is None or s is None or s.checklist is None:
            return None
        return ck.next_item(self.checklist, self.ck_store.results(s.checklist), s.spot)

    def _ck_kind(self, text: str, s: Optional[Session], overheard: bool = False) -> Optional[str]:
        """What an utterance is to the checklist: start | status | skip | finish | reading | None."""
        if self.checklist is None or s is None or not text:
            return None
        hit = fastpath.match(text)
        if hit and hit[0] in ("stop_all", "listen_off", "card_off", "where_am_i", "here_is", "qr_align"):
            return None                                  # "점검표 꺼" is not a start (it names 점검표)
        if s.checklist is None:
            return "start" if self._starts(text) and not overheard else None
        named = bool(self.checklist.mentions(text))
        if not overheard:
            if not named:
                for kind, pat in (("finish", ck.FINISH), ("skip", ck.SKIP), ("status", ck.STATUS)):
                    if pat.search(text):
                        return kind
            if self._starts(text):
                return "start"                           # while open: where it stands (or a new one)
        if overheard and not named and ck.FINISH.search(text):
            return "finish"                              # "점검 다 했어" needs no "홀로야" either
        rs = ck.parse(self.checklist, text, self._current(s))
        if overheard:
            # nobody called the glasses: only words about the items themselves count, not "괜찮아"
            return "reading" if any(r.value is not None or r.states or (named and r.heard) for r in rs) else None
        if any(r.heard for r in rs):
            return "reading"
        if named and (all(not r.rest for r in rs) or not (
                hit or COMMAND_RE.search(text) or any(re.search(p, text, re.IGNORECASE) for _, p in INTENTS))):
            return "reading"         # an item named alone (it is asked for), or with words the table lacks
        return None

    def claims(self, text: str, s: Session, overheard: bool = False) -> bool:
        """For the dispatcher: this goes to the checklist before Fast-Path's rules see it."""
        return self._ck_kind(WAKE_RE.sub("", text).strip(), s, overheard) is not None

    def near(self, s: Session, spot: str) -> list[Action]:
        """The glasses walked into a spot: what is checked there, asked now (nothing if none is left)."""
        s.spot = spot or None
        self._use(s)
        if self.checklist is None or s.checklist is None or not spot:
            return []
        res = self.ck_store.results(s.checklist)
        here = [i for i in self.checklist.items if i.id not in res and i.spot == spot]
        if not here:
            return []
        say = f"{spot}예요. {here[0].name}: {here[0].ask}."
        if len(here) > 1:
            say += " 여기서 " + ", ".join(i.name for i in here[1:]) + "도 봐 주세요."
        return [Say(text=say), ck.card(self.checklist, res, room=s.place or "")]

    # ------------------------------------------------------------ nodes: command / lookup / guard
    async def classify(self, st: AgentState, config: Optional[RunnableConfig] = None) -> dict:
        tr = self._mark(config, "classify")
        raw = st.get("text", "")
        text = WAKE_RE.sub("", raw).strip()

        def done(intent: str, **more) -> dict:
            if tr is not None:
                tr["intent"] = intent
            return {"intent": intent, "text": text, **more}

        if raw.strip() and not text:
            return done("wake", answer="네, 무엇을 도와드릴까요?")
        kind = self._ck_kind(text, self._session(config))
        if kind == "reading":
            return done("reading")
        if kind:
            return done("checklist", ck=kind)
        if COMMAND_RE.search(text):
            return done("command")
        for intent, pat in INTENTS:
            if re.search(pat, text, re.IGNORECASE):
                if intent == "slot_info" and not st.get("focus"):
                    continue                      # "이거" with nothing touched yet
                return done(intent)
        return done("chat")

    async def lookup(self, st: AgentState, config: Optional[RunnableConfig] = None) -> dict:
        self._mark(config, "lookup")
        db, intent = self.svc.db, st["intent"]
        if intent == "changes":
            rows = db.changes_since(_today_start())
            lines = [f"{r['asset_id']}: {r['from_slot'] or '?'} → {r['to_slot']}" for r in rows]
            return {"facts": {"오늘 바뀐 건수": len(rows), "목록": lines},
                    "actions": [Card(title="오늘 바뀐 자리", lines=lines or ["바뀐 게 없어요"]).model_dump()]}
        if intent == "check_needed":
            rows = db.assets_with_status("check_needed")
            acts = [Card(title="위치 확인 필요",
                         lines=[f"{r['asset_id']} (마지막: {r['last_slot']})" for r in rows] or ["없어요"]).model_dump()]
            acts += [Highlight(objectId=r["last_slot"], color="amber").model_dump() for r in rows if r["last_slot"]]
            return {"facts": {"확인 필요 대수": len(rows), "목록": [r["asset_id"] for r in rows]}, "actions": acts}
        if intent == "room_summary":
            slots = db.tracked_slots()
            registered = sum(1 for sid in slots if db.asset_at(sid) is not None)
            empty = len(slots) - registered
            check_needed = len(db.assets_with_status("check_needed"))
            room = f"{db.room}호" if db.room.isdigit() else db.room
            lines = [f"전체 자리: {len(slots)}대", f"등록된 PC: {registered}대"]
            if empty:
                lines.append(f"빈 자리: {empty}곳")
            if check_needed:
                lines.append(f"위치 확인 필요: {check_needed}대")
            return {
                "facts": {"강의실": room, "전체 자리": len(slots), "등록된 PC": registered,
                          "빈 자리": empty, "확인 필요": check_needed},
                "actions": [Card(title=f"{room} 현황", lines=lines).model_dump()],
            }
        # slot_info: what the registry says about the slot in focus
        slot = st["focus"]
        a = db.asset_at(slot)
        facts = {"자리": slot,
                 "등록된 PC": a["asset_id"] if a else None,
                 "재산번호": a["asset_no"] if a else None,
                 "상태": STATUS_KO.get(a["status"], a["status"]) if a else "비어 있음"}
        return {"facts": facts, "actions": []}

    def _build_tool_call(self, data: dict) -> dict:
        """Extract normalized tool call arguments from router JSON (handling swapped destination/name)."""
        tool = str(data.get("tool") or "none")
        args = {a: str(data.get(a) or "").strip() for a in self._tool_args.get(tool, [])}
        spare = [str(data.get(k) or "").strip() for k in ("destination", "name") if k not in args]
        for k in [k for k, v in args.items() if not v]:
            args[k] = next((v for v in spare if v), "")
        return {"name": tool, "args": {k: v for k, v in args.items() if v}, "id": "json"}

    async def llm_node(self, st: AgentState, config: Optional[RunnableConfig] = None) -> dict:
        tr = self._mark(config, "llm")
        question = HumanMessage(content=st.get("text", ""))
        intent = st.get("intent", "chat")
        facts = dict(st.get("facts") or {})
        use_tools = intent in TOOL_INTENTS
        sess = self._session(config)
        ctx = getattr(self.svc, "context", None)
        if sess is not None and sess.evac is not None and ctx is not None:
            # EvacuationGuide glasses: where the wearer is, the door checklist, what just happened
            facts["안경 상황"] = await asyncio.to_thread(ctx.describe, sess.evac or None)
        if use_tools:
            if st.get("focus") and "자리" not in facts:
                facts["보고 있는 자리"] = st["focus"]
            if self.svc.nav is not None:
                facts["갈 수 있는 곳"] = self.svc.nav.names()
            sess = self._session(config)
            if sess is not None and sess.pending:
                facts["확인 대기 중"] = "화면에 자리 변경 확인창이 떠 있음 (승인=accept, 거절/취소=cancel)"

        answer = None
        if self._llm_up():
            history = st.get("messages", [])[-MAX_HISTORY_MESSAGES:]
            system = SystemMessage(content=(ROUTER.format(tools=self._tool_menu, facts=facts)
                                            if use_tools else SYSTEM.format(facts=facts)))
            raw, elapsed_ms = await self._invoke_llm(self._router if use_tools else self.llm,
                                                     [system, *history, question], tr)
            if raw is not None:
                if use_tools:
                    data = json_object(raw)
                    if data is None:                         # ignored the format: take it as a plain answer
                        answer = subtitle(raw) or None
                    elif str(data.get("tool") or "none") != "none":
                        call = self._build_tool_call(data)
                        log.info("llm route %.0f ms: %s %s", elapsed_ms, call["name"], call["args"])
                        return {"tool_calls": [call], "answer": None}
                    else:
                        answer = subtitle(str(data.get("reply") or "")) or None
                        if intent == "chat" and (answer is None or data.get("for_me") is False):
                            log.info("llm route %.0f ms: none (ignored)", elapsed_ms)
                            if tr is not None:
                                tr["status"] = "ignored"
                            return {"answer": None, "tool_calls": [], "quiet": True}
                else:
                    answer = subtitle(raw) or None
                log.info("llm %.0f ms: %r", elapsed_ms, answer)

        if answer is None:                                   # no LLM, empty reply, or it was slow/down
            if intent in LOOKUP_INTENTS or self.llm is None:
                answer = self._template(intent, st.get("facts") or {})
                if tr is not None and tr["status"] == "ok":
                    tr["status"] = "template"
            else:
                answer = FALLBACK_SAY
                if tr is not None and tr["status"] == "ok":
                    tr["status"] = "fallback"
        return {"answer": answer, "tool_calls": [], "messages": [question, AIMessage(content=answer)]}

    def _check(self, name: str, args: dict, text: str, history: str,
               focus: Optional[str] = None) -> tuple[Optional[str], dict]:
        return check_tool_call(self._tool_args, name, args, text, history, focus)

    async def guard(self, st: AgentState, config: Optional[RunnableConfig] = None) -> dict:
        """Keep only the tool calls the words support; clean their arguments."""
        tr = self._mark(config, "guard")
        text = st.get("text", "")
        focus = st.get("focus")
        history = " ".join(str(m.content) for m in st.get("messages", [])[-MAX_HISTORY_MESSAGES:])
        kept, blocked = [], []
        for call in st.get("tool_calls") or []:
            name = call.get("name") or ""
            args = call.get("args") if isinstance(call.get("args"), dict) else {}
            why, clean = self._check(name, args, text, history, focus)
            if why:
                blocked.append({"name": name, "args": args, "why": why})
            else:
                kept.append({**call, "args": clean})
        if blocked:
            log.info("guard blocked %s on %r", [(b["name"], b["why"]) for b in blocked], text)
            if tr is not None:
                tr["blocked"] = tr.get("blocked", []) + blocked
        if kept:
            return {"tool_calls": kept}
        question = HumanMessage(content=text)
        if st.get("intent") == "chat" and all(b["why"] == "ungrounded" for b in blocked):
            if tr is not None:
                tr["status"] = "ignored"
            return {"tool_calls": [], "answer": None, "quiet": True}
        if tr is not None and tr["status"] == "ok":
            tr["status"] = "fallback"
        return {"tool_calls": [], "answer": FALLBACK_SAY,
                "messages": [question, AIMessage(content=FALLBACK_SAY)]}

    async def run_tools(self, st: AgentState, config: Optional[RunnableConfig] = None) -> dict:
        """Run the tool the router picked and the guard let through (one per utterance)."""
        tr = self._mark(config, "tools")
        collected: list[dict] = []
        called_desc: list[str] = []

        for call in st.get("tool_calls") or []:
            name = call.get("name") or ""
            args = call.get("args") or {}
            tool = self._tool_map.get(name)
            if tool is None:
                continue
            try:
                out = await tool.ainvoke(args, config=config)
            except Exception as e:                                               # noqa: BLE001
                log.warning("tool %s(%s) failed: %s: %s", name, args, type(e).__name__, e)
                if tr is not None:
                    tr["error"] = f"{name}: {type(e).__name__}: {e}"
                continue
            if isinstance(out, list):
                acts = [a for a in out if isinstance(a, dict)]
                collected.extend(acts)
                called_desc.append(f"{name}({', '.join(f'{k}={v!r}' for k, v in args.items())})")
                if tr is not None:
                    tr["tool_calls"].append({"name": name, "args": args})
                if any(a.get("kind") == "confirm" for a in acts):
                    break                                  # never chain anything after a Confirm prompt

        question = HumanMessage(content=st.get("text", ""))
        if not collected:
            if tr is not None and tr["status"] == "ok":
                tr["status"] = "fallback"
            return {"answer": FALLBACK_SAY, "tool_calls": [],
                    "messages": [question, AIMessage(content=FALLBACK_SAY)]}
        say_texts = [a["text"] for a in collected if a.get("kind") == "say" and a.get("text")]
        summary = f"[{', '.join(called_desc)}] " + (" ".join(say_texts) if say_texts else "실행했어요.")
        return {
            "actions": [*st.get("actions", []), *collected],
            "answer": None,
            "tool_calls": [],
            "messages": [question, AIMessage(content=summary)],
        }

    # ------------------------------------------------------------ nodes: checklist
    @staticmethod
    def _said_back(text: str, answer: str, actions: list[dict]) -> dict:
        return {"answer": answer, "actions": actions,
                "messages": [HumanMessage(content=text), AIMessage(content=answer)]}

    @staticmethod
    def _ask(item: ck.Item) -> str:
        return f"다음은 {item.name}. {item.ask}."

    @staticmethod
    def _lead(s: Session, item: Optional[ck.Item], acts: list[dict]) -> str:
        """An item checked somewhere else ("교탁"): a word saying where. No arrows: a checklist does
        not walk you anywhere unless you ask ("앞문 어디야")."""
        if item is None or not item.spot or item.spot == s.spot:
            return ""
        return f" ({item.spot})"

    def _finish(self, s: Session) -> tuple[str, list[dict]]:
        cl, run = self.checklist, s.checklist
        res = self.ck_store.results(run)
        self.ck_store.finish(run)
        s.checklist = None
        left = [i for i in cl.items if i.id not in res]
        flagged = sorted(((cl.by_id[k].name, r["grade"]) for k, r in res.items()
                          if r["grade"] in ("위험", "주의", "확인 필요")),
                         key=lambda x: -ck.RANK[x[1]])
        say = f"{cl.title} 끝: " + (ck.counts_text(ck.counts(res)) or "기록 없음")
        if left:
            say += f". 안 본 항목 {len(left)}개"
        if flagged:
            say += ". " + ", ".join(f"{n} {g}" for n, g in flagged[:3])
        if s.touring:
            say += ". 다른 방에 들어가면 그 방 점검표를 띄울게요"
        return say, [ck.card(cl, res, finished=True, room=s.place or "").model_dump()]

    async def checklist_node(self, st: AgentState, config: Optional[RunnableConfig] = None) -> dict:
        self._mark(config, "checklist")
        s, text, kind = self._session(config), st.get("text", ""), st.get("ck")
        want = fastpath.checklist_start(text) if kind == "start" and s.checklist is None else None
        if want:                                         # "배전반 점검" -> that checklist, wherever you are
            p = ck.CHECKLISTS / f"{want}.json"
            if p.exists():
                self._switch(s, p)
        said = room_said(text) if kind == "start" and s.checklist is None and not want else None
        if said:                                         # "307호 점검표": the glasses do not know where they are
            p = self.room_checklist(said)
            if p is not None:
                s.place = said
                self._switch(s, p)
        cl, store = self.checklist, self.ck_store
        if kind == "start" and (s.checklist is None or ck.NEW.search(text)):
            say, acts = self._open_run(s, new=bool(ck.NEW.search(text)))
            return self._said_back(text, say, [a.model_dump() for a in acts])
        if kind == "finish":
            say, acts = self._finish(s)
            return self._said_back(text, say, acts)
        res = store.results(s.checklist)
        cur = ck.next_item(cl, res, s.spot)
        if kind == "skip" and cur is not None:
            store.record(s.checklist, None, text, item=cur.id)
            res = store.results(s.checklist)
            nxt = ck.next_item(cl, res, s.spot)
            if nxt is None:
                say, acts = self._finish(s)
                return self._said_back(text, f"{cur.name} 건너뛸게요. {say}", acts)
            acts = [ck.card(cl, res, room=s.place or "").model_dump()]
            return self._said_back(text, f"{cur.name} 건너뛸게요. {self._ask(nxt)}" + self._lead(s, nxt, acts), acts)
        done = sum(1 for i in cl.items if i.id in res)
        say = (f"{len(cl.items)}개 중 {done}개 봤어요. 지금은 {cur.name}: {cur.ask}." if cur
               else "모든 항목을 봤어요. '점검표 끝'이라고 하면 정리할게요.")
        return self._said_back(text, say, [ck.card(cl, res, room=s.place or "").model_dump()])

    async def extract(self, st: AgentState, config: Optional[RunnableConfig] = None) -> dict:
        """Readings in the answer: the rule table first; the LLM only for words it does not know."""
        tr = self._mark(config, "extract")
        s, text = self._session(config), st.get("text", "")
        readings = ck.parse(self.checklist, text, self._current(s))
        if not readings:                                     # every item already answered
            return {"readings": [], "asks": [],
                    **self._said_back(text, "모든 항목을 봤어요. '점검표 끝'이라고 하면 정리할게요.", [])}
        out, asks = [], []
        for r in readings:
            item = self.checklist.by_id[r.item]
            if not r.heard and r.rest and self._llm_up():
                await self._llm_read(item, r, text, tr)
            if not r.heard and r.rest:
                r.symptom = r.rest                           # words the table does not know: a person checks
            if r.heard:
                out.append(r.to_dict())
            else:
                asks.append(item.id)                         # named, nothing said: ask for it
        return {"readings": out, "asks": asks}

    async def _llm_read(self, item: ck.Item, r: ck.Reading, text: str, tr: Optional[dict]) -> None:
        """Map words the rules did not know onto one of the item's states (or a symptom)."""
        names = [st.name for st in item.states] + ["기타"]
        schema = {"type": "object", "properties": {
            "state": {"type": "string", "enum": names},
            "value": {"type": ["number", "null"]},
            "symptom": {"type": "string"}}, "required": ["state", "value", "symptom"]}
        system = SystemMessage(content=EXTRACT.format(
            title=self.checklist.title, name=item.name, ask=item.ask,
            states=", ".join(names), unit=item.number.unit if item.number else "없음"))
        raw, _ = await self._invoke_llm(self._bind_format(self.llm, schema),
                                        [system, HumanMessage(content=text)], tr)
        if raw is None:
            return
        data = json_object(raw) or {}
        state, value = data.get("state"), data.get("value")
        # a number only if it was said ("스물여덟 도"): small models fill the field anyway
        if (item.number and isinstance(value, (int, float)) and not isinstance(value, bool)
                and item.number.valid[0] <= value <= item.number.valid[1]
                and any(abs(value - n) < 1e-6 for n in ck.spoken_numbers(text))):
            r.value = float(value)
        st = item.state(state)
        if st is not None and not (st.grade == "정상" and r.value is not None):   # a value said decides
            r.llm_state = state
        elif state == "기타" and r.value is None:
            r.symptom = subtitle(str(data.get("symptom") or ""), 1).rstrip(".") or r.rest
        if r.heard:
            r.source = "llm"
        log.info("llm read %s %r -> state=%s value=%s symptom=%s", item.id, text, r.llm_state, r.value, r.symptom)

    async def judge_node(self, st: AgentState, config: Optional[RunnableConfig] = None) -> dict:
        """Grades by the table, recorded for the report and for the next check's trend."""
        tr = self._mark(config, "judge")
        s, text = self._session(config), st.get("text", "")
        verdicts = []
        for d in st.get("readings") or []:
            r = ck.Reading.from_dict(d)
            item = self.checklist.by_id[r.item]
            v = ck.judge(item, r, self.ck_store.history(item.id, before_run=s.checklist))
            self.ck_store.record(s.checklist, v, text)
            verdicts.append(v.to_dict())
        if tr is not None:
            tr["verdicts"] = [{"item": v["item"], "grade": v["grade"], "source": v["source"]} for v in verdicts]
        return {"verdicts": verdicts}

    async def explain(self, st: AgentState, config: Optional[RunnableConfig] = None) -> dict:
        tr = self._mark(config, "explain")
        s, text = self._session(config), st.get("text", "")
        cl = self.checklist
        parts = []
        for v in st.get("verdicts") or []:
            if v["grade"] == "정상":
                parts.append(f"{v['name']} 정상.")
                continue
            why = await self._llm_explain(v, text, tr) if self._llm_up() else None
            parts.append(f"{v['name']} {v['measured']}, {v['grade']}. " + (why or ck.template(ck.Verdict(**v))))
        for item_id in st.get("asks") or []:
            item = cl.by_id[item_id]
            parts.append(f"{item.name}: {item.ask}.")
        res = self.ck_store.results(s.checklist)
        acts = [ck.card(cl, res, room=s.place or "").model_dump()]
        if not st.get("asks"):
            nxt = ck.next_item(cl, res, s.spot)
            if nxt is not None:
                parts.append(self._ask(nxt) + self._lead(s, nxt, acts))
            else:                                            # the last item: the summary, as the round does
                say, acts = self._finish(s)
                parts.append(say)
        return self._said_back(text, " ".join(p.strip() for p in parts if p.strip()), acts)

    async def _llm_explain(self, v: dict, text: str, tr: Optional[dict]) -> Optional[str]:
        """Why and what to do, in the model's words; None if it contradicts the verdict or invents numbers."""
        facts = {"항목": v["name"], "들은 말": text, "측정": v["measured"], "판정": v["grade"],
                 "근거": v["rule"], "조치": v["action"]}
        if v.get("trend"):
            facts["추세"] = v["trend"]
        if v.get("repeat"):
            facts["반복"] = v["repeat"]
        raw, _ = await self._invoke_llm(
            self.llm,
            [SystemMessage(content=EXPLAIN.format(facts=facts)),
             HumanMessage(content=f"{v['name']} 판정을 설명해 줘")],
            tr,
            record_ms=False,
        )
        if raw is None:
            return None
        out = subtitle(raw)
        numbers = r"\d+(?:\.\d+)?"
        known = set(re.findall(numbers, json.dumps(facts, ensure_ascii=False)))
        # "정상 범위보다 낮아요" and "주의하세요" are fine; "정상이에요" or "괜찮아요" for a 위험 is not
        other_grade = [g for g in ck.GRADES if g != v["grade"] and re.search(
            rf"(?<!비){g}\s*(?:이에요|입니다|이다|이야|예요|이네|으로|이라|이고|상태|해요|합니다|한\s*상태|[.,]|$)", out)]
        if v["grade"] != "정상" and re.search(r"괜찮|문제\s*(?:가|는)?\s*없|안전해", out):
            other_grade.append("괜찮")
        new_numbers = [n for n in re.findall(numbers, out) if n not in known]
        if not out or other_grade or new_numbers:
            log.info("explain rejected (%s): %r", other_grade or new_numbers or "empty", out)
            if tr is not None:
                tr["explain_rejected"] = out
            return None
        return out

    # ------------------------------------------------------------ output & fallback templates
    async def emit(self, st: AgentState, config: Optional[RunnableConfig] = None) -> dict:
        self._mark(config, "emit")
        actions = list(st.get("actions") or [])
        answer = st.get("answer")
        if answer:
            actions.append(Say(text=answer).model_dump())
        elif not actions and not st.get("quiet"):
            actions.append(Say(text=FALLBACK_SAY).model_dump())
        return {"actions": actions}

    @staticmethod
    def _template(intent: str, f: dict) -> str:
        if intent == "changes":
            return f"오늘 {f['오늘 바뀐 건수']}건 바뀌었어요"
        if intent == "check_needed":
            return f"확인이 필요한 PC는 {f['확인 필요 대수']}대예요"
        if intent == "room_summary":
            msg = f"{f['강의실']}에는 총 {f['전체 자리']}자리 중 {f['등록된 PC']}대가 등록돼 있어요"
            if f.get("확인 필요"):
                msg += f". 위치 확인이 필요한 PC는 {f['확인 필요']}대예요"
            return msg
        if intent == "slot_info":
            if not f.get("등록된 PC"):
                return f"{f['자리']} 자리에는 등록된 PC가 없어요"
            return f"{f['자리']}에는 {f['등록된 PC']}(재산번호 {f['재산번호']})가 등록돼 있고, 상태는 {f['상태']}이에요"
        return "LLM이 아직 연결되지 않아서 그 질문엔 답할 수 없어요"

    # ------------------------------------------------------------ 4. graph
    def _build(self):
        g = StateGraph(AgentState)
        for name, fn in (
            ("classify", self.classify),
            ("lookup", self.lookup),
            ("llm", self.llm_node),
            ("guard", self.guard),
            ("tools", self.run_tools),
            ("checklist", self.checklist_node),
            ("extract", self.extract),
            ("judge", self.judge_node),
            ("explain", self.explain),
            ("emit", self.emit),
        ):
            g.add_node(name, fn)
        g.add_edge(START, "classify")

        def after_classify(st: AgentState) -> str:
            intent = st["intent"]
            if intent == "wake":
                return "emit"              # bare wake word: answered without the LLM
            if intent == "checklist":
                return "checklist"
            if intent == "reading":
                return "extract"
            return "lookup" if intent in LOOKUP_INTENTS else "llm"   # DB facts first, then the LLM

        g.add_conditional_edges("classify", after_classify,
                                {"lookup": "lookup", "llm": "llm", "emit": "emit",
                                 "checklist": "checklist", "extract": "extract"})
        g.add_edge("lookup", "llm")
        g.add_conditional_edges("llm", lambda st: "guard" if st.get("tool_calls") else "emit",
                                {"guard": "guard", "emit": "emit"})
        g.add_conditional_edges("guard", lambda st: "tools" if st.get("tool_calls") else "emit",
                                {"tools": "tools", "emit": "emit"})
        g.add_edge("tools", "emit")
        g.add_edge("checklist", "emit")
        g.add_conditional_edges("extract", lambda st: "judge" if st.get("readings") else
                                ("explain" if st.get("asks") else "emit"),
                                {"judge": "judge", "explain": "explain", "emit": "emit"})
        g.add_edge("judge", "explain")
        g.add_edge("explain", "emit")
        g.add_edge("emit", END)
        return g.compile(checkpointer=MemorySaver())

    # ------------------------------------------------------------ agent slot contract
    async def run(self, text: str, s: Session) -> list[Action]:
        # per-turn fields are reset; only `messages` carries over (checkpointer)
        self._use(s)
        t0 = time.perf_counter()
        trace = {"intent": None, "path": [], "tool_calls": [], "llm_ms": None, "status": "ok", "error": None}
        try:
            out = await self.graph.ainvoke(
                {"text": text, "focus": s.last_slot, "facts": {}, "actions": [], "tool_calls": [], "answer": None,
                 "ck": None, "readings": [], "asks": [], "verdicts": [], "quiet": False},
                {"configurable": {"thread_id": s.sid, "session": s, "trace": trace}, "recursion_limit": 12},
            )
            actions = out["actions"]       # app.py validates these with actions_adapter
        except Exception as e:                                                   # noqa: BLE001
            log.warning("agent graph failed (%s: %s)", type(e).__name__, e)
            trace["status"] = "error"
            trace["error"] = f"{type(e).__name__}: {e}"
            actions = [Say(text=FALLBACK_SAY).model_dump()]
        self._write_trace({
            "ts": dt.datetime.now().isoformat(timespec="seconds"),
            "sid": s.sid,
            "room": s.room,
            "focus": s.last_slot,
            "llm": self.llm_name,
            "text": text,
            "intent": trace["intent"],
            "path": trace["path"],
            "tool_calls": trace["tool_calls"],
            "blocked": trace.get("blocked", []),
            "verdicts": trace.get("verdicts", []),
            "llm_ms": trace["llm_ms"],
            "total_ms": round((time.perf_counter() - t0) * 1000, 1),
            "status": trace["status"],
            "error": trace["error"],
            "actions": actions,
        })
        return actions
