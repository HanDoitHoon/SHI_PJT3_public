"""점검표 등록 (web): saving checks the file, fills a new item's words, the agent re-reads it, hello sends it."""
import json
import os
import tempfile
import time
import unittest
from pathlib import Path
from unittest import mock

from server import checklist as ck
from server.db import DB
from server.lg_agent import LangGraphAgent
from server.service import Classroom, Session
from tests.test_checklist import DEMO_OBJECTS
from tools import inspect_view as iv


class Save(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        root = Path(self.tmp.name)
        (root / "srv").mkdir(); (root / "dev").mkdir()
        self.srv, self.dev = root / "srv", root / "dev"
        self.p = [mock.patch.object(iv, "CHECKLISTS", self.srv), mock.patch.object(iv, "DEVICE_CHECKLISTS", self.dev)]
        for p in self.p:
            p.start()

    def tearDown(self):
        for p in self.p:
            p.stop()
        self.tmp.cleanup()

    def new(self, **kw):
        d = {"id": "room_302", "title": "302호 마감", "room": "302호",
             "spots": [{"name": "배전반", "x": 1, "z": -2, "r": 1.5}],
             "items": [{"name": "배전반", "ask": "배전반 문 닫혔는지 말해 주세요", "spot": "배전반",
                        "action": {"주의": "문을 닫으세요"}}]}
        d.update(kw)
        return d

    def test_new_checklist_is_written_twice_and_loads(self):
        out = iv.save_checklist(self.new())
        self.assertTrue(out["ok"], out)
        cl = ck.Checklist.load(self.srv / "room_302.json")
        it = cl.items[0]
        self.assertEqual((it.id, it.spot, it.aliases), ("item1", "배전반", ["배전반"]))
        self.assertEqual((self.dev / "room_302.json").read_text(encoding="utf-8"),
                         (self.srv / "room_302.json").read_text(encoding="utf-8"))
        # the default words judge plain answers
        r = [x for x in ck.parse(cl, "배전반 이상 없어", it) if x.heard][0]
        self.assertEqual(ck.judge(it, r, []).grade, "정상")
        r = [x for x in ck.parse(cl, "배전반 고장났어", it) if x.heard][0]
        self.assertEqual(ck.judge(it, r, []).grade, "주의")

    def test_bad_input_is_refused_and_nothing_written(self):
        for d, word in [(self.new(id="Bad Id"), "ID"), (self.new(items=[]), "항목"),
                        (self.new(items=[{"name": "x", "ask": ""}]), "질문"),
                        (self.new(items=[{"name": "x", "ask": "y", "spot": "없는곳"}]), "위치")]:
            out = iv.save_checklist(d)
            self.assertIn(word, out.get("error", ""), d)
        self.assertEqual(list(self.srv.iterdir()), [])

    def test_existing_states_are_kept(self):
        d = json.loads(ck.DEFAULT.read_text(encoding="utf-8"))
        d["items"][0]["ask"] = "PC 꺼졌어요?"
        self.assertTrue(iv.save_checklist(d)["ok"])
        saved = json.loads((self.srv / "dt_closing.json").read_text(encoding="utf-8"))
        self.assertEqual(saved["items"][0]["ask"], "PC 꺼졌어요?")
        self.assertEqual(saved["items"][0]["states"], json.loads(ck.DEFAULT.read_text(encoding="utf-8"))["items"][0]["states"])


class Reload(unittest.IsolatedAsyncioTestCase):
    async def test_agent_reads_the_file_again_and_hello_sends_it(self):
        with tempfile.TemporaryDirectory() as t:
            path = Path(t) / "dt_closing.json"
            path.write_text(ck.DEFAULT.read_text(encoding="utf-8"), encoding="utf-8")
            agent = LangGraphAgent(Classroom(DB(":memory:", DEMO_OBJECTS)), None, checklist=path)
            self.assertIn("PC·모니터", agent.checklist_json())
            d = json.loads(path.read_text(encoding="utf-8"))
            d["items"][0]["name"] = "컴퓨터"
            path.write_text(json.dumps(d, ensure_ascii=False), encoding="utf-8")
            os.utime(path, (time.time() + 5, time.time() + 5))
            s = Session()
            await agent.run("마감 점검 시작", s)
            self.assertEqual(agent.checklist.items[0].name, "컴퓨터")
            path.write_text("{broken", encoding="utf-8")                       # a bad file keeps the last good one
            os.utime(path, (time.time() + 9, time.time() + 9))
            agent._ck_fresh()
            self.assertEqual(agent.checklist.items[0].name, "컴퓨터")


if __name__ == "__main__":
    unittest.main()
