"""Asset-tag reading through the server: a photo of a QR sticker (what tools/qr_sheet prints)
is read and compared with the registry.
    .venv\\Scripts\\python -m unittest tests.test_vision -v"""
import base64
import io
import tempfile
import unittest
from pathlib import Path

try:
    import cv2  # noqa: F401
    from PIL import Image
    HAVE = True
except ImportError:
    HAVE = False

from server.app import App, Config
from tests import test_e2e as base
from tests.test_e2e import first, kinds


def tag_photo(no: str = "2023-0002", frame=(1280, 720), qr: int = 200) -> bytes:
    """A QR sticker holding the 재산번호 on a dark PC case, as a head camera might see it."""
    from tools.qr_sheet import qr_image
    img = Image.new("RGB", frame, (70, 72, 78))
    sticker = qr_image(no, 400).resize((qr, qr), Image.LANCZOS)
    img.paste(sticker.convert("RGB"), ((frame[0] - qr) // 2, (frame[1] - qr) // 2))
    buf = io.BytesIO()
    img.save(buf, "JPEG", quality=85)
    return buf.getvalue()


def blank_photo() -> bytes:
    buf = io.BytesIO()
    Image.new("RGB", (640, 360), (70, 72, 78)).save(buf, "JPEG")
    return buf.getvalue()


@unittest.skipUnless(HAVE, "needs opencv + Pillow")
class TagReadingE2E(base.E2E):
    """Photo of PC-002's tag at slot 6 -> misplaced flow, with what was read on the HUD."""

    async def asyncSetUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        (Path(self.tmp.name) / "shot.jpg").write_bytes(tag_photo("2023-0002"))
        self.app = App(Config(host="127.0.0.1", port=0, db_path=":memory:", agent_delay=0.05,
                              request_timeout=self.timeout, camera=f"folder:{self.tmp.name}"))
        self.server = await self.app.start()
        port = self.server.sockets[0].getsockname()[1]
        from websockets.asyncio.client import connect
        self.ws = await connect(f"ws://127.0.0.1:{port}")
        self.n = 0

    async def asyncTearDown(self):
        await super().asyncTearDown()
        self.tmp.cleanup()

    async def test_camera_photo_is_read_and_compared(self):
        await self.req(type="touch", objectId="DEMO-PC-006")
        m = await self.req(type="photo", objectId="DEMO-PC-006", image="", decoded="")   # what Unity sends
        self.assertEqual(m["source"], "vision")
        self.assertIn("2023-0002", m["seen"])
        self.assertEqual(first(m, "ghost")["assetId"], "PC-002")
        self.assertIn("confirm", kinds(m))

    async def test_spoken_request_reads_the_touched_slot(self):
        await self.req(type="touch", objectId="DEMO-PC-006")
        m = await self.req(type="utterance", text="재산표 읽어줘")
        # the glasses frame the tag of that slot; their photo (or the server camera's) follows
        self.assertEqual(first(m, "command"), {"kind": "command", "cmd": "read_tag", "arg": "DEMO-PC-006"})
        m = await self.req(type="photo", objectId="DEMO-PC-006")
        self.assertEqual(m["source"], "vision")
        self.assertEqual(first(m, "status")["state"], "misplaced")

    async def test_image_sent_by_the_client(self):
        img = base64.b64encode(tag_photo("2023-0006")).decode()
        m = await self.req(type="photo", objectId="DEMO-PC-006", image=img)
        self.assertEqual(first(m, "status"), {"kind": "status", "objectId": "DEMO-PC-006", "state": "ok"})

    async def test_unreadable_photo_says_so(self):
        img = base64.b64encode(blank_photo()).decode()
        m = await self.req(type="photo", objectId="DEMO-PC-006", image=img)
        self.assertIn("못 읽었어요", first(m, "say")["text"])
        self.assertIn("실패", m["seen"])


# inherited E2E tests already run in test_e2e
for name in [n for n in dir(base.E2E) if n.startswith("test_")]:
    if name not in TagReadingE2E.__dict__:
        setattr(TagReadingE2E, name, unittest.skip("covered by test_e2e")(getattr(base.E2E, name)))


class NoCamera(base.E2E):
    async def test_photo_without_image_or_camera(self):
        await self.req(type="touch", objectId="DEMO-PC-006")
        m = await self.req(type="photo", objectId="DEMO-PC-006", image="", decoded="")
        self.assertIn("카메라가 연결되지 않았어요", first(m, "say")["text"])


for name in [n for n in dir(base.E2E) if n.startswith("test_")]:
    if name not in NoCamera.__dict__:
        setattr(NoCamera, name, unittest.skip("covered by test_e2e")(getattr(base.E2E, name)))


if __name__ == "__main__":
    unittest.main()
