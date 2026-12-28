"""Fast-Path: fixed phrases handled by rules, no LLM.
Returns actions, or None to hand the utterance to the agent."""
from __future__ import annotations

import json
import logging
import re
from pathlib import Path
from typing import Callable, Optional

from . import english
from .protocol import Action, Command, Say
from .service import Classroom, Session

Handler = Callable[[Classroom, Session], list[Action]]
log = logging.getLogger(__name__)

# "홀로야" (and how Whisper hears it): the wake word, one pattern for the gate (app) and the agent
WAKE_RE = re.compile(r"^\s*(?:(?:헤이|hey|hi)[\s,]*)?(?:(?:홀로|올로|홀루|홀러|헐로)\s*(?:야|아|이야|님|씨|에|여)?"
                     r"|(?:holo|hollow|hollo|halo|holla|hola)(?![a-z]))(?:[\s,.:!?~]+|$)", re.IGNORECASE)



def wake_lang(text: str) -> Optional[str]:
    """The language the wake word asks for: "홀로야" -> ko, "Hey Holo" -> en (also when Whisper writes it
    "헤이 홀로"); None without one."""
    m = WAKE_RE.match(text)
    if not m:
        return None
    name = m.group().strip(" \t,.:!?~").lower()
    if re.match(r"헤이|hey|hi\b", name):
        return "ko" if re.search(r"[가-힣]\s*(?:야|아|이야|님|씨|에|여)$", name) else "en"      # "헤이 홀로야"
    return "ko" if re.search(r"[가-힣]", text) else "en"                    # "Holo, 화장실 어디야" is Korean


# 길 안내 phrases (the place name is whatever comes before the verb)
SAVE_RE = re.compile(r"(여기|이\s*곳|지금\s*(위치|자리)|현재\s*위치)\s*(?:를|을)?\s*(.+?)\s*(?:으로|로)\s*(저장|기억)")
PC_RE = re.compile(
    r"(?:(\d+)\s*(?:번|분)?\s*(?:PC|피씨|피시|컴퓨터|자리)|(?:PC|피씨|피시|컴퓨터)\s*(\d+)\s*(?:번|분)?)"
    r"\s*(?:은|는|이|가|을|를|로|으로|쪽|쪽으로)?\s*(?:어디|어딘|어딨|찾|위치|가는|안내|데려)"
    r"|\b(?:where|find|take|bring|guide|lead|show|way|go|get|directions)\b[^.?!]{0,25}?"
    r"\b(?:pc|computer|seat|desk)\s*(?:number|no\.?|#)?\s*(\d{1,3})\b",
    re.IGNORECASE,
)


def _pc_dest(text: str) -> str:
    m = PC_RE.search(text)
    num = int(next(g for g in m.groups() if g))
    return f"{num}번 PC"


_GO_KO = (r"(어디\s*로\s*가|어디\s*(야|예요|에요|있|에\s*있)|어딨|어딘지|가는\s*(길|법|방법)|가\s*려면|어떻게\s*가|가고\s*싶|가자|가\s*줘|가\s*주세요|데려|길\s*(알려|안내)|안내\s*해|찾아\s*가)")
# the place comes after the verb: "take me to room 301", "where is the restroom"
_GO_EN = (r"\b(?P<asks>(?:take|bring|guide|lead|walk)\s+(?:me|us)\s+(?:back\s+)?to"
          r"|(?:(?:show|tell|give)\s+(?:me|us)\s+)?(?:the\s+)?(?:way|route|directions)\s+to|navigate\s+to)\s+(?P<to>[^?.!,]+)"
          r"|\b(?:where(?:['’]?s|\s+is|\s+are)|how\s+(?:do|can|should)\s+(?:i|we)\s+(?:get|go)\s+to"
          r"|(?:i|we)\s+(?:want|need|have)\s+to\s+(?:go|get)\s+to|go\s+to)\s+(?P<at>[^?.!,]+)")
GO_RE = re.compile(f"{_GO_KO}|{_GO_EN}", re.IGNORECASE)
# Everyday non-destination words ("집에 가고 싶다", "밖으로 나가려면 어디로 가") that nav_go should
# leave to the LLM instead of launching route guidance.
_CASUAL_DEST = {"", "집", "밖", "바깥", "밥", "점심", "저녁", "커피", "퇴근", "여기", "거기", "저기"}


def _is_casual_nav(text: str) -> bool:
    m = GO_RE.search(text)
    if m and (m["to"] or m["at"]):                # "where is my phone": no place on the map, so not a way to go
        return not m["asks"] and english.place_ko(m["at"]) is None
    d = destination(text)
    if d in _CASUAL_DEST:
        return True
    if re.search(r"(?:^|\s)(?:집|밖|바깥)(?:으로|로|에|\s|$)", d):
        return True
    return False


def destination(text: str) -> str:
    """ "301호 가는 길 알려줘" -> "301호", "여기서 307호로 안내해줘" -> "307호" """
    m = GO_RE.search(text)
    if m and (m["to"] or m["at"]):
        name = m["to"] or m["at"]
        return english.place_ko(name) or re.sub(r"^\s*the\s+|\s+please\s*$", "", name, flags=re.IGNORECASE).strip()
    head = text[:m.start()] if m else text
    head = WAKE_RE.sub("", head)                                          # the wake word
    head = re.sub(r"^\s*(여기서|지금|나|저)\s*", "", head)
    head = re.sub(r"\s*(으로|로|에|까지|에게)\s*$", "", head.strip())
    return head.strip(" .,?!")


HERE_RE = re.compile(r"(30[17])\s*호|room\s*(30[17])|(복도|corridor|hallway)", re.I)


def _here_is(text: str) -> list[Action]:
    """"여기 복도야": where the speaker says they are; the glasses move the room frame to agree."""
    m = HERE_RE.search(text or "")
    if not m:
        return [Say(text="301호, 복도, 307호 중에 말해 주세요")]
    place = f"{m.group(1) or m.group(2)}호" if (m.group(1) or m.group(2)) else "3층 복도"
    return [Command(cmd="here_is", arg=place)]


def _cmd(cmd: str, say: Optional[str] = None, arg: Optional[str] = None) -> Callable[[Classroom, Session], list[Action]]:
    def run(c: Classroom, s: Session) -> list[Action]:
        acts: list[Action] = [Command(cmd=cmd, arg=arg)]
        if say:
            acts.append(Say(text=say))
        return acts
    return run


def _stop_all(c: Classroom, s: Session) -> list[Action]:
    c.cancel(s)                                   # drop any open question (its "취소했어요" is not said)
    s.touring = False                             # and the 점검표 round: rooms no longer open their checklist
    route_off = c.stop_navigation(s)[0]           # the empty arrow clears the route line
    return [Command(cmd="cancel"), Command(cmd="card_off"), route_off, Say(text="멈췄어요")]


# what each action does (the words that trigger them are in rules/commands.json, edited on the dashboard)
HANDLERS: dict[str, Handler] = {
    "stop_all": lambda c, s: _stop_all(c, s),
    "listen_off": _cmd("listen_off", "항상 듣기를 껐어요. 앱을 다시 켜면 다시 들어요"),
    "card_off": _cmd("card_off", "닫았어요"),
    # "기록해줘" ... "기록 종료": the dispatcher runs these first (server/memo.py), before any other rule
    "memo_start": lambda c, s: [],
    "memo_end": lambda c, s: [],
    "here_is": lambda c, s: _here_is(s.last_text),
    "qr_align": _cmd("qr_align"),          # the pinned card goes; the run stays open
    # "내 위치 어디야": the glasses know where they are (lined up on the twin): they show it
    "where_am_i": _cmd("where"),
    # "재산표 읽어줘" / "태그 찍어": the dispatcher takes a photo and reads it (vision)
    "read_tag": lambda c, s: [Say(text="재산표 판독은 서버 카메라가 있어야 해요")],
    "nav_save": lambda c, s: c.save_place(s, SAVE_RE.search(s.last_text).group(3)),
    "nav_stop": lambda c, s: c.stop_navigation(s),
    "nav_exit": lambda c, s: c.navigate_exit(s),
    "nav_places": lambda c, s: c.places(s),
    "relocate_here": lambda c, s: c.relocate_here(s),
    "accept": lambda c, s: c.accept(s),
    "cancel": lambda c, s: [Command(cmd="cancel"), *c.cancel(s)],   # also closes the question on the glasses
    "show_home": lambda c, s: c.show_home(s),
    "info": lambda c, s: c.info(s),
    # "이거 확인해줘": the glasses know which monitor you look at; they send its photo (mode look)
    "look": _cmd("look", "볼게요"),
    "nav_pc": lambda c, s: c.navigate(s, _pc_dest(s.last_text)),
    "nav_go": lambda c, s: c.navigate(s, destination(s.last_text)),
}


def _lang(arg: Optional[str]) -> Callable[[Classroom, Session], list[Action]]:
    """"영어로 바꿔" / "Korean, please": what is heard and shown from now on (the glasses keep it)."""
    def run(c: Classroom, s: Session) -> list[Action]:
        s.lang = "en" if arg == "en" else "ko"
        return [Command(cmd="lang", arg=s.lang), Say(text="영어로 할게요" if s.lang == "en" else "한국어로 할게요")]
    return run


# actions a command added on the dashboard can use, with its `arg`
ARG_ACTIONS = {
    "lang": _lang,
    "say": lambda arg: (lambda c, s: [Say(text=arg or "")]),
    "go": lambda arg: (lambda c, s: c.navigate(s, arg)),
}
# fixed commands pull a value out of the words with their own pattern: that pattern stays as written here
FIXED = {"nav_save": SAVE_RE, "nav_pc": PC_RE, "nav_go": GO_RE}
COMMANDS = Path(__file__).resolve().parents[1] / "rules" / "commands.json"


def phrase_re(phrase: str) -> str:
    """A plain phrase as a pattern: spaces anywhere ("탕비실 가자" = "탕비실가자")."""
    chars = [re.escape(ch) for ch in phrase if not ch.isspace()]
    return r"\s*".join(chars)


def compile_command(d: dict) -> Optional[re.Pattern]:
    if d.get("fixed") and d.get("action") in FIXED:
        return FIXED[d["action"]]
    parts = [p for p in d.get("patterns") or [] if p] + [phrase_re(p) for p in d.get("phrases") or [] if p.strip()]
    return re.compile("|".join(f"(?:{p})" for p in parts), re.IGNORECASE) if parts else None


_cache: dict = {"mtime": None, "rules": [], "checklist": []}


def _load() -> dict:
    """rules/commands.json, read again when it changed (the dashboard saves it while the server runs)."""
    try:
        m = COMMANDS.stat().st_mtime
    except OSError:
        m = -1.0
    if m == _cache["mtime"]:
        return _cache
    try:
        doc = json.loads(COMMANDS.read_text(encoding="utf-8"))
        rules, starts = [], []
        for d in doc.get("commands", []):
            if d.get("off"):
                continue
            pat = compile_command(d)
            if pat is None:
                continue
            act = d.get("action")
            if act == "checklist":                  # the agent starts it (lg_agent); listed apart
                starts.append((pat, d.get("arg") or ""))
            elif act in HANDLERS:
                rules.append((d["id"], pat, HANDLERS[act]))
            elif act in ARG_ACTIONS:
                rules.append((d["id"], pat, ARG_ACTIONS[act](d.get("arg"))))
        _cache.update(mtime=m, rules=rules, checklist=starts)
        if _cache.get("loaded"):
            log.info("명령어 목록 다시 읽음: %d개", len(rules) + len(starts))
        _cache["loaded"] = True
    except (OSError, ValueError, re.error, KeyError) as e:
        log.warning("명령어 목록 %s: %s (kept the last good one)", COMMANDS, e)
        _cache["mtime"] = m
    return _cache


def rules() -> list[tuple[str, re.Pattern, Handler]]:
    """In order: the first match wins."""
    return _load()["rules"]


def checklist_start(text: str) -> Optional[str]:
    """A 점검표 start: "" = the room's checklist, an id = that one; None = not a start."""
    for pat, arg in _load()["checklist"]:
        if pat.search(text):
            return arg
    return None


def find(name: str, text: str) -> Optional[re.Match]:
    """Where that command's words are in the text (rules/commands.json), None when they are not."""
    return next((m for n, pat, _ in rules() if n == name and (m := pat.search(text))), None)


def match_heard(text: str) -> Optional[tuple[str, Handler]]:
    """match() on speech as heard, "홀로야" and all (the measurement tools: the server strips it first)."""
    return match(WAKE_RE.sub("", text, count=1).strip())


def match(text: str) -> Optional[tuple[str, Handler]]:
    for name, pat, fn in rules():
        if pat.search(text):
            if name == "nav_go" and _is_casual_nav(text):
                continue
            return name, fn
    return None
