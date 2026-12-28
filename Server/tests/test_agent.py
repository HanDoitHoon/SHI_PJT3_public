"""LangGraph agent in the agent slot, over a real WebSocket:
    .venv\\Scripts\\python -m unittest tests.test_agent -v"""
import json
import tempfile
import unittest
from pathlib import Path
from unittest import mock

from langchain_core.language_models.fake_chat_models import FakeListChatModel
from langchain_core.messages import AIMessage

from server.app import App, Config
from server.db import DB
from server.lg_agent import FALLBACK_SAY, LangGraphAgent
from server.nav import FloorNav, floor_for
from server.protocol import Confirm, Say, Vec3, actions_adapter
from server.service import Classroom, Session
from tests import test_e2e as base
from tests.test_e2e import first, kinds

DEMO_OBJECTS = Path(__file__).resolve().parents[1] / "fixtures" / "demo.objects.json"
ROOMS = Path(__file__).resolve().parents[2] / "Assets" / "Classroom" / "Data" / "Rooms"
PC004 = (-2.43, -2.59)


class ClassifyIntents(unittest.IsolatedAsyncioTestCase):
    """Field-utterance intent classification checks (fast, no WebSocket)."""

    def setUp(self):
        self.agent = LangGraphAgent(Classroom(DB(":memory:", DEMO_OBJECTS)))

    async def test_field_questions(self):
        cases = [
            # (text, focus, expected_intent)
            ("이 PC 원래 어디 거야?", "DEMO-PC-006", "slot_info"),
            ("이 pc 상태 어때?", "DEMO-PC-006", "slot_info"),
            ("여기 재산번호 몇 번이야?", "DEMO-PC-006", "slot_info"),
            ("이 자리 빈 자리야?", "DEMO-PC-006", "slot_info"),
            ("이 PC 원래 어디 거야?", None, "chat"),
            ("오늘 옮겨진 거 보여줘", None, "changes"),
            ("자리 이동한 PC 목록 알려줘", None, "changes"),
            ("방금 수정된 내역 있어?", None, "changes"),
            ("없어진 PC 있어?", None, "check_needed"),
            ("사라진 컴퓨터 보여줘", None, "check_needed"),
            ("위치 확인 필요한 PC 알려줘", None, "check_needed"),
            ("301호 몇 대야?", None, "room_summary"),
            ("여기 PC 총 몇 대 있어?", "DEMO-PC-006", "room_summary"),
            ("빈 자리 몇 개야?", None, "room_summary"),
            ("전체 현황 알려줘", None, "room_summary"),
            ("그럼 어떻게 해야 돼?", "DEMO-PC-006", "chat"),
            ("재산표는 어떻게 읽어?", "DEMO-PC-006", "chat"),
            ("홀로", None, "wake"),
            ("홀로야", None, "wake"),
            ("홀로님", None, "wake"),
            ("홀로, 오늘 옮겨진 거 보여줘", None, "changes"),
            ("홀로야, 오늘 옮겨진 거 보여줘", None, "changes"),
            ("헤이 홀로 301호 몇 대야?", None, "room_summary"),
            ("홀로렌즈 연결됐어?", None, "chat"),
        ]
        for text, focus, expected in cases:
            with self.subTest(text=text, focus=focus):
                out = await self.agent.classify({"text": text, "focus": focus})
                self.assertEqual(out["intent"], expected)

    async def test_wake_word_strips_prefix_only_at_word_boundary(self):
        out = await self.agent.classify({"text": "홀로야, 오늘 옮겨진 거 보여줘", "focus": None})
        self.assertEqual(out["text"], "오늘 옮겨진 거 보여줘")
        out2 = await self.agent.classify({"text": "홀로렌즈 연결됐어?", "focus": None})
        self.assertEqual(out2["text"], "홀로렌즈 연결됐어?")


class LangGraphE2E(base.E2E):
    async def asyncSetUp(self):
        self.app = App(Config(host="127.0.0.1", port=0, db_path=":memory:", agent="langgraph",
                              request_timeout=self.timeout))
        self.server = await self.app.start()
        port = self.server.sockets[0].getsockname()[1]
        from websockets.asyncio.client import connect
        self.ws = await connect(f"ws://127.0.0.1:{port}")
        self.n = 0

    async def test_slot_question_uses_the_touched_slot(self):
        await self.req(type="touch", objectId="DEMO-PC-006")
        m = await self.req(type="utterance", text="이 자리 상태 어때?")
        self.assertEqual(m["source"], "agent")
        say = first(m, "say")["text"]
        self.assertIn("DEMO-PC-006", say)
        self.assertIn("PC-006", say)

    async def test_changes_card_and_memory_across_turns(self):
        await self.req(type="touch", objectId="DEMO-PC-006")
        await self.req(type="photo", objectId="DEMO-PC-006", decoded="2023-0002")
        await self.req(type="utterance", text="여기로 바꿔")                 # Fast-Path move
        m = await self.req(type="utterance", text="오늘 바뀐 거 정리해줘")
        self.assertEqual(kinds(m), ["card", "say"])
        self.assertIn("PC-002: DEMO-PC-002 → DEMO-PC-006", first(m, "card")["lines"])
        m = await self.req(type="utterance", text="그럼 어떻게 해야 돼?")      # follow-up: chat branch
        self.assertEqual(kinds(m), ["say"])
        # both turns are remembered under this connection's thread
        agent = self.app.dispatch.agent
        thread = next(iter(agent.graph.checkpointer.storage))
        state = agent.graph.get_state({"configurable": {"thread_id": thread}})
        self.assertEqual(len(state.values["messages"]), 4)

    async def test_original_slot_question_uses_focus(self):
        await self.req(type="touch", objectId="DEMO-PC-006")
        m = await self.req(type="utterance", text="이 PC 원래 어디 거야?")
        self.assertEqual(m["source"], "agent")
        say = first(m, "say")["text"]
        self.assertIn("DEMO-PC-006", say)
        self.assertIn("PC-006", say)

    async def test_moved_question_returns_changes_card(self):
        await self.req(type="touch", objectId="DEMO-PC-006")
        await self.req(type="photo", objectId="DEMO-PC-006", decoded="2023-0002")
        await self.req(type="utterance", text="여기로 바꿔")
        m = await self.req(type="utterance", text="오늘 옮겨진 거 보여줘")
        self.assertEqual(m["source"], "agent")
        self.assertEqual(kinds(m), ["card", "say"])
        self.assertIn("PC-002: DEMO-PC-002 → DEMO-PC-006", first(m, "card")["lines"])

    async def test_missing_pc_question_highlights_real_slot(self):
        await self.req(type="touch", objectId="DEMO-PC-006")
        await self.req(type="photo", objectId="DEMO-PC-006", decoded="2023-0002")
        await self.req(type="utterance", text="여기로 바꿔")                 # displaces PC-006
        m = await self.req(type="utterance", text="없어진 PC 있어?")
        self.assertEqual(m["source"], "agent")
        self.assertEqual(kinds(m), ["card", "highlight", "say"])
        self.assertEqual(first(m, "highlight")["objectId"], "DEMO-PC-006")
        self.assertIn("1대", first(m, "say")["text"])

    async def test_room_count_question_returns_summary_card(self):
        m = await self.req(type="utterance", text="301호 몇 대야?")
        self.assertEqual(m["source"], "agent")
        self.assertEqual(kinds(m), ["card", "say"])
        self.assertIn("현황", first(m, "card")["title"])
        total = len(self.app.db.tracked_slots())
        self.assertIn(f"{total}자리", first(m, "say")["text"])

    async def test_wake_word_alone_and_with_question(self):
        m = await self.req(type="utterance", text="홀로야")
        self.assertEqual(m["source"], "agent")
        self.assertEqual(kinds(m), ["say"])
        self.assertIn("도와드릴까요", first(m, "say")["text"])

        m2 = await self.req(type="utterance", text="홀로야, 301호 몇 대야?")
        self.assertEqual(m2["source"], "agent")
        self.assertEqual(kinds(m2), ["card", "say"])
        self.assertIn("현황", first(m2, "card")["title"])


# the inherited E2E tests also run against this agent; mock-specific ones are skipped
for name in [n for n in dir(base.E2E) if n.startswith("test_")]:
    if name not in LangGraphE2E.__dict__:
        setattr(LangGraphE2E, name, unittest.skip("mock-agent test")(getattr(base.E2E, name)))


class FakeToolChatModel:
    """Chat model stub for the JSON router: a scripted AIMessage with tool_calls is answered as the
    router's JSON (its first call), the way gemma3 fills the schema."""

    def __init__(self, handler):
        self._handler = handler
        self.calls: list[list] = []

    async def ainvoke(self, messages, **_kwargs):
        self.calls.append(messages)
        res = self._handler(messages)
        if isinstance(res, Exception):
            raise res
        if getattr(res, "tool_calls", None):
            c = res.tool_calls[0]
            res = AIMessage(content=json.dumps({"for_me": True, "tool": c["name"], "destination": "", "name": "",
                                                **c["args"], "reply": ""}, ensure_ascii=False))
        return res


class ToolCallingAgent(unittest.IsolatedAsyncioTestCase):
    """Voice utterance -> tool selection -> Classroom protocol actions (fast, no Ollama needed)."""

    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        objects = ROOMS / "301.objects.json"
        if objects.exists() and floor_for(objects) is not None:
            self.db = DB(str(Path(self.tmp.name) / "t.db"), str(objects))
            self.svc = Classroom(self.db)
            self.svc.nav = FloorNav.load(floor_for(objects)).use_file(Path(self.tmp.name) / "3F.places.json")
            self.slot_id = self.db.tracked_slots()[0]
        else:
            self.db = DB(":memory:", DEMO_OBJECTS)
            self.svc = Classroom(self.db)
            self.slot_id = "DEMO-PC-006"
        self.s = Session(room=self.db.room, user_pos=Vec3(x=PC004[0], y=1.6, z=PC004[1]))

    def tearDown(self):
        self.db.conn.close()
        self.tmp.cleanup()

    def _agent(self, handler) -> tuple[LangGraphAgent, FakeToolChatModel]:
        fake = FakeToolChatModel(handler)
        return LangGraphAgent(self.svc, fake), fake

    async def test_navigate_307(self):
        agent, fake = self._agent(
            lambda _m: AIMessage(content="", tool_calls=[{"name": "navigate", "args": {"destination": "307호"}, "id": "1"}])
        )
        acts = await agent.run("307호 가는 길 알려줘", self.s)
        validated = actions_adapter.validate_python(acts)
        self.assertEqual(len(fake.calls), 1)                         # single LLM call
        self.assertIn("navigate(destination)", fake.calls[0][0].content)   # the tool menu in the prompt
        if self.svc.nav is not None:
            self.assertEqual([a.kind for a in validated], ["arrow", "say"])
            self.assertEqual(validated[0].to, "307")
            self.assertGreaterEqual(len(validated[0].path), 2)
        else:
            self.assertEqual([a.kind for a in validated], ["say"])

    async def test_navigate_exit(self):
        if self.svc.nav is not None:
            self.svc.nav.add_place("계단실 1", (-5.5, 2.5))
        agent, fake = self._agent(
            lambda _m: AIMessage(content="", tool_calls=[{"name": "navigate_exit", "args": {}, "id": "1"}])
        )
        acts = await agent.run("비상구", self.s)
        validated = actions_adapter.validate_python(acts)
        self.assertEqual(len(fake.calls), 1)
        if self.svc.nav is not None:
            self.assertEqual([a.kind for a in validated], ["arrow", "say"])
            self.assertIn("계단실 1", validated[1].text)
        else:
            self.assertEqual([a.kind for a in validated], ["say"])

    async def test_stop_navigation(self):
        agent, fake = self._agent(
            lambda _m: AIMessage(content="", tool_calls=[{"name": "stop_navigation", "args": {}, "id": "1"}])
        )
        acts = await agent.run("안내 그만", self.s)
        validated = actions_adapter.validate_python(acts)
        self.assertEqual(len(fake.calls), 1)
        self.assertEqual([a.kind for a in validated], ["arrow", "say"])
        self.assertEqual(validated[0].to, "")
        self.assertEqual(validated[0].path, [])
        self.assertIn("껐어요", validated[1].text)

    async def test_info_with_and_without_focus(self):
        agent, _ = self._agent(
            lambda _m: AIMessage(content="", tool_calls=[{"name": "info", "args": {}, "id": "1"}])
        )
        # without touched slot -> Say: look at its asset-tag QR
        self.s.last_slot = None
        acts_none = actions_adapter.validate_python(await agent.run("여기 자리 정보", self.s))
        self.assertEqual([a.kind for a in acts_none], ["say"])
        self.assertIn("모니터를 바라보고", acts_none[0].text)

        # with touched slot -> Status + Highlight + Card
        self.s.last_slot = self.slot_id
        acts = actions_adapter.validate_python(await agent.run("여기 자리 정보", self.s))
        self.assertEqual([a.kind for a in acts], ["status", "highlight", "card"])
        self.assertEqual(acts[2].objectId, self.slot_id)

    async def test_unknown_utterance_returns_single_say(self):
        # Empty reply (neither tool call nor content) -> fallback Say
        agent, _ = self._agent(lambda _m: AIMessage(content=""))
        acts = actions_adapter.validate_python(await agent.run("우주선 발사해줘", self.s))
        self.assertEqual([a.kind for a in acts], ["say"])
        self.assertEqual(acts[0].text, FALLBACK_SAY)

        # Unknown tool name -> fallback Say
        agent2, _ = self._agent(
            lambda _m: AIMessage(content="", tool_calls=[{"name": "launch_rocket", "args": {}, "id": "1"}])
        )
        acts2 = actions_adapter.validate_python(await agent2.run("우주선 발사해줘", self.s))
        self.assertEqual([a.kind for a in acts2], ["say"])
        self.assertEqual(acts2[0].text, FALLBACK_SAY)

    async def test_llm_exception_returns_single_say(self):
        agent, _ = self._agent(lambda _m: RuntimeError("ollama crashed"))
        acts = actions_adapter.validate_python(await agent.run("저기 307 쪽으로 데려다줄래?", self.s))
        self.assertEqual([a.kind for a in acts], ["say"])
        self.assertEqual(acts[0].text, FALLBACK_SAY)

    async def test_confirm_action_passed_through(self):
        confirm = Confirm(confirmId="c123", question="PC-002를 이 자리로 바꿀까요?")
        with mock.patch.object(self.svc, "relocate_here", return_value=[confirm, Say(text="바꿀까요?")]), \
             mock.patch.object(self.svc, "accept") as mock_accept:
            agent, _ = self._agent(
                lambda _m: AIMessage(
                    content="",
                    tool_calls=[{"name": "relocate_here", "args": {}, "id": "1"}],
                )
            )
            acts = actions_adapter.validate_python(await agent.run("이걸 여기로 옮겨줘", self.s))
            self.assertEqual([a.kind for a in acts], ["confirm", "say"])
            self.assertEqual(acts[0].confirmId, "c123")
            mock_accept.assert_not_called()

    async def test_fake_list_chat_model_and_no_llm_do_not_crash(self):
        agent_fake = LangGraphAgent(self.svc, FakeListChatModel(responses=["확인했어요."]))
        acts = actions_adapter.validate_python(await agent_fake.run("307호 가는 길 알려줘", self.s))
        self.assertEqual([a.kind for a in acts], ["say"])
        self.assertEqual(acts[0].text, "확인했어요.")

        agent_none = LangGraphAgent(self.svc, None)
        acts_none = actions_adapter.validate_python(await agent_none.run("307호 가는 길 알려줘", self.s))
        self.assertEqual([a.kind for a in acts_none], ["say"])

    async def test_memory_carries_previous_tool_turn_for_followup(self):
        def handler(messages):
            last = messages[-1].content
            if "307" in last:
                return AIMessage(content="", tool_calls=[{"name": "navigate", "args": {"destination": "307호"}, "id": "1"}])
            # follow-up: verify prior tool summary mentioning 307호 is in history
            history_text = " ".join(str(m.content) for m in messages[:-1])
            if "307호" in history_text:
                return AIMessage(content="", tool_calls=[{"name": "navigate", "args": {"destination": "307호"}, "id": "2"}])
            return AIMessage(content="")

        agent, _ = self._agent(handler)
        await agent.run("307호 가는 길 알려줘", self.s)
        acts = actions_adapter.validate_python(await agent.run("아까 그 방 다시", self.s))
        if self.svc.nav is not None:
            self.assertEqual([a.kind for a in acts], ["arrow", "say"])
            self.assertEqual(acts[0].to, "307")
        else:
            self.assertEqual([a.kind for a in acts], ["say"])

    async def test_trace_logging_and_dashboard_summary(self):
        from tools.agent_dashboard import load_traces, summarize_traces

        # In-memory DB does not write to default trace file
        mem_agent = LangGraphAgent(Classroom(DB(":memory:", DEMO_OBJECTS)))
        self.assertIsNone(mem_agent.trace_path)

        trace_file = Path(self.tmp.name) / "trace.jsonl"
        fake = FakeToolChatModel(
            lambda m: RuntimeError("boom") if "에러" in m[-1].content
            else AIMessage(content="", tool_calls=[{"name": "stop_navigation", "args": {}, "id": "1"}])
        )
        agent = LangGraphAgent(self.svc, fake, trace_path=trace_file)
        await agent.run("안내 그만", self.s)
        await agent.run("에러 테스트", self.s)

        rows = load_traces(trace_file)
        self.assertEqual(len(rows), 2)
        self.assertEqual(rows[0]["intent"], "command")
        self.assertEqual(rows[0]["path"], ["classify", "llm", "guard", "tools", "emit"])
        self.assertEqual(rows[0]["tool_calls"], [{"name": "stop_navigation", "args": {}}])
        self.assertEqual(rows[0]["status"], "ok")
        self.assertEqual(rows[1]["status"], "error")
        self.assertIn("RuntimeError", rows[1]["error"])

        summary = summarize_traces(rows)
        self.assertEqual(summary["total"], 2)
        self.assertEqual(summary["tool_rate"], 50.0)
        self.assertEqual(summary["errors"], 1)
        self.assertEqual(summary["tools"], [("stop_navigation", 1)])

    async def test_pc_location_navigation_not_blocked_by_guard(self):
        self.svc.glasses_nav = True
        cases = [
            ("30번 PC 어디 있어?", None, "301-PC-030", "30번 PC"),
            ("30분 PC 어디 있어?", None, "301-PC-030", "30번 PC"),
            ("4번 PC 찾아줘", None, "4번 PC", "4번 PC"),
            ("PC 위치 알려줘", "301-PC-004", "301-PC-004", "4번 PC"),
        ]
        for text, focus, llm_dest, expected_to in cases:
            with self.subTest(text=text):
                self.s.last_slot = focus
                agent, _ = self._agent(
                    lambda _m, d=llm_dest: AIMessage(
                        content="",
                        tool_calls=[{"name": "navigate", "args": {"destination": d}, "id": "1"}],
                    )
                )
                acts = actions_adapter.validate_python(await agent.run(text, self.s))
                self.assertEqual([a.kind for a in acts], ["arrow"])
                self.assertEqual(acts[0].to, expected_to)

        # Overheard unrelated talk with a slot id must still be blocked
        self.s.last_slot = "301-PC-030"
        agent_noise, _ = self._agent(
            lambda _m: AIMessage(
                content="",
                tool_calls=[{"name": "navigate", "args": {"destination": "301-PC-030"}, "id": "1"}],
            )
        )
        acts_noise = actions_adapter.validate_python(await agent_noise.run("점심 뭐 먹지", self.s))
        self.assertEqual(acts_noise, [])

    async def test_look_and_read_tag_tools_match_fastpath(self):
        # look -> Command(cmd="look") + Say("볼게요")
        agent_look, _ = self._agent(
            lambda _m: AIMessage(content="", tool_calls=[{"name": "look", "args": {}, "id": "1"}])
        )
        acts_look = actions_adapter.validate_python(await agent_look.run("이 화면 켜졌는지 봐줄래", self.s))
        self.assertEqual([a.kind for a in acts_look], ["command", "say"])
        self.assertEqual(acts_look[0].cmd, "look")
        self.assertEqual(acts_look[1].text, "볼게요")

        # overheard "어제 그거 봤어?" must NOT pass look guard
        acts_noise = actions_adapter.validate_python(await agent_look.run("어제 그거 봤어?", self.s))
        self.assertEqual(acts_noise, [])

        # read_tag without focus -> Say prompt
        agent_tag, _ = self._agent(
            lambda _m: AIMessage(content="", tool_calls=[{"name": "read_tag", "args": {}, "id": "1"}])
        )
        self.s.last_slot = None
        acts_no_slot = actions_adapter.validate_python(await agent_tag.run("이 PC 큐알 스캔해 줄래", self.s))
        self.assertEqual([a.kind for a in acts_no_slot], ["say"])
        self.assertEqual(acts_no_slot[0].text, "몇 번 자리인지 먼저 말해 주세요")

        # read_tag with focus -> Command(cmd="read_tag", arg=slot)
        self.s.last_slot = self.slot_id
        acts_tag = actions_adapter.validate_python(await agent_tag.run("이 PC 큐알 스캔해 줄래", self.s))
        self.assertEqual([a.kind for a in acts_tag], ["command"])
        self.assertEqual(acts_tag[0].cmd, "read_tag")
        self.assertEqual(acts_tag[0].arg, self.slot_id)

    async def test_info_guard_allows_equipment_what_and_blocks_noise(self):
        self.s.last_slot = self.slot_id
        agent, _ = self._agent(
            lambda _m: AIMessage(content="", tool_calls=[{"name": "info", "args": {}, "id": "1"}])
        )
        acts = actions_adapter.validate_python(await agent.run("이 장비 뭔지 알려줘", self.s))
        self.assertEqual([a.kind for a in acts], ["status", "highlight", "card"])

        acts_noise = actions_adapter.validate_python(await agent.run("뭔가, 뭔가 다름", self.s))
        self.assertEqual(acts_noise, [])

        self.s.last_slot = None
        acts_noise2 = actions_adapter.validate_python(await agent.run("이거 어떻게 만든 거야", self.s))
        self.assertEqual(acts_noise2, [])

    async def test_messages_history_is_bounded(self):
        from server.lg_agent import MAX_HISTORY_MESSAGES

        agent, _ = self._agent(lambda _m: AIMessage(content="확인했어요."))
        for i in range(10):
            await agent.run(f"질문 {i}", self.s)
        state = agent.graph.get_state({"configurable": {"thread_id": self.s.sid}})
        self.assertEqual(len(state.values["messages"]), MAX_HISTORY_MESSAGES)


if __name__ == "__main__":
    unittest.main()
