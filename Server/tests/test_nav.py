"""길 안내: routes on the measured 3F floor (301, corridor, 307) and the voice rules."""
import tempfile
import unittest
from pathlib import Path

from server import fastpath
from server.db import DB
from server.nav import FloorNav, floor_for
from server.protocol import Arrow, Card, Say, Vec3
from server.service import Classroom, Session

ROOMS = Path(__file__).resolve().parents[2] / "Assets" / "Classroom" / "Data" / "Rooms"
PC004 = (-2.43, -2.59)        # standing at 301-PC-004
IN_307 = (-11.0, -16.0)


def _in(p, zone, pad=0.05):
    return (zone.lo[0] - pad <= p[0] <= zone.hi[0] + pad) and (zone.lo[1] - pad <= p[1] <= zone.hi[1] + pad)


class NavTest(unittest.TestCase):
    def setUp(self):
        self.nav = FloorNav.load(floor_for(ROOMS / "301.objects.json"))

    def test_floor_found_and_named(self):
        self.assertEqual(set(self.nav.names()), {"301호", "3층 복도", "307호"})
        self.assertEqual(self.nav.find("307호 가는 길").id, "307")
        self.assertEqual(self.nav.find("301").id, "301")
        self.assertEqual(self.nav.find("복도").id, "HALL3")
        self.assertIsNone(self.nav.find("화성"))

    def test_route_goes_through_doors_and_corridor(self):
        r = self.nav.route(PC004, "307호")
        self.assertEqual(r.path[0], PC004)
        hall = self.nav.zones["HALL3"]
        # leaves 301 by a door on its west wall, walks the corridor, ends in 307
        self.assertTrue(any(_in(p, hall) for p in r.path[1:-1]))
        self.assertTrue(_in(r.path[-1], self.nav.zones["307"]))
        self.assertGreater(r.meters, 10)
        self.assertLess(r.meters, 30)
        # every leg stays on the floor (inside some zone)
        for p in r.path:
            self.assertTrue(any(_in(p, z, 0.6) for z in self.nav.zones.values()), p)

    def test_exit_needs_a_saved_place(self):
        self.assertIsNone(self.nav.nearest_exit(PC004))
        with tempfile.TemporaryDirectory() as d:
            f = Path(d) / "3F.places.json"
            self.nav.use_file(f)
            self.nav.add_place("계단실 1", (-5.5, 2.5))
            self.nav.add_place("화장실", (-5.5, -19.0))
            r = self.nav.nearest_exit(IN_307)
            self.assertEqual(r.to.name, "계단실 1")
            self.assertEqual(r.path[-1], (-5.5, 2.5))
            # saved: a new map of the floor knows them too
            again = FloorNav.load(floor_for(ROOMS / "301.objects.json")).use_file(f)
            self.assertEqual(again.find("계단실1").name, "계단실 1")
            self.assertFalse(again.find("화장실").is_exit)


class NavVoiceTest(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        db = DB(str(Path(self.tmp.name) / "t.db"), str(ROOMS / "301.objects.json"))
        self.svc = Classroom(db)
        self.svc.nav = FloorNav.load(floor_for(ROOMS / "301.objects.json")).use_file(
            Path(self.tmp.name) / "3F.places.json")
        self.s = Session(room="301", user_pos=Vec3(x=PC004[0], y=1.6, z=PC004[1]))

    def tearDown(self):
        self.svc.db.conn.close()
        self.tmp.cleanup()

    def say(self, text):
        self.s.last_text = text
        hit = fastpath.match(text)
        self.assertIsNotNone(hit, text)
        return hit[0], hit[1](self.svc, self.s)

    def test_go_save_exit_stop(self):
        name, acts = self.say("307호 가는 길 알려줘")
        self.assertEqual(name, "nav_go")
        arrow = next(a for a in acts if isinstance(a, Arrow))
        self.assertEqual(arrow.to, "307")
        self.assertGreaterEqual(len(arrow.path), 3)

        _, acts = self.say("비상구 어디야")
        self.assertIn("저장된 비상구가 없어요", acts[0].text)

        self.s.user_pos = Vec3(x=-5.5, y=1.6, z=2.5)
        name, acts = self.say("여기를 계단실 1로 저장해줘")
        self.assertEqual(name, "nav_save")
        self.assertIn("계단실 1", acts[0].text)

        self.s.user_pos = Vec3(x=IN_307[0], y=1.6, z=IN_307[1])
        _, acts = self.say("비상구로 안내해줘")
        arrow = next(a for a in acts if isinstance(a, Arrow))
        self.assertEqual(arrow.path[-1].z, 2.5)

        name, acts = self.say("안내 꺼줘")
        self.assertEqual(name, "nav_stop")
        self.assertEqual(acts[0].path, [])

    def test_unknown_place_and_list(self):
        _, acts = self.say("화성 가는 길 알려줘")
        self.assertIsInstance(acts[0], Say)
        self.assertIn("갈 수 있는 곳", acts[0].text)
        _, acts = self.say("어디 갈 수 있어?")
        self.assertIsInstance(acts[0], Card)

    def test_no_position(self):
        self.s.user_pos = None
        _, acts = self.say("301호 가는 길 알려줘")
        self.assertIn("위치", acts[0].text)


if __name__ == "__main__":
    unittest.main()


class GlassesNavTest(NavVoiceTest):
    """Glasses mode: the server only names the place; the glasses find the way on the twin."""
    def test_place_is_passed_on(self):
        self.svc.glasses_nav = True
        self.s.user_pos = None                      # the glasses do not send where you stand
        rule, acts = self.say("301호 가는 길 알려줘")
        self.assertEqual((rule, acts[0].kind, acts[0].to, acts[0].path), ("nav_go", "arrow", "301호", []))
        rule, acts = self.say("비상구 어디야")
        self.assertEqual((rule, acts[0].to, acts[0].path), ("nav_exit", "비상구", []))
        rule, acts = self.say("안내 꺼줘")
        self.assertEqual((rule, acts[0].to), ("nav_stop", ""))
        for phrase, want in [
            ("30번 PC 위치 알려줘", "30번 PC"),
            ("PC 30번 위치 알려줘", "30번 PC"),
            ("30분 PC 어디 있어?", "30번 PC"),
            ("4번 PC 찾아줘", "4번 PC"),
            ("4번 PC 쪽으로 안내해줘", "4번 PC"),
        ]:
            with self.subTest(phrase=phrase):
                rule, acts = self.say(phrase)
                self.assertEqual((rule, acts[0].kind, acts[0].to), ("nav_pc", "arrow", want))
