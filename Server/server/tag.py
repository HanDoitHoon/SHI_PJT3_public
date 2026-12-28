"""What an asset tag (재산표) says: its number (24K-032, or a demo 2023-0006), read off its QR
sticker, and what the registry keeps about it for the card (품명, 표시 위치, 입고)."""
from __future__ import annotations

import re
from dataclasses import asdict, dataclass
from typing import Optional

# The one rule for what a 재산번호 looks like (the QR reader, the ledger and the registry all use it):
#   301-PC-011   가상 재산표: the seat id (tools.ledger virtual, tools.qr_sheet)
#   24K-032      KHP 관리번호
#   2023-0006    demo numbers (a room with no ledger)
# Spaces and long dashes are allowed and taken out; letters count in either case.
TAG_FORMS = "301-PC-011 · 24K-032 · 2023-0006"
TAG_RE = re.compile(r"(?<![0-9A-Z])(?:([0-9A-Z]{3,4})\s*[-–—]\s*([A-Z]{2,})\s*[-–—]\s*(\d{2,3})"
                    r"|(\d{2}[A-Z]|\d{4})\s*[-–—]\s*(\d{3,4}))(?![0-9A-Z])")


@dataclass
class TagInfo:
    no: Optional[str] = None           # 관리번호 24K-032
    name: Optional[str] = None         # 품명
    place: Optional[str] = None        # 장비위치 as printed
    price: Optional[int] = None        # 구매금액 (원)
    date: Optional[str] = None         # 입고일 2024-04-26

    def as_dict(self) -> dict:
        return {k: v for k, v in asdict(self).items() if v is not None}

    def card_lines(self) -> list[str]:
        out = []
        if self.name:
            out.append(f"품명: {self.name}")
        if self.place:
            out.append(f"표시 위치: {self.place}")
        if self.date or self.price is not None:
            bits = [self.date or "", f"{self.price:,}원" if self.price is not None else ""]
            out.append("입고: " + " · ".join(b for b in bits if b))
        return out


def parse_tag_no(text: str) -> Optional[str]:
    """The 재산번호 in a text, written the one way the registry keeps it ("301-PC-011"), or None."""
    m = TAG_RE.search((text or "").upper())
    if m is None:
        return None
    return "-".join(g for g in m.groups() if g)
