"""English mode: English words in, English on the glasses, Korean in the records."""
import asyncio
import json
import time
import unittest

from server import checklist as ck
from server import english, fastpath
from server.app import Dispatcher, is_filler
from server.db import DB
from server.lg_agent import LangGraphAgent
from server.protocol import AudioStart, ConfirmReply, Hello, Utterance
from server.service import Classroom, Session
from server.stt import Transcript
from tests.test_checklist import DEMO_OBJECTS

CL = ck.Checklist.load(ck.DEFAULT)


def grades(text: str, current: str = "pc") -> dict:
    """item -> grade, as the rules alone read it (None: named, nothing said about it)."""
    return {r.item: ck.judge(CL.by_id[r.item], r, []).grade if r.heard else None
            for r in ck.parse(CL, text, CL.by_id[current])}


class Answers(unittest.TestCase):
    def check(self, cases):
        for text, want in cases:
            with self.subTest(text=text):
                self.assertEqual(grades(text), want)

    def test_plain(self):
        self.check([
            ("The PCs are off", {"pc": "정상"}),
            ("All the computers and monitors are off.", {"pc": "정상"}),
            ("Everything's off", {"pc": "정상"}),
            ("They're all off now", {"pc": "정상"}),
            ("Off", {"pc": "정상"}),
            ("One monitor is still on.", {"pc": "주의"}),
            ("The lights are on", {"lights": "주의"}),
            ("The door is locked", {"door": "정상"}),
            ("The front door is open", {"door": "주의"}),
            ("All windows are closed and locked", {"window": "정상"}),
            ("The window is slightly open", {"window": "주의"}),
        ])

    def test_turned_around_by_not(self):
        self.check([
            ("The PCs are not off", {"pc": "주의"}),
            ("The lights aren't off yet", {"lights": "주의"}),
            ("The lights aren’t off yet", {"lights": "주의"}),
            ("I forgot to turn off the lights", {"lights": "주의"}),
            ("The door isn't locked", {"door": "주의"}),
            ("The windows are closed but not locked", {"window": "주의"}),
            ("All the PCs are off except one", {"pc": "주의"}),
            ("The PCs are off but one is still on", {"pc": "주의"}),
            ("Some of the lights are off", {"lights": "주의"}),
            ("No lights are on", {"lights": "정상"}),
            ("None of the PCs are on", {"pc": "정상"}),
            ("The lights are not on", {"lights": "정상"}),
            ("No, they are on", {"pc": "주의"}),
            ("No they are on", {"pc": "주의"}),                   # Whisper leaves the comma out
            ("No the lights are on", {"lights": "주의"}),
            ("It's not off it's on", {"pc": "주의"}),
        ])

    def test_state_before_the_item_and_several_at_once(self):
        self.check([
            ("I locked the door", {"door": "정상"}),
            ("I turned off the lights and closed the windows", {"lights": "정상", "window": "정상"}),
            ("The PCs and the lights are off", {"pc": "정상", "lights": "정상"}),
            ("I turned off the PCs and the lights", {"pc": "정상", "lights": "정상"}),
            ("PCs are off, lights are off, the door is locked and one window is open",
             {"pc": "정상", "lights": "정상", "door": "정상", "window": "주의"}),
            ("The PCs are off, and the lights?", {"pc": "정상", "lights": None}),
            ("The door and the windows are locked", {"door": "정상", "window": "정상"}),
            ("The front lights are off", {"lights": "정상"}),          # "front" is not "…n't"
        ])

    def test_danger_and_faults(self):
        self.check([
            ("There is smoke coming from the PC", {"pc": "위험"}),
            ("I smell something burning", {"pc": "위험"}),
            ("The monitor is on fire", {"pc": "위험"}),
            ("The window is broken", {"window": "주의"}),
            ("There's no smoke, the PCs are off", {"pc": "정상"}),
            ("The lights are okay", {"lights": "정상"}),
            ("The lights are not okay", {"lights": "주의"}),
        ])

    def test_not_a_result(self):
        """Asked for, asked about, a bare okay, or a guess: never 정상."""
        self.check([
            ("Turn off the lights", {"lights": None}),
            ("Are the lights off?", {"lights": None}),
            ("Okay", {"pc": None}),
            ("No problem", {}),
            ("I'm off to lunch", {"pc": None}),
            ("The meeting is on Monday", {"pc": None}),
            ("I think the door is locked", {"door": "확인 필요"}),
            ("I'm not sure if the lights are off", {"lights": "주의"}),
        ])

    def test_korean_answers_still_read_the_same(self):
        for text, want in (("PC 다 꺼졌어", {"pc": "정상"}), ("불 안 꺼졌어", {"lights": "주의"}),
                           ("PC랑 불 다 꺼졌어", {"pc": "정상", "lights": "정상"})):
            self.assertEqual(grades(text), want)

    def test_recorded_under_korean_names(self):
        r = ck.parse(CL, "There is smoke, the PC is broken", CL.by_id["pc"])[0]
        self.assertEqual((r.danger, r.bad), (["연기"], ["고장"]))


class Commands(unittest.TestCase):
    def test_which_command(self):
        for text, want in (
                ("Stop", "stop_all"), ("stop it please", "stop_all"), ("Read the asset tag", "read_tag"),
                ("Where is PC 12?", "nav_pc"), ("Take me to seat number 4", "nav_pc"),
                ("Take me to room 301", "nav_go"), ("How do I get to the restroom?", "nav_go"),
                ("Where is the restroom", "nav_go"), ("Take me to the cafeteria", "nav_go"),
                ("Where is the emergency exit?", "nav_exit"), ("Stop guidance", "nav_stop"),
                ("Yes", "accept"), ("Yes, please", "accept"), ("Cancel", "cancel"), ("No, thanks", "cancel"),
                ("Check this monitor", "look"), ("What is this?", "info"), ("Move it here", "relocate_here"),
                ("English, please", "lang_en"), ("영어로 바꿔줘", "lang_en"), ("Switch to Korean", "lang_ko"),
                ("Korean please", "lang_ko"), ("한국어로 바꿔줘", "lang_ko"),
                # not for the rules: the LLM, or nobody
                ("Where is my phone?", None), ("I want to go to lunch", None), ("No smoking here", None),
                ("What's the weather like", None)):
            with self.subTest(text=text):
                self.assertEqual((fastpath.match(text) or (None,))[0], want)
        self.assertEqual(fastpath.checklist_start("Start the checklist"), "")
        self.assertIsNone(fastpath.checklist_start("The PCs are off"))

    def test_places(self):
        for text, want in (("Take me to room 301", "301호"), ("Where is the restroom", "화장실"),
                           ("take me to the men's room please", "남자 화장실"), ("Take me to the fourth floor", "4층"),
                           ("Show me the way to the restroom on the 4th floor", "4층 화장실"),
                           ("Take me to the cafeteria", "cafeteria")):
            self.assertEqual(fastpath.destination(text), want)
        self.assertEqual(fastpath._pc_dest("Where is PC 12?"), "12번 PC")
        self.assertEqual(english.digits("Where is PC five?"), "Where is PC 5?")

    def test_wake_word(self):
        for text in ("Holo, start the checklist", "Hey Holo start the checklist", "hollow. start the checklist"):
            self.assertIn("start the checklist", fastpath.WAKE_RE.sub("", text))
            self.assertNotEqual(fastpath.WAKE_RE.sub("", text), text)
        self.assertIsNone(fastpath.WAKE_RE.match("Hologram is on"))
        self.assertTrue(is_filler("Oh wow, nice"))
        self.assertFalse(is_filler("the lights are right there"))


class FakeLlm:
    """Stands in for the translation of sentences the table does not know."""
    def __init__(self, reply):
        self.reply, self.asked = reply, []

    async def ainvoke(self, prompt):
        self.asked.append(prompt)
        return type("R", (), {"content": self.reply})()


class Session_(unittest.TestCase):
    """The server's whole way, without sockets: English in, English out, Korean kept."""
    def setUp(self):
        self.svc = Classroom(DB(":memory:", DEMO_OBJECTS))
        self.svc.glasses_nav = True
        self.agent = LangGraphAgent(self.svc, None, trace_path="")
        self.d = Dispatcher(self.svc, self.agent, stt=None)
        self.s = Session()
        self.n = 0

    def send(self, msg):
        return asyncio.run(self.d.handle(msg, self.s))

    def say(self, text):
        self.n += 1
        r = self.send(Utterance(type="utterance", reqId=str(self.n), text=text))
        return r, " ".join(a.text for a in r.actions if a.kind == "say")

    def no_korean(self, r):
        for a in r.actions:
            for t in [getattr(a, "text", ""), getattr(a, "title", ""), getattr(a, "question", ""), *getattr(a, "lines", [])]:
                self.assertIsNone(english.HANGUL.search(t or ""), t)

    def test_a_whole_inspection(self):
        self.send(Hello(type="hello", reqId="h", lang="en"))
        said = []
        for text in ("Start the checklist", "The PCs are off", "The lights are still on", "What's left?", "skip"):
            r, line = self.say(text)
            self.no_korean(r)
            said.append(line)
        self.assertIn("Starting the closing inspection: 4 items. Start with the PCs and monitors.", said[0])
        self.assertIn("PCs and monitors OK. Next:", said[1])
        self.assertIn("room lights on, Caution. Turn off the lights before you leave.", said[2])
        self.assertIn("2 of 4 done.", said[3])
        run = self.s.checklist
        r, line = self.say("All windows are closed")
        self.no_korean(r)
        self.assertIn("Finished the closing inspection", line)
        self.assertIn("Caution 1", line)
        rows = self.agent.ck_store.results(run)                      # the report's side
        self.assertEqual((rows["pc"]["grade"], rows["pc"]["measured"]), ("정상", "꺼짐"))
        self.assertEqual((rows["lights"]["grade"], rows["lights"]["measured"]), ("주의", "켜짐"))
        self.assertEqual(rows["lights"]["said"], "The lights are still on")
        self.assertEqual(rows["door"]["grade"], ck.SKIPPED)

    def test_switching_and_back(self):
        r, line = self.say("영어로 바꿔줘")
        self.assertEqual([(a.cmd, a.arg) for a in r.actions if a.kind == "command"], [("lang", "en")])
        self.assertEqual(line, "English from now on")
        self.assertEqual(self.say("Stop guidance")[1], "Guidance is off")
        self.assertEqual(self.say("안내 꺼")[1], "Guidance is off")      # the console's buttons send Korean
        self.assertEqual(self.say("Korean, please")[1], "한국어로 할게요")
        self.assertEqual(self.say("안내 꺼")[1], "길 안내를 껐어요")

    def test_the_glasses_get_korean_place_names(self):
        self.s.lang = "en"
        r, _ = self.say("Take me to room 301")
        self.assertEqual([a.to for a in r.actions], ["301호"])
        r, _ = self.say("Where is the emergency exit?")
        self.assertEqual([a.to for a in r.actions], ["비상구"])

    def test_an_older_app_stays_korean(self):
        r = self.send(Hello(type="hello", reqId="h"))
        self.assertIn("서버에 연결됐어요", r.actions[0].text)

    def test_checklist_copy_keeps_ids_and_spots(self):
        r = self.send(Hello(type="hello", reqId="h", lang="en"))
        d, ko = json.loads(r.checklist), json.loads(ck.DEFAULT.read_text(encoding="utf-8"))
        self.assertEqual(d["items"][1]["name"], "room lights")
        self.assertEqual([i["id"] for i in d["items"]], [i["id"] for i in ko["items"]])
        self.assertEqual(d["spots"], ko["spots"])

    def test_answers_are_not_taken_for_its_own_voice(self):
        """The questions hold the words of the answers ("… the door is locked or open")."""
        self.s.lang = "en"
        self.say("Start the checklist")
        for text in ("The PCs are off", "All the lights are off", "The door is locked", "The door is open",
                     "All the windows are closed", "All the windows are open"):
            for it in english.checklist_words("dt_closing").values():
                self.s.said = [(time.monotonic(), f"Next: {it['name']}. {it['ask']}.")]
                self.assertIsNone(self.d._echo(text, self.s), (text, it["ask"]))

    def test_cancel_a_question(self):
        self.s.lang = "en"
        r = self.send(ConfirmReply(type="confirm_reply", reqId="c", confirmId="x", accept=False))
        self.assertEqual(r.actions[0].text, "Cancelled")


class WakeWordPicksTheLanguage(unittest.TestCase):
    def test_wake_lang(self):
        for text, lang in (("Hey Holo, start the checklist.", "en"), ("Hey, Holo.", "en"), ("Holo, what's left?", "en"),
                           ("헤이 홀로", "en"), ("헤이 홀로, 스타트 더 체크리스트", "en"), ("홀로야", "ko"),
                           ("홀로야, 301호 어디야?", "ko"), ("홀로 남은 거 뭐야", "ko"), ("헤이 홀로야, 점검 시작", "ko"),
                           ("Holo, 화장실 어디야", "ko"), ("The PCs are off", None), ("다 꺼졌어", None),
                           ("Hey, look at that", None)):
            with self.subTest(text):
                self.assertEqual(fastpath.wake_lang(text), lang)

    def setUp(self):
        svc = Classroom(DB(":memory:", DEMO_OBJECTS))
        svc.glasses_nav = True
        self.heard = []
        self.d = Dispatcher(svc, LangGraphAgent(svc, None, trace_path=""), self, wake=True)
        self.s = Session()

    def transcribe(self, pcm, rate, lang, wake):                        # stands in for Whisper
        text = pcm.decode()
        return Transcript(text=text, audio_s=1.0, ms=1.0, lang=wake(text) or lang)

    def hear(self, text):
        r = asyncio.run(self.d.handle(AudioStart(type="audio_start", reqId="a"), self.s, text.encode()))
        return r, [a.arg for a in r.actions if a.kind == "command" and a.cmd == "lang"]

    def test_the_glasses_follow(self):
        r, lang = self.hear("Hey Holo, start the checklist")
        self.assertEqual(lang, ["en"])
        self.assertIn("Starting the closing inspection", next(a.text for a in r.actions if a.kind == "say"))
        self.assertIn("room lights", r.checklist)                       # the copy kept for a lost link, too
        r, lang = self.hear("The PCs are off")                          # no wake word: goes on in English
        self.assertEqual((lang, self.s.lang), ([], "en"))
        r, lang = self.hear("홀로야, 남은 거 뭐야")
        self.assertEqual((lang, self.s.lang), (["ko"], "ko"))
        self.assertIn("4개 중 1개", " ".join(a.text for a in r.actions if a.kind == "say"))
        self.assertEqual(self.hear("홀로야, 실내등 다 꺼졌어")[1], [])     # already Korean: nothing to switch

    def test_asking_for_the_other_one_wins(self):
        self.assertEqual(self.hear("Hey Holo, Korean, please")[1], ["ko"])
        self.assertEqual(self.s.lang, "ko")


class UnknownSentences(unittest.TestCase):
    KO = "창문 열림, 주의. 비가 들이칠 수 있으니 2분 안에 닫으세요."

    def test_by_the_llm(self):
        llm = FakeLlm("Rain may come in, so close it within 2 minutes.")
        out = asyncio.run(english.say(self.KO, lambda t: self.ask(llm, t)))
        self.assertEqual(out, "windows open, Caution. Rain may come in, so close it within 2 minutes.")
        self.assertEqual(len(llm.asked), 1)                            # only the one the table lacks

    @staticmethod
    async def ask(llm, text):
        return (await llm.ainvoke(text)).content

    def test_bad_translation_or_no_llm(self):
        for reply in ("Close it within 5 minutes.", "창문을 닫으세요"):
            out = asyncio.run(english.say(self.KO, lambda t, r=reply: self.ask(FakeLlm(r), t)))
            self.assertEqual(out, "windows open, Caution.")
        self.assertEqual(asyncio.run(english.say(self.KO)), "windows open, Caution.")
        self.assertIn("English", asyncio.run(english.say("비가 들이칠 수 있어요")))


class EveryClosingSentence(unittest.TestCase):
    def test_the_table_matches_the_checklist(self):
        """An item, state or action renamed in Korean must not silently lose its English."""
        d = json.loads(ck.DEFAULT.read_text(encoding="utf-8"))
        words = english.checklist_words(d["id"])
        for it in d["items"]:
            self.assertEqual(set(words[it["id"]]["states"]), {s["name"] for s in it["states"]})
            self.assertEqual(set(words[it["id"]]["action"]), set(it["action"]))


if __name__ == "__main__":
    unittest.main()
