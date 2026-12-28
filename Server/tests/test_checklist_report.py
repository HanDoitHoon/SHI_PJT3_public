"""점검 보고서: one day's runs, room by room, with what needs doing first."""
import datetime as dt
import sqlite3
import tempfile
import time
import unittest
from pathlib import Path

from server import checklist as ck
from tools import checklist_report as rep


class Report(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.db = Path(self.tmp.name) / "r.db"
        conn = sqlite3.connect(self.db)
        st = ck.Store(conn)
        now = time.time()
        old = st.start("dt_closing", ts=now - 3 * 86400, room="302호")           # another day: left out
        conn.execute("INSERT INTO checklist_readings(ts,run,item,grade,measured,said) VALUES(?,?,?,?,?,?)",
                     (now - 3 * 86400, old, "door", "정상", "잠김", "문 잠갔어"))
        a = st.start("dt_closing", ts=now - 60, room="301호")
        for item, g, m, said in (("pc", "정상", "꺼짐", "PC 다 꺼졌어"), ("lights", "주의", "켜짐", "불 켜져 있어"),
                                 ("door", "정상", "잠김", "문 잠갔어"), ("window", "정상", "닫힘", "창문 닫았어")):
            conn.execute("INSERT INTO checklist_readings(ts,run,item,grade,measured,said) VALUES(?,?,?,?,?,?)",
                         (now - 30, a, item, g, m, said))
        st.finish(a)
        b = st.start("dt_closing", ts=now - 20, room="302호")                    # still going
        conn.execute("INSERT INTO checklist_readings(ts,run,item,grade,measured,said) VALUES(?,?,?,?,?,?)",
                     (now - 10, b, "pc", "위험", "타는 냄새", "PC에서 타는 냄새 나"))
        conn.commit()
        conn.close()

    def tearDown(self):
        self.tmp.cleanup()

    def test_today_room_by_room(self):
        r = rep.collect(self.db, dt.date.today())
        self.assertEqual([x["room"] for x in r["rooms"]], ["301호", "302호"])
        self.assertEqual(r["done"], 1)
        self.assertEqual((r["totals"]["위험"], r["totals"]["주의"], r["totals"]["정상"]), (1, 1, 3))
        self.assertEqual(r["unseen"], 3)                                           # 302호: 3 not seen yet
        self.assertEqual([(t["room"], t["grade"]) for t in r["todo"]], [("302호", "위험"), ("301호", "주의")])

    def test_page(self):
        page = rep.page(self.db).decode("utf-8")
        for s in ("점검 보고서", "301호", "302호", "진행 중", "타는 냄새", "불 켜져 있어", "PDF로 저장"):
            self.assertIn(s, page)

    def test_empty_day(self):
        page = rep.page(self.db, "2000-01-01").decode("utf-8")
        self.assertIn("점검 기록이 없어요", page)


if __name__ == "__main__":
    unittest.main()
