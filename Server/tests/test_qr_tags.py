"""The tag reader: a QR sticker printed by tools/qr_sheet reads back as its 재산번호."""
import io
import unittest

try:
    import cv2  # noqa: F401
    from PIL import Image
    HAVE = True
except ImportError:
    HAVE = False


@unittest.skipUnless(HAVE, "needs opencv + Pillow")
class QrTagTest(unittest.TestCase):
    def photo(self, text, qr=180, frame=(1280, 720), at=(640, 360)):
        from tools.qr_sheet import qr_image
        img = Image.new("RGB", frame, (120, 110, 100))
        sticker = qr_image(text, 400).resize((qr, qr), Image.LANCZOS)    # a camera blurs, it does not snap
        img.paste(sticker.convert("RGB"), (at[0] - qr // 2, at[1] - qr // 2))
        b = io.BytesIO(); img.save(b, "JPEG", quality=85)
        return b.getvalue()

    def reader(self):
        from server.vision import TagReader
        return TagReader().load()

    def test_reads_virtual_number(self):
        r = self.reader().read(self.photo("301-PC-011"))
        self.assertEqual(r.tag, "301-PC-011")
        self.assertEqual(r.how, "qr")

    def test_reads_real_number(self):
        self.assertEqual(self.reader().read(self.photo("24K-032")).tag, "24K-032")

    def test_small_off_centre(self):
        r = self.reader().read(self.photo("301-PC-005", qr=70, at=(250, 200)))
        self.assertEqual(r.tag, "301-PC-005")

    def test_nothing(self):
        from PIL import Image
        b = io.BytesIO(); Image.new("RGB", (640, 480), (90, 90, 90)).save(b, "JPEG")
        r = self.reader().read(b.getvalue())
        self.assertIsNone(r.tag)
        self.assertIn("실패", r.summary())

    def test_position_qr_is_not_a_tag(self):
        r = self.reader().read(self.photo("HCPOS|R301|front|-4.018|-2.200|90"))
        self.assertIsNone(r.tag)



if __name__ == "__main__":
    unittest.main()
