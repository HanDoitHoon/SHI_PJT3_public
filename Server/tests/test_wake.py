"""Hands-free gate: heard speech counts only after the wake word, a touch or a question."""
import time
import unittest

from server.app import AWAKE_S, Dispatcher
from server.service import Session


class FakeSvc:
    class db:
        @staticmethod
        def slot(sid):
            return {"id": sid} if sid in ("301-PC-004", "301-PC-012") else None

    @staticmethod
    def _room():
        return "301"


class WakeGateTest(unittest.TestCase):
    def setUp(self):
        self.d = Dispatcher(FakeSvc(), agent=None, stt=None, wake=True)
        self.s = Session(room="301")

    def test_talk_without_wake_word_is_ignored(self):
        self.assertIsNone(self.d._gate("오늘 점심 뭐 먹지", self.s))

    def test_wake_word_is_stripped_and_wakes(self):
        self.assertEqual(self.d._gate("홀로야, 307호 가는 길 알려줘", self.s), "307호 가는 길 알려줘")
        self.assertGreater(self.s.awake_until, time.monotonic())

    def test_bare_wake_word(self):
        for w in ("홀로", "홀로야", "홀로님", "헤이 홀로"):
            with self.subTest(w=w):
                self.assertEqual(self.d._gate(w, self.s), "")
        self.assertEqual(self.d._gate("홀로, 307호 가는 길 알려줘", self.s), "307호 가는 길 알려줘")
        self.assertEqual(self.d._gate("홀로 307호 가는 길 알려줘", self.s), "307호 가는 길 알려줘")
        self.s.awake_until = 0
        self.assertIsNone(self.d._gate("홀로렌즈 연결됐어?", self.s))

    def test_follow_up_without_wake_word_while_awake(self):
        self.d._gate("홀로야", self.s)
        self.assertEqual(self.d._gate("점검 시작", self.s), "점검 시작")

    def test_falls_asleep(self):
        self.s.awake_until = time.monotonic() - 1
        self.assertIsNone(self.d._gate("점검 시작", self.s))

    def test_pending_question_needs_no_wake_word(self):
        self.s.pending["c1"] = ("24K-032", "301-PC-004")
        self.assertEqual(self.d._gate("네 바꿔줘", self.s), "네 바꿔줘")

    def test_gate_off(self):
        d = Dispatcher(FakeSvc(), agent=None, stt=None, wake=False)
        self.assertEqual(d._gate("점검 시작", self.s), "점검 시작")

    def test_awake_window_length(self):
        self.d._gate("홀로야", self.s)
        self.assertAlmostEqual(self.s.awake_until - time.monotonic(), AWAKE_S, delta=0.5)

    def test_seat_by_number(self):
        self.d._seat("4번 자리 뭐야?", self.s)
        self.assertEqual(self.s.last_slot, "301-PC-004")
        self.d._seat("PC 12번 정보", self.s)
        self.assertEqual(self.s.last_slot, "301-PC-012")
        self.d._seat("99번 자리", self.s)            # no such seat: focus stays
        self.assertEqual(self.s.last_slot, "301-PC-012")


if __name__ == "__main__":
    unittest.main()


class SlowAgent:
    """An LLM that answers one request at a time, slowly."""
    def __init__(self):
        self.done: list[str] = []

    async def run(self, text, s):
        import asyncio
        await asyncio.sleep(0.2)
        self.done.append(text)
        return [{"kind": "say", "text": text}]


class SpeechToTheAgent(unittest.IsolatedAsyncioTestCase):
    async def test_newer_speech_drops_the_one_still_waiting(self):
        import asyncio
        agent = SlowAgent()
        d = Dispatcher(FakeSvc(), agent=agent, stt=None, wake=True)
        s = Session(room="301")
        first = asyncio.create_task(d._ask_agent("화장실 어디야", s, heard=True))
        await asyncio.sleep(0.05)
        second = await d._ask_agent("307호 가는 길", s, heard=True)
        self.assertIsNone(await first)                         # dropped, nothing said
        self.assertEqual(second, [{"kind": "say", "text": "307호 가는 길"}])
        self.assertEqual(agent.done, ["307호 가는 길"])

    async def test_typed_requests_are_never_dropped(self):
        import asyncio
        agent = SlowAgent()
        d = Dispatcher(FakeSvc(), agent=agent, stt=None, wake=True)
        s = Session(room="301")
        a, b = await asyncio.gather(d._ask_agent("하나", s, heard=False), d._ask_agent("둘", s, heard=False))
        self.assertEqual(sorted(agent.done), ["둘", "하나"])

    def test_said_to_oneself(self):
        import re
        from server.app import FILLER_RE
        squash = lambda t: re.sub(r"[\s,.!?~…]+", "", t)     # noqa: E731
        for t in ("오", "오, 대박", "신기해", "오 오 뭐야, 오와", "와 진짜 대박", "감사합니다"):
            with self.subTest(t=t):
                self.assertTrue(FILLER_RE.fullmatch(squash(t)))
        for t in ("오 307호 가자", "이거 뭐야", "아 화장실 어디야", "그만", "네 바꿔줘", "좋아 해줘"):
            with self.subTest(t=t):
                self.assertFalse(FILLER_RE.fullmatch(squash(t)))


class OwnVoice(unittest.TestCase):
    """The glasses' own spoken line, heard back through their mic, is not a request."""

    def setUp(self):
        self.s = Session(room="301")
        now = time.monotonic()
        self.s.said = [(now, "네, 무엇을 도와드릴까요?"), (now, "여자 화장실까지 24m, 초록 화살표를 따라가세요"),
                       (now, "실내등이 다 꺼졌는지 말해 주세요"), (now, "창문이 다 닫히고 잠겼는지 말해 주세요")]

    def test_echo_is_caught(self):
        for t in ("네, 무엇을 도와드릴까 하면 됐는데 오, 24m 초록 화살표를 따라가세요",
                  "초록 화살표를 따라가세요", "실내등이 다 꺼졌는지 말해 주세요"):
            with self.subTest(t=t):
                self.assertIsNotNone(Dispatcher._echo(t, self.s))

    def test_answers_are_not_echo(self):
        for t in ("실내등 다 꺼졌어", "창문 다 닫히고 잠겼어", "창문이 다 닫히고 잠겼어요", "실내등이 다 꺼졌는지 모르겠어",
                  "여자 화장실 가는 길 알려줘", "네 바꿔줘"):
            with self.subTest(t=t):
                self.assertIsNone(Dispatcher._echo(t, self.s))

    def test_old_lines_are_forgotten(self):
        self.s.said = [(time.monotonic() - 60, "초록 화살표를 따라가세요")]
        self.assertIsNone(Dispatcher._echo("초록 화살표를 따라가세요", self.s))


class Mishearings(unittest.TestCase):
    def test_known_mishearings_are_fixed(self):
        from server.stt import correct
        cases = {"홀로야, 점검표 뛰어줘": "홀로야, 점검표 띄워줘", "출입문 다 장갔어": "출입문 다 잠갔어",
                 "창문 닮겼어": "창문 닫혔어", "점검 종류": "점검 종료", "PC 꺼젔어": "PC 꺼졌어",
                 "점검 종류 뭐 있어?": "점검 종류 뭐 있어?", "307호 가는 길": "307호 가는 길"}
        for heard, want in cases.items():
            with self.subTest(heard=heard):
                self.assertEqual(correct(heard), want)
