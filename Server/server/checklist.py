"""Voice checklist and its judge (점검표 판정).

Who decides what:
  * the rule table (checklists/*.json) holds, per item, its normal range or its states, what to
    do about it, and whether a slow drift over past checks matters (trend)
  * code reads the answer (parse) and decides the grade (judge): the same words always get the
    same grade, and every grade can be traced back to one line of the table
  * the LLM (lg_agent) only helps with words the rules could not read, by picking one of that
    item's own states; it can make a grade worse but never "정상"; and it explains a verdict the
    code already made

Grades, mildest first: 정상 < 확인 필요 (could not judge: a person looks) < 주의 < 위험.
"""
from __future__ import annotations

import json
import datetime as dt
import re
import sqlite3
import time
from dataclasses import asdict, dataclass, field
from pathlib import Path
from typing import Optional

from . import english as en
from .protocol import Card

GRADES = ("정상", "확인 필요", "주의", "위험")
RANK = {g: i for i, g in enumerate(GRADES)}
SKIPPED = "건너뜀"
CHECKLISTS = Path(__file__).resolve().parents[1] / "checklists"
DEFAULT = CHECKLISTS / "dt_closing.json"           # 마감 점검 (the demo)
FACILITY = CHECKLISTS / "dt_classroom.json"        # 시설 점검 (tests and tools/eval_agent.py)

DEFAULT_ACTION = {"확인 필요": "직접 다시 보고 상태를 말해 주세요",
                  "주의": "관리 담당자에게 알려 주세요",
                  "위험": "바로 관리 담당자에게 알리세요"}


def worst(grades) -> Optional[str]:
    grades = [g for g in grades if g in RANK]
    return max(grades, key=RANK.__getitem__) if grades else None


# ---------------------------------------------------------------- words said about anything
# checked around each item's own states (which come first: they are more specific)
DANGER = re.compile(r"탄\s*냄새|타는\s*냄새|탄내|연기|불꽃|스파크|그을|누전|감전|불\s*(?:이\s*)?(?:났|붙)")
GOOD = re.compile(r"이상\s*(?:이|은)?\s*없|이상\s*무|문제\s*(?:가|는)?\s*없|괜찮|(?<!비)정상|양호|멀쩡")
BAD = re.compile(r"비정상|고장|이상\s*(?:해|하|있|한|함)|문제\s*(?:가|는)?\s*있|불량|망가|먹통")
# "소리 안 나", "먼지 없어", "고장 안 났어": a bad word taken back by what follows it
NEGATED = re.compile(r"^[^,.!?]{0,6}?(?:없|아니|안\s*(?:나|났|보|들|해|했|돼|됐|되|생|새))")

# controls: what to do with the checklist itself
FINISH = re.compile(r"(?:체크\s*리스트|점검\s*표|점검)\s*(?:을|은|는|이)?\s*(?:다\s*)?(?:끝|마쳐|마치|마칠|종료|완료|닫|그만)"
                    r"|다\s*(?:했|봤|끝났)|여기까지"
                    r"|\b(?:finish|end|close|stop|complete)\b.{0,15}\b(?:check\s*list|inspection|checks?)\b"
                    r"|\b(?:check\s*list|inspection)\b.{0,10}\b(?:done|finished|complete|over)\b"
                    r"|\b(?:i['’]?m|we['’]?re|all)\s+(?:done|finished)\b", re.IGNORECASE)
STATUS = re.compile(r"남은|몇\s*개|어디까지|현황|진행\s*(?:상황|률)|뭐\s*(?:남|했)|안\s*한\s*(?:거|것|항목)|목록"
                    r"|\bwhat(?:['’]?s|\s+is)\s+(?:left|next)\b|\bhow\s+many\b|\bremaining\b|\bprogress\b", re.IGNORECASE)
SKIP = re.compile(r"건너\s*뛰|넘어가|넘겨|패스|스킵|나중에|^\W*다음\s*(?:거|것|항목|꺼)?\s*(?:으로|로)?\W*$"
                  r"|\bskip\b|^\W*pass\b|\blater\b|^\W*next(?:\s+(?:one|item))?\W*$", re.IGNORECASE)
NEW = re.compile(r"새로|처음부터|다시\s*시작|\bstart\s+over\b|\brestart\b|\bfrom\s+the\s+(?:start|beginning)\b", re.IGNORECASE)

# The same in English. What was found is kept under its Korean name: the records and the report are Korean.
# A bare "okay" or "no problem" only says "I heard you": it is not a good result.
_EN_FINE = r"(?:fine|okay|ok|good|normal|clear|working|right)"
NOT_GOOD_EN = re.compile(rf"{en.NOT}\s+(?:\w+\s+){{0,2}}{_EN_FINE}\b", re.IGNORECASE)
GOOD_EN = re.compile(rf"(?:\b(?:is|are|looks?|all|everything|seems?)|['’]s|['’]re|\x00)\s+(?:\w+\s+){{0,2}}{_EN_FINE}\b"
                     r"|\bnormal\b|\bno\s+(?:problems|issues)\b|\bno\s+(?:problem|issue)\s+(?:with|here|there|found|at)\b"
                     r"|\bnothing\s+(?:is\s+)?(?:wrong|unusual)\b", re.IGNORECASE)
DANGER_EN = [(re.compile(p, re.IGNORECASE), ko) for p, ko in (
    (r"\b(?:burning|burnt|burned)\s+smell\b|\bsmell\w*\s+(?:like\s+)?(?:\w+\s+){0,2}(?:burn\w*|smoke)\b", "탄 냄새"),
    (r"\bsmok(?:e|y|ing)\b", "연기"),
    (r"\b(?:on\s+)?fire\b(?!\s*(?:extinguisher|door|alarm|exit|hydrant|escape|drill))|\bflames?\b|\bburn(?:ing|t)\b", "화재"),
    (r"\bspark(?:s|ing)?\b", "스파크"),
    (r"\belectric(?:al)?\s+shock\b|\b(?:got|gets?)\s+shocked\b", "감전"),
    (r"\bshort\s+circuit\w*\b", "누전"))]
BAD_EN = [(re.compile(p, re.IGNORECASE), ko) for p, ko in (
    (r"\b(?:broken|damaged|faulty|cracked|out\s+of\s+order)\b", "고장"),
    (r"\bleak(?:s|ing|ed)?\b", "누수"),
    (r"\b(?:problems?|issues?|wrong|abnormal|weird|strange)\b", "이상 있음"))]
# taken back by what comes before: "no smoke", "none of the lights are on"; "no they are on" is not that
NEGATED_EN = re.compile(r"(?:\bno\s+(?!(?:the|it|they|we|i|one|that|this|there|some|all|still|actually|sorry|wait)\b)(?:[\w\x00]+\s+){0,2}"
                        rf"|(?:\bnot|\bnever|\bwithout|{en.AUX_NOT})\s+(?:[\w\x00]+\s+){{0,3}}"
                        r"|\b(?:none|nothing|nobody|neither)\s+(?:[\w\x00]+\s+){0,4})$", re.IGNORECASE)
UNSURE_EN = re.compile(r"\bnot\s+(?:so\s+|really\s+)?sure\b|\bdon['’]?t\s+(?:know|think)\b"
                       r"|\b(?:maybe|probably|i\s+think|i\s+guess)\b", re.IGNORECASE)
# "turn off the lights", "are the lights off?": asked for or asked about (or "no problem"), not something seen
NOT_SEEN_EN = re.compile(r"^\W*(?:please\s+|(?:can|could|would)\s+you\s+)?(?:turn|switch|shut|close|lock)\s+[a-z]"
                         r"|^\W*(?:is|are|did|do|does|should|can|have|where|what|how|which|why)\b.*\?\s*$"
                         r"|^\W*no\s+problem\W*$", re.IGNORECASE)
_EN_CLAUSE = re.compile(r"[,;!?]+|\.(?!\d)|\b(?:and|but|then|while|though|nor)\b", re.IGNORECASE)

# numbers as heard: "0.78", "0점78", "3,500", or read out ("영점칠팔", "이십사", "삼천오백")
_DIGITS = re.compile(r"(?<![\d.])(\d{1,3}(?:,\d{3})+|\d+)(?:\s*(?:\.|점)\s*(\d+))?")
_KO = re.compile(r"(?<![가-힣])([영공일이삼사오육륙칠팔구십백천만]+(?:\s?점\s?[영공일이삼사오육륙칠팔구]+)?)")
_KO_DIGIT = {"영": 0, "공": 0, "일": 1, "이": 2, "삼": 3, "사": 4, "오": 5, "육": 6, "륙": 6, "칠": 7, "팔": 8, "구": 9}
_KO_UNIT = {"십": 10, "백": 100, "천": 1000}
_COUNTS = re.compile(r"^\s*(?:번|층|호|대|개|명|곳|자리|차례|분|초|살|월|일)")
_KO_ENDS = r"\s|$|[^가-힣]|요|이요|입니다|이에요|예요|이야|야|정도|쯤|이고|고|이네|네|이랑|하고"

# what is left once the item, its value and its states are taken out: a symptom the table does not know
_STOP = {"이거", "그거", "저거", "지금", "현재", "일단", "그리고", "근데", "그냥", "좀", "다", "잘", "확인", "체크",
         "상태", "정도", "대략", "음", "어", "아", "네", "예", "응", "거", "것", "게", "건", "데", "쪽", "여기", "거기",
         "했어", "했어요", "했고", "봤어", "봤어요", "있어", "있어요", "있고", "있음", "입니다", "해", "했다", "하고",
         "이랑", "랑", "요", "보니까", "보니", "봤는데", "같아", "같아요", "같은데", "인데", "이고", "임",
         *("the a an is are was were be been it its they them this that these those there here and or of in at to for with my our "
           "i we you he she all every everything any some still now just also too yes yeah ok okay well so please check checked "
           "looks look seems see saw one ones both where what which how when do does did done have has room re ve ll").split()}
_PARTICLE = re.compile(r"(?:은|는|이|가|을|를|도|에|에서|의|요|이요|이에요|예요|입니다|이고|고|랑|이랑|하고|까지|부터|만|인데)$")


def fmt(v: float) -> str:
    if float(v).is_integer():
        return f"{int(v):,}" if abs(v) >= 10000 else str(int(v))
    return f"{v:.2f}".rstrip("0").rstrip(".")


def ko_number(span: str) -> Optional[float]:
    """Sino-Korean numerals: "이십사" 24, "삼천오백" 3500, "영점칠팔" 0.78, "공칠" 7."""
    s = span.replace(" ", "")
    ip, _, fp = s.partition("점")
    if not ip and not fp:
        return None
    if any(ch not in _KO_DIGIT and ch not in _KO_UNIT and ch != "만" for ch in ip):
        return None
    if any(ch not in _KO_DIGIT for ch in fp):
        return None
    if any(ch in _KO_UNIT or ch == "만" for ch in ip):            # positional: 이십사, 삼천오백
        total = section = num = 0
        for ch in ip:
            if ch in _KO_DIGIT:
                num = _KO_DIGIT[ch]
            elif ch in _KO_UNIT:
                section += (num or 1) * _KO_UNIT[ch]
                num = 0
            else:                                                 # 만
                total += ((section + num) or 1) * 10000
                section = num = 0
        whole = total + section + num
    else:                                                         # digit by digit: 영, 공칠
        whole = int("".join(str(_KO_DIGIT[ch]) for ch in ip)) if ip else 0
    if fp:
        return float(f"{whole}.{''.join(str(_KO_DIGIT[ch]) for ch in fp)}")
    return float(whole)


_ONE_END = r"(?=$|[^가-힣]|이|은|을|는|도|좀|다|만|들|쪽|에)"


def _alias_re(aliases: list[str], english: list[str] = ()) -> re.Pattern:
    # any spacing: Whisper writes "유도 등" as often as "유도등"
    parts = [r"\s*".join(re.escape(ch) for ch in a if not ch.isspace()) for a in aliases]
    # a one-syllable name only as a word: "불이 켜져" yes, "불량" / "불편" no
    parts = [p + _ONE_END if len(a.strip()) == 1 and re.match(r"[가-힣]", a.strip()) else p
             for p, a in zip(parts, aliases)]
    parts = sorted(parts, key=len, reverse=True)
    # English names only as whole words, one or many ("light", "lights", not "slightly")
    parts += [rf"(?<![A-Za-z]){re.escape(a)}(?:e?s)?(?![A-Za-z])" for a in sorted(english, key=len, reverse=True)]
    return re.compile("|".join(parts), re.IGNORECASE)


# ---------------------------------------------------------------- the table
@dataclass
class State:
    name: str
    grade: str
    pattern: re.Pattern


@dataclass
class Number:
    unit: str
    words: list[str]
    normal: tuple[float, float]
    caution: list[tuple[float, float]]
    valid: tuple[float, float]

    def grade(self, v: float) -> str:
        lo, hi = self.normal
        if lo <= v <= hi:
            return "정상"
        if any(a <= v <= b for a, b in self.caution):
            return "주의"
        return "위험"

    def text(self, v: float) -> str:
        return f"{fmt(v)}{self.unit}"

    def rule(self) -> str:
        lo, hi = self.normal
        return f"기준 {fmt(lo)}~{fmt(hi)}{self.unit}"


@dataclass
class Item:
    id: str
    name: str
    aliases: list[str]
    ask: str
    states: list[State]
    action: dict[str, str]
    number: Optional[Number] = None
    trend: Optional[str] = None          # "up" / "down": which way is getting worse
    trend_min: float = 0.0               # how far it must have moved over the last three checks
    spot: Optional[str] = None           # where it is checked ("교탁"): asked when you are there
    alias_re: Optional[re.Pattern] = None

    def state(self, name: Optional[str]) -> Optional[State]:
        return next((s for s in self.states if s.name == name), None)


class Checklist:
    def __init__(self, id: str, title: str, items: list[Item]):
        self.id, self.title, self.items = id, title, items
        self.by_id = {i.id: i for i in items}

    @classmethod
    def load(cls, path: str | Path = DEFAULT) -> "Checklist":
        d = json.loads(Path(path).read_text(encoding="utf-8"))
        items, english = [], en.checklist_words(d["id"])
        for it in d["items"]:
            num, words = None, english.get(it["id"], {})
            if "number" in it:
                n = it["number"]
                num = Number(unit=n["unit"], words=n.get("words", []), normal=tuple(n["normal"]),
                             caution=[tuple(c) for c in n.get("caution", [])], valid=tuple(n["valid"]))
            states = [State(s["name"], s["grade"], re.compile("|".join(
                s["say"] + words.get("states", {}).get(s["name"], {}).get("say", [])), re.IGNORECASE))
                      for s in it.get("states", [])]
            for s in states:
                if s.grade not in RANK:
                    raise ValueError(f"{it['id']}: unknown grade {s.grade!r}")
            items.append(Item(id=it["id"], name=it["name"], aliases=it["aliases"], ask=it["ask"],
                              states=states, action=it.get("action", {}), number=num,
                              trend=it.get("trend"), trend_min=float(it.get("trend_min", 0)),
                              spot=it.get("spot"), alias_re=_alias_re(it["aliases"], words.get("aliases", []))))
        return cls(d["id"], d["title"], items)

    def mentions(self, text: str) -> list[tuple[int, int, Item]]:
        """Items named in the text, in order; a longer name wins where two overlap."""
        found = [(m.start(), m.end(), it) for it in self.items for m in it.alias_re.finditer(text)]
        found.sort(key=lambda f: (-(f[1] - f[0]), f[0]))
        picked: list[tuple[int, int, Item]] = []
        for f in found:
            if all(f[1] <= p[0] or f[0] >= p[1] for p in picked):
                picked.append(f)
        return sorted(picked, key=lambda f: f[0])


# ---------------------------------------------------------------- reading an answer
@dataclass
class Reading:
    """What was said about one item. Plain values only: it travels in the graph state."""
    item: str
    value: Optional[float] = None
    states: list[str] = field(default_factory=list)      # the item's own states heard
    good: list[str] = field(default_factory=list)        # "이상 없", "괜찮", a bad word taken back
    bad: list[str] = field(default_factory=list)         # "고장", "이상해"
    danger: list[str] = field(default_factory=list)      # "탄 냄새", "연기"
    rest: str = ""                                        # other words: a symptom the table does not know
    llm_state: Optional[str] = None                       # the item's state the LLM picked for the rest
    symptom: Optional[str] = None                         # the LLM's words for something the table does not know
    source: str = "rule"

    @property
    def heard(self) -> bool:
        """Something the judge can grade."""
        return bool(self.value is not None or self.states or self.good or self.bad or self.danger
                    or self.llm_state or self.symptom)

    def to_dict(self) -> dict:
        return asdict(self)

    @classmethod
    def from_dict(cls, d: dict) -> "Reading":
        return cls(**d)


def _take(text: str, pat: re.Pattern, negatable: bool) -> tuple[str, list[tuple[str, bool]]]:
    """Matches of pat, each blanked out so later patterns do not count it again: (words, taken back?)."""
    hits: list[tuple[str, bool]] = []

    def blank(m: re.Match) -> str:
        back = negatable and bool(NEGATED.match(text[m.end():]) or NEGATED_EN.search(text[:m.start()]))
        hits.append((m.group(0), back))
        return "\x00" * len(m.group(0))

    return pat.sub(blank, text), hits


def find_number(text: str, num: Number) -> tuple[Optional[float], str]:
    """The first value in the item's valid range; the text with it blanked out."""
    units = "|".join(re.escape(w) for w in sorted(num.words, key=len, reverse=True)) or "(?!)"
    ko_end = re.compile(rf"^(?:{units}|{_KO_ENDS})")
    cands: list[tuple[int, int, float]] = []
    for m in _DIGITS.finditer(text):
        if _COUNTS.match(text[m.end():]):
            continue                                       # "2대", "3번": a count, not a reading
        whole = m.group(1).replace(",", "")
        v = float(f"{whole}.{m.group(2)}") if m.group(2) else float(whole)
        cands.append((m.start(), m.end(), v))
    unit_next = re.compile(rf"^\s*(?:{units})")
    for m in _KO.finditer(text):
        after, span = text[m.end():], m.group(1)
        if not ko_end.match(after) or _COUNTS.match(after):
            continue                                       # "이거", "사용": not a number
        if not unit_next.match(after) and not re.search(r"[점십백천만]", span):
            continue                                       # a bare "이", "오": a word, unless a unit follows
        v = ko_number(span)
        if v is not None:
            cands.append((m.start(), m.end(), v))
    for a, b, v in sorted(cands):
        if num.valid[0] <= v <= num.valid[1]:
            return v, text[:a] + "\x00" * (b - a) + text[b:]
    return None, text


# native numerals, for checking a number an LLM read: "스물여덟 도" (the rules read only 이십팔-style)
_NATIVE_TENS = {"열": 10, "스물": 20, "스무": 20, "서른": 30, "마흔": 40, "쉰": 50, "예순": 60, "일흔": 70,
                "여든": 80, "아흔": 90}
_NATIVE_ONES = {"하나": 1, "한": 1, "둘": 2, "두": 2, "셋": 3, "세": 3, "석": 3, "넷": 4, "네": 4, "넉": 4,
                "다섯": 5, "여섯": 6, "일곱": 7, "여덟": 8, "아홉": 9}
_NATIVE = re.compile("({})?\\s?({})?".format("|".join(_NATIVE_TENS), "|".join(sorted(_NATIVE_ONES, key=len, reverse=True))))


def spoken_numbers(text: str) -> set[float]:
    """Every number said in the text, in any form: an LLM may only report one of these."""
    out: set[float] = set()
    for m in _DIGITS.finditer(text):
        whole = m.group(1).replace(",", "")
        out.add(float(f"{whole}.{m.group(2)}") if m.group(2) else float(whole))
    for m in _KO.finditer(text):
        v = ko_number(m.group(1))
        if v is not None:
            out.add(v)
    for m in _NATIVE.finditer(text):
        if m.group(1) or m.group(2):
            out.add(float(_NATIVE_TENS.get(m.group(1), 0) + _NATIVE_ONES.get(m.group(2), 0)))
    return out


def _rest(text: str) -> str:
    words = []
    for w in re.sub(r"[^가-힣a-zA-Z]+", " ", text).split():
        w = _PARTICLE.sub("", w)
        if len(w) > 1 and w.lower() not in _STOP:          # one syllable: what is left of a word already read
            words.append(w)
    return " ".join(words)


def _labels(text: str, pats: list[tuple[re.Pattern, str]], good: list[str], found: list[str]) -> str:
    """English words, each kept under its Korean name."""
    for pat, ko in pats:
        text, hits = _take(text, pat, True)
        for _, back in hits:
            (good if back else found).append(ko)
    return text


def read_item(item: Item, seg: str) -> Reading:
    """Everything said in one stretch of speech about one item."""
    r = Reading(item=item.id)
    t, hits = _take(seg, DANGER, True)                     # first: "불이 났어" names 불 (the lights) too
    for w, back in hits:
        (r.good if back else r.danger).append(w)
    t = _labels(t, DANGER_EN, r.good, r.danger)
    t, _ = _take(t, item.alias_re, False)                  # the item's own name is not a symptom
    for st in item.states:
        t, hits = _take(t, st.pattern, st.grade != "정상")
        for w, back in hits:
            if back:
                r.good.append(w)
            elif st.name not in r.states:
                r.states.append(st.name)
    t, hits = _take(t, NOT_GOOD_EN, False)
    r.bad += ["이상 있음" for _ in hits]
    for pat in (GOOD, GOOD_EN):
        t, hits = _take(t, pat, False)
        r.good += [w for w, _ in hits]
    t, hits = _take(t, BAD, True)
    for w, back in hits:
        (r.good if back else r.bad).append(w)
    t = _labels(t, BAD_EN, r.good, r.bad)
    if r.heard and UNSURE_EN.search(seg):
        r.symptom = "확실하지 않음"                          # "I think it is locked": a person looks again
    if item.number:
        r.value, t = find_number(t, item.number)
    if item.number:                                          # unit words left over ("도", "%") are not symptoms
        for w in item.number.words:
            t = t.replace(w, " ")
    r.rest = _rest(t)
    return r


def _parse_en(cl: Checklist, text: str, current: Optional[Item]) -> list[Reading]:
    """English puts the state before or after the item ("I locked the door", "the door is locked"), so
    words belong to the item named in the same clause, not to the one named before them."""
    if NOT_SEEN_EN.search(text):
        return [Reading(item=i) for i in dict.fromkeys(sp[2].id for sp in cl.mentions(text))]
    said: dict[str, str] = {}                              # item id -> its clauses
    last, named = (current.id if current else None), False
    for clause in _EN_CLAUSE.split(text):
        spans: list[tuple[int, int, Item]] = []
        for sp in cl.mentions(clause):                     # "the PC monitors": one item, named twice
            if not spans or sp[2] is not spans[-1][2]:
                spans.append(sp)
        if not spans:                                      # "… but one is still on": about the last item
            if last and clause.strip():
                said[last] = said.get(last, "") + " , " + clause
            continue
        if not named and last and not read_item(cl.by_id[last], said.get(last, "")).heard:
            said.pop(last, None)                           # "okay, …" before the first item: about none
        named = True
        for i, (a, _, item) in enumerate(spans):
            part = clause[a if i else 0:spans[i + 1][0] if i + 1 < len(spans) else len(clause)]
            said[item.id] = said.get(item.id, "") + " , " + part
            last = item.id
    ids = list(said)
    rs = [read_item(cl.by_id[i], said[i]) for i in ids]

    def share(i: int, other: int) -> None:                 # said about both
        if not rs[i].heard and not rs[i].rest:
            said[ids[i]] = said[ids[other]]
            rs[i] = read_item(cl.by_id[ids[i]], said[ids[i]])

    for i in range(len(rs) - 2, -1, -1):                   # "the PCs and the lights are off"
        share(i, i + 1)
    for i in range(1, len(rs)):                            # "I turned off the PCs and the lights"
        if re.match(r"[\s,]*(?:i|we)\b", said[ids[i - 1]], re.IGNORECASE):
            share(i, i - 1)
    return rs


def parse(cl: Checklist, text: str, current: Optional[Item]) -> list[Reading]:
    """Readings in an utterance: each item named gets the words up to the next item named;
    nothing named = the item being asked about now."""
    if re.search(r"[A-Za-z]", text) and not en.HANGUL.search(text):
        return _parse_en(cl, text, current)
    spans = cl.mentions(text)
    if len(spans) >= 2:
        # "멀티탭에서 불이 났어": ignore a lights alias ("불") that is actually part of a DANGER phrase
        danger_spans = [(m.start(), m.end()) for m in DANGER.finditer(text)]
        if danger_spans:
            filtered = [sp for sp in spans if not (
                sp[2].id == "lights" and any(da <= sp[0] and sp[1] <= db for da, db in danger_spans))]
            if filtered:
                spans = filtered
    if not spans:
        return [read_item(current, text)] if current else []
    out: dict[str, Reading] = {}
    for i, (a, _, item) in enumerate(spans):
        end = spans[i + 1][0] if i + 1 < len(spans) else len(text)
        out[item.id] = read_item(item, text[a:end])          # said twice: the later one counts
    rs = list(out.values())
    # "유도등이랑 통로 다 괜찮아", "PC랑 프로젝터 다 꺼졌어": an item named with nothing said shares
    # what the next one got (its states too, where this item has a state of that name)
    for i in range(len(rs) - 2, -1, -1):
        r, nxt = rs[i], rs[i + 1]
        if not r.heard and not r.rest:
            r.good, r.bad, r.danger = list(nxt.good), list(nxt.bad), list(nxt.danger)
            r.states = [s for s in nxt.states if cl.by_id[r.item].state(s) is not None]
    return rs


# ---------------------------------------------------------------- judging
@dataclass
class Verdict:
    item: str
    name: str
    grade: str
    measured: str                    # what was heard, as shown: "0.78MPa", "깜빡임", "탄 냄새"
    rule: str                        # which line of the table decided it
    action: str
    value: Optional[float] = None
    state: Optional[str] = None
    trend: Optional[str] = None      # "최근 3번 계속 떨어짐 (0.92 → 0.85 → 0.78MPa)"
    repeat: Optional[str] = None     # "지난 점검에도 주의"
    source: str = "rule"

    def to_dict(self) -> dict:
        return asdict(self)


def judge(item: Item, r: Reading, history: list[dict]) -> Verdict:
    """The grade for one reading. history: this item's results in earlier checks, oldest first
    (dicts with value, grade). The LLM's part (llm_state, symptom) can only make it worse."""
    grades: list[str] = []
    said: list[str] = []
    rules: list[str] = []
    state_name = None
    if r.value is not None and item.number:
        g = item.number.grade(r.value)
        grades.append(g)
        said.append(item.number.text(r.value))
        rules.append(item.number.rule())
    for name in r.states:
        st = item.state(name)
        if st is None:
            continue
        grades.append(st.grade)
        said.append(st.name)
        rules.append(f"{st.name} → {st.grade}")
        state_name = state_name or st.name
    if r.danger:
        grades.append("위험")
        said.append(r.danger[0])
        rules.append(f"'{r.danger[0]}'은(는) 위험 신호")
    if r.bad:
        grades.append("주의")
        said.append(r.bad[0])
        rules.append(f"'{r.bad[0]}' → 주의")
    if r.llm_state:
        st = item.state(r.llm_state)
        if st is not None:
            # the model may only make it worse: its "fine" stays for a person to check
            g = st.grade if st.grade != "정상" else "확인 필요"
            grades.append(g)
            said.append(st.name)
            rules.append(f"{st.name} → {st.grade}" + (" (모델 판단이라 다시 확인)" if g != st.grade else ""))
            state_name = state_name or st.name
    if r.symptom:
        g = "위험" if DANGER.search(r.symptom) else "확인 필요"   # not in the table: a person checks
        grades.append(g)
        said.append(r.symptom)
        rules.append("기준표에 없는 증상" if g == "확인 필요" else f"'{r.symptom}'은(는) 위험 신호")
    if r.good and not grades:
        grades.append("정상")
        said.append("이상 없음")
        rules.append("이상 없음")
    grade = worst(grades) or "확인 필요"
    if not said:
        said.append(r.rest or "알 수 없음")
        rules.append("알아듣지 못함")

    trend = None
    if item.trend and item.number and r.value is not None and grade == "정상":
        past = [h["value"] for h in history if h.get("value") is not None][-2:]
        seq = past + [r.value]
        if len(seq) == 3:
            d1, d2 = seq[1] - seq[0], seq[2] - seq[1]
            down = item.trend == "down"
            if ((d1 < 0 and d2 < 0) if down else (d1 > 0 and d2 > 0)) and abs(seq[2] - seq[0]) >= item.trend_min:
                grade = "주의"
                trend = (f"최근 3번 계속 {'떨어짐' if down else '오름'} "
                         f"({' → '.join(fmt(v) for v in seq)}{item.number.unit})")
                nxt = r.value + d2
                if item.number.grade(nxt) != "정상":
                    trend += f", 이대로면 다음엔 {item.number.text(round(nxt, 2))}로 기준 밖"
                rules.append("추세")

    repeat = None
    if grade in ("주의", "위험") and history and history[-1].get("grade") in ("주의", "위험"):
        repeat = f"지난 점검에도 {history[-1]['grade']}"

    action = (item.action.get("추세") if trend else None) or item.action.get(grade) or DEFAULT_ACTION.get(grade, "")
    return Verdict(item=item.id, name=item.name, grade=grade, measured=", ".join(dict.fromkeys(said)),
                   rule="; ".join(dict.fromkeys(rules)), action=action, value=r.value, state=state_name,
                   trend=trend, repeat=repeat, source=r.source)


def template(v: Verdict) -> str:
    """The explanation when there is no LLM (or it said something else): why, and what to do."""
    if v.grade == "정상":
        return ""
    why = v.trend or next((r for r in v.rule.split("; ") if r.startswith("기준")), "")
    return " ".join(f"{x}." for x in (why, v.action) if x)


# ---------------------------------------------------------------- records
class Store:
    """Checklist runs and readings, in the room's SQLite next to the asset registry."""
    SCHEMA = """
    CREATE TABLE IF NOT EXISTS checklist_runs(
        id INTEGER PRIMARY KEY AUTOINCREMENT, ts REAL NOT NULL, checklist TEXT NOT NULL, finished REAL,
        room TEXT NOT NULL DEFAULT '');
    CREATE TABLE IF NOT EXISTS checklist_readings(
        id INTEGER PRIMARY KEY AUTOINCREMENT, ts REAL NOT NULL, run INTEGER NOT NULL,
        item TEXT NOT NULL, value REAL, state TEXT, grade TEXT NOT NULL, measured TEXT,
        rule TEXT, said TEXT, source TEXT);
    """

    def __init__(self, conn: sqlite3.Connection):
        self.conn = conn
        conn.executescript(self.SCHEMA)
        # each room keeps its own runs of the same checklist (older files have no room: '' then)
        if "room" not in [r[1] for r in conn.execute("PRAGMA table_info(checklist_runs)")]:
            with conn:
                conn.execute("ALTER TABLE checklist_runs ADD COLUMN room TEXT NOT NULL DEFAULT ''")

    def start(self, checklist: str, ts: Optional[float] = None, room: str = "") -> int:
        with self.conn:
            return self.conn.execute("INSERT INTO checklist_runs(ts, checklist, room) VALUES(?,?,?)",
                                     (ts or time.time(), checklist, room or "")).lastrowid

    def unfinished(self, checklist: str, since: float, room: str = "") -> Optional[int]:
        row = self.conn.execute("SELECT id FROM checklist_runs WHERE checklist=? AND room=? AND finished IS NULL "
                                "AND ts>=? ORDER BY id DESC LIMIT 1", (checklist, room or "", since)).fetchone()
        return row[0] if row else None

    def finished_since(self, checklist: str, since: float, room: str = "") -> Optional[int]:
        """This room's run of the checklist finished since then (today), if any."""
        row = self.conn.execute("SELECT id FROM checklist_runs WHERE checklist=? AND room=? AND finished IS NOT NULL "
                                "AND ts>=? ORDER BY id DESC LIMIT 1", (checklist, room or "", since)).fetchone()
        return row[0] if row else None

    def finish(self, run: int) -> None:
        with self.conn:
            self.conn.execute("UPDATE checklist_runs SET finished=? WHERE id=?", (time.time(), run))

    def record(self, run: int, v: Optional[Verdict], said: str, item: Optional[str] = None,
               ts: Optional[float] = None) -> None:
        """A verdict, or (v None) the item skipped."""
        with self.conn:
            if v is None:
                self.conn.execute("INSERT INTO checklist_readings(ts,run,item,grade,said,source) VALUES(?,?,?,?,?,?)",
                                  (ts or time.time(), run, item, SKIPPED, said, "user"))
            else:
                self.conn.execute(
                    "INSERT INTO checklist_readings(ts,run,item,value,state,grade,measured,rule,said,source) "
                    "VALUES(?,?,?,?,?,?,?,?,?,?)",
                    (ts or time.time(), run, v.item, v.value, v.state, v.grade, v.measured, v.rule, said, v.source))

    def import_run(self, checklist: str, started: float, finished: Optional[float],
                   readings: list[tuple[str, str, float, str]], room: str = "") -> Optional[int]:
        """A run recorded elsewhere (the glasses, offline): (item, grade, ts, said) each.
        None if a run of this checklist with the same start is already stored (a resend)."""
        if self.conn.execute("SELECT 1 FROM checklist_runs WHERE checklist=? AND ts=?",
                             (checklist, started)).fetchone():
            return None
        with self.conn:
            run = self.conn.execute("INSERT INTO checklist_runs(ts, checklist, finished, room) VALUES(?,?,?,?)",
                                    (started, checklist, finished, room or "")).lastrowid
            for item, grade, ts, said in readings:
                self.conn.execute(
                    "INSERT INTO checklist_readings(ts,run,item,grade,measured,rule,said,source) VALUES(?,?,?,?,?,?,?,?)",
                    (ts, run, item, grade, "" if grade == SKIPPED else grade, "안경에서 직접 고름 (연결 끊김)",
                     said, "offline"))
        return run

    def results(self, run: int) -> dict[str, dict]:
        """item -> its latest reading in this run."""
        out: dict[str, dict] = {}
        for row in self.conn.execute("SELECT * FROM checklist_readings WHERE run=? ORDER BY id", (run,)):
            out[row["item"] if isinstance(row, sqlite3.Row) else row[3]] = _row(row)
        return out

    def history(self, item: str, before_run: int, limit: int = 5) -> list[dict]:
        """This item's result in each earlier run of the same room (the last reading of each), oldest first;
        skips left out."""
        rows = self.conn.execute(
            "SELECT r.* FROM checklist_readings r JOIN ("
            "  SELECT run, MAX(id) AS id FROM checklist_readings WHERE item=? AND run<? AND grade<>? "
            "  AND run IN (SELECT id FROM checklist_runs WHERE room=(SELECT room FROM checklist_runs WHERE id=?)) "
            "  GROUP BY run"
            ") last ON r.id = last.id ORDER BY r.run DESC LIMIT ?",
            (item, before_run, SKIPPED, before_run, limit)).fetchall()
        return [_row(r) for r in reversed(rows)]


def _row(row) -> dict:
    keys = ("id", "ts", "run", "item", "value", "state", "grade", "measured", "rule", "said", "source")
    return dict(row) if isinstance(row, sqlite3.Row) else dict(zip(keys, row))


# ---------------------------------------------------------------- what the glasses show
def next_item(cl: Checklist, results: dict[str, dict], spot: Optional[str] = None) -> Optional[Item]:
    """The first item not answered (or skipped) yet; one checked where you stand (spot) first."""
    left = [i for i in cl.items if i.id not in results]
    return next((i for i in left if spot and i.spot == spot), None) or next(iter(left), None)


def day_start(day: Optional[dt.date] = None) -> float:
    """Midnight of that day (today), as a timestamp: what "today's run" means everywhere."""
    return dt.datetime.combine(day or dt.date.today(), dt.time()).timestamp()


def head(cl: Checklist, room: str = "") -> str:
    """The checklist's name as said and shown, with the room it is run in ("302호 마감 점검")."""
    return f"{room} {cl.title}" if room else cl.title


def counts(results: dict[str, dict]) -> dict[str, int]:
    n = {g: 0 for g in (*GRADES, SKIPPED)}
    for r in results.values():
        n[r["grade"]] = n.get(r["grade"], 0) + 1
    return n


def counts_text(n: dict[str, int]) -> str:
    return " · ".join(f"{g} {n[g]}" for g in ("위험", "주의", "확인 필요", "정상", SKIPPED) if n.get(g))


def card(cl: Checklist, results: dict[str, dict], finished: bool = False, room: str = "") -> Card:
    done = sum(1 for i in cl.items if i.id in results)
    cur = None if finished else next_item(cl, results)
    lines = []
    for n, it in enumerate(cl.items, 1):
        r = results.get(it.id)
        if r is None:
            lines.append(f"{n}. {it.name}: " + ("지금 차례" if cur is it else "-"))
        elif r["grade"] == SKIPPED:
            lines.append(f"{n}. {it.name}: {SKIPPED}")
        else:
            lines.append(f"{n}. {it.name}: {r['measured']} · {r['grade']}")
    tally = counts_text(counts(results))
    if tally:
        lines.append(tally)
    return Card(title=f"{head(cl, room)} {'결과' if finished else f'{done}/{len(cl.items)}'}", lines=lines)
