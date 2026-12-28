"""품목 코드: every monitor's tag reads the same 관리번호 (24K-032), so the tag only says what kind
of thing it is; which PC it is comes from the monitor being looked at (its seat id).
    .venv\\Scripts\\python -m unittest tests.test_item_code -v"""
import tempfile
import unittest
from pathlib import Path

from server.db import DB
from server.ledger import load_ledger
from server.service import Classroom, Session

ROOT = Path(__file__).resolve().parents[1]
DESK = ROOT / "fixtures" / "desk_test.json"
LEDGER = """자리,위치,재산번호,품명,비고
DESK-PC-001,가운데,2019-0101,데스크톱,
DESK-PC-002,오른쪽,2019-0102,데스크톱,
"""


class ItemCode(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        p = Path(self.tmp.name) / "desk.ledger.csv"
        p.write_text(LEDGER, encoding="utf-8-sig")
        self.svc = Classroom(DB(":memory:", DESK, ledger=load_ledger(p)))
        self.svc.item_codes = {"24K-032": {"type": "PC", "name": "PC 모니터"},
                               "24K-082": {"type": "CHAIR", "name": "의자"}}
        self.s = Session()

    def tearDown(self):
        self.tmp.cleanup()

    def test_shared_code_names_the_looked_at_pc(self):
        for slot, aid in (("DESK-PC-001", "PC-001"), ("DESK-PC-002", "PC-002")):
            acts = self.svc.photo(self.s, slot, "관리번호 24K-032")
            card = next(a for a in acts if a.kind == "card")
            self.assertEqual(card.objectId, slot)
            self.assertIn("확인", card.title)
            self.assertEqual(self.s.verified[slot], aid)
            self.assertFalse(any(a.kind == "confirm" for a in acts))     # no "move it here?" for a shared code

    def test_other_kind_is_flagged(self):
        acts = self.svc.photo(self.s, "DESK-PC-001", "24K-082")
        card = next(a for a in acts if a.kind == "card")
        self.assertEqual(card.title, "없는 재산")
        self.assertTrue(any(a.kind == "highlight" and a.color == "red" for a in acts))

    def test_own_number_still_works(self):
        acts = self.svc.photo(self.s, "DESK-PC-001", "2019-0102")
        self.assertTrue(any(a.kind == "confirm" for a in acts))           # PC-002's tag at seat 1


if __name__ == "__main__":
    unittest.main()
