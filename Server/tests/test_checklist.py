"""점검표 판정: the rule table, the judge, the graph's checklist branch, the router and its guard.
    .venv\\Scripts\\python -m unittest tests.test_checklist -v
No model needed: fake chat models stand in for the LLM (tools/eval_agent.py runs the real one)."""
import json
import sqlite3
import unittest
from pathlib import Path

from langchain_core.messages import AIMessage

from server import checklist as ck
from server.app import App, Config, Dispatcher
from server.db import DB
from server.lg_agent import FALLBACK_SAY, LangGraphAgent
from server.protocol import Vec3, actions_adapter
from server.service import Classroom, Session
from tests import test_e2e as base
from tests.test_e2e import first, kinds

ROOT = Path(__file__).resolve().parents[1]
FULL_CLOSING = Path(__file__).resolve().parent / "fixtures" / "dt_closing_full.json"   # 8 items (the live one has 4)
DEMO_OBJECTS = ROOT / "fixtures" / "demo.objects.json"
EVAL = json.loads((ROOT / "fixtures" / "eval" / "checklist.json").read_text(encoding="utf-8"))["cases"]
ROUTE = json.loads((ROOT / "fixtures" / "eval" / "route.json").read_text(encoding="utf-8"))["cases"]


class Numbers(unittest.TestCase):
    def test_read_out_numbers(self):
        for said, want in [("이십사", 24), ("삼천오백", 3500), ("영점칠팔", 0.78), ("공점칠", 0.7), ("십", 10),
                           ("오십오", 55), ("백", 100), ("이만", 20000), ("칠", 7)]:
            with self.subTest(said=said):
                self.assertAlmostEqual(ck.ko_number(said), want)

    def test_words_are_not_numbers(self):
        cl = ck.Checklist.load(ck.FACILITY)
        temp = cl.by_id["temperature"]
        for said in ["이 정도면 괜찮아", "이거 사용 중이야", "오늘 일단 봤어", "사이에 있어", "천천히 볼게"]:
            with self.subTest(said=said):
                self.assertIsNone(ck.find_number(said, temp.number)[0])

    def test_counts_are_not_readings(self):
        cl = ck.Checklist.load(ck.FACILITY)
        self.assertIsNone(ck.find_number("PC 2대 안 켜져", cl.by_id["temperature"].number)[0])
        self.assertEqual(ck.find_number("3,500시간", cl.by_id["projector"].number)[0], 3500)
        self.assertEqual(ck.find_number("0점8", cl.by_id["extinguisher"].number)[0], 0.8)


class Judge(unittest.TestCase):
    def setUp(self):
        self.cl = ck.Checklist.load(ck.FACILITY)

    def grades(self, text: str, current) -> dict:
        cur = self.cl.by_id[current] if current else None
        return {r.item: ck.judge(self.cl.by_id[r.item], r, []).grade for r in ck.parse(self.cl, text, cur)}

    def test_rule_cases_of_the_eval_set(self):
        """Every answer marked rules=true is graded right without any model."""
        cases = [c for c in EVAL if c["rules"]]
        self.assertGreaterEqual(len(cases), 40)
        for c in cases:
            with self.subTest(text=c["text"]):
                self.assertEqual(self.grades(c["text"], c["current"]), c["expect"])

    def test_taken_back(self):
        self.assertEqual(self.grades("에어컨 소리 안 나고 시원해", None), {"aircon": "정상"})
        self.assertEqual(self.grades("멀티탭 먼지 없어", None), {"power_strip": "정상"})
        self.assertEqual(self.grades("고장 안 났어", "pc"), {"pc": "정상"})

    def test_worst_word_wins(self):
        self.assertEqual(self.grades("유도등 켜져 있는데 깜빡여", None), {"exit_light": "주의"})
        self.assertEqual(self.grades("온도 24도인데 탄 냄새 나", None), {"temperature": "위험"})

    def test_model_can_only_make_it_worse(self):
        aircon = self.cl.by_id["aircon"]
        fine = ck.judge(aircon, ck.Reading(item="aircon", llm_state="잘 작동", source="llm"), [])
        self.assertEqual(fine.grade, "확인 필요")                  # the model's "fine" is checked by a person
        leak = ck.judge(aircon, ck.Reading(item="aircon", llm_state="물 샘", source="llm"), [])
        self.assertEqual(leak.grade, "위험")

    def test_symptoms_the_table_does_not_know(self):
        pc = self.cl.by_id["pc"]
        self.assertEqual(ck.judge(pc, ck.Reading(item="pc", symptom="키보드 키 빠짐"), []).grade, "확인 필요")
        self.assertEqual(ck.judge(pc, ck.Reading(item="pc", symptom="본체에서 연기"), []).grade, "위험")

    def test_trend_turns_a_normal_reading_into_a_warning(self):
        ext = self.cl.by_id["extinguisher"]
        past = [{"value": 0.95, "grade": "정상"}, {"value": 0.86, "grade": "정상"}]
        v = ck.judge(ext, ck.Reading(item="extinguisher", value=0.77), past)
        self.assertEqual(v.grade, "주의")
        self.assertIn("0.95 → 0.86 → 0.77MPa", v.trend)
        self.assertIn("기준 밖", v.trend)                          # 0.77 - 0.09 = 0.68 next time
        self.assertIn("교체를 준비", v.action)
        steady = [{"value": 0.90, "grade": "정상"}, {"value": 0.89, "grade": "정상"}]
        self.assertEqual(ck.judge(ext, ck.Reading(item="extinguisher", value=0.88), steady).grade, "정상")

    def test_repeat_is_noted(self):
        pc = self.cl.by_id["pc"]
        v = ck.judge(pc, ck.Reading(item="pc", states=["안 켜짐"]), [{"value": None, "grade": "주의"}])
        self.assertEqual(v.repeat, "지난 점검에도 주의")

    def test_template_says_why_and_what_to_do(self):
        ext = self.cl.by_id["extinguisher"]
        v = ck.judge(ext, ck.Reading(item="extinguisher", value=0.6), [])
        self.assertEqual(ck.template(v), "기준 0.7~0.98MPa. 압력이 기준 밖이에요. 소화기를 바꾸거나 다시 충전하세요.")


class Closing(unittest.TestCase):
    """The default table: the closing round (마감 점검), where off and locked is 정상."""
    CASES = [
        ("PC 다 꺼졌어", None, {"pc": "정상"}), ("모니터 하나 켜져 있어", None, {"pc": "주의"}),
        ("컴퓨터 안 꺼져 있네", None, {"pc": "주의"}), ("안 켜져 있어", "pc", {"pc": "정상"}),
        ("프로젝터 켜져 있어", None, {"projector": "주의"}), ("빔 안 나와", None, {"projector": "정상"}),
        ("에어컨 아직 돌아가", None, {"aircon": "주의"}), ("에어컨 안 돌아가", None, {"aircon": "정상"}),
        ("충전기 꽂혀 있어", None, {"power_strip": "주의"}), ("멀티탭 불 들어와 있어", None, {"power_strip": "주의"}),
        ("충전기 다 뽑았어", None, {"power_strip": "정상"}), ("멀티탭 뜨거워", None, {"power_strip": "위험"}),
        ("창문 열려 있어", None, {"window": "주의"}), ("창문 안 잠겼어", None, {"window": "주의"}),
        ("아무도 없어요", "people", {"people": "정상"}), ("한 명 남아 있어", "people", {"people": "주의"}),
        ("불 다 꺼졌어", None, {"lights": "정상"}), ("형광등 하나 안 꺼졌어", None, {"lights": "주의"}),
        ("불이 났어", None, {"lights": "위험"}), ("앞문 잠갔어", None, {"door": "정상"}),
        ("출입문 안 잠겼어", None, {"door": "주의"}), ("PC 불량이야", None, {"pc": "주의"}),
        ("PC랑 프로젝터 다 꺼졌어", None, {"pc": "정상", "projector": "정상"}),
        ("에어컨이랑 창문 다 닫혔어", None, {"aircon": "확인 필요", "window": "정상"}),
    ]

    def test_closing_answers(self):
        cl = ck.Checklist.load(FULL_CLOSING)
        self.assertEqual(cl.id, "dt_closing")
        for text, cur, want in self.CASES:
            with self.subTest(text=text):
                rs = ck.parse(cl, text, cl.by_id[cur] if cur else None)
                self.assertEqual({r.item: ck.judge(cl.by_id[r.item], r, []).grade for r in rs}, want)

    def test_jamgwosseo_is_locked(self):
        """"잠궜어 / 잠궈 놨어", as people say 잠갔어: locked in both rooms, but not when it is still to be done."""
        for room in ("dt_closing", "room_307"):
            cl = ck.Checklist.load(ck.CHECKLISTS / f"{room}.json")
            door = cl.by_id["door"]
            for text, want in (("출입문 다 잠궜어", "정상"), ("문 잠궈 놨어", "정상"), ("출입문 잠궈놨어요", "정상"),
                               ("문 다 잠궈져 있어", "정상"), ("출입문 안 잠궜어", "주의"), ("문 못 잠궜어", "주의"),
                               ("문 안 잠궈 놨어", "주의"), ("출입문 잠궈야 돼", "확인 필요"),
                               ("문 잠궈져 있지 않아", "확인 필요")):
                with self.subTest(room=room, text=text):
                    self.assertEqual([ck.judge(door, r, []).grade for r in ck.parse(cl, text, door)], [want])

    def test_closing_eval_rule_cases(self):
        """Every rule case in fixtures/eval/closing.json passes without an LLM."""
        cl = ck.Checklist.load(FULL_CLOSING)
        cases = [c for c in json.loads((ROOT / "fixtures" / "eval" / "closing.json").read_text(encoding="utf-8"))["cases"]
                 if c["rules"]]
        self.assertGreaterEqual(len(cases), 50)
        for c in cases:
            with self.subTest(text=c["text"]):
                cur = cl.by_id[c["current"]] if c["current"] else None
                rs = [r for r in ck.parse(cl, c["text"], cur) if r.heard]
                self.assertEqual({r.item: ck.judge(cl.by_id[r.item], r, []).grade for r in rs}, c["expect"])


class ClosingFlow(unittest.IsolatedAsyncioTestCase):
    """Full 8-item closing round (마감 점검) through LangGraphAgent."""

    async def test_full_closing_round_from_start_to_door(self):
        db = DB(":memory:", DEMO_OBJECTS)
        agent = LangGraphAgent(Classroom(db), None, checklist=FULL_CLOSING)   # the 8-item closing round
        s = Session(room=db.room)

        acts = actions_adapter.validate_python(await agent.run("마감 점검 시작", s))
        self.assertEqual(acts[0].title, "DT 교육장 마감 점검 0/8")
        self.assertIn("PC·모니터부터", acts[1].text)

        answers = [
            ("PC 다 끄고 나왔어", "정상"),
            ("프로젝터 안 껐어", "주의"),
            ("에어컨 멈췄어", "정상"),
            ("멀티탭에 불 들어와 있어", "주의"),
            ("창문 다 닫혔어", "정상"),
            ("아무도 안 계셔", "정상"),
            ("불 다 꺼졌어", "정상"),
            ("출입문 잠금 완료", "정상"),
        ]
        for text, expected_grade in answers:
            acts = actions_adapter.validate_python(await agent.run(text, s))
            self.assertIn(expected_grade, acts[-1].text)

        self.assertIsNone(s.checklist)                                  # closed automatically on door
        self.assertEqual(acts[0].title, "DT 교육장 마감 점검 결과")
        self.assertIn("주의 2 · 정상 6", acts[-1].text)


class Records(unittest.TestCase):
    def test_runs_results_and_history(self):
        conn = sqlite3.connect(":memory:")
        conn.row_factory = sqlite3.Row
        store, cl = ck.Store(conn), ck.Checklist.load(ck.FACILITY)
        ext = cl.by_id["extinguisher"]
        for n, value in enumerate([0.95, 0.86]):
            run = store.start(cl.id, ts=1000.0 + n)
            store.record(run, ck.judge(ext, ck.Reading(item="extinguisher", value=value), []), "말")
            store.finish(run)
        run = store.start(cl.id)
        self.assertEqual([h["value"] for h in store.history("extinguisher", before_run=run)], [0.95, 0.86])
        store.record(run, None, "다음", item="exit_light")
        self.assertEqual(store.results(run)["exit_light"]["grade"], ck.SKIPPED)
        self.assertEqual(ck.next_item(cl, store.results(run)).id, "exit_path")
        self.assertEqual(store.unfinished(cl.id, since=0), run)
        self.assertEqual(ck.card(cl, store.results(run)).lines[1], "2. 비상구 통로: 지금 차례")


class FakeJson:
    """A chat model stub: handler(messages) -> reply text (JSON for the router / reader, prose to explain)."""

    def __init__(self, handler):
        self.handler = handler
        self.calls: list[list] = []

    def bind_tools(self, tools):
        return self

    async def ainvoke(self, messages, **_kw):
        self.calls.append(messages)
        out = self.handler(messages)
        if isinstance(out, Exception):
            raise out
        return out if isinstance(out, AIMessage) else AIMessage(content=out if isinstance(out, str) else json.dumps(out))


def route(tool="none", reply="", **args):
    return json.dumps({"tool": tool, "destination": args.get("destination", ""), "name": args.get("name", ""),
                       "reply": reply}, ensure_ascii=False)


class Agent(unittest.IsolatedAsyncioTestCase):
    def setUp(self):
        self.db = DB(":memory:", DEMO_OBJECTS)
        self.svc = Classroom(self.db)
        self.s = Session(room=self.db.room, user_pos=Vec3(x=-2.4, y=1.6, z=-2.6))

    def agent(self, handler=None) -> LangGraphAgent:
        return LangGraphAgent(self.svc, FakeJson(handler) if handler else None, checklist=ck.FACILITY)

    async def say(self, agent, text) -> list:
        return actions_adapter.validate_python(await agent.run(text, self.s))

    def test_card_off_and_where_are_not_checklist_words(self):
        a = self.agent()
        self.assertFalse(a.claims("점검표 꺼", self.s))                 # no run: not a start
        self.assertTrue(a.claims("점검표 띄워줘", self.s))
        self.s.checklist = a.ck_store.start(a.checklist.id)             # a run open: still not a status
        self.assertFalse(a.claims("홀로야 점검표 꺼", self.s))
        self.assertFalse(a.claims("내 위치 어디야", self.s))

    # ---------------------------------------------------------- router + guard
    async def test_json_route_runs_the_tool(self):
        a = self.agent(lambda m: route("places"))
        acts = await self.say(a, "어디 갈 수 있어?")
        self.assertEqual([x.kind for x in acts], ["say"])             # demo room has no floor: a say
        self.assertIn("도면", acts[0].text)

    async def test_json_route_none_stays_quiet(self):
        a = self.agent(lambda m: route())
        self.assertEqual(await self.say(a, "뭔가, 뭔가 다름"), [])       # talk not meant for the glasses
        self.assertEqual(await self.say(a, "아 배고프다"), [])
        acts = await self.say(a, "점검 어떻게 해?")                      # a command word: ask again
        self.assertEqual(acts[0].text, FALLBACK_SAY)
        a2 = self.agent(lambda m: route(reply="점검은 '점검 시작'이라고 말하면 돼요."))
        acts = await self.say(a2, "점검 어떻게 해?")
        self.assertEqual(acts[0].text, "점검은 '점검 시작'이라고 말하면 돼요.")

    async def test_a_model_that_ignores_the_format_is_taken_as_prose(self):
        a = self.agent(lambda m: "<think>음</think>안녕하세요. 무엇을 도와드릴까요?")
        acts = await self.say(a, "안녕")
        self.assertEqual(acts[0].text, "안녕하세요. 무엇을 도와드릴까요?")

    async def test_guard_blocks_tools_on_overheard_talk(self):
        """What a small model really picked on overheard talk (data/agent_trace.jsonl, 12/09-12/10)."""
        before = None if self.svc.nav is None else list(self.svc.nav.names())
        calls = {"정신": ("save_place", {"name": "계단실 1"}), "뱀": ("save_place", {"name": "비상구"}),
                 "제가 생각했을 때는": ("navigate", {"destination": "307호"}),
                 "2차례": ("accept", {}), "생각한 거랑": ("save_place", {"name": "생각한 거랑"})}
        for text, (name, args) in calls.items():
            with self.subTest(text=text):
                a = self.agent(lambda m, n=name, g=args: route(n, **g))
                self.assertEqual(await self.say(a, text), [])
        self.assertEqual(before, None if self.svc.nav is None else list(self.svc.nav.names()))

    async def test_guard_lets_what_was_said_run(self):
        g = self.agent().guard
        text = "여기를 계단실 1로 저장해"
        out = await g({"text": text, "intent": "command", "tool_calls": [
            {"name": "save_place", "args": {"name": "계단실 1"}, "id": "1"}], "messages": []})
        self.assertEqual(out["tool_calls"][0]["args"], {"name": "계단실 1"})
        out = await g({"text": "저기 307 쪽으로 데려다줄래?", "intent": "command", "tool_calls": [
            {"name": "navigate", "args": {"destination": "307호"}, "id": "1"}], "messages": []})
        self.assertTrue(out["tool_calls"])
        # an argument the tool does not take is dropped (a small model sent info(destination=...))
        out = await g({"text": "이 자리 정보 좀 보여줘", "intent": "slot_info", "tool_calls": [
            {"name": "info", "args": {"destination": "자리"}, "id": "1"}], "messages": []})
        self.assertEqual(out["tool_calls"][0]["args"], {})

    async def test_guard_never_lets_a_write_through_on_noise(self):
        g = self.agent().guard
        writes = [("save_place", {"name": "계단실 1"}), ("relocate_here", {}),
                  ("navigate", {"destination": "307호"}), ("accept", {})]
        for c in [c for c in ROUTE if c.get("noise")]:
            for name, args in writes:
                with self.subTest(text=c["text"], tool=name):
                    out = await g({"text": c["text"], "intent": "chat", "messages": [],
                                   "tool_calls": [{"name": name, "args": args, "id": "1"}]})
                    self.assertEqual(out["tool_calls"], [])

    # ---------------------------------------------------------- the checklist branch
    async def test_checklist_round_without_a_model(self):
        a = self.agent()
        acts = await self.say(a, "체크리스트 띄워줘")
        self.assertEqual([x.kind for x in acts], ["card", "say"])
        self.assertEqual(acts[0].title, "DT 교육장 점검 0/9")
        self.assertIn("비상구 유도등부터", acts[1].text)
        self.assertIsNotNone(self.s.checklist)

        acts = await self.say(a, "켜져 있어요")
        self.assertTrue(acts[1].text.startswith("비상구 유도등 정상. 다음은 비상구 통로."), acts[1].text)
        self.assertEqual(acts[0].lines[0], "1. 비상구 유도등: 켜짐 · 정상")

        acts = await self.say(a, "비상구 앞에 박스 쌓여 있어")
        self.assertIn("비상구 통로 물건 있음, 주의. 통로에 놓인 물건을 치우세요.", acts[1].text)

        acts = await self.say(a, "소화기")                              # named, nothing said: asked, not recorded
        self.assertIn("소화기 압력: 소화기 게이지 바늘 값이나 색을 말해 주세요.", acts[1].text)
        self.assertNotIn("extinguisher", a.ck_store.results(self.s.checklist))

        acts = await self.say(a, "영점육")
        self.assertIn("소화기 압력 0.6MPa, 위험.", acts[1].text)
        self.assertIn("기준 0.7~0.98MPa", acts[1].text)

        acts = await self.say(a, "다음")                               # skip 실내 온도
        self.assertIn("실내 온도 건너뛸게요. 다음은 습도.", acts[1].text)

        acts = await self.say(a, "남은 거 뭐야")
        self.assertIn("9개 중 4개 봤어요. 지금은 습도", acts[1].text)

        acts = await self.say(a, "점검표 끝")
        self.assertEqual(acts[0].title, "DT 교육장 점검 결과")
        self.assertIn("위험 1 · 주의 1 · 정상 1 · 건너뜀 1", acts[1].text)
        self.assertIn("안 본 항목 5개", acts[1].text)
        self.assertIn("소화기 압력 위험", acts[1].text)
        self.assertIsNone(self.s.checklist)

    async def test_last_answer_closes_the_round(self):
        a = self.agent()
        await self.say(a, "점검표 시작")
        run = self.s.checklist
        for it in a.checklist.items[:-1]:
            a.ck_store.record(run, None, "", item=it.id)
        acts = await self.say(a, "프로젝터 잘 나와")
        self.assertIn("DT 교육장 점검 끝", acts[-1].text)
        self.assertEqual(acts[0].title, "DT 교육장 점검 결과")
        self.assertIsNone(self.s.checklist)

    async def test_resume_the_same_day(self):
        a = self.agent()
        await self.say(a, "체크리스트")
        await self.say(a, "유도등 켜져 있어")
        self.s = Session(room=self.db.room)                            # reconnected
        acts = await self.say(a, "체크리스트 띄워줘")
        self.assertIn("이어서 할게요 (1/9)", acts[1].text)
        acts = await self.say(a, "체크리스트 새로 시작")
        self.assertEqual(acts[0].title, "DT 교육장 점검 0/9")

    async def test_the_model_reads_what_the_rules_do_not_know_and_explains(self):
        def handler(messages):
            system = str(messages[0].content)
            if "분류기" in system:                                     # read: pick one of the item's states
                return {"state": "작동 이상", "value": None, "symptom": ""}
            return "바람이 약하면 필터가 막혔을 수 있어요. 필터 청소를 요청하세요."
        a = self.agent(handler)
        await self.say(a, "체크리스트")
        acts = await self.say(a, "에어컨 바람이 찔끔 나와")
        self.assertIn("냉난방기 작동 이상, 주의. 바람이 약하면 필터가 막혔을 수 있어요.", acts[1].text)
        row = a.ck_store.results(self.s.checklist)["aircon"]
        self.assertEqual((row["grade"], row["source"]), ("주의", "llm"))

    async def test_answers_and_commands_while_open(self):
        a = self.agent()
        await self.say(a, "체크리스트")
        self.assertTrue(a.claims("아니 꺼져 있어", self.s))                # an answer that starts like "취소"
        for text in ["PC 7번 정보 보여줘", "비상구 앞으로 가자", "그만", "307호 가는 길 알려줘", "재산표 읽어줘"]:
            with self.subTest(text=text):
                self.assertFalse(a.claims(text, self.s))
        self.assertTrue(a.claims("소화기 상태", self.s))                   # named alone: asked for
        self.assertTrue(a.claims("PC 키보드 키가 빠졌어", self.s))          # words the table lacks
        a.ck_store.record(self.s.checklist, None, "", item="exit_light")
        self.assertTrue(a.claims("비상구 쪽 깨끗해", self.s))              # the passage, not the exit route

    async def test_a_number_the_model_reads_must_have_been_said(self):
        def handler(messages):
            said = str(messages[-1].content)
            if "스물여덟" in said:
                return {"state": "기타", "value": 28, "symptom": ""}
            return {"state": "기타", "value": 31, "symptom": "숫자가 높음"}   # 31 was never said
        a = self.agent(handler)
        await self.say(a, "체크리스트")
        await self.say(a, "온도계가 스물여덟 도야")
        row = a.ck_store.results(self.s.checklist)["temperature"]
        self.assertEqual((row["value"], row["grade"], row["measured"]), (28.0, "주의", "28도"))
        await self.say(a, "온도계 숫자가 높아")
        row = a.ck_store.results(self.s.checklist)["temperature"]
        self.assertEqual((row["value"], row["grade"], row["measured"]), (None, "확인 필요", "숫자가 높음"))

    async def test_an_explanation_that_contradicts_the_grade_is_replaced(self):
        for wrong in ["소화기는 정상이에요.", "괜찮아요, 그냥 쓰셔도 돼요.", "압력이 0.5라서 위험해요."]:
            with self.subTest(wrong=wrong):
                self.s = Session(room=self.db.room)
                a = self.agent(lambda m, w=wrong: w)
                await self.say(a, "체크리스트 새로")
                acts = await self.say(a, "소화기 압력 영점육")
                self.assertIn("소화기 압력 0.6MPa, 위험. 기준 0.7~0.98MPa. 압력이 기준 밖이에요.", acts[1].text)


class Routing(base.E2E):
    """Over the WebSocket: checklist answers reach the agent before the Fast-Path rules."""

    async def asyncSetUp(self):
        self.app = App(Config(host="127.0.0.1", port=0, db_path=":memory:", agent="langgraph",
                              request_timeout=self.timeout))
        self.server = await self.app.start()
        self.app.dispatch.agent.checklist = ck.Checklist.load(ck.FACILITY)   # the table these tests know
        port = self.server.sockets[0].getsockname()[1]
        from websockets.asyncio.client import connect
        self.ws = await connect(f"ws://127.0.0.1:{port}")
        self.n = 0

    async def test_answers_are_not_route_requests(self):
        m = await self.req(type="utterance", text="안전 점검 시작")
        self.assertEqual(m["source"], "agent")
        self.assertIn("DT 교육장 점검 시작", first(m, "say")["text"])
        m = await self.req(type="utterance", text="비상구 유도등 꺼져 있어")  # "비상구" would be the exit route
        self.assertEqual(kinds(m), ["card", "say"])
        self.assertIn("비상구 유도등 꺼짐, 위험.", first(m, "say")["text"])
        m = await self.req(type="utterance", text="남은 거 뭐야")
        self.assertIn("9개 중 1개 봤어요", first(m, "say")["text"])
        m = await self.req(type="utterance", text="점검표 끝")
        self.assertIn("끝", first(m, "say")["text"])

    async def test_mock_agent_has_no_checklist(self):
        self.app.dispatch.agent = type("Mock", (), {"run": None})()
        self.assertFalse(self.app.dispatch._claims("체크리스트", Session()))


class Gate(unittest.TestCase):
    def test_open_checklist_hears_answers_without_the_wake_word(self):
        db = DB(":memory:", DEMO_OBJECTS)
        svc = Classroom(db)
        agent = LangGraphAgent(svc, None, checklist=ck.FACILITY)
        d = Dispatcher(svc, agent, None, wake=True)
        s = Session()
        self.assertIsNone(d._gate("유도등 켜져 있어", s))                   # nothing open: not for the glasses
        self.assertIsNone(d._gate("체크리스트 띄워줘", s))                   # starting it needs "홀로야"
        s.checklist = agent.ck_store.start(agent.checklist.id)
        # outside the listening window: a value or a state of an item, not a passer-by's "괜찮아"
        for text, heard in [("유도등 켜져 있어", True), ("켜져 있어요", True), ("아 괜찮아", False),
                            ("다음", False), ("점심 뭐 먹지", False), ("에어컨 좀 켜 줘", False)]:
            with self.subTest(text=text):
                s.awake_until = 0
                self.assertEqual(d._gate(text, s), text if heard else None)
        for item in ("exit_light", "exit_path"):
            agent.ck_store.record(s.checklist, None, "", item=item)
        for text in ("영점팔", "초록색이에요"):                              # the extinguisher's turn
            s.awake_until = 0
            self.assertEqual(d._gate(text, s), text)


if __name__ == "__main__":
    unittest.main()
