"""Inspection (점검) result sheet from the server's registry: one row per seat, CSV for Excel.

    .venv\\Scripts\\python -m tools.report --objects <ROOM>.objects.json [--ledger <csv>] [--round N] [-o out.csv]

The DB is found the way the server names it (data\\<objects>[__<ledger>].db) unless --db is
given. 대장 재산번호 is what the registry expected at the seat when its tag was read;
결과 is the seat's latest verdict in the round (a failed reading only shows while the seat
has nothing better). PCs whose seat is unknown are listed at the end.
"""
from __future__ import annotations

import argparse
import csv
import sys
import time
from pathlib import Path

from server.app import db_path_for
from server.db import DB, RESULT_KO
from server.ledger import row_numbers, seat_label

ROOT = Path(__file__).resolve().parent.parent
HEAD = ["자리번호", "자리", "위치", "대장 재산번호", "읽은 재산번호", "결과", "시각"]


def rows_for(db: DB, round_id: int) -> list[list[str]]:
    res = db.round_results(round_id)
    rows = row_numbers(list(db.objects.values()))
    out = []
    for slot in sorted(db.tracked_slots(), key=lambda x: int(x.rsplit("-", 1)[-1])):
        r = res.get(slot)
        reg = db.asset_at(slot)
        out.append([slot.rsplit("-", 1)[-1].lstrip("0"), slot, seat_label(db.objects.get(slot, {}), rows.get(slot)),
                    (r["expected_no"] if r else (reg["asset_no"] if reg else "")) or "",
                    (r["seen_no"] if r else "") or "",
                    RESULT_KO[r["result"]] if r else "미점검",
                    time.strftime("%H:%M:%S", time.localtime(r["ts"])) if r else ""])
    for a in db.assets_with_status("check_needed"):
        if a["slot_id"] is None:
            out.append(["", "", f"마지막 자리 {a['last_slot'] or '-'}", a["asset_no"], "", "위치 모름", ""])
    return out


def main() -> int:
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--objects", required=True)
    p.add_argument("--ledger")
    p.add_argument("--db")
    p.add_argument("--round", type=int, help="default: the latest")
    p.add_argument("-o", "--out")
    a = p.parse_args()
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    db_path = Path(a.db or db_path_for(a.objects, a.ledger))
    if not db_path.exists():
        print(f"!! {db_path} 가 없어요: 서버를 같은 --objects/--ledger 로 돌린 적이 있어야 해요")
        return 1
    db = DB(db_path, a.objects)
    rid = a.round or db.round()
    rows = rows_for(db, rid)
    started = time.localtime(db.round_started(rid))
    db.conn.close()
    out = Path(a.out) if a.out else ROOT / "reports" / f"{db.room}_점검{rid}_{time.strftime('%Y%m%d-%H%M', started)}.csv"
    out.parent.mkdir(parents=True, exist_ok=True)
    with out.open("w", encoding="utf-8-sig", newline="") as f:
        w = csv.writer(f)
        w.writerow(HEAD)
        w.writerows(rows)
    seats = [r for r in rows if r[1]]
    counts: dict[str, int] = {}
    for r in seats:
        counts[r[5]] = counts.get(r[5], 0) + 1
    print(f"{out}: {db.room} 점검 {rid} ({time.strftime('%m-%d %H:%M', started)} 시작), 자리 {len(seats)}개 - "
          + ", ".join(f"{k} {v}" for k, v in counts.items()))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
