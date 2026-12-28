""""이거 확인해줘": seat by position, state by the camera, identity by the asset tag.
    .venv\\Scripts\\python -m unittest tests.test_look -v
"""
import base64
import unittest
from pathlib import Path

from server import fastpath
from server.db import DB
from server.protocol import Card, Command, Highlight, Say
from server.service import Classroom, Session
from server.vision import Look, Seen, pick_target, screen_state
from tests import test_e2e as base
from tests.test_e2e import first
from tests.test_vision import blank_photo

ROOT = Path(__file__).resolve().parents[1]
DEMO = ROOT / "fixtures" / "demo.objects.json"
PHOTO = ROOT.parent / "Captures" / "발표자료_HTML" / "media" / "classroom_pc.jpg"


def look(state="on", conf=0.9, light=150.0, target=True) -> Look:
    s = Seen("모니터", conf, (10, 10, 90, 70), state, light)
    return Look(objects=[s] if target else [], target=s if target else None, model="fake")


def get(acts, cls):
    return next(a for a in acts if isinstance(a, cls))


class Fusion(unittest.TestCase):
    def setUp(self):
        self.c = Classroom(DB(":memory:", DEMO))
        self.s = Session(room=self.c.db.room)

    def test_on_screen(self):
        acts = self.c.look(self.s, "DEMO-PC-006", look("on"))
        self.assertTrue(any("켜짐" in l for l in get(acts, Card).lines))
        self.assertEqual(get(acts, Highlight).color, "amber")
        self.assertIn("켜져", get(acts, Say).text)
        self.assertEqual(self.c.db.looks("DEMO-PC-006")[0]["result"], "on")

    def test_off_screen(self):
        acts = self.c.look(self.s, "DEMO-PC-006", look("off", light=40))
        self.assertEqual(get(acts, Highlight).color, "green")
        self.assertIn("꺼져", get(acts, Say).text)

    def test_unsure_is_asked_not_guessed(self):
        acts = self.c.look(self.s, "DEMO-PC-006", look("off", conf=0.3))
        self.assertIn("직접 확인", get(acts, Say).text)
        self.assertEqual(self.c.db.looks("DEMO-PC-006")[0]["result"], "unsure")

    def test_nothing_seen(self):
        acts = self.c.look(self.s, "DEMO-PC-006", look(target=False))
        self.assertIn("안 보여요", get(acts, Say).text)
        self.assertEqual(get(acts, Highlight).color, "red")

    def test_no_position_uses_the_pc_whose_tag_was_read(self):
        self.s.last_slot = "DEMO-PC-006"                    # its asset-tag QR was read
        acts = self.c.look(self.s, "", look("off", light=40))
        self.assertEqual(get(acts, Card).title, "6번 PC 확인")

    def test_no_position_no_tag_still_judges_the_monitor(self):
        self.s.last_slot = None
        acts = self.c.look(self.s, "", look("on"))
        self.assertEqual(get(acts, Card).title, "모니터 확인")
        self.assertEqual(get(acts, Say).text, "모니터가 켜져 있어요")
        self.assertIn("재산표 QR", " ".join(get(acts, Card).lines))
        self.assertIn("직접 확인", get(self.c.look(self.s, "", look(conf=0.3)), Say).text)

    def test_tag_read_before_says_which_pc(self):
        no = self.c.db.asset_at("DEMO-PC-006")["asset_no"]
        card = get(self.c.look(self.s, "DEMO-PC-006", look()), Card)
        self.assertTrue(any(l.startswith("재산표: 미확인") and no in l for l in card.lines))
        self.c.photo(self.s, "DEMO-PC-006", no)                          # the QR at that seat
        card = get(self.c.look(self.s, "DEMO-PC-006", look()), Card)
        self.assertTrue(any(l.startswith("재산표: 확인됨") for l in card.lines))
        self.assertEqual(self.c.db.looks("DEMO-PC-006")[0]["tag_ok"], 1)

    def test_unknown_seat(self):
        self.assertEqual(get(self.c.look(self.s, "NOPE", look()), Say).text, "모니터가 켜져 있어요")


class Pieces(unittest.TestCase):
    def test_voice_command(self):
        for text in ("이거 확인해줘", "이 모니터 체크해줘", "화면 확인해 줘"):
            hit = fastpath.match(text)
            self.assertEqual(hit[0], "look", text)
            self.assertEqual(hit[1](None, None)[0], Command(cmd="look"))
        self.assertEqual(fastpath.match("이거 뭐야")[0], "info")

    def test_target_is_the_one_in_the_middle(self):
        side = Seen("모니터", 0.9, (0, 0, 20, 20))
        mid = Seen("모니터", 0.6, (40, 40, 60, 60))
        self.assertIs(pick_target([side, mid], (100, 100)), mid)

    def test_screen_light(self):
        from PIL import Image
        dark = Image.new("RGB", (100, 100), (30, 35, 40))
        lit = Image.new("RGB", (100, 100), (220, 225, 230))
        self.assertEqual(screen_state(dark, (0, 0, 100, 100))[0], "off")
        self.assertEqual(screen_state(lit, (0, 0, 100, 100))[0], "on")


class FakeDetector:
    def look(self, image: bytes) -> Look:
        return look("off", light=50)


class OverTheWire(base.E2E):
    async def test_look_photo(self):
        self.app.dispatch.detector = FakeDetector()
        m = await self.req(type="photo", objectId="DEMO-PC-006", mode="look",
                           image=base64.b64encode(blank_photo()).decode())
        self.assertEqual(first(m, "card")["title"], "6번 PC 확인")
        self.assertIn("꺼져", first(m, "say")["text"])

    async def test_look_without_a_seat(self):           # the glasses send "" (no position)
        self.app.dispatch.detector = FakeDetector()
        m = await self.req(type="photo", objectId="", mode="look", image=base64.b64encode(blank_photo()).decode())
        self.assertIn("꺼져", first(m, "say")["text"])

    async def test_vision_off(self):
        self.app.dispatch.detector = None
        m = await self.req(type="photo", objectId="DEMO-PC-006", mode="look", image="AAAA")
        self.assertIn("비전이 꺼져", first(m, "say")["text"])

    async def test_tag_photo_unchanged(self):
        m = await self.req(type="photo", objectId="DEMO-PC-006", decoded="2023-0006")
        self.assertIn("제자리", first(m, "say")["text"])


@unittest.skipUnless(PHOTO.exists() and (ROOT / "models" / "yolo11n.pt").exists(), "YOLO 모델·사진 없음")
class RealModel(unittest.TestCase):
    def test_classroom_monitor_is_off(self):
        from server.vision import ObjectDetector
        res = ObjectDetector("yolo11n").look(PHOTO.read_bytes())
        self.assertIsNotNone(res.target)
        self.assertEqual(res.target.label, "모니터")
        self.assertEqual(res.target.state, "off")
        self.assertGreater(res.target.conf, 0.5)


if __name__ == "__main__":
    unittest.main()


# inherited E2E tests already run in test_e2e
for name in [n for n in dir(base.E2E) if n.startswith("test_")]:
    if name not in OverTheWire.__dict__:
        setattr(OverTheWire, name, unittest.skip("covered by test_e2e")(getattr(base.E2E, name)))
