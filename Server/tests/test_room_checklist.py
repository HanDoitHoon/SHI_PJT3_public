"""Walking into a room switches to that room's checklist (the "room" set on the 점검표 등록 page)."""
import json
import tempfile
import unittest
from pathlib import Path
from unittest import mock

from server import checklist as ck
from server import fastpath
from server.db import DB
from server.lg_agent import LangGraphAgent
from server.protocol import actions_adapter
from server.service import Classroom, Session
from tests.test_checklist import DEMO_OBJECTS


class RoomChecklist(unittest.IsolatedAsyncioTestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        d = Path(self.tmp.name)
        (d / "dt_closing.json").write_text(ck.DEFAULT.read_text(encoding="utf-8"), encoding="utf-8")
        (d / "room_302.json").write_text(json.dumps({
            "id": "room_302", "title": "302호 점검", "room": "302호",
            "items": [{"id": "panel", "name": "배전반", "aliases": ["배전반"], "ask": "배전반 문 닫혔어요?",
                       "states": [{"name": "정상", "grade": "정상", "say": ["닫"]}]}]}, ensure_ascii=False), encoding="utf-8")
        self.p = mock.patch.object(ck, "CHECKLISTS", d)
        self.p.start()
        self.agent = LangGraphAgent(Classroom(DB(":memory:", DEMO_OBJECTS)), None, checklist=d / "dt_closing.json")
        self.s = Session()

    def tearDown(self):
        self.p.stop()
        self.tmp.cleanup()

    async def say(self, text):
        return actions_adapter.validate_python(await self.agent.run(text, self.s))

    async def test_room_switches_and_back(self):
        acts, sent = self.agent.enter(self.s, "302호")
        self.assertIn("302호 점검", acts[0].text)
        self.assertIn("room_302", sent)
        out = await self.say("점검표 시작")
        self.assertIn("302호 점검", out[0].title)
        hit = fastpath.match("그만")                                             # the round ends (Fast-Path)
        hit[1](self.agent.svc, self.s)
        self.assertFalse(self.s.touring)
        self.assertEqual(self.agent.enter(self.s, "303호"), ([], None))           # mid-run: no switch
        await self.say("점검표 끝")
        self.assertEqual(self.agent.enter(self.s, "303호"), ([], None))           # no checklist there: keep
        acts, sent = self.agent.enter(self.s, "301호")                           # back: the 마감 점검
        self.assertIn("마감 점검", acts[0].text)
        out = await self.say("점검표 시작")
        self.assertIn("마감 점검", out[0].title)


class RoundOfRooms(unittest.IsolatedAsyncioTestCase):
    """The same checklist in every room, each room's answers kept apart; in a 점검 round, walking into
    a room opens its own run at once."""

    def setUp(self):
        self.agent = LangGraphAgent(Classroom(DB(":memory:", DEMO_OBJECTS)), None)
        self.s = Session()

    async def say(self, text):
        return actions_adapter.validate_python(await self.agent.run(text, self.s))

    def runs(self):
        rows = self.agent.ck_store.conn.execute("SELECT room, finished IS NOT NULL FROM checklist_runs ORDER BY id").fetchall()
        return [tuple(r) for r in rows]

    async def test_not_touring_nothing_opens(self):
        self.agent.enter(self.s, "301호")
        acts, _ = self.agent.enter(self.s, "302호")
        self.assertEqual(acts, [])
        self.assertIsNone(self.s.checklist)

    async def test_round_opens_each_room_and_keeps_them_apart(self):
        self.agent.enter(self.s, "301호")
        out = await self.say("점검표 시작")
        self.assertIn("301호", out[0].title)
        await self.say("PC 모니터 다 꺼졌어")
        r301 = self.s.checklist
        acts, sent = self.agent.enter(self.s, "302호")                   # walked on: 302호's own run, shown
        self.assertIn("302호", acts[0].text)
        self.assertIn("시작", acts[0].text)
        self.assertIn("302호", acts[1].title)
        self.assertIn("0/", acts[1].title)                                 # 301호's answers are not here
        self.assertIsNotNone(sent)
        self.assertNotEqual(self.s.checklist, r301)
        await self.say("다 했어")
        self.assertEqual(self.runs(), [("301호", 0), ("302호", 1)])
        acts, _ = self.agent.enter(self.s, "301호")                      # back: 301호 goes on where it was
        self.assertIn("이어서", acts[0].text)
        self.assertEqual(self.s.checklist, r301)
        self.assertIn("1/", acts[1].title)
        acts, _ = self.agent.enter(self.s, "302호")                      # done today: not opened again
        self.assertIn("끝냈어요", acts[0].text)
        self.assertIsNone(self.s.checklist)

    async def test_history_is_per_room(self):
        st = self.agent.ck_store
        a = st.start("dt_closing", room="301호")
        b = st.start("dt_closing", room="302호")
        st.conn.execute("INSERT INTO checklist_readings(ts,run,item,grade) VALUES(1,?,'pc','주의')", (a,))
        c = st.start("dt_closing", room="302호")
        self.assertEqual(st.history("pc", before_run=c), [])                      # 301호's is not 302호's
        self.assertEqual(len(st.history("pc", before_run=st.start("dt_closing", room="301호"))), 1)

    async def test_two_sessions_keep_their_own(self):
        other = Session()
        self.agent.enter(self.s, "302호")
        out = actions_adapter.validate_python(await self.agent.run("점검표 시작", other))
        self.assertIn("마감 점검", out[0].title)


if __name__ == "__main__":
    unittest.main()
