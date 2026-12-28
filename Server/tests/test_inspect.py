"""Asset-number inspection (재산번호 점검) with a real ledger, over the WebSocket:
    .venv\\Scripts\\python -m unittest tests.test_inspect -v

The 3-seat desk fixture stands in for a room: a ledger says which 재산번호 belongs at
which seat, the tag reader reports what is really there (decoded= skips the camera)."""
import csv
import io
import json
import tempfile
import unittest
from contextlib import redirect_stdout
from pathlib import Path
from unittest import mock

from server.app import App, Config
from server.db import DB
from server.ledger import LedgerError, load_ledger
from tests import test_e2e as base
from tests.test_e2e import first, kinds

ROOT = Path(__file__).resolve().parents[1]
DESK = ROOT / "fixtures" / "desk_test.json"
ROOM301 = ROOT.parent / "Assets" / "Classroom" / "Data" / "Rooms" / "301.objects.json"

LEDGER = """자리,위치,재산번호,품명,비고
DESK-PC-001,가운데,2019-0101,데스크톱,
DESK-PC-002,오른쪽,2019 - 0102,데스크톱,띄어 써도 같은 번호
DESK-PC-003,왼쪽,,,PC 없음
,창고,2018-0007,데스크톱,예비
"""


def write(dir_: str, text: str, name: str = "desk.ledger.csv") -> Path:
    p = Path(dir_) / name
    p.write_text(text, encoding="utf-8-sig")        # as Excel saves "CSV UTF-8"
    return p


class Inspection(base.E2E):
    async def asyncSetUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.ledger = write(self.tmp.name, LEDGER)
        self.app = App(Config(host="127.0.0.1", port=0, db_path=":memory:", request_timeout=self.timeout,
                              objects_json=str(DESK), ledger=str(self.ledger)))
        self.server = await self.app.start()
        port = self.server.sockets[0].getsockname()[1]
        from websockets.asyncio.client import connect
        self.ws = await connect(f"ws://127.0.0.1:{port}")
        self.n = 0

    async def asyncTearDown(self):
        await super().asyncTearDown()
        self.tmp.cleanup()

    def say(self, m):
        return first(m, "say")["text"]

    async def test_ledger_numbers_are_what_the_tags_are_compared_with(self):
        m = await self.req(type="touch", objectId="DESK-PC-002")
        self.assertIn("재산번호 2019-0102", first(m, "card")["lines"])          # normalised
        m = await self.req(type="photo", objectId="DESK-PC-002", decoded="재산번호 2019-0102")
        self.assertIn("제자리예요", self.say(m))
        m = await self.req(type="photo", objectId="DESK-PC-001", decoded="2023-0001")   # a demo number
        self.assertEqual(first(m, "card")["title"], "없는 재산")
        self.assertEqual(first(m, "status")["state"], "misplaced")
        m = await self.req(type="touch", objectId="DESK-PC-003")
        self.assertEqual(first(m, "card")["title"], "등록된 PC 없음")
        # the spare from the store room turns up at the empty seat
        m = await self.req(type="photo", objectId="DESK-PC-003", decoded="2018-0007")
        self.assertEqual(first(m, "move"), {"kind": "move", "assetId": "PC-2018-0007", "toSlot": "DESK-PC-003"})


for name in [n for n in dir(base.E2E) if n.startswith("test_")]:     # DEMO-room tests do not apply
    if name not in Inspection.__dict__:
        setattr(Inspection, name, None)


class LedgerFile(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()

    def tearDown(self):
        self.tmp.cleanup()

    def test_mistakes_are_named_with_their_line(self):
        head = "자리,위치,재산번호,품명,비고\n"
        cases = {
            "DESK-PC-001,,A-123,,\n": "재산번호 형식",                                  # a format the reader cannot see
            "DESK-PC-001,,2019-0101,,\nDESK-PC-002,,2019-0101,,\n": "2번째 줄과 겹쳐요",  # one number twice
            "DESK-PC-001,,2019-0101,,\nDESK-PC-001,,2019-0102,,\n": "두 대",          # one seat twice
        }
        for body, msg in cases.items():
            with self.subTest(body=body), self.assertRaisesRegex(LedgerError, msg):
                load_ledger(write(self.tmp.name, head + body))
        with self.assertRaisesRegex(LedgerError, "재산번호"):
            load_ledger(write(self.tmp.name, "자리,번호\n"))
        with self.assertRaisesRegex(LedgerError, "방 모델에 없어요"):
            DB(":memory:", DESK, ledger=load_ledger(write(self.tmp.name, head + "301-PC-001,,2019-0101,,\n")))

    def test_template_for_301_then_check(self):
        from tools import ledger as tool
        out = Path(self.tmp.name) / "301.ledger.csv"
        with redirect_stdout(io.StringIO()):
            self.assertEqual(tool.template(ROOM301, out, force=False), 0)
            self.assertEqual(tool.template(ROOM301, out, force=False), 1)              # never overwrites
        rows = list(csv.reader(out.read_text(encoding="utf-8-sig").splitlines()))
        self.assertEqual(rows[0], ["자리", "위치", "재산번호", "품명", "제원", "비고"])
        self.assertEqual(len(rows), 1 + 32)
        self.assertEqual(rows[1][:2], ["301-PC-001", "1줄 오른쪽 책상, 왼쪽에서 2번째"])   # numbered from the right
        self.assertEqual(rows[32][:2], ["301-PC-032", "교탁"])
        rows[1][2] = "2019-0001"
        with out.open("w", encoding="utf-8-sig", newline="") as f:
            csv.writer(f).writerows(rows)
        buf = io.StringIO()
        with redirect_stdout(buf):
            self.assertEqual(tool.check(out, ROOM301), 0)
        self.assertIn("32개 중 1개 재산번호 있음", buf.getvalue())

    def test_existing_db_keeps_what_was_moved_and_says_so(self):
        db_path = Path(self.tmp.name) / "desk.db"
        rows = load_ledger(write(self.tmp.name, LEDGER))
        db = DB(db_path, DESK, ledger=rows)
        self.assertTrue(db.seeded)
        db.relocate("PC-001", "DESK-PC-003", note="test")
        db.conn.close()
        again = DB(db_path, DESK, ledger=rows)
        self.assertFalse(again.seeded)
        self.assertEqual(again.ledger_differences(rows),
                         ["DESK-PC-001: 대장 2019-0101 / DB -", "DESK-PC-003: 대장 - / DB 2019-0101"])
        again.conn.close()

    def test_report_file(self):
        from tools import report
        db_path = Path(self.tmp.name) / "desk.db"
        db = DB(db_path, DESK, ledger=load_ledger(write(self.tmp.name, LEDGER)))
        db.add_check("DESK-PC-001", "2019-0101", "2019-0101", "PC-001", "ok")
        db.conn.close()
        out = Path(self.tmp.name) / "r.csv"
        with redirect_stdout(io.StringIO()) as buf, \
                mock.patch("sys.argv", ["report", "--objects", str(DESK), "--db", str(db_path), "-o", str(out)]):
            self.assertEqual(report.main(), 0)
        self.assertIn("제자리 1, 미점검 2", buf.getvalue())
        rows = list(csv.reader(out.read_text(encoding="utf-8-sig").splitlines()))
        self.assertEqual(rows[0], report.HEAD)
        self.assertEqual(rows[1][1:6], ["DESK-PC-001", "", "2019-0101", "2019-0101", "제자리"])
        self.assertEqual(rows[-1][3:6], ["2018-0007", "", "위치 모름"])       # the spare, seat unknown


if __name__ == "__main__":
    unittest.main()
