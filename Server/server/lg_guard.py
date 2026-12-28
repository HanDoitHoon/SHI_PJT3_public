"""Intent routing patterns and tool-call grounding guard for the LangGraph agent."""
from __future__ import annotations

import re
from typing import Mapping, Optional

INTENTS = [   # (intent, pattern) first match wins; an LLM router can replace this later
    ("changes", r"바뀐|바뀌|바꾼|변경|옮긴|옮겨|옮겼|이동|변동|수정된"),
    ("check_needed", r"확인\s*(이\s*)?필요|확인해야|못\s*찾|없어진|사라진|분실|잃어버린|위치\s*(를\s*)?모르|안\s*보이"),
    ("room_summary", r"몇\s*(대|개|자리)|총\s*몇|전체\s*(PC|피씨|컴퓨터|현황|자리|대수)|"
                     r"빈\s*자리\s*(있|알려|보여|어디|몇)|강의실\s*(현황|정보)|\d+호.*(현황|대수|몇)"),
    ("slot_info", r"이거|이건|이\s*(PC|피씨|컴퓨터|자리)|여기|원래\s*어디|어디\s*거|뭐야|정보|재산\s*번호|상태"),
]

# Explicit command patterns (navigation, inspection, save/stop, confirm/cancel, look/read_tag).
# Even if an utterance misses this regex (e.g. "아까 그 방 다시"), chat also gets the tools.
COMMAND_RE = re.compile(
    r"비상구|대피|탈출|피난|출구|나가는\s*길|"
    r"안내\s*(꺼|끄|끝|그만|종료|멈춰|취소)|화살표\s*(꺼|끄|지워|없애|안\s*보여)|^\s*그만[.,!?\s]*$|"
    r"점검|남은\s*(자리|PC|피씨|거|곳|대)|"
    r"(?:\d+\s*(?:번|분)?\s*(?:PC|피씨|피시|컴퓨터|자리)|(?:PC|피씨|피시|컴퓨터)\s*\d+\s*(?:번|분)?)"
    r"\s*(?:은|는|이|가|을|를|로|으로|쪽|쪽으로)?\s*(?:어디|찾|차와|위치|가는|안내|데려)|"
    r"(?:PC|피씨|피시|컴퓨터)\s*위치\s*(?:알려|보여|찾|어디|안내)|"
    r"가는\s*(길|법)|어떻게\s*가|가고\s*싶|데려|안내\s*해|찾아\s*가|갈\s*수\s*있는|쪽으로\s*가|"
    r"(여기|이\s*자리|지금\s*(?:위치|자리)|현재\s*위치)\s*(?:으로|로)?\s*(바꿔|옮겨|등록|변경)|"
    r"원래\s*자리|"
    r"(?:재산\s*표|태그|qr|큐알|바코드)\s*(?:을|를|좀)?\s*(?:읽어|스캔|찍어)|"
    r"(?:화면|모니터|이거|이\s*(?:PC|피씨|피시|컴퓨터|장비|기기))\s*(?:켜졌는지|켜져\s*있는지|꺼졌는지|상태\s*좀?)?\s*(?:확인\s*해|체크\s*해|봐\s*줘|봐\s*줄래)|"
    r"(저장|기억)\s*(?:해\s*(?:줘|주세요|줄래)?|할래|하자)?[.,!?\s]*$|"
    r"^\s*(?:응|네|예|그래|좋아요?|확인|수락|취소|아니|아냐|됐어)(?:\s*(?:그렇게\s*해|바꿔|할게|해\s*줘|취소\s*할게|하지\s*마|안\s*해|말아))?[.,!?\s]*$",
    re.IGNORECASE,
)

LOOKUP_INTENTS = frozenset(("changes", "check_needed", "room_summary", "slot_info"))
TOOL_INTENTS = frozenset(("command", "chat", "slot_info"))

# A tool runs only if the utterance asks for it. Writes (save_place, relocate, accept) above all:
# llama3.2:3b, given tools, saved "계단실 1" as an exit on hearing "정신" (tools/eval_agent.py).
TOOL_CUES = {
    "navigate_exit": re.compile(r"비상구|대피|탈출|피난|출구|나가|계단"),
    "save_place": re.compile(r"저장|기억"),
    "stop_navigation": re.compile(r"안내|화살표|선|길|그만|꺼|끄|멈춰|종료|취소|끝|치워|지워|없애"),
    "places": re.compile(r"어디|갈\s*수|장소|목록|곳|데"),
    "relocate_here": re.compile(r"바꿔|옮겨|등록|변경"),
    "accept": re.compile(r"응|네|예|그래|좋아|ㅇㅇ|확인|수락|바꿔|할게|그렇게\s*해"),
    "cancel": re.compile(r"취소|아니|아냐|됐어|그만|안\s*해|말아|하지\s*마"),
    "show_home": re.compile(r"원래|제자리|어디\s*(?:거|둬)"),
    "info": re.compile(r"정보|뭐|뭔지|뭔데|뭔가요|무슨|이\s*(?:PC|피씨|피시|컴퓨터|자리|장비|기기)|장비|기기|상태|자리|누구|어떤", re.IGNORECASE),
    "look": re.compile(r"확인|봐\s*(?:줘|줄래|봐|요)|체크|켜졌|켜져|꺼졌|꺼져|화면|모니터|상태|비전|찍어", re.IGNORECASE),
    "read_tag": re.compile(r"재산\s*표|태그|qr|큐알|바코드|스캔|읽어", re.IGNORECASE),
}
REFERS_BACK = re.compile(r"아까|다시|거기|그\s*(방|곳|데|자리)|방금|또|한\s*번\s*더")

_PC_DEST_RE = re.compile(
    r"(?:^|-)pc-?0*(\d+)$|^(\d+)\s*(?:번|분)?\s*(?:pc|피씨|피시|컴퓨터|자리)$|^(?:pc|피씨|피시|컴퓨터)\s*(\d+)\s*(?:번|분)?$",
    re.IGNORECASE,
)
_PC_WORD_RE = re.compile(r"pc|피씨|피시|컴퓨터|자리|모니터|본체|번|분", re.IGNORECASE)
_LOC_WORD_RE = re.compile(r"위치|어디|찾|차와|안내|가는\s*길|데려", re.IGNORECASE)


def _norm(s: str) -> str:
    return re.sub(r"[\s.,!?~'\"]+", "", s or "").lower()


def _pc_num(value: str) -> Optional[int]:
    m = _PC_DEST_RE.search((value or "").strip())
    if not m:
        return None
    return int(next(g for g in m.groups() if g is not None))


def _said(value: str, text: str) -> bool:
    """Was this argument actually said? "307호" counts for "307 데려다줘", "301-PC-030" for "30번 PC 어디 있어?"."""
    v, t = _norm(value), _norm(text)
    if not v:
        return False
    if v in t or (len(v) > 2 and re.sub(r"(호|실|번|으로|로)$", "", v) in t):
        return True
    n = _pc_num(value)
    if n is not None and re.search(rf"(?<!\d)0*{n}(?!\d)", text or "") and _PC_WORD_RE.search(text or ""):
        return True
    return False


def check_tool_call(
    tool_args: Mapping[str, list[str]],
    name: str,
    args: dict,
    text: str,
    history: str,
    focus: Optional[str] = None,
) -> tuple[Optional[str], dict]:
    """Validate and normalize one LLM tool call -> (block_reason or None, clean_args)."""
    if name not in tool_args:
        return "unknown", {}
    expected = tool_args[name]
    clean = {
        a: str(args[a]).strip()
        for a in expected
        if isinstance(args.get(a), (str, int, float)) and str(args[a]).strip()
    }
    if len(clean) < len(expected):
        return "args", clean
    cue = TOOL_CUES.get(name)
    if cue is not None and not cue.search(text):
        return "ungrounded", clean
    if name == "save_place" and not _said(clean["name"], text):
        return "ungrounded", clean
    if name == "navigate":
        dest = clean["destination"]
        n = _pc_num(dest)
        focus_match = (
            n is not None and focus and _pc_num(focus) == n
            and _PC_WORD_RE.search(text) and _LOC_WORD_RE.search(text)
        )
        if not (_said(dest, text) or focus_match or (REFERS_BACK.search(text) and _said(dest, history))):
            return "ungrounded", clean
        if n is not None:
            clean["destination"] = f"{n}번 PC"
    return None, clean
