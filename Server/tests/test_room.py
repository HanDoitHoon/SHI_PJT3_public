"""Measured room pipeline:  .venv\\Scripts\\python -m unittest tests.test_room -v"""
import json
import tempfile
import unittest
from pathlib import Path

from server.db import DB
from server.service import Classroom, Session
from server.protocol import Vec3
from tools.build_room import build

SPEC = Path(__file__).resolve().parents[2] / "Assets" / "Classroom" / "Data" / "Rooms" / "example.spec.json"


class MeasuredRoom(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.spec = json.loads(SPEC.read_text(encoding="utf-8"))
        cls.data = build(cls.spec)
        cls.pcs = [o for o in cls.data["objects"] if o["type"] == "PC"]

    def test_seats_numbered_front_to_back_left_to_right(self):
        n_seats = sum(b["rows"] * b["seats"] for b in self.spec["blocks"]) - len(self.spec["skip"])
        self.assertEqual(len(self.pcs), n_seats)
        ids = [o["id"] for o in self.data["objects"]]
        self.assertEqual(len(ids), len(set(ids)))
        first, fourth = self.pcs[0], self.pcs[3]
        self.assertEqual(first["seat"], {"block": "왼쪽", "row": 1, "seat": 1})
        self.assertEqual(fourth["seat"], {"block": "오른쪽", "row": 1, "seat": 1})
        self.assertLess(first["position"]["x"], fourth["position"]["x"])
        self.assertTrue(all(p["position"]["z"] < 0 for p in self.pcs))       # room lies at z <= 0
        self.assertNotIn({"block": "오른쪽", "row": 6, "seat": 3}, [p["seat"] for p in self.pcs])

    def test_measurements_land_where_measured(self):
        # left block seat 1: 60 cm from the left wall + half a 65 cm pitch, room 820 wide
        self.assertAlmostEqual(self.pcs[0]["position"]["x"], (60 + 32.5 - 410) / 100, places=3)
        a = self.data["refs"][0]["position"]
        self.assertEqual((a["x"], a["y"], a["z"]), (-2.0, 0.9, 0.0))
        self.assertEqual(self.data["layout"]["aisles"], [-3.8, -0.5, 3.3])

    def test_arrow_walks_the_nearest_aisle(self):
        with tempfile.TemporaryDirectory() as d:
            f = Path(d) / "room.json"
            f.write_text(json.dumps(self.data, ensure_ascii=False), encoding="utf-8")
            db = DB(":memory:", f)
            svc = Classroom(db)
            target = self.pcs[-1]                                   # back row, right block
            start = Vec3(x=-2.5, y=0, z=-3.5)                       # behind the left block's 1st row
            path = svc._path(Session(room="LAB", user_pos=start), target["id"], None)
            xs = {round(p.x, 2) for p in path}
            self.assertIn(-0.5, xs)                                 # the middle aisle, not a wall one
            end = path[-1]
            self.assertAlmostEqual(end.x, target["position"]["x"], places=2)
            self.assertAlmostEqual(end.z, round(target["position"]["z"] + self.data["layout"]["seatOffsetZ"], 2), places=2)



class ClassroomDraft(unittest.TestCase):
    """The real classroom's spec, measured 2026-12-07; the rest are "?" guesses."""
    SPEC = SPEC.with_name("classroom.spec.json")

    def setUp(self):
        from tools.build_room import resolve_estimates
        self.spec, self.guesses = resolve_estimates(json.loads(self.SPEC.read_text(encoding="utf-8")))
        self.pcs = [o for o in build(self.spec)["objects"] if o["type"] == "PC"]

    def test_guesses_are_found_and_resolved(self):
        self.assertGreater(len(self.guesses), 0)
        self.assertEqual(self.spec["size"]["width"], 803.5)        # measured: no "?"
        self.assertNotIn("size.width", dict(self.guesses))
        self.assertIn(("desk.depth", 75), self.guesses)            # "?75" -> 75
        self.assertEqual(self.spec["room"], "301")                 # read off the door sign: not a guess

    def test_layout_from_the_photos(self):
        """Corridor (both doors) on the left, electronic board on the right wall, windows at the back."""
        data = build(self.spec)
        objs = {o["id"]: o for o in data["objects"]}
        half_w = self.spec["size"]["width"] / 200
        doors = [o for o in objs.values() if o["type"] == "DOOR"]
        self.assertEqual(len(doors), 2)
        self.assertTrue(all(abs(d["position"]["x"] + half_w) < 1e-3 for d in doors))      # left wall (mm)
        board = objs["301-BOARD-003"]                                # 전자칠판 on its stand
        self.assertAlmostEqual(board["position"]["x"], half_w - 0.4, places=3)
        self.assertLess(board["size"]["x"], board["size"]["z"])     # faces the room, not the front
        win = objs["301-WINDOW-001"]
        self.assertAlmostEqual(win["position"]["z"], -self.spec["size"]["depth"] / 100, places=3)
        self.assertEqual(sum(o["type"] == "TV" for o in objs.values()), 4)
        a = data["refs"][0]["position"]
        self.assertAlmostEqual(a["x"], -half_w, places=2)            # front door frame,
        self.assertEqual(a["z"], -2.6)                               # 260 cm from the front wall

    def test_rows_counted_on_site(self):
        """Counted on site (left + right): 3+2, 4+3, 4+3, 3+3, 3+3 from the front, teacher's PC last.
        Left and right desks of a row do not start at the same distance: rows are the spec's."""
        rows = {}
        for p in self.pcs[:-1]:
            rows.setdefault(p["seat"]["roomRow"], []).append(p)
        by_front = [rows[r] for r in sorted(rows)]
        self.assertEqual([[sum(p["position"]["x"] < 0 for p in r), sum(p["position"]["x"] > 0 for p in r)]
                          for r in by_front], [[3, 2], [4, 3], [4, 3], [3, 3], [3, 3]])
        first = by_front[0]
        self.assertEqual(sum(p["position"]["x"] < 0 for p in first), 3)    # left of the centre aisle
        xs = [p["position"]["x"] for p in first]
        self.assertEqual(xs, sorted(xs, reverse=True))                     # PC-001 is the rightmost
        self.assertEqual(len(self.pcs), 32)
        self.assertEqual(self.pcs[-1]["seat"]["block"], "교탁")

    def test_strict_refuses_guesses(self):
        import subprocess, sys
        r = subprocess.run([sys.executable, "-m", "tools.build_room", str(self.SPEC), "--strict",
                            "-o", str(Path(tempfile.gettempdir()) / "strict.json")],
                           capture_output=True, text=True, encoding="utf-8",
                           cwd=Path(__file__).resolve().parents[1])
        self.assertNotEqual(r.returncode, 0)


if __name__ == "__main__":
    unittest.main()


class FloorZones(unittest.TestCase):
    """3F zone map: 301 + corridor + 307, the floor the server routes on (길 안내)."""
    FLOOR = SPEC.with_name("floor3.spec.json")

    @classmethod
    def setUpClass(cls):
        from tools.build_floor import build_floor
        from tools.build_room import resolve_estimates
        cls.build_floor = staticmethod(build_floor)
        cls.spec = resolve_estimates(json.loads(cls.FLOOR.read_text(encoding="utf-8")))[0]
        cls.floor, cls.objects, cls.guesses = build_floor(cls.spec, cls.FLOOR.parent)
        cls.zones = {z["id"]: z for z in cls.floor["zones"]}

    def test_neighbours_come_from_facing_doors(self):
        n = {z: sorted(v["neighbors"]) for z, v in self.zones.items()}
        self.assertEqual(n, {"301": ["HALL3"], "HALL3": ["301", "307"], "307": ["HALL3"]})
        ways = {(w["door"], w["toDoor"]) for z in self.zones.values() for w in z["doorways"]}
        self.assertIn(("301-DOOR-001", "HALL3-DOOR-001"), ways)        # front door
        self.assertIn(("301-DOOR-002", "HALL3-DOOR-002"), ways)        # back door
        self.assertIn(("307-DOOR-001", "HALL3-DOOR-003"), ways)
        self.assertEqual(self.floor["unmatchedDoors"], [])

    def test_floor_frame_is_the_301_frame(self):
        z = self.zones["301"]
        self.assertEqual((self.floor["frame"], self.floor["start"]), ("301", "301"))
        self.assertEqual((z["position"], z["rotationY"]), ({"x": 0.0, "y": 0.0, "z": 0.0}, 0.0))
        self.assertEqual((z["bounds"]["min"]["x"], z["bounds"]["max"]["z"]), (-4.018, 0.0))
        spec = json.loads(SPEC.with_name("classroom.spec.json").read_text(encoding="utf-8"))
        from tools.build_room import resolve_estimates
        self.assertEqual(self.objects["301"]["objects"], build(resolve_estimates(spec)[0])["objects"])

    def test_zones_do_not_overlap_and_ids_are_unique(self):
        ids = [o["id"] for d in self.objects.values() for o in d["objects"]]
        self.assertEqual(len(ids), len(set(ids)))
        self.assertEqual(sum(o["type"] == "PC" for o in self.objects["HALL3"]["objects"]), 0)
        self.assertEqual(self.objects["HALL3"]["refs"], [])
        bad = json.loads(json.dumps(self.spec))
        bad["zones"][2]["at"]["x"] = -600                                # 307 on top of the corridor
        with self.assertRaisesRegex(ValueError, "overlap"):
            self.build_floor(bad, self.FLOOR.parent)
        bad = json.loads(json.dumps(self.spec))
        bad["zones"][0]["at"]["x"] = 10
        with self.assertRaisesRegex(ValueError, "floor frame"):
            self.build_floor(bad, self.FLOOR.parent)

    def test_rotation_matches_unity(self):
        from tools.build_floor import placer
        # Quaternion.Euler(0, 90, 0) * Vector3.forward == Vector3.right
        self.assertEqual(placer({"x": 0, "z": 0}, 90)(0, 1), (1.0, 0.0))
        self.assertEqual(placer({"x": 100, "z": -200}, 180)(1, -1), (0.0, -1.0))

    def test_checked_in_floor_file_is_current(self):
        f = json.loads(self.FLOOR.with_name("3F.floor.json").read_text(encoding="utf-8"))
        f.pop("estimates")
        self.assertEqual(f, json.loads(json.dumps(self.floor)), "run tools.build_floor again")
