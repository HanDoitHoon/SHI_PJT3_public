"""Prompts and HUD-safe text/JSON sanitizers for the LangGraph agent."""
from __future__ import annotations

import json
import re
from typing import Optional

FALLBACK_SAY = "잘 못 알아들었어요. 다시 말해 주세요."

THINK_RE = re.compile(r"<think>.*?</think>", re.S)
_MD_LINE = re.compile(r"^\s*(?:#{1,6}\s+|>\s*|[-*+•]\s+|\d+[.)]\s+)")    # heading, quote, bullet, "1."
_MD_INLINE = [
    (re.compile(r"\[([^\]]+)\]\([^)]*\)"), r"\1"),        # [text](url) -> text
    (re.compile(r"(\*\*|__|\*|`)"), ""),                  # bold, italic, code marks
]
_NO_FONT = re.compile(r"[\U0001F000-\U0001FFFF☀-➿️]")   # emoji: the HUD font has no glyphs
_SENTENCE_END = re.compile(r"(?<=[.!?。])\s+")


def subtitle(text: str, sentences: int = 2) -> str:
    """LLM reply -> HoloLens subtitle: no markdown or emoji, one line, the first `sentences` sentences.
    Small models write lists and bold whatever the prompt says, and the HUD shows the marks as-is."""
    text = _NO_FONT.sub("", THINK_RE.sub("", text))
    parts = []
    for line in text.splitlines():
        line = _MD_LINE.sub("", line)
        for pat, rep_ in _MD_INLINE:
            line = pat.sub(rep_, line)
        line = line.strip()
        if not line or set(line) <= set("-=_|:"):            # blank lines, rules, table borders
            continue
        if not re.search(r"[.!?。:,]$", line):               # list items end here: make them sentences
            line += "."
        parts.append(line)
    one = re.sub(r"\s+", " ", " ".join(parts)).strip()
    return " ".join(_SENTENCE_END.split(one)[:sentences])


def json_object(text: str) -> Optional[dict]:
    """The JSON object in a model reply (with or without code fences / think tags), else None."""
    text = THINK_RE.sub("", text or "").strip()
    text = re.sub(r"^```(?:json)?\s*|\s*```$", "", text).strip()
    for cand in (text, *(m.group(0) for m in re.finditer(r"\{.*\}", text, re.S))):
        try:
            obj = json.loads(cand)
        except ValueError:
            continue
        if isinstance(obj, dict):
            return obj
    return None


SYSTEM = (
    "너의 이름은 '홀로'이며, 점검표 점검과 길 안내를 돕는 스마트 안경 안내원이다. 답은 안경 자막으로 뜬다.\n"
    "규칙:\n"
    "- 한국어로 한두 문장, 60자 안팎으로 짧게.\n"
    "- 아래 '사실'과 앞선 대화에 있는 내용만 말한다. 없는 PC 번호·날짜·숫자·점검 내용을 지어내지 않는다.\n"
    "- 음성 인식이 잘못 들은 듯 뜻이 분명하지 않으면 짐작해서 답하지 말고 "
    "'잘 못 알아들었어요. 다시 말해 주세요.'라고만 한다.\n"
    "- 모르면 모른다고 하고, 할 수 있는 일(재산표 QR 보기, '오늘 바뀐 거', 점검표)을 안내한다.\n"
    "- 마크다운, 목록, 이모지 없이 평문으로.\n"
    "사실: {facts}")

ROUTER = (
    "너의 이름은 '홀로'이며, 홀로렌즈 음성 비서다. 사용자의 말을 보고 아래 도구 중 하나를 고르거나(tool), 도구 없이 답한다(reply).\n"
    "규칙:\n"
    "- 사실에 '확인 대기 중'이 있으면 짧은 긍정('네', '응', '예', '그래', '응 그렇게 해', '좋아 바꿔')은 for_me=true, tool=accept / "
    "짧은 거절('취소', '아니', '아니 하지 마', '됐어 취소할게')은 for_me=true, tool=cancel을 반드시 고른다.\n"
    "- 말이 도구 하나를 분명히 요청할 때만 그 도구를 고른다. '아까 그 방 다시'처럼 앞 대화를 가리키면 "
    "앞 대화에서 목적지를 찾는다.\n"
    "- for_me: 이 말이 너(홀로렌즈)에게 한 요청·명령·질문이면 true. 옆 사람과의 대화, 혼잣말, 감탄('오 대박', '와 신기하다'), "
    "잘리거나 뜻 없는 말('뱀', '정신', '생각한 거랑', '이거 어떻게 만든 거야')이면 false이고, 그때 tool은 none, reply는 빈 문자열.\n"
    "- 짧은 명령('그만', '안내 그만해', '여기로 바꿔', '취소', '이거 뭐야', '재산표 읽어줘')은 너에게 한 명령이므로 for_me=true이고 알맞은 도구를 고른다.\n"
    "- 번호가 있는 PC·장소 위치 질문('5번 PC 어디야', '12번 컴퓨터가 어디 있더라', '307호 가는 길')은 show_home이 아니라 반드시 navigate(destination='5번 PC' 등)를 고른다.\n"
    "- 보고 있는 PC·장비 관련 도구 구분: 원래 자리 질문('원래 어디 있던 거야', '원래 자리') → show_home / "
    "화면·켜짐·상태 체크('확인해줘', '켜졌는지 봐줄래', '모니터 상태 체크해') → look / "
    "재산표·QR 스캔('재산표 읽어줘', '큐알 스캔') → read_tag / "
    "자리 이동('여기로 바꿔', '지금 위치로 옮겨 줘') → relocate_here / "
    "무엇인지·등록 정보('이거 뭐야', '이 PC 정보', '이 장비 뭔지 알려줘') → 텍스트 답 대신 반드시 info 도구를 고른다.\n"
    "- 지금 위치를 이름 붙여 저장/기억('~로 저장', '~로 기억해 줘')은 save_place를 고르고 name에 장소 이름만 넣는다.\n"
    "- 질문인데 도구로 할 일이 아니면 tool은 none, reply에 아래 '사실'과 대화만 바탕으로 한국어 한두 문장"
    "(60자 안팎). 없는 번호·숫자·점검 내용을 지어내지 않는다.\n"
    "- 너에게 한 말 같지만 음성 인식이 잘못 들은 듯 뜻이 분명하지 않으면(예: '점검 종류'처럼 말이 안 되는 짧은 말) "
    "짐작하지 말고 tool은 none, reply는 '잘 못 알아들었어요. 다시 말해 주세요.'\n"
    "- destination, name에는 사용자가 실제로 말한 낱말만 넣고, 그 도구에 쓰지 않는 칸은 빈 문자열로 둔다.\n"
    "- relocate_here와 accept를 함께 고르지 않는다. accept/cancel은 사용자가 분명히 승인/거절할 때만.\n"
    "- 마크다운, 목록, 이모지 없이.\n"
    "도구:\n{tools}\n"
    "사실: {facts}")

EXTRACT = (
    "너는 점검 답변을 점검표의 상태 이름으로 옮기는 분류기다. 등급은 정하지 않는다.\n"
    "점검: {title}\n"
    "항목: {name} ({ask})\n"
    "고를 수 있는 상태: {states}\n"
    "사용자의 말이 위 상태 중 하나를 뜻하거나 물리적 징후로 분명히 가리키면(예: 팬 소리·전원 램프·날개 열림 → 켜짐, 잠금 신호 없음 → 열림) "
    "그 상태 이름을 고른다. 정말 판단할 수 없는 다른 증상이면 '기타'.\n"
    "value: 사용자가 숫자를 말했으면 그 숫자({unit}), 아니면 null. 말하지 않은 숫자는 넣지 않는다.\n"
    "symptom: '기타'일 때 사용자가 말한 증상을 짧게, 아니면 빈 문자열.")

EXPLAIN = (
    "너는 점검 결과를 알려 주는 안내원이다. 판정은 기준표로 이미 정해졌다.\n"
    "규칙:\n"
    "- 판정을 바꾸지 않는다. 판정과 다른 등급 말(정상, 주의, 위험, 확인 필요)을 쓰지 않는다.\n"
    "- 왜 그 판정인지와 지금 할 일을 한국어 한두 문장, 60자 안팎으로 말한다.\n"
    "- 아래 사실에 없는 숫자나 내용은 지어내지 않는다. 마크다운, 목록, 이모지 없이.\n"
    "사실: {facts}")
