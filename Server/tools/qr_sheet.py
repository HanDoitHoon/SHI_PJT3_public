"""QR stickers for the 재산번호 of a ledger, on A4 pages (PDF) to print and stick beside each tag.

    python -m tools.qr_sheet                      # ledger/301.ledger.csv -> ledger/301.qr.pdf
    python -m tools.qr_sheet ledger/x.csv out.pdf
    python -m tools.qr_sheet --pos                # position QRs (one a page, 15 cm) -> ledger/301.pos.qr.pdf

Each QR holds the 재산번호 exactly as the ledger has it, so the server reads the number
without guessing. OpenCV's own encoder: no new package.
"""
from __future__ import annotations

import sys
from pathlib import Path

import cv2
import numpy as np
from PIL import Image, ImageDraw, ImageFont

ROOT = Path(__file__).resolve().parents[1]
DPI = 200
PAGE = (int(8.27 * DPI), int(11.69 * DPI))          # A4
COLS, ROWS = 4, 6                                   # 24 stickers a page, ~4.5 cm QR each
MARGIN = int(0.4 * DPI)


def numbers(ledger: Path) -> list[tuple[str, str]]:
    """(재산번호, 자리) of every PC, checked and written the way the server reads them back."""
    from server.ledger import load_ledger
    return [(r.asset_no, r.slot) for r in load_ledger(ledger)]


def qr_image(text: str, size: int) -> Image.Image:
    enc = cv2.QRCodeEncoder.create()
    m = enc.encode(text)                            # 1 module = 1 px, with its quiet zone
    img = Image.fromarray(np.asarray(m)).convert("L")
    return img.resize((size, size), Image.NEAREST)


def font(px: int):
    for f in ("C:/Windows/Fonts/malgunbd.ttf", "C:/Windows/Fonts/malgun.ttf"):
        try:
            return ImageFont.truetype(f, px)
        except OSError:
            pass
    return ImageFont.load_default()


def build(ledger: Path, out: Path) -> int:
    items = numbers(ledger)
    cw = (PAGE[0] - 2 * MARGIN) // COLS
    ch = (PAGE[1] - 2 * MARGIN) // ROWS
    q = min(cw, ch) - int(0.45 * DPI)
    big, small = font(int(0.16 * DPI)), font(int(0.11 * DPI))
    pages = []
    for start in range(0, len(items), COLS * ROWS):
        page = Image.new("L", PAGE, 255)
        d = ImageDraw.Draw(page)
        for i, (no, seat) in enumerate(items[start:start + COLS * ROWS]):
            x = MARGIN + (i % COLS) * cw
            y = MARGIN + (i // COLS) * ch
            d.rectangle([x + 4, y + 4, x + cw - 4, y + ch - 4], outline=180)       # cut line
            page.paste(qr_image(no, q), (x + (cw - q) // 2, y + 10))
            d.text((x + cw // 2, y + q + 22), no, fill=0, font=big, anchor="mt")
            if seat and seat != no:
                d.text((x + cw // 2, y + q + 22 + int(0.22 * DPI)), seat, fill=90, font=small, anchor="mt")
        pages.append(page.convert("RGB"))
    if not pages:
        raise SystemExit(f"{ledger}: 재산번호가 없어요")
    pages[0].save(out, save_all=True, append_images=pages[1:], resolution=DPI)
    return len(items)


# ---------------------------------------------------------------- position QRs
# HoloLens finds these by itself and puts 301호 right from where it sees one (QrAlign on the glasses):
#   HCPOS|<frame>|<name>|<a>|<b>|<face>   ASCII only (a reader may take the bytes as Latin-1)
#   frame R301: 301호, room metres x, z (301.objects.json: x east,
#   z north, front wall z = 0, the doors' wall at x = -4.018); face: the way it looks, deg from north
# The 301호 doors: 앞문 z -2.6 .. -3.6, 뒷문 z -8.8 .. -10.6 (on the west wall, x -4.018 inside).
POS_MARKS = [
    ("R301", "front", -4.018, -2.2, 90.0,
     "301호 안쪽, 문이 있는 벽 · 앞문의 칠판 쪽 문틀에서 40 cm 칠판 쪽 · 눈높이"),
    ("R301", "back", -4.018, -8.4, 90.0,
     "301호 안쪽, 문이 있는 벽 · 뒷문의 칠판 쪽 문틀에서 40 cm 칠판 쪽 · 눈높이"),
]
POS_CM = 15.0


def pos_text(frame: str, name: str, a: float, b: float, face: float) -> str:
    return f"HCPOS|{frame}|{name}|{a:.3f}|{b:.3f}|{face:.0f}"


def build_pos(out: Path) -> int:
    q = int(POS_CM / 2.54 * DPI)
    big, small = font(int(0.28 * DPI)), font(int(0.14 * DPI))
    pages = []
    for frame, name, a, b, face, where in POS_MARKS:
        page = Image.new("L", PAGE, 255)
        d = ImageDraw.Draw(page)
        x, y = (PAGE[0] - q) // 2, int(1.3 * DPI)
        page.paste(qr_image(pos_text(frame, name, a, b, face), q), (x, y))
        d.rectangle([x - 6, y - 6, x + q + 6, y + q + 6], outline=170)                  # cut line
        title = {"front": "301호 앞문 옆", "back": "301호 뒷문 옆"}.get(name, f"{frame} {name}")
        d.text((PAGE[0] // 2, int(0.6 * DPI)), f"위치 QR · {title}", fill=0, font=big, anchor="mt")
        d.text((PAGE[0] // 2, y + q + int(0.4 * DPI)), "붙이는 곳 (QR 한가운데를 맞춰서, 벽에 평평하게)",
               fill=60, font=small, anchor="mt")
        d.text((PAGE[0] // 2, y + q + int(0.75 * DPI)), where, fill=0, font=small, anchor="mt")
        d.text((PAGE[0] // 2, y + q + int(1.1 * DPI)), f"100% 크기로 인쇄 (테두리 상자 한 변 약 {POS_CM:.0f} cm)",
               fill=60, font=small, anchor="mt")
        pages.append(page.convert("RGB"))
    pages[0].save(out, save_all=True, append_images=pages[1:], resolution=DPI)
    return len(pages)


def main() -> None:
    if "--pos" in sys.argv:
        out = ROOT / "ledger" / "301.pos.qr.pdf"
        print(f"위치 QR {build_pos(out)}장 -> {out}")
        return
    ledger = Path(sys.argv[1]) if len(sys.argv) > 1 else ROOT / "ledger" / "301.ledger.csv"
    out = Path(sys.argv[2]) if len(sys.argv) > 2 else ledger.with_name(ledger.name.split(".")[0] + ".qr.pdf")
    n = build(ledger, out)
    print(f"QR {n}장 -> {out}")


if __name__ == "__main__":
    main()
