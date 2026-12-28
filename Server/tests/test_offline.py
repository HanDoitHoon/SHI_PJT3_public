"""마감 점검 done on the glasses while the server was unreachable, sent on reconnect (offline_log)."""
import json
import unittest
from pathlib import Path

from server import checklist as ck
from server.app import Dispatcher
from server.db import DB
from server.protocol import client_adapter
from server.service import Classroom, Session

ROOT = Path(__file__).resolve().parents[1]
DEMO_OBJECTS = ROOT / "fixtures" / "demo.objects.json"
DEVICE_DIR = ROOT.parent / "Assets" / "Classroom" / "Resources" / "Checklists"
OFFLINE = {"301호": "dt_closing", "307호": "room_307", "3층 복도": "hall3_closing"}   # place -> its checklist


def log(run_id="r1", started=1_800_000_000.25, grades=("정상", "주의", "정상", "건너뜀")):
    items = ["pc", "lights", "door", "window"]
    return client_adapter.validate_python({
        "type": "offline_log", "reqId": "q1", "runId": run_id, "checklist": "dt_closing",
        "started": started, "finished": started + 120,
        "readings": [{"item": i, "grade": g, "ts": started + 10 * k, "said": f"[버튼] {g}"}
                     for k, (i, g) in enumerate(zip(items, grades))]})


class OfflineLog(unittest.IsolatedAsyncioTestCase):
    def setUp(self):
        self.db = DB(":memory:", DEMO_OBJECTS)
        self.d = Dispatcher(Classroom(self.db), None, None)
        self.s = Session(room=self.db.room)

    async def test_stored_with_device_times_and_flagged_items_reported(self):
        r = await self.d.handle(log(), self.s)
        self.assertIn("4개 항목을 서버에 저장", r.actions[0].text)
        self.assertEqual(r.actions[1].lines, ["실내등: 주의"])
        run = self.db.conn.execute("SELECT * FROM checklist_runs").fetchone()
        self.assertEqual((run["ts"], run["finished"]), (1_800_000_000.25, 1_800_000_120.25))
        res = ck.Store(self.db.conn).results(run["id"])
        self.assertEqual(res["lights"]["grade"], "주의")
        self.assertEqual(res["window"]["grade"], ck.SKIPPED)

    async def test_resend_is_stored_once(self):
        await self.d.handle(log(), self.s)
        r = await self.d.handle(log(), self.s)               # the ack was lost: the glasses send it again
        self.assertEqual(r.actions, [])
        self.assertEqual(self.db.conn.execute("SELECT COUNT(*) FROM checklist_runs").fetchone()[0], 1)

    async def test_offline_run_counts_in_the_next_runs_history(self):
        await self.d.handle(log(), self.s)
        store = ck.Store(self.db.conn)
        later = store.start("dt_closing", room="301호")     # a live run in the same room (lg_agent starts it so)
        self.assertEqual([h["grade"] for h in store.history("lights", later)], ["주의"])

    def test_bad_grade_is_rejected(self):
        with self.assertRaises(Exception):
            log(grades=("좋음", "정상", "정상", "정상"))


class DeviceCopy(unittest.TestCase):
    def test_glasses_checklists_match_the_server(self):
        if not DEVICE_DIR.exists():
            self.skipTest("Unity project not next to the server")
        for cid in OFFLINE.values():
            with self.subTest(cid):
                self.assertEqual((DEVICE_DIR / f"{cid}.json").read_text(encoding="utf-8"),
                                 (ck.CHECKLISTS / f"{cid}.json").read_text(encoding="utf-8"),
                                 f"Resources/Checklists/{cid}.json is out of date: copy Server/checklists/{cid}.json")

    def test_each_place_has_its_own_checklist(self):
        seen = set()
        for place, cid in OFFLINE.items():
            data = json.loads((ck.CHECKLISTS / f"{cid}.json").read_text(encoding="utf-8"))
            self.assertEqual(data["room"], place)       # OfflineChecklist and the server pick it by this
            items = frozenset(i["id"] for i in data["items"])
            self.assertNotIn(items, seen, f"{cid}: same items as another place")
            seen.add(items)


class OfflineRoom(unittest.IsolatedAsyncioTestCase):
    async def test_offline_run_is_filed_under_its_room(self):
        db = DB(":memory:", DEMO_OBJECTS)
        d = Dispatcher(Classroom(db), None, None)
        msg = client_adapter.validate_python({
            "type": "offline_log", "reqId": "q2", "runId": "r307", "checklist": "room_307",
            "started": 1_800_000_500.0, "finished": 1_800_000_560.0,
            "readings": [{"item": "aircon", "grade": "주의", "ts": 1_800_000_510.0, "said": "[버튼] 주의"}]})
        r = await d.handle(msg, Session(room=db.room))
        self.assertEqual(r.actions[1].lines, ["냉난방기: 주의"])
        self.assertEqual(db.conn.execute("SELECT room FROM checklist_runs").fetchone()[0], "307호")


if __name__ == "__main__":
    unittest.main()
