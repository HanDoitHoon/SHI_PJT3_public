"""재산 대장 (asset ledger): which 재산번호 is registered at which seat.

One CSV row per PC (Excel: save as "CSV UTF-8"):

    자리,위치,재산번호,품명,비고
    301-PC-001,1줄 오른쪽 / 왼쪽에서 2번째,2019-0123,데스크톱,
    ,창고,2018-0007,데스크톱,예비        <- no seat: registered as 위치 확인 필요

Only 자리 and 재산번호 are read; the rest is for the people filling it in. Rows with an
empty 재산번호 mean "no PC registered at this seat". Without a ledger the server makes
up demo numbers (2023-0006 for seat 6), which is fine for a demo but proves nothing on site.

    Server> .venv\\Scripts\\python -m tools.ledger template <ROOM>.objects.json   -> ledger/<ROOM>.ledger.csv
    Server> .venv\\Scripts\\python -m server.app --objects <ROOM>.objects.json --ledger ledger/<ROOM>.ledger.csv
"""
from __future__ import annotations

import csv
from dataclasses import dataclass
from pathlib import Path

from .tag import TAG_FORMS, parse_tag_no

COLUMNS = ["자리", "위치", "재산번호", "품명", "제원", "비고"]   # 위치·품명·제원·비고: optional, shown on the card
TEXT = {"위치": "place", "품명": "name", "제원": "spec", "비고": "note"}   # column -> LedgerRow field


class LedgerError(ValueError):
    pass


@dataclass
class LedgerRow:
    slot: str            # "" = not at any seat
    asset_no: str        # normalised the way the tag reader reports it: 2019-0123
    line: int
    name: str = ""       # 품명
    place: str = ""      # 위치 (where on the floor, in words)
    spec: str = ""       # 제원 (model, size, rating …)
    note: str = ""       # 비고


def _cell(row: dict, column: str) -> str:
    return (row.get(column) or "").strip()


def load_ledger(path: str | Path) -> list[LedgerRow]:
    path = Path(path)
    rows: list[LedgerRow] = []
    with path.open(encoding="utf-8-sig", newline="") as f:     # utf-8-sig: Excel's BOM
        reader = csv.DictReader(f)
        missing = [c for c in ("자리", "재산번호") if c not in (reader.fieldnames or [])]
        if missing:
            raise LedgerError(f"{path.name}: 열이 없어요: {', '.join(missing)} (첫 줄: {','.join(COLUMNS)})")
        for line, r in enumerate(reader, start=2):
            raw = _cell(r, "재산번호")
            if not raw:
                continue
            no = parse_tag_no(raw)
            if no is None:
                raise LedgerError(f"{path.name}:{line}: 재산번호 {raw!r} 가 재산번호 형식({TAG_FORMS})과 달라요. "
                                  "다른 형식이면 server/tag.py 의 TAG_RE 를 고쳐야 해요")
            rows.append(LedgerRow(_cell(r, "자리"), no, line, **{f: _cell(r, c) for c, f in TEXT.items()}))
    seen_no: dict[str, int] = {}
    seen_slot: dict[str, int] = {}
    for r in rows:
        if r.asset_no in seen_no:
            raise LedgerError(f"{path.name}:{r.line}: 재산번호 {r.asset_no} 가 {seen_no[r.asset_no]}번째 줄과 겹쳐요")
        seen_no[r.asset_no] = r.line
        if r.slot:
            if r.slot in seen_slot:
                raise LedgerError(f"{path.name}:{r.line}: 자리 {r.slot} 에 PC가 두 대예요 ({seen_slot[r.slot]}번째 줄)")
            seen_slot[r.slot] = r.line
    return rows


def check_slots(rows: list[LedgerRow], slots: set[str]) -> None:
    unknown = [f"{r.slot} ({r.line}번째 줄)" for r in rows if r.slot and r.slot not in slots]
    if unknown:
        raise LedgerError("대장의 자리가 방 모델에 없어요: " + ", ".join(unknown[:5]))


def row_numbers(objects: list[dict]) -> dict[str, int]:
    """Seat id -> desk row counted from the front (board) of the whole room."""
    seats = [o for o in objects if o.get("seat", {}).get("row")]
    if seats and all("roomRow" in o["seat"] for o in seats):  # the spec numbers its rows (build_room "row")
        return {o["id"]: o["seat"]["roomRow"] for o in seats}
    fronts = sorted({round(o["position"]["z"], 2) for o in seats}, reverse=True)   # z = 0 at the board
    return {o["id"]: fronts.index(round(o["position"]["z"], 2)) + 1 for o in seats}


def seat_label(obj: dict, row: int | None = None) -> str:
    """Where a seat is, in words, for people filling in the ledger on site."""
    s = obj.get("seat")
    if not s:
        return ""
    if not s.get("row"):
        return s["block"]                                       # extra seat (교탁)
    side = "왼쪽" if "왼쪽" in s["block"] else "오른쪽" if "오른쪽" in s["block"] else s["block"]
    where = f"{row}줄 {side}" if row else s["block"]
    return f"{where} 책상, 왼쪽에서 {s['seat']}번째"
