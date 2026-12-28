"""Checklist spots: the item checked where you stand is asked there; one elsewhere gets arrows."""
import json
import unittest

from server import checklist as ck
from server.db import DB
from server.lg_agent import LangGraphAgent
from server.protocol import client_adapter, actions_adapter
from server.service import Classroom, Session
from tests.test_checklist import DEMO_OBJECTS, FULL_CLOSING


class Spots(unittest.IsolatedAsyncioTestCase):
    def setUp(self):
        self.db = DB(":memory:", DEMO_OBJECTS)
        self.agent = LangGraphAgent(Classroom(self.db), None, checklist=FULL_CLOSING)
        self.s = Session(room=self.db.room)

    async def say(self, text):
        return actions_adapter.validate_python(await self.agent.run(text, self.s))

    def test_items_carry_their_spot(self):
        cl = ck.Checklist.load(FULL_CLOSING)
        self.assertEqual(cl.by_id["projector"].spot, "교탁")
        self.assertEqual(cl.by_id["window"].spot, "창가")
        self.assertIsNone(cl.by_id["pc"].spot)
        res = {"pc": {"grade": "정상"}}
        self.assertEqual(ck.next_item(cl, res).id, "projector")              # in order
        self.assertEqual(ck.next_item(cl, res, "창가").id, "window")         # here first

    async def test_walking_to_a_spot_asks_what_is_there(self):
        self.assertEqual(self.agent.near(self.s, "교탁"), [])                # no checklist open
        await self.say("마감 점검 시작")
        acts = self.agent.near(self.s, "창가")
        self.assertIn("창문", acts[0].text)
        acts = await self.say("창문 다 닫았어")                               # answered where you stand
        self.assertIn("창문 정상", acts[-1].text)
        self.assertEqual(self.agent.near(self.s, "창가"), [])                # nothing left there
        acts = self.agent.near(self.s, "교탁")
        self.assertIn("프로젝터", acts[0].text)
        self.assertIn("멀티탭", acts[0].text)                                # both at the lectern

    async def test_next_item_elsewhere_names_it_without_arrows(self):
        await self.say("마감 점검 시작")
        acts = await self.say("PC 다 끄고 나왔어")                            # next: 프로젝터 at 교탁
        self.assertFalse([a for a in acts if a.kind == "arrow"])            # a checklist walks you nowhere unasked
        self.assertTrue(any(a.kind == "say" and "교탁" in a.text for a in acts))
        self.agent.near(self.s, "교탁")
        acts = await self.say("프로젝터 껐어")                                # next: 냉난방기, no spot
        self.assertFalse([a for a in acts if a.kind == "arrow"])

    def test_near_message_parses(self):
        m = client_adapter.validate_python({"type": "near", "reqId": "r1", "spot": "교탁"})
        self.assertEqual(m.spot, "교탁")

    def test_device_copy_has_the_same_spots(self):
        from pathlib import Path
        here = Path(__file__).resolve().parents[2]
        dev = json.loads((here / "Assets/Classroom/Resources/Checklists/dt_closing.json").read_text(encoding="utf-8"))
        self.assertEqual(dev["spots"], json.loads(ck.DEFAULT.read_text(encoding="utf-8"))["spots"])


if __name__ == "__main__":
    unittest.main()
