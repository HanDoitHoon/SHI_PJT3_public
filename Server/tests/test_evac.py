"""EvacuationGuide (jun's app) on this server: its context batches, notices, the door round by voice,
and the agent answering with what those glasses reported.
    .venv\\Scripts\\python -m unittest tests.test_evac -v"""
import asyncio
import json
import tempfile
import unittest
from dataclasses import dataclass
from pathlib import Path

from server.app import App, Config, Dispatcher, door_answer, door_round
from server import checklist as ck
from server.context import ContextStore
from server.jun_live import JunLive, state_in
from server.jun_feed import JunDb, JunFeed, room_of
from server.db import DB
from server.lg_agent import LangGraphAgent
from server.protocol import AudioStart, Context
from server.service import Classroom, Session
from tests.test_checklist import FakeJson, route

ROOT = Path(__file__).resolve().parents[1]
DEMO_OBJECTS = ROOT / "fixtures" / "demo.objects.json"

SNAP = {"t": "2026-12-21T16:00:00+09:00", "aligned": True, "placed": True, "floor": "3F", "room": "복도",
        "map": {"x": 12.0, "y": 3.5}, "heading": 90, "nearDoor": "302호 앞문",
        "checklist": {"title": "3층 문 잠금", "active": True, "total": 5, "pass": 2, "fail": 0, "skipped": 0,
                      "pending": 3, "next": "302호 앞문", "items": []}}
EVENTS = [{"seq": 1, "t": "2026-12-21T15:59:58+09:00", "type": "door_check", "floor": "3F", "door": "301호 앞문",
           "result": "pass"}]


class Rounds(unittest.TestCase):
    def test_start_and_stop(self):
        for said, want in [("지금부터 문잠금 점검 시작할거야", "start"), ("점검 시작", "start"),
                           ("시작하자 점검", "start"), ("점검 끝", "stop"), ("오늘 점검 다 마쳤어", "stop"),
                           ("점검 종료할게", "stop")]:
            with self.subTest(said=said):
                self.assertEqual(door_round(said), want)

    def test_other_talk(self):
        for said in ("오늘 점심 뭐 먹지", "302호 어디야", "문 잠겼어"):
            with self.subTest(said=said):
                self.assertIsNone(door_round(said))


class Answers(unittest.TestCase):
    def test_door_answers(self):
        for said, want in [("잠겼어", "pass"), ("문 잠겨 있어요", "pass"), ("이상 없어", "pass"), ("잠금 확인", "pass"),
                           ("열려 있어", "fail"), ("안 잠겼어", "fail"), ("문이 열렸네", "fail"), ("잠기지 않았어", "fail"),
                           ("건너뛰어", "skip"), ("나중에 할게", "skip"), ("넘어가자", "skip"),
                           ("되돌려 줘", "undo"), ("방금 거 취소", "undo"), ("잘못 말했어", "undo")]:
            with self.subTest(said=said):
                self.assertEqual(door_answer(said), want)

    def test_not_answers(self):
        for said in ("302호 어디야", "오늘 점심 뭐 먹지", "점검 시작"):
            with self.subTest(said=said):
                self.assertIsNone(door_answer(said))


@dataclass
class Heard:
    text: str
    lang: str = "ko"
    audio_s: float = 1.0
    ms: float = 10.0


class FakeStt:
    def __init__(self, text):
        self.text = text

    def transcribe(self, pcm, rate, lang=None, wake=None):
        return Heard(self.text)


class Voice(unittest.IsolatedAsyncioTestCase):
    async def heard(self, text, evac, round_on=None):
        ctx = ContextStore()
        if round_on is not None:
            ctx.add(evac, {**SNAP, "checklist": {**SNAP["checklist"], "active": round_on}}, [])
        d = Dispatcher(Classroom(DB(":memory:", DEMO_OBJECTS)), agent=None, stt=FakeStt(text), wake=True,
                       context=ctx)
        s = Session(room="EVAC")
        s.evac = evac
        return await d._speech(AudioStart(type="audio_start", reqId="voice-1"), b"\0\0" * 1600, s)

    async def test_door_answer_while_the_round_is_on(self):
        r = await self.heard("안 잠겼어", evac="glasses-1", round_on=True)
        self.assertEqual([(a.kind, a.cmd, a.arg) for a in r.actions], [("command", "door_answer", "fail")])

    async def test_door_answer_ignored_with_no_round(self):
        r = await self.heard("잠겼어", evac="glasses-1", round_on=False)
        self.assertEqual(r.actions, [])                         # talk about a door, not an answer: wake word needed

    async def test_round_without_wake_word(self):
        r = await self.heard("지금부터 문잠금 점검 시작할거야", evac="glasses-1")
        self.assertEqual([(a.kind, a.cmd, a.arg) for a in r.actions], [("command", "door_round", "start")])
        self.assertEqual(r.transcript, "지금부터 문잠금 점검 시작할거야")

    async def test_classroom_glasses_keep_their_own_checklist(self):
        r = await self.heard("점검 시작", evac=None)           # no wake word, not the evacuation app: ignored
        self.assertEqual(r.actions, [])


class Link(unittest.IsolatedAsyncioTestCase):
    """Over a real WebSocket, as ContextRecorder.cs talks."""

    async def asyncSetUp(self):
        from websockets.asyncio.client import connect
        self.app = App(Config(host="127.0.0.1", port=0, db_path=":memory:", context_db=":memory:", stt="none"))
        self.server = await self.app.start()
        port = self.server.sockets[0].getsockname()[1]
        self.ws = await connect(f"ws://127.0.0.1:{port}")

    async def asyncTearDown(self):
        await self.ws.close()
        self.server.close()
        await self.server.wait_closed()

    async def send(self, msg):
        await self.ws.send(json.dumps(msg, ensure_ascii=False))
        return json.loads(await asyncio.wait_for(self.ws.recv(), 5))

    async def test_hello_then_context_is_stored_and_acked(self):
        m = await self.send({"type": "hello", "reqId": "ctx-hello", "device": "hololens2", "room": "EVAC"})
        self.assertEqual((m["reqId"], m["actions"]), ("ctx-hello", []))    # no classroom seats for this app
        m = await self.send({"type": "context", "reqId": "ctx-1", "session": "glasses-1",
                             "snapshot": SNAP, "events": EVENTS})
        self.assertEqual((m["type"], m["reqId"]), ("actions", "ctx-1"))    # not "error": the batch is kept
        self.assertEqual(self.app.context.snapshot("glasses-1")["nearDoor"], "302호 앞문")
        self.assertEqual(len(self.app.context.recent("glasses-1")), 1)

    async def test_notice_goes_out_once(self):
        self.app.context.add_notice("301호 PC 2대가 켜져 있어요")
        await self.send({"type": "context", "reqId": "ctx-1", "session": "glasses-1", "events": []})
        n = json.loads(await asyncio.wait_for(self.ws.recv(), 5))
        self.assertTrue(n["reqId"].startswith("notice-"))
        self.assertEqual(n["actions"], [{"kind": "say", "text": "301호 PC 2대가 켜져 있어요"}])
        self.assertEqual(self.app.context.pending_notices(), [])


class AgentSeesTheGlasses(unittest.IsolatedAsyncioTestCase):
    async def test_situation_is_in_the_facts(self):
        svc = Classroom(DB(":memory:", DEMO_OBJECTS))
        svc.context = ContextStore()
        svc.context.add("glasses-1", SNAP, EVENTS)
        llm = FakeJson(lambda msgs: route(reply="3층 복도, 302호 앞문 앞이에요"))
        agent = LangGraphAgent(svc, llm)
        s = Session(room="EVAC")
        s.evac = "glasses-1"
        acts = await agent.run("홀로야 나 지금 어디야", s)
        system = llm.calls[0][0].content
        self.assertIn("안경 상황", system)
        self.assertIn("302호 앞문", system)
        self.assertIn("3층 복도, 302호 앞문 앞이에요", json.dumps(acts, ensure_ascii=False))


def check(door, result, seq=1):
    return {"seq": seq, "t": "2026-12-21T17:00:00+09:00", "type": "check_result", "checklist": "3F 문잠금 점검",
            "item": "D03", "title": door, "result": result, "how": "음성/키"}


class JunDoorsCheckOurChecklists(unittest.TestCase):
    def setUp(self):
        self.agent = LangGraphAgent(Classroom(DB(":memory:", DEMO_OBJECTS)), None)
        self.feed = JunFeed(self.agent)

    def door(self, room):
        store = self.agent.ck_store
        cl = ck.Checklist.load(self.agent.room_checklist(room))
        run = store.unfinished(cl.id, since=ck.day_start(), room=room)
        return store.results(run).get("door") if run else None

    def test_rooms_of_juns_doors(self):
        self.assertEqual(room_of("301호 문"), "301호")
        self.assertEqual(room_of("휴게실 · 강사대기실 문"), "307호")
        self.assertIsNone(room_of("남쪽 계단 문"))

    def test_locked_door_checks_the_rooms_item(self):
        notes = self.feed.apply([check("301호 문", "잠김")])
        self.assertEqual([n.note for n in notes], ["301호 출입문: 잠김 (정상)"])
        self.assertEqual(notes[0].card.title, "301호 DT 교육장 마감 점검 1/4")
        self.assertEqual((self.door("301호")["grade"], self.door("301호")["source"]), ("정상", "jun"))

    def test_open_door_is_a_caution(self):
        self.feed.apply([check("휴게실 · 강사대기실 문", "열림")])
        self.assertEqual(self.door("307호")["grade"], "주의")

    def test_video_lock_try_counts_too(self):
        self.feed.apply([{"seq": 1000001, "type": "camera_lock_try", "door": "301호 문", "result": "잠김"}])
        self.assertEqual(self.door("301호")["grade"], "정상")

    def test_skips_and_unknown_doors_record_nothing(self):
        self.assertEqual(self.feed.apply([check("301호 문", "건너뜀"), check("304호 문", "잠김"),
                                          {"seq": 3, "type": "pose"}]), [])
        self.assertIsNone(self.door("301호"))

    def test_juns_own_db(self):
        with tempfile.TemporaryDirectory() as d:
            path = str(Path(d) / "context.db")
            jun = ContextStore(path)
            jun.add("jun-1", None, [check("301호 문", "열림", seq=1)])
            db = JunDb(path)
            self.assertEqual(db.poll(), [])                 # what was there before we started: not ours
            jun.add("jun-1", None, [check("301호 문", "잠김", seq=2)])
            self.assertEqual([n.note for n in self.feed.apply(db.poll())], ["301호 출입문: 잠김 (정상)"])
            jun._db.close()


class RoomBySaying(unittest.IsolatedAsyncioTestCase):
    """No position on the glasses: "307호 점검표" opens that room's checklist."""

    def test_room_said(self):
        from server.lg_agent import room_said
        self.assertEqual(room_said("홀로야 307호 점검표 띄워줘"), "307호")
        self.assertEqual(room_said("복도 점검 시작"), "3층 복도")
        self.assertIsNone(room_said("점검표 띄워줘"))

    async def test_saying_the_room_opens_its_checklist(self):
        svc = Classroom(DB(":memory:", DEMO_OBJECTS))
        agent = LangGraphAgent(svc, None)
        s = Session(room="301")
        acts = await agent.run("307호 점검표 띄워줘", s)
        card = next(a for a in acts if a["kind"] == "card")
        self.assertTrue(card["title"].startswith("307호"), card["title"])
        self.assertEqual(s.place, "307호")


class JunDoorOverTheLink(unittest.IsolatedAsyncioTestCase):
    async def test_glasses_hear_it_was_recorded(self):
        svc = Classroom(DB(":memory:", DEMO_OBJECTS))
        d = Dispatcher(svc, LangGraphAgent(svc, None), None, context=ContextStore())
        s = Session(room="EVAC")
        await d._handle(Context(type="context", reqId="ctx-1", session="g1", events=[check("301호 문", "잠김")]), s)
        self.assertEqual([n["text"] for n in d.context.pending_notices()],
                         ["점검표에 기록했어요 · 301호 출입문: 잠김 (정상)"])


class TwoServers(unittest.IsolatedAsyncioTestCase):
    """My glasses → this server → jun's server (a stand-in here) → back → my glasses."""

    async def asyncSetUp(self):
        from websockets.asyncio.client import connect
        from websockets.asyncio.server import serve
        from websockets.exceptions import ConnectionClosed
        self.jun_got: list[dict] = []
        self.jun_ws = None

        async def jun(ws):                           # jun's server: keeps what comes, can answer later
            self.jun_ws = ws
            try:
                async for raw in ws:
                    self.jun_got.append(json.loads(raw))
            except ConnectionClosed:                 # the test ending
                pass

        self.jun = await serve(jun, "127.0.0.1", 0)
        jun_port = self.jun.sockets[0].getsockname()[1]
        self.app = App(Config(host="127.0.0.1", port=0, db_path=":memory:", context_db=":memory:", stt="none",
                              agent="langgraph", llm="", jun_url=f"ws://127.0.0.1:{jun_port}"))
        self.app.jun_link.retry = 0.1
        self.link = asyncio.create_task(self.app.jun_link.run())
        self.server = await self.app.start()
        port = self.server.sockets[0].getsockname()[1]
        self.mine = await connect(f"ws://127.0.0.1:{port}")         # my glasses (HoloClassroom)
        await self.mine.send(json.dumps({"type": "hello", "reqId": "h1", "room": "301"}))
        await self.recv(self.mine)
        for _ in range(50):
            if self.jun_ws is not None and self.jun_got:
                break
            await asyncio.sleep(0.05)

    async def asyncTearDown(self):
        self.link.cancel()
        await self.mine.close()
        self.server.close()
        await self.server.wait_closed()
        self.jun.close()
        await self.jun.wait_closed()

    @staticmethod
    async def recv(ws):
        return json.loads(await asyncio.wait_for(ws.recv(), 5))

    async def wait_jun(self, kind):
        for _ in range(100):
            hit = [m for m in self.jun_got if m.get("type") == kind]
            if hit:
                return hit
            await asyncio.sleep(0.05)
        self.fail(f"jun's server got no {kind}: {self.jun_got}")

    async def test_what_my_glasses_heard_goes_to_jun(self):
        self.assertEqual(self.jun_got[0]["room"], "EVAC")            # hello, as jun's app says it
        await self.mine.send(json.dumps({"type": "utterance", "reqId": "u1", "text": "홀로야 점검표 보여줘"}))
        await self.recv(self.mine)
        batch = (await self.wait_jun("context"))[0]
        self.assertEqual(batch["events"][0]["type"], "speech_ko")
        self.assertEqual(batch["events"][0]["text"], "홀로야 점검표 보여줘")

    async def test_juns_notice_is_shown_on_my_glasses(self):
        await self.jun_ws.send(json.dumps({"type": "actions", "reqId": "notice-7",
                                           "actions": [{"kind": "say", "text": "301호 문 열림 감지"}]}))
        m = await self.recv(self.mine)
        self.assertTrue(m["reqId"].startswith("push-"))
        self.assertEqual(m["actions"], [{"kind": "say", "text": "jun: 301호 문 열림 감지"}])

    async def test_juns_door_result_checks_my_checklist_and_shows_the_card(self):
        await self.jun_ws.send(json.dumps({"type": "context", "events": [check("301호 문", "잠김")]}))
        m = await self.recv(self.mine)
        kinds = [a["kind"] for a in m["actions"]]
        self.assertEqual(kinds, ["say", "card"])
        self.assertIn("301호 출입문: 잠김 (정상)", m["actions"][0]["text"])
        self.assertEqual(m["actions"][1]["title"], "301호 DT 교육장 마감 점검 1/4")


class LiveAnswers(unittest.TestCase):
    """What jun's picture judge answers, as door results."""

    def setUp(self):
        self.now = 100.0
        self.live = JunLive("http://x/frame", None, None, clock=lambda: self.now)

    def got(self, reply):
        return [(e["door"], e["result"]) for e in self.live.events(reply)]

    def test_sentences(self):
        for text, state in (("301호 문 열림", "열림"), ("301호 문 잠김", "잠김"), ("문이 안 열림", "잠김"),
                            ("문이 안 잠김", "열림"), ("301호 문 손잡이 잡음", None), ("301호 문 앞", None)):
            self.assertEqual(state_in(text), state, text)

    def test_same_result_is_recorded_once_but_a_change_is_recorded(self):
        self.assertEqual(self.got({"say": ["301호 문 열림"]}), [("301호 문", "열림")])
        self.assertEqual(self.got({"say": ["301호 문 열림"]}), [])
        self.assertEqual(self.got({"say": ["301호 문 잠김"]}), [("301호 문", "잠김")])

    def test_sentence_without_a_room_needs_a_plate_just_seen(self):
        self.assertEqual(self.got({"say": ["문 잠김"]}), [])
        self.got({"say": [], "plate": {"number": "307"}})
        self.now += 5
        self.assertEqual(self.got({"say": ["문 잠김"]}), [("307호 문", "잠김")])
        self.now += 60
        self.assertEqual(self.got({"say": ["문 열림"]}), [])

    def test_events_win_over_sentences(self):
        e = {"type": "camera_lock_try", "door": "301호 문", "result": "잠김"}
        self.assertEqual(self.got({"say": ["307호 문 열림"], "events": [e]}), [("301호 문", "잠김")])
        self.assertEqual(self.got({"say": ["307호 문 열림"], "events": []}), [])

    def test_the_wearer_is_told_while_the_judge_looks(self):
        for say, note in (("301호 문 손잡이 잡음", "301호 문 확인 중… 그대로 당겨 주세요"),
                          ("301호 문 판단 못 함, 손잡이 주변이 잘 안 보여요",
                           "301호 문 손잡이가 잘 안 보여요 · 바라보고 다시 당겨 주세요"),
                          ("301호 문 앞", None),
                          ("문 열림", "문 열림 · 어느 방인지 몰라요, 번호판을 봐 주세요"),
                          ("301호 문 안 움직임, 잠김으로 보임", None),
                          ("301호 문 안 움직임, 잠김으로 보임", "301호 문 잠김 · 이미 기록했어요")):
            self.live.events({"say": [say]})
            self.assertEqual(self.live.note, note, say)

    def test_a_result_is_not_covered_by_the_hand_still_there(self):
        self.live.events({"say": ["301호 문 열림"]})
        self.live.events({"say": ["301호 문 손잡이 잡음"]})
        self.assertIsNone(self.live.note)
        self.now += 3
        self.live.events({"say": ["301호 문 손잡이 잡음"]})
        self.assertIn("확인 중", self.live.note)

    def test_odd_replies(self):
        for r in (None, [], "x", {}, {"say": None}, {"say": [1, None]}, {"events": [1]}, {"plate": None}):
            self.assertEqual(self.got(r), [], r)


class LivePictures(unittest.IsolatedAsyncioTestCase):
    """My glasses' picture → this server → jun's judge (a stand-in here) → my checklist → my glasses."""

    async def test_the_whole_way(self):
        from websockets.asyncio.client import connect
        got = []

        async def judge(reader, writer):
            try:
                while True:
                    head = (await reader.readuntil(b"\r\n\r\n")).decode().lower()
                    size = int(head.split("content-length:")[1].split("\r\n")[0])
                    got.append((head, await reader.readexactly(size)))
                    body = json.dumps({"say": [["301호 문 손잡이 잡음"], ["301호 문 안 움직임, 잠김으로 보임"]]
                                       [len(got) - 1]}, ensure_ascii=False).encode()
                    writer.write(b"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: "
                                 + str(len(body)).encode() + b"\r\n\r\n" + body)
                    await writer.drain()
            except (asyncio.IncompleteReadError, ConnectionError):
                pass
            finally:
                writer.close()

        jun = await asyncio.start_server(judge, "127.0.0.1", 0)
        port = jun.sockets[0].getsockname()[1]
        app = App(Config(host="127.0.0.1", port=0, db_path=":memory:", context_db=":memory:", stt="none",
                         agent="langgraph", llm="", jun_live=f"http://127.0.0.1:{port}/frame"))
        run = asyncio.create_task(app.jun_live.run())
        server = await app.start()
        base = f"ws://127.0.0.1:{server.sockets[0].getsockname()[1]}"
        jpg = b"\xff\xd8picture\xff\xd9"
        try:
            async with connect(base) as mine, connect(base + "/live") as live:
                await mine.send(json.dumps({"type": "hello", "reqId": "h1", "room": "301"}))
                await asyncio.wait_for(mine.recv(), 5)
                self.assertEqual(json.loads(await asyncio.wait_for(live.recv(), 5)), {"jun": False, "sent": 0})
                await live.send(b"not a picture")
                await live.send((1766361600123).to_bytes(8, "big") + jpg)
                m = json.loads(await asyncio.wait_for(mine.recv(), 5))
                self.assertEqual([a.get("text") for a in m["actions"]], ["301호 문 확인 중… 그대로 당겨 주세요"])
                await live.send((1766361600223).to_bytes(8, "big") + jpg)
                m = json.loads(await asyncio.wait_for(mine.recv(), 5))
                self.assertEqual([a["kind"] for a in m["actions"]], ["say", "card"])
                self.assertIn("301호 출입문: 잠김 (정상)", m["actions"][0]["text"])
                self.assertEqual([b for _, b in got], [jpg, jpg])
                self.assertIn("post /frame ", got[0][0])
                self.assertIn(".123", got[0][0].split("x-time:")[1])
        finally:
            run.cancel()
            server.close()
            await server.wait_closed()
            jun.close()

    async def test_without_a_judge_the_link_is_closed(self):
        from websockets.asyncio.client import connect
        from websockets.exceptions import ConnectionClosed
        app = App(Config(host="127.0.0.1", port=0, db_path=":memory:", context_db=":memory:", stt="none"))
        server = await app.start()
        try:
            async with connect(f"ws://127.0.0.1:{server.sockets[0].getsockname()[1]}/live") as live:
                with self.assertRaises(ConnectionClosed):
                    await asyncio.wait_for(live.recv(), 5)
        finally:
            server.close()
            await server.wait_closed()


if __name__ == "__main__":
    unittest.main()
