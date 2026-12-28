"""재산 대장 CSV for a room: an empty one to fill in on site, or a check of a filled one.

    .venv\\Scripts\\python -m tools.ledger template <ROOM>.objects.json      -> ledger\\<ROOM>.ledger.csv
    .venv\\Scripts\\python -m tools.ledger check ledger\\<ROOM>.ledger.csv <ROOM>.objects.json

Fill in 재산번호 (and 품명 if you like) seat by seat, using 위치 and the seat numbers on the
desks; PCs that are not at a seat (spares, in repair) go in extra rows with 자리 empty.
Then start the server with --ledger (see server/ledger.py).
"""
from __future__ import annotations

import argparse
import csv
import json
import sys
from pathlib import Path

from server.ledger import COLUMNS, LedgerError, check_slots, load_ledger, row_numbers, seat_label

ROOT = Path(__file__).resolve().parent.parent


def pcs_of(objects_json: Path) -> tuple[str, list[dict]]:
    data = json.loads(Path(objects_json).read_text(encoding="utf-8"))
    pcs = sorted((o for o in data["objects"] if o["type"] == "PC"), key=lambda o: int(o["id"].rsplit("-", 1)[-1]))
    return data["room"], pcs


def template(objects_json: Path, out: Path | None, force: bool) -> int:
    room, pcs = pcs_of(objects_json)
    out = out or ROOT / "ledger" / f"{room}.ledger.csv"
    if out.exists() and not force:
        print(f"{out} 가 이미 있어요 (채운 내용을 덮어쓰지 않아요). 새로 만들려면 --force")
        return 1
    out.parent.mkdir(parents=True, exist_ok=True)
    rows = row_numbers(pcs)
    with out.open("w", encoding="utf-8-sig", newline="") as f:          # BOM: Excel reads Korean right
        w = csv.DictWriter(f, fieldnames=COLUMNS, restval="")
        w.writeheader()
        for o in pcs:
            w.writerow({"자리": o["id"], "위치": seat_label(o, rows.get(o["id"]))})
    print(f"{out}: {room} PC 자리 {len(pcs)}개. 재산번호 칸을 채우고 check 로 확인하세요")
    return 0


def check(ledger_csv: Path, objects_json: Path) -> int:
    room, pcs = pcs_of(objects_json)
    try:
        rows = load_ledger(ledger_csv)
        check_slots(rows, {o["id"] for o in pcs})
    except LedgerError as e:
        print(f"!! {e}")
        return 1
    filled = {r.slot for r in rows if r.slot}
    empty = [o["id"].rsplit("-", 1)[-1].lstrip("0") for o in pcs if o["id"] not in filled]
    print(f"{ledger_csv.name}: {room} 자리 {len(pcs)}개 중 {len(filled)}개 재산번호 있음, "
          f"자리 없는 PC {sum(1 for r in rows if not r.slot)}대")
    if empty:
        print(f"   빈 자리 (PC 없음으로 등록됨): {', '.join(empty)}")
    return 0


def virtual(objects_json: Path) -> int:
    """가상 재산표: the real tags on the monitors all read the same, so every PC seat gets its
    own number = its seat id (301-PC-004, the label the headset shows, and what tools.qr_sheet
    prints). Written to the room's ledger, and given to the seats of the registry the server
    runs on (data/<room>.objects.db, a copy kept first), so a QR sticker reads as that seat's PC.
    Stop the server first."""
    import shutil
    import time
    from server.app import db_path_for
    from server.db import DB
    room, pcs = pcs_of(objects_json)
    rows = row_numbers(pcs)
    out = ROOT / "ledger" / f"{room}.ledger.csv"
    with out.open("w", newline="", encoding="utf-8-sig") as f:
        w = csv.DictWriter(f, fieldnames=COLUMNS, restval="")
        w.writeheader()
        for o in pcs:
            w.writerow({"자리": o["id"], "위치": seat_label(o, rows.get(o["id"])), "재산번호": o["id"],
                        "품명": "데스크톱", "비고": "가상 재산표"})
    print(f"{out.relative_to(ROOT)}: {len(pcs)} PCs")
    db_path = Path(db_path_for(str(objects_json), None))
    if db_path.exists():
        keep = db_path.with_name(f"{db_path.stem}.before-virtual-{time.strftime('%Y%m%d-%H%M%S')}.db")
        shutil.copy2(db_path, keep)
        print(f"{keep.name}: copy of the registry before")
    db = DB(str(db_path), objects_json)
    n = db.renumber({o["id"]: o["id"] for o in pcs}, note="가상 재산표")
    db.conn.close()
    print(f"{db_path.name}: {n} seat(s) renumbered")
    return 0


def main() -> int:
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = p.add_subparsers(dest="cmd", required=True)
    t = sub.add_parser("template", help="empty ledger for a room")
    t.add_argument("objects")
    t.add_argument("-o", "--out")
    t.add_argument("--force", action="store_true")
    c = sub.add_parser("check", help="check a filled ledger against the room")
    c.add_argument("ledger")
    c.add_argument("objects")
    v = sub.add_parser("virtual", help="가상 재산표: register every PC seat under its own number")
    v.add_argument("objects")
    a = p.parse_args()
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    if a.cmd == "template":
        return template(Path(a.objects), Path(a.out) if a.out else None, a.force)
    if a.cmd == "virtual":
        return virtual(Path(a.objects).resolve())
    return check(Path(a.ledger), Path(a.objects))


if __name__ == "__main__":
    raise SystemExit(main())
