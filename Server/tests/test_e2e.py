"""End-to-end over a real WebSocket:  .venv\\Scripts\\python -m unittest -v"""
import asyncio
import json
import time
import unittest

from websockets.asyncio.client import connect

from server.app import App, Config


def kinds(m):
    return [a["kind"] for a in m["actions"]]


def first(m, kind):
    return next(a for a in m["actions"] if a["kind"] == kind)


class E2E(unittest.IsolatedAsyncioTestCase):
    agent_delay = 0.05
    timeout = 5.0

    async def asyncSetUp(self):
        self.app = App(Config(host="127.0.0.1", port=0, db_path=":memory:",
                              agent_delay=self.agent_delay, request_timeout=self.timeout))
        self.server = await self.app.start()
        port = self.server.sockets[0].getsockname()[1]
        self.ws = await connect(f"ws://127.0.0.1:{port}")
        self.n = 0

    async def asyncTearDown(self):
        await self.ws.close()
        self.server.close()
        await self.server.wait_closed()

    async def req(self, **msg):
        self.n += 1
        rid = f"t{self.n}"
        await self.ws.send(json.dumps({**msg, "reqId": rid}, ensure_ascii=False))
        m = json.loads(await asyncio.wait_for(self.ws.recv(), 10))
        self.assertEqual(m.get("reqId"), rid)
        return m

    async def test_layout_moves_slot_and_arrow_follows(self):
        # slots aligned on site replace the seeded positions; unknown ids are ignored
        m = await self.req(type="layout", slots=[
            {"id": "DEMO-PC-002", "pos": {"x": 9.0, "y": 0.0, "z": 1.0}},
            {"id": "NOPE-1", "pos": {"x": 0, "y": 0, "z": 0}}])
        self.assertEqual((m["type"], m["actions"]), ("actions", []))
        await self.req(type="touch", objectId="DEMO-PC-006")
        m = await self.req(type="photo", objectId="DEMO-PC-006", decoded="2023-0002")
        self.assertEqual(first(m, "arrow")["path"][-1]["x"], 9.0)

    async def test_fitted_slots_come_back_on_hello(self):
        # a slot fitted on site (pose + box size) is handed back to every (re)connecting client;
        # a position-only layout moves the arrow target but is not a fit
        m = await self.req(type="hello", room="DEMO")
        self.assertEqual(kinds(m), ["say"])
        await self.req(type="layout", slots=[
            {"id": "DEMO-PC-003", "pos": {"x": 1.0, "y": 0.9, "z": -3.0}, "rotY": 12.5,
             "scale": {"x": 0.54, "y": 0.32, "z": 0.05}},
            {"id": "DEMO-PC-004", "pos": {"x": 2.0, "y": 0.9, "z": -3.0}}])
        m = await self.req(type="hello", room="DEMO")
        self.assertEqual(kinds(m), ["say", "fit"])
        self.assertEqual(first(m, "fit"), {"kind": "fit", "objectId": "DEMO-PC-003",
                                           "pos": {"x": 1.0, "y": 0.9, "z": -3.0}, "rotY": 12.5,
                                           "scale": {"x": 0.54, "y": 0.32, "z": 0.05}})
        self.assertEqual(self.app.db.slot("DEMO-PC-004")["x"], 2.0)

    async def test_misplaced_pc_full_flow(self):
        # 1. touch slot 6: registry says PC-006
        m = await self.req(type="touch", objectId="DEMO-PC-006",
                           userPos={"x": 4, "y": 1.6, "z": -2.2})
        self.assertEqual(first(m, "card")["title"], "PC-006")

        # 2. tag actually reads PC-002 -> ghost at its home, path, confirm
        m = await self.req(type="photo", objectId="DEMO-PC-006", decoded="재산번호 2023-0002")
        self.assertEqual(first(m, "status")["state"], "misplaced")
        self.assertEqual(first(m, "ghost"), {"kind": "ghost", "assetId": "PC-002", "at": "DEMO-PC-002"})
        path = first(m, "arrow")["path"]
        self.assertEqual((path[0]["x"], path[-1]["x"]), (4, 2.15))
        self.assertIn("confirm", kinds(m))

        # 3. "여기로 바꿔" goes through Fast-Path, old occupant becomes check_needed
        m = await self.req(type="utterance", text="이거 자리 여기로 바꿔", gazeId="DEMO-PC-006")
        self.assertEqual(m["source"], "fastpath")
        self.assertEqual(first(m, "move"), {"kind": "move", "assetId": "PC-002", "toSlot": "DEMO-PC-006"})
        self.assertEqual(self.app.db.asset("PC-006")["status"], "check_needed")
        self.assertIsNone(self.app.db.asset_at("DEMO-PC-002"))

        # 4. slot 2 is now empty in the registry
        m = await self.req(type="touch", objectId="DEMO-PC-002")
        self.assertEqual(first(m, "status")["state"], "check_needed")

        # 5. the lost PC-006 turns up there -> auto-resolved, no question asked
        m = await self.req(type="photo", objectId="DEMO-PC-002", decoded="2023-0006")
        self.assertEqual(first(m, "move")["assetId"], "PC-006")
        self.assertEqual(self.app.db.asset("PC-006")["status"], "ok")

        # 6. open question -> agent (mock), summary of today's changes
        m = await self.req(type="utterance", text="오늘 바뀐 거 전부 정리해서 보여줘")
        self.assertEqual(m["source"], "agent")
        self.assertEqual(len(first(m, "card")["lines"]), 2)

    async def test_confirm_reply_and_in_place(self):
        m = await self.req(type="photo", objectId="DEMO-PC-010", decoded="2023-0010")
        self.assertEqual(first(m, "highlight")["color"], "green")
        m = await self.req(type="photo", objectId="DEMO-PC-010", decoded="2023-0011")
        cid = first(m, "confirm")["confirmId"]
        m = await self.req(type="confirm_reply", confirmId=cid, accept=True)
        self.assertEqual(self.app.db.asset_at("DEMO-PC-010")["asset_id"], "PC-011")

    async def test_unreadable_tag_and_bad_request(self):
        m = await self.req(type="photo", objectId="DEMO-PC-001", decoded="흐릿함")
        self.assertIn("못 읽었어요", first(m, "say")["text"])
        await self.ws.send('{"type":"touch"}')
        m = json.loads(await self.ws.recv())
        self.assertEqual((m["type"], m["code"]), ("error", "bad_request"))

    async def test_fast_touch_not_blocked_by_slow_agent(self):
        self.app.dispatch.agent.delay = 1.0
        t0 = time.perf_counter()
        await self.ws.send(json.dumps({"type": "utterance", "reqId": "slow", "text": "확인 필요한 거 뭐 있어?"}))
        await self.ws.send(json.dumps({"type": "touch", "reqId": "fast", "objectId": "DEMO-PC-003"}))
        first_reply = json.loads(await self.ws.recv())
        self.assertEqual(first_reply["reqId"], "fast")
        self.assertLess(time.perf_counter() - t0, 0.5)
        self.assertEqual(json.loads(await self.ws.recv())["reqId"], "slow")


class Timeout(E2E):
    agent_delay = 1.0
    timeout = 0.2

    async def test_agent_timeout(self):
        m = await self.req(type="utterance", text="아무 말")
        self.assertEqual((m["type"], m["code"]), ("error", "timeout"))

    # inherited tests are not relevant with this config
    test_misplaced_pc_full_flow = test_confirm_reply_and_in_place = None
    test_unreadable_tag_and_bad_request = test_fast_touch_not_blocked_by_slow_agent = None


if __name__ == "__main__":
    unittest.main()
