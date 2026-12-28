"""음성 메모: "홀로야, 기록해줘" ... "기록 종료" (server/memo.py), on scripted STT."""
import asyncio
import datetime as dt
import json
import tempfile
import unittest
from pathlib import Path
from unittest import mock

from websockets.asyncio.client import connect

from server import app as app_mod, fastpath, memo
from server.app import App, Config
from server.stt import Transcript
from tools import checklist_report, inspect_view


class Heard:
    """STT that "hears" the bytes it is given."""
    def transcribe(self, pcm, rate=16000, lang="ko", wake=None):
        return Transcript(text=pcm.decode("utf-8"), lang=lang, audio_s=1.0, ms=1.0, raw="")


class Words(unittest.TestCase):
    def test_opening_and_closing_words(self):
        for t in ("기록해줘", "기록 해 줘.", "메모해줘", "특이사항 기록해줘", "기록 시작", "기록할게", "메모 남겨줘"):
            self.assertTrue(fastpath.find("memo_start", t), t)
        for t in ("기록 종료", "기록종료.", "기록 끝", "메모 끝!", "물도 새 기록 종료해줘", "기록 끝낼게요"):
            self.assertTrue(fastpath.find("memo_end", t), t)

    def test_talk_about_records_is_neither(self):
        for t in ("점검 기록 보여줘", "지난 기록이 어디 있어", "기록 종료 버튼이 고장났어", "이상 없음으로 기록해줘"):
            self.assertIsNone(fastpath.find("memo_start", t), t)
            self.assertIsNone(fastpath.find("memo_end", t), t)


class Memo(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.db = Path(self.tmp.name) / "room.db"
        self.app = App(Config(host="127.0.0.1", port=0, db_path=str(self.db), context_db=":memory:", stt="none",
                              agent_delay=0.01))
        self.app.dispatch.stt = Heard()
        self.server = await self.app.start()
        self.url = f"ws://127.0.0.1:{self.server.sockets[0].getsockname()[1]}"
        self.ws = await connect(self.url)
        self.n = 0

    async def asyncTearDown(self):
        await self.ws.close()
        self.server.close()
        await self.server.wait_closed()
        self.app.db.conn.close()
        self.tmp.cleanup()

    async def recv(self):
        return json.loads(await asyncio.wait_for(self.ws.recv(), 5))

    async def send(self, **m):
        await self.ws.send(json.dumps(m, ensure_ascii=False))

    async def stream(self, text):
        self.n += 1
        await self.send(type="audio_start", reqId=f"a{self.n}")
        await self.ws.send(text.encode())
        await self.send(type="audio_end", reqId=f"a{self.n}")

    async def say(self, text):
        await self.stream(text)
        return (await self.recv())["actions"]

    def stored(self):
        return memo.recent(self.app.db.conn)

    async def test_everything_said_until_the_closing_words(self):
        await self.say("")                                                    # the link is up
        next(iter(self.app.links.values()))[0].place = "307호"                # as lg_agent.enter sets it
        acts = await self.say("홀로야, 기록해줘")
        self.assertEqual([a["kind"] for a in acts], ["say", "card"])
        acts = await self.say("배관 옆에 녹이 있고")                          # no wake word, no answer aloud
        self.assertEqual([a["kind"] for a in acts], ["card"])
        self.assertIn("배관 옆에 녹이 있고", acts[0]["lines"])
        await self.say("비상구 쪽으로 가는 길에 물도 새")                       # a route rule would take this
        acts = await self.say("내일 다시 봐야 해, 기록 종료")
        self.assertIn("3문장", acts[0]["text"])
        m, = self.stored()
        self.assertEqual(m["lines"], ["배관 옆에 녹이 있고", "비상구 쪽으로 가는 길에 물도 새", "내일 다시 봐야 해"])
        self.assertEqual(m["room"], "307호")
        self.assertIsNotNone(m["finished"])

    async def test_needs_the_wake_word_to_open(self):
        self.assertEqual(await self.say("기록해줘"), [])
        self.assertEqual(self.stored(), [])

    async def test_opened_and_filled_in_one_breath(self):
        await self.say("홀로야, 기록해줘 천장에 금이 갔어")
        await self.say("기록 종료")
        self.assertEqual(self.stored()[0]["lines"], ["천장에 금이 갔어"])

    async def test_sentences_sent_together_keep_their_order(self):
        for t in ("홀로야 기록해줘", "하나", "둘", "셋", "기록 끝"):
            await self.stream(t)
        for _ in range(5):
            await self.recv()
        self.assertEqual(self.stored()[0]["lines"], ["하나", "둘", "셋"])

    async def test_a_request_with_the_wake_word_still_runs_and_is_not_written(self):
        await self.say("홀로야 기록해줘")
        await self.say("첫 문장")
        self.assertIn("arrow", [a["kind"] for a in await self.say("홀로야, 안내 꺼줘")])
        acts = await self.say("홀로야, 그만")                                   # stops everything, the memo is kept
        self.assertTrue(any("저장했어요" in a.get("text", "") for a in acts))
        self.assertEqual(self.stored()[0]["lines"], ["첫 문장"])

    async def test_speech_not_made_out_is_told(self):
        class Lost(Heard):
            def transcribe(self, pcm, *a, **k):
                return Transcript(text="", lang="ko", audio_s=1.0, ms=1.0, raw="")
        await self.say("홀로야 기록해줘")
        s = next(iter(self.app.links.values()))[0]
        d, start = self.app.dispatch, app_mod.AudioStart(type="audio_start", reqId="x", serverEnd=True)
        d.stt = Lost()
        self.assertTrue(any("못 알아들었어요" in x for x in (await d.handle(start, s, b"voice")).actions[0].lines))
        self.assertEqual((await d.handle(start, s, b"")).actions, [])             # only noise: quiet
        self.assertEqual(self.stored(), [])

    async def test_empty_one_is_not_kept(self):
        await self.say("홀로야 기록해줘")
        self.assertIn("저장하지 않았어요", (await self.say("기록 종료"))[0]["text"])
        self.assertEqual(self.app.db.conn.execute("SELECT COUNT(*) FROM memos").fetchone()[0], 0)

    async def test_a_forgotten_one_closes_itself_even_in_noise(self):
        with mock.patch.object(app_mod, "MEMO_IDLE_S", 0.4):
            await self.say("홀로야 기록해줘")
            await self.say("잊어버린 메모")
            await asyncio.sleep(0.2)
            await self.say("")                                                # noise does not keep it open
            push = await self.recv()
        self.assertTrue(push["reqId"].startswith("push-"))
        self.assertIn("저장했어요", push["actions"][0]["text"])
        self.assertIsNotNone(self.stored()[0]["finished"])

    async def test_goes_on_after_the_link_dropped(self):
        await self.say("홀로야 기록해줘")
        await self.say("끊기기 전")
        self.ws, old = await connect(self.url), self.ws                       # the old link is not noticed as dead yet
        await self.send(type="hello", reqId="h", room="DEMO")
        self.assertTrue(any("기록 중" in a.get("title", "") for a in (await self.recv())["actions"]))
        await self.say("끊긴 뒤")
        await self.say("기록 종료")
        await old.close()
        self.assertEqual(self.stored()[0]["lines"], ["끊기기 전", "끊긴 뒤"])

    async def test_on_the_dashboard_and_in_the_report(self):
        for t in ("홀로야 기록해줘", "밸브 <손잡이> 헐거움", "기록 종료"):
            await self.say(t)
        self.assertEqual(json.loads(inspect_view.api(self.db))["memos"][0]["lines"], ["밸브 <손잡이> 헐거움"])
        html = checklist_report.page(self.db).decode()
        self.assertIn("밸브 &lt;손잡이&gt; 헐거움", html)
        yesterday = (dt.date.today() - dt.timedelta(days=1)).isoformat()
        self.assertNotIn("음성 메모", checklist_report.page(self.db, yesterday).decode())


if __name__ == "__main__":
    unittest.main()
