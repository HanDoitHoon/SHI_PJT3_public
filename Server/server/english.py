"""English mode (a session with lang "en"), all from rules/english.json.

In:  nothing is translated. The rules themselves know the English words: rules/commands.json for
     commands, `checklists` here for answers to a checklist (server/checklist.py reads them next
     to the Korean ones). "not off" read as "off" would turn a check around; a rule can be tested.
Out: the server keeps thinking and recording in Korean (the report stays Korean); only what goes to
     the glasses is put into English, here, right before it is sent (app.Dispatcher.handle).
"""
from __future__ import annotations

import json
import logging
import re
from functools import lru_cache
from pathlib import Path
from typing import Optional

from .protocol import Action, Card, Confirm, Say

log = logging.getLogger(__name__)
TABLE = Path(__file__).resolve().parents[1] / "rules" / "english.json"
HANGUL = re.compile(r"[가-힣]")
_SENTENCE = re.compile(r"(?<=[.!?])\s+")

# a word that turns the next one around ("isn't off", "forgot to lock"); not any word ending in "nt" ("front")
AUX_NOT = r"\b(?:is|are|was|were|do|does|did|have|has|had|could|would|should|wo|ca)n['’]?t\b"
NOT = rf"(?:\bnot\b|\bnever\b|\bcannot\b|\bforgot\b|\bfailed\b|{AUX_NOT})"
GAP = r"[^,.!?;]{0,25}?"

_NUMBERS = {w: str(i) for i, w in enumerate(
    "one two three four five six seven eight nine ten eleven twelve".split(), 1)}
_ORDINALS = {"first": "1", "second": "2", "third": "3", "fourth": "4", "fifth": "5"}


def _patterns(d: dict, say) -> list[str]:
    """"@off" = the shared list of that name; {not} and {gap} filled in."""
    pats = d["say"][say[1:]] if isinstance(say, str) else say
    return [p.replace("{not}", NOT).replace("{gap}", GAP) for p in pats]


@lru_cache(maxsize=1)
def table() -> dict:
    d = json.loads(TABLE.read_text(encoding="utf-8"))
    for cl in d["checklists"].values():
        for it in cl["items"].values():
            it["states"] = {k: {**st, "say": _patterns(d, st["say"])} for k, st in it["states"].items()}
        d["terms"].update(cl.get("spots", {}))
    d["sentences"] = [(re.compile(p), r) for p, r in d["sentences"]]
    d["places"] = [(re.compile(p, re.IGNORECASE), ko) for p, ko in d["places"]]
    return d


def checklist_words(checklist_id: str) -> dict:
    """item id -> {name, ask, aliases, states, action} in English, for this checklist ({}: Korean only)."""
    return table()["checklists"].get(checklist_id, {}).get("items", {})


# ---------------------------------------------------------------- in: numbers and names of places
def digits(text: str) -> str:
    """"PC five" -> "PC 5": Whisper writes small numbers as words."""
    return re.sub(rf"\b(pc|seat|computer|desk|room|number)\s+({'|'.join(_NUMBERS)})\b",
                  lambda m: f"{m.group(1)} {_NUMBERS[m.group(2).lower()]}", text, flags=re.IGNORECASE)


def place_ko(name: str) -> Optional[str]:
    """"room 301" -> "301호", "the restroom on the 4th floor" -> "4층 화장실"; None = not a place we know."""
    floor = re.search(rf"\b(\d|{'|'.join(_ORDINALS)})(?:st|nd|rd|th)?\s+floor\b|\bfloor\s+(\d)\b", name, re.IGNORECASE)
    up = ""
    if floor:
        n = (floor.group(1) or floor.group(2)).lower()
        up = f"{_ORDINALS.get(n, n)}층"
        name = name[:floor.start()] + name[floor.end():]
    room = re.search(r"\b(\d{3})\b", name)
    where = f"{room.group(1)}호" if room else next((ko for pat, ko in table()["places"] if pat.search(name)), "")
    return " ".join(x for x in (up, where) if x) or None


# ---------------------------------------------------------------- out: what the glasses show
@lru_cache(maxsize=1)
def _names() -> dict[str, str]:
    """Korean titles, names, questions and actions of the checklists -> English."""
    from . import checklist as ck
    out: dict[str, str] = {}
    for cid, en in table()["checklists"].items():
        try:
            d = json.loads((ck.CHECKLISTS / f"{cid}.json").read_text(encoding="utf-8"))
        except (OSError, ValueError):
            continue
        out[d["title"]] = en["title"]
        for it in d["items"]:
            e = en["items"].get(it["id"])
            if e:
                out[it["name"]], out[it["ask"]] = e["name"], e["ask"]
                out.update({ko: e["action"][g] for g, ko in it.get("action", {}).items() if g in e.get("action", {})})
    return out


def line(text: str) -> str:
    """One sentence, a line of a card, a question, a title: whole sentences first, then the words left."""
    for pat, rep in table()["sentences"]:
        text = pat.sub(rep, text)
    if not HANGUL.search(text):
        return text
    words = {**table()["terms"], **_names()}
    for ko in sorted(words, key=len, reverse=True):
        text = text.replace(ko, words[ko])
    text = re.sub(r"(\d{3})호", r"Room \1", text)
    return re.sub(r"(\d+)번 PC", r"PC \1", text)


def unknown(en: str) -> bool:
    """Still Korean, more than a name or two in it: the table does not know this sentence."""
    return len(HANGUL.findall(en)) > len(re.findall(r"[A-Za-z]", en))


async def say(text: str, llm=None) -> str:
    """A spoken line, sentence by sentence. One the table does not know (the LLM wrote it) goes to the
    LLM (llm: async Korean -> English or None); without one it is left out."""
    out = []
    for ko in _SENTENCE.split(text):
        en: Optional[str] = line(ko)
        if unknown(en):
            log.info("no English for %r", ko)
            en = (await llm(ko)) if llm else None
            # it may not bring numbers of its own, and must be English
            if en and (HANGUL.search(en) or set(re.findall(r"\d+", en)) - set(re.findall(r"\d+", ko))):
                log.info("translation dropped: %r", en)
                en = None
        if en:
            out.append(en)
    return " ".join(out) or "Sorry, I can't say that in English yet."


async def actions(acts: list[Action], llm=None) -> list[Action]:
    """The same actions with their words in English. Names the glasses look up (arrow.to) stay Korean."""
    out: list[Action] = []
    for a in acts:
        if isinstance(a, Say):
            a = a.model_copy(update={"text": await say(a.text, llm)})
        elif isinstance(a, Card):
            a = a.model_copy(update={"title": line(a.title), "lines": [line(x) for x in a.lines]})
        elif isinstance(a, Confirm):
            a = a.model_copy(update={"question": line(a.question)})
        out.append(a)
    return out


def checklist_file(text: str) -> str:
    """The checklist the glasses keep (buttons while offline): names and questions in English. Ids, grades
    and spot names stay, the glasses send them back."""
    d = json.loads(text)
    en = table()["checklists"].get(d.get("id"))
    if not en:
        return text
    d["title"] = en["title"]
    for it in d["items"]:
        e = en["items"].get(it["id"])
        if e:
            it["name"], it["ask"] = e["name"], e["ask"]
    return json.dumps(d, ensure_ascii=False)
