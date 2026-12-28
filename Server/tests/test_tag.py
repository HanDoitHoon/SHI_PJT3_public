"""The 재산번호 in what a QR sticker says (24K-032 style, or a demo 2023-0006)."""
import unittest
from pathlib import Path

from server.db import DB
from server.service import Classroom, Session
from server.tag import parse_tag_no

ROOM301 = Path(__file__).resolve().parents[2] / "Assets" / "Classroom" / "Data" / "Rooms" / "301.objects.json"


class TagNumber(unittest.TestCase):
    def test_numbers(self):
        self.assertEqual(parse_tag_no("관리번호 24K-032"), "24K-032")
        self.assertEqual(parse_tag_no("2023-0006"), "2023-0006")      # demo tags still read
        self.assertEqual(parse_tag_no("24K—032"), "24K-032")          # a long dash
        self.assertIsNone(parse_tag_no("2024.04.26"))                 # a date is not a number
        self.assertEqual(parse_tag_no("301-PC-011"), "301-PC-011")    # 가상 재산표 (the seat id)
        self.assertEqual(parse_tag_no("301 - pc — 011"), "301-PC-011")
        self.assertEqual(parse_tag_no("DESK-PC-001"), "DESK-PC-001")
        self.assertEqual(parse_tag_no("2019 - 0102"), "2019-0102")
        self.assertIsNone(parse_tag_no("A-123"))
        self.assertIsNone(parse_tag_no("HCPOS|R301|front|-4.018|-2.200|90"))



class VirtualNumbers(unittest.TestCase):
    """tools.ledger virtual: every seat's PC is numbered by its seat id, and its QR reads back so."""

    def test_renumbered_registry_knows_the_qr(self):
        db = DB(":memory:", ROOM301)                                    # demo numbers (2023-0011)
        svc = Classroom(db)
        self.assertEqual(db.renumber({"301-PC-011": "301-PC-011", "301-PC-012": "301-PC-012"}, "가상 재산표"), 2)
        self.assertEqual(db.renumber({"301-PC-011": "301-PC-011"}, "가상 재산표"), 0)       # already so
        self.assertEqual(db.asset_at("301-PC-011")["asset_id"], "PC-011")                  # same PC, new number
        acts = svc.photo(Session(), "301-PC-011", "301-PC-011")
        self.assertIn("제자리", next(a.text for a in acts if a.kind == "say"))
        acts = svc.photo(Session(), "301-PC-011", "301-PC-012")                            # another seat's sticker
        self.assertEqual(next(a.state for a in acts if a.kind == "status"), "misplaced")

    def test_a_moved_pc_goes_back_to_its_own_seat(self):
        db = DB(":memory:", ROOM301)
        db.relocate("PC-017", "301-PC-010", note="test")           # PC-010 is pushed off its seat
        seats = {f"301-PC-{n:03d}": f"301-PC-{n:03d}" for n in (10, 17)}
        self.assertEqual(db.renumber(seats, "가상 재산표"), 2)
        self.assertEqual(db.asset_at("301-PC-010")["asset_id"], "PC-010")
        self.assertEqual(db.asset_at("301-PC-017")["asset_no"], "301-PC-017")


if __name__ == "__main__":
    unittest.main()
