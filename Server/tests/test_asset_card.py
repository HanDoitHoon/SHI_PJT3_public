"""The asset card: what the ledger says (품명·제원·위치·비고) and the last checks of that number.
    .venv\\Scripts\\python -m unittest tests.test_asset_card -v
"""
import tempfile
import unittest
from pathlib import Path

from server.db import DB
from server.ledger import load_ledger
from server.protocol import Card
from server.service import Classroom, Session

ROOT = Path(__file__).resolve().parents[1]
DESK = ROOT / "fixtures" / "desk_test.json"
CSV = ("자리,위치,재산번호,품명,제원,비고\n"
       "DESK-PC-001,가운데,2019-0101,데스크톱,i5-12400 · 16GB,\n"
       "DESK-PC-002,오른쪽,2019-0102,모니터,,교체 예정\n")
OLD_CSV = "자리,위치,재산번호,품명,비고\nDESK-PC-001,가운데,2019-0101,데스크톱,\n"


def card(acts) -> Card:
    return next(a for a in acts if isinstance(a, Card))


class AssetCard(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.addCleanup(self.tmp.cleanup)

    def svc(self, text: str) -> Classroom:
        p = Path(self.tmp.name) / "desk.ledger.csv"
        p.write_text(text, encoding="utf-8-sig")
        return Classroom(DB(":memory:", DESK, ledger=load_ledger(p)))

    def test_ledger_lines_no_history(self):
        c = self.svc(CSV)
        s = Session(room=c.db.room)
        first = card(c.photo(s, "DESK-PC-001", "2019-0101"))
        self.assertIn("품명: 데스크톱", first.lines)
        self.assertIn("제원: i5-12400 · 16GB", first.lines)
        self.assertIn("위치: 가운데", first.lines)
        self.assertFalse(any(l.startswith("최근 점검") for l in first.lines))   # never read before
        again = card(c.photo(s, "DESK-PC-001", "2019-0101"))
        self.assertFalse(any(l.startswith(("최근 점검", "이번 점검", "상태")) for l in again.lines))   # PC info and number only

    def test_note_shown(self):
        c = self.svc(CSV)
        lines = card(c.photo(Session(room=c.db.room), "DESK-PC-002", "2019-0102")).lines
        self.assertIn("비고: 교체 예정", lines)
        self.assertFalse(any(l.startswith("제원") for l in lines))           # empty cell: no line

    def test_ledger_without_spec_column(self):
        c = self.svc(OLD_CSV)
        lines = card(c.photo(Session(room=c.db.room), "DESK-PC-001", "2019-0101")).lines
        self.assertIn("품명: 데스크톱", lines)


if __name__ == "__main__":
    unittest.main()
