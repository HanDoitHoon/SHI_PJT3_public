"""명령어 목록 (rules/commands.json): today's rules as data, and commands added on the dashboard."""
import json
import shutil
import tempfile
import unittest
from pathlib import Path
from unittest import mock

from server import fastpath
from server.db import DB
from server.service import Classroom, Session
from tests.test_checklist import DEMO_OBJECTS
from tools import inspect_view as iv


class CommandList(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.file = Path(self.tmp.name) / "commands.json"
        shutil.copy(fastpath.COMMANDS, self.file)
        self.p = mock.patch.object(fastpath, "COMMANDS", self.file)
        self.p.start()
        fastpath._cache["mtime"] = None
        self.doc = json.loads(self.file.read_text(encoding="utf-8"))

    def tearDown(self):
        self.p.stop()
        fastpath._cache["mtime"] = None
        self.tmp.cleanup()

    def save(self, cmds):
        out = iv.save_commands({"commands": cmds})
        fastpath._cache["mtime"] = None
        return out

    def test_the_file_holds_every_built_in_action(self):
        acts = {c["action"] for c in self.doc["commands"]}
        self.assertTrue(set(fastpath.HANDLERS) <= acts)

    def test_added_say_and_go_commands_run(self):
        cmds = [{"id": "custom_1", "name": "탕비실", "action": "go", "arg": "탕비실", "phrases": ["탕비실 가자"]},
                {"id": "custom_2", "name": "도움말", "action": "say", "arg": "홀로야 하고 말해 주세요", "phrases": ["도움말"]},
                *self.doc["commands"]]
        self.assertTrue(self.save(cmds)["ok"])
        name, fn = fastpath.match("탕비실가자")                                    # spaces do not matter
        self.assertEqual(name, "custom_1")
        name, fn = fastpath.match("도움말 줘")
        acts = fn(Classroom(DB(":memory:", DEMO_OBJECTS)), Session())
        self.assertEqual(acts[0].text, "홀로야 하고 말해 주세요")

    def test_off_and_phrase_added_to_built_in(self):
        cmds = json.loads(json.dumps(self.doc["commands"]))
        for c in cmds:
            if c["id"] == "stop_all":
                c["off"] = True
            if c["id"] == "nav_places":
                c["phrases"] = ["구경할 데 추천"]
        self.assertTrue(self.save(cmds)["ok"])
        self.assertNotEqual((fastpath.match("그만") or ("",))[0], "stop_all")
        self.assertEqual(fastpath.match("구경할 데 추천")[0], "nav_places")

    def test_fixed_rules_keep_their_pattern_and_bad_input_is_refused(self):
        cmds = json.loads(json.dumps(self.doc["commands"]))
        for c in cmds:
            if c["id"] == "nav_go":
                c["patterns"] = ["아무거나"]
        self.assertTrue(self.save(cmds)["ok"])
        self.assertEqual(fastpath.match("301호 가는 길 알려줘")[0], "nav_go")
        before = self.file.read_text(encoding="utf-8")
        for bad, word in [([{"id": "x", "name": "x", "action": "say", "arg": "a", "patterns": ["("]}], "정규식"),
                          ([{"id": "x", "name": "x", "action": "go", "phrases": ["가"]}], "갈 곳"),
                          ([{"id": "x", "name": "x", "action": "rm -rf", "phrases": ["a"]}], "모르는 동작"),
                          ([{"id": "x", "name": "x", "action": "say", "arg": "a"}], "말을")]:
            self.assertIn(word, self.save(bad).get("error", ""))
        self.assertEqual(self.file.read_text(encoding="utf-8"), before)

    def test_checklist_command_names_one(self):
        cmds = [{"id": "c1", "name": "시설 점검", "action": "checklist", "arg": "dt_classroom", "phrases": ["시설 점검 해보자"]},
                *self.doc["commands"]]
        self.assertTrue(self.save(cmds)["ok"])
        self.assertEqual(fastpath.checklist_start("시설 점검 해보자"), "dt_classroom")
        self.assertEqual(fastpath.checklist_start("점검표 시작"), "")
        self.assertIsNone(fastpath.checklist_start("점검 시작"))


if __name__ == "__main__":
    unittest.main()
