"""SQLite registry: twin slots, the assets registered to them, and a change log.

slot  = a place in the digital twin (id = the Unity twin object id, e.g. DEMO-PC-006)
asset = a physical PC, identified by its 재산번호 (asset tag number)
An asset with slot_id NULL is "위치 확인 필요": the registry no longer knows where it is.
check = one asset-tag reading at a slot during an inspection round (점검): what the
        registry expected there, what the tag said, and the verdict.
"""
from __future__ import annotations

import json
import sqlite3
import time
from pathlib import Path
from typing import Optional

from .ledger import LedgerRow, check_slots

SCHEMA = """
CREATE TABLE IF NOT EXISTS slots(
    slot_id TEXT PRIMARY KEY, type TEXT NOT NULL, x REAL, y REAL, z REAL);
CREATE TABLE IF NOT EXISTS assets(
    asset_id  TEXT PRIMARY KEY,
    type      TEXT NOT NULL,
    asset_no  TEXT UNIQUE NOT NULL,
    slot_id   TEXT REFERENCES slots(slot_id),
    last_slot TEXT,
    status    TEXT NOT NULL DEFAULT 'ok');
CREATE TABLE IF NOT EXISTS slot_fit(
    slot_id TEXT PRIMARY KEY REFERENCES slots(slot_id),
    x REAL, y REAL, z REAL, rot_y REAL, sx REAL, sy REAL, sz REAL, ts REAL NOT NULL);
CREATE TABLE IF NOT EXISTS asset_info(
    asset_no TEXT PRIMARY KEY,        -- what the tag itself says (server/tag.py), by 관리번호
    name TEXT, place TEXT, price INTEGER, date TEXT, ts REAL NOT NULL);
CREATE TABLE IF NOT EXISTS changes(
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    ts REAL NOT NULL, asset_id TEXT NOT NULL,
    from_slot TEXT, to_slot TEXT, note TEXT);
CREATE TABLE IF NOT EXISTS rounds(
    id INTEGER PRIMARY KEY AUTOINCREMENT, ts REAL NOT NULL);
CREATE TABLE IF NOT EXISTS checks(
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    ts REAL NOT NULL, round INTEGER NOT NULL REFERENCES rounds(id),
    slot_id TEXT NOT NULL, expected_no TEXT, seen_no TEXT, asset_id TEXT,
    result TEXT NOT NULL);
CREATE INDEX IF NOT EXISTS checks_seen ON checks(seen_no, ts);   -- the card's 최근 점검
CREATE TABLE IF NOT EXISTS looks(          -- "이거 확인해줘": seat by position, state by camera, id by QR
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    ts REAL NOT NULL, slot_id TEXT NOT NULL,
    label TEXT, state TEXT, conf REAL, model TEXT,
    tag_ok INTEGER NOT NULL DEFAULT 0,      -- its asset tag was read and matched this session
    result TEXT NOT NULL);                  -- on / off / unsure / unseen
"""

# check results, in the order the report lists them
RESULT_KO = {"ok": "제자리", "misplaced": "자리 다름", "moved": "등록 수정", "found": "새로 찾음",
             "unknown": "대장에 없음", "unread": "판독 실패"}

TRACKED_TYPES = {"PC"}


def asset_no_for(n: int) -> str:
    """Demo 재산번호 scheme until the real list arrives: 2023-0006 for PC #6."""
    return f"2023-{n:04d}"


class DB:
    def __init__(self, path: str | Path, objects_json: str | Path, reset: bool = False,
                 ledger: Optional[list[LedgerRow]] = None):
        path = str(path)
        if path != ":memory:":
            p = Path(path)
            p.parent.mkdir(parents=True, exist_ok=True)
            if reset and p.exists():
                p.unlink()
        self.conn = sqlite3.connect(path, check_same_thread=False)
        self.conn.row_factory = sqlite3.Row
        self.conn.executescript(SCHEMA)
        data = json.loads(Path(objects_json).read_text(encoding="utf-8"))
        self.room: str = data.get("room", "DEMO")
        self.layout: dict = data.get("layout", {})          # e.g. {"path": "straight"} for the desk test
        self.objects: dict[str, dict] = {o["id"]: o for o in data["objects"]}
        self.seeded = False
        # what the ledger says about each number (품명, 위치, 제원, 비고), for the card: kept from the
        # file every start, so editing the CSV shows at once (the registry itself is the DB)
        self.ledger_info: dict[str, LedgerRow] = {r.asset_no: r for r in ledger or []}
        if self.conn.execute("SELECT 1 FROM slots LIMIT 1").fetchone() is None:
            self._seed(ledger)
        else:
            # the room file is the truth for where seats are (it gets re-measured and
            # rebuilt), except seats re-taken on site (slot_fit): those were seen for real
            with self.conn:
                for oid, o in self.objects.items():
                    p = o["position"]
                    self.conn.execute("UPDATE slots SET x=?, y=?, z=? WHERE slot_id=? "
                                      "AND slot_id NOT IN (SELECT slot_id FROM slot_fit)",
                                      (p["x"], p["y"], p["z"], oid))

    def _seed(self, ledger: Optional[list[LedgerRow]]) -> None:
        tracked = {oid: o for oid, o in self.objects.items() if o["type"] in TRACKED_TYPES}
        if ledger is not None:
            check_slots(ledger, set(tracked))
        by_slot = {r.slot: r.asset_no for r in ledger or [] if r.slot}
        with self.conn:
            for oid, o in sorted(tracked.items()):
                n = int(oid.rsplit("-", 1)[-1])
                p = o["position"]
                self.conn.execute("INSERT INTO slots VALUES(?,?,?,?,?)",
                                  (oid, o["type"], p["x"], p["y"], p["z"]))
                # the real ledger when there is one, demo numbers otherwise
                no = by_slot.get(oid) if ledger is not None else asset_no_for(n)
                if no:
                    self.conn.execute(
                        "INSERT INTO assets(asset_id,type,asset_no,slot_id,last_slot) VALUES(?,?,?,?,?)",
                        (f'{o["type"]}-{n:03d}', o["type"], no, oid, oid))
            for r in ledger or []:
                if not r.slot:                       # spare / unknown seat: 위치 확인 필요
                    self.conn.execute(
                        "INSERT INTO assets(asset_id,type,asset_no,slot_id,last_slot,status) "
                        "VALUES(?,?,?,NULL,NULL,'check_needed')", (f"PC-{r.asset_no}", "PC", r.asset_no))
        self.seeded = True

    def ledger_differences(self, ledger: list[LedgerRow]) -> list[str]:
        """Seats where the stored registry no longer matches the ledger file (it changed, or
        assets were moved on site since the DB was made from it)."""
        want = {r.slot: r.asset_no for r in ledger if r.slot}
        have = {r["slot_id"]: r["asset_no"] for r in self.conn.execute(
            "SELECT slot_id, asset_no FROM assets WHERE slot_id IS NOT NULL")}
        return [f"{s}: 대장 {want.get(s) or '-'} / DB {have.get(s) or '-'}"
                for s in sorted(set(want) | set(have)) if want.get(s) != have.get(s)]

    def renumber(self, by_slot: dict[str, str], note: str) -> int:
        """Make the registry say what the ledger now says (가상 재산표: each seat's own PC, numbered by
        the seat id): that seat's PC (PC-011 for 301-PC-011) is put back at it under that number,
        whatever sat there is moved off; every change is logged. -> seats changed."""
        changed = 0
        with self.conn:
            for slot_id, no in sorted(by_slot.items()):
                t = self.slot(slot_id)["type"]
                aid = f"{t}-{int(slot_id.rsplit('-', 1)[-1]):03d}"
                now = self.asset(aid)
                if now is not None and (now["slot_id"], now["asset_no"], now["status"]) == (slot_id, no, "ok"):
                    continue
                self.conn.execute("UPDATE assets SET slot_id=NULL, status='check_needed' "
                                  "WHERE slot_id=? AND asset_id<>?", (slot_id, aid))
                self.conn.execute("UPDATE assets SET asset_no=asset_no||' (전)' WHERE asset_no=? AND asset_id<>?",
                                  (no, aid))
                if now is None:
                    self.conn.execute("INSERT INTO assets(asset_id,type,asset_no,slot_id,last_slot) VALUES(?,?,?,?,?)",
                                      (aid, t, no, slot_id, slot_id))
                else:
                    self.conn.execute("UPDATE assets SET asset_no=?, slot_id=?, last_slot=?, status='ok' WHERE asset_id=?",
                                      (no, slot_id, slot_id, aid))
                self.conn.execute("INSERT INTO changes(ts,asset_id,from_slot,to_slot,note) VALUES(?,?,?,?,?)",
                                  (time.time(), aid, now["slot_id"] if now else None, slot_id,
                                   f"{note} {now['asset_no'] if now else '-'} -> {no}"))
                changed += 1
        return changed

    def tracked_slots(self) -> list[str]:
        return [r["slot_id"] for r in self.conn.execute("SELECT slot_id FROM slots ORDER BY slot_id")]

    # ------------------------------------------------------------ queries
    def _one(self, sql: str, *args) -> Optional[dict]:
        row = self.conn.execute(sql, args).fetchone()
        return dict(row) if row else None

    def slot(self, slot_id: str) -> Optional[dict]:
        return self._one("SELECT * FROM slots WHERE slot_id=?", slot_id)

    def set_slot_pos(self, slot_id: str, x: float, y: float, z: float) -> bool:
        with self.conn:
            cur = self.conn.execute("UPDATE slots SET x=?, y=?, z=? WHERE slot_id=?", (x, y, z, slot_id))
        return cur.rowcount == 1

    def set_slot_fit(self, slot_id: str, x: float, y: float, z: float, rot_y: float,
                     sx: float, sy: float, sz: float) -> bool:
        """The full pose a slot box was fitted to on site; survives Unity restarts."""
        if not self.set_slot_pos(slot_id, x, y, z):
            return False
        with self.conn:
            self.conn.execute("INSERT OR REPLACE INTO slot_fit VALUES(?,?,?,?,?,?,?,?,?)",
                              (slot_id, x, y, z, rot_y, sx, sy, sz, time.time()))
        return True

    def slot_fits(self) -> list[dict]:
        return [dict(r) for r in self.conn.execute("SELECT * FROM slot_fit ORDER BY slot_id")]

    def asset(self, asset_id: str) -> Optional[dict]:
        return self._one("SELECT * FROM assets WHERE asset_id=?", asset_id)

    def asset_by_no(self, asset_no: str) -> Optional[dict]:
        return self._one("SELECT * FROM assets WHERE asset_no=?", asset_no)

    def set_info(self, asset_no: str, info: dict) -> None:
        """Keep what the tag printed (품명, 장비위치, 금액, 입고일); a blank re-read keeps the old."""
        old = self.info(asset_no) or {}
        row = {k: info.get(k) if info.get(k) is not None else old.get(k)
               for k in ("name", "place", "price", "date")}
        with self.conn:
            self.conn.execute("INSERT OR REPLACE INTO asset_info VALUES(?,?,?,?,?,?)",
                              (asset_no, row["name"], row["place"], row["price"], row["date"], time.time()))

    def history(self, asset_no: str, n: int = 3) -> list[dict]:
        """The last n times this number's tag was read (newest first)."""
        rows = self.conn.execute(
            "SELECT ts, slot_id, result FROM checks WHERE seen_no=? ORDER BY ts DESC, id DESC LIMIT ?", (asset_no, n))
        return [dict(r) for r in rows]

    def info(self, asset_no: Optional[str]) -> Optional[dict]:
        return self._one("SELECT * FROM asset_info WHERE asset_no=?", asset_no) if asset_no else None

    def asset_at(self, slot_id: str) -> Optional[dict]:
        return self._one("SELECT * FROM assets WHERE slot_id=?", slot_id)

    def assets_with_status(self, status: str) -> list[dict]:
        rows = self.conn.execute(
            "SELECT * FROM assets WHERE status=? ORDER BY asset_id", (status,))
        return [dict(r) for r in rows]

    def changes_since(self, ts: float) -> list[dict]:
        rows = self.conn.execute("SELECT * FROM changes WHERE ts>=? ORDER BY id", (ts,))
        return [dict(r) for r in rows]

    def add_look(self, slot_id: str, seen, model: str, tag_ok: bool, result: str) -> None:
        """seen: what the camera took for the screen there (server.vision.Seen), or None."""
        with self.conn:
            self.conn.execute(
                "INSERT INTO looks(ts,slot_id,label,state,conf,model,tag_ok,result) VALUES(?,?,?,?,?,?,?,?)",
                (time.time(), slot_id, seen and seen.label, seen and seen.state,
                 seen and round(seen.conf, 3), model, int(tag_ok), result))

    def looks(self, slot_id: str, n: int = 3) -> list[dict]:
        rows = self.conn.execute("SELECT * FROM looks WHERE slot_id=? ORDER BY id DESC LIMIT ?", (slot_id, n))
        return [dict(r) for r in rows]

    # ------------------------------------------------------------ inspection rounds (점검)
    def round(self) -> int:
        """The current round (the latest one; the first check starts one if none exists)."""
        row = self.conn.execute("SELECT id FROM rounds ORDER BY id DESC LIMIT 1").fetchone()
        return row["id"] if row else self.new_round()

    def new_round(self) -> int:
        with self.conn:
            return self.conn.execute("INSERT INTO rounds(ts) VALUES(?)", (time.time(),)).lastrowid

    def round_started(self, round_id: int) -> float:
        return self.conn.execute("SELECT ts FROM rounds WHERE id=?", (round_id,)).fetchone()["ts"]

    def add_check(self, slot_id: str, expected_no: Optional[str], seen_no: Optional[str],
                  asset_id: Optional[str], result: str) -> None:
        with self.conn:
            self.conn.execute(
                "INSERT INTO checks(ts,round,slot_id,expected_no,seen_no,asset_id,result) VALUES(?,?,?,?,?,?,?)",
                (time.time(), self.round(), slot_id, expected_no, seen_no, asset_id, result))

    def round_results(self, round_id: Optional[int] = None) -> dict[str, dict]:
        """slot -> its latest verdict in the round. A failed reading only counts while the
        slot has no real verdict: it is still to be checked."""
        rid = self.round() if round_id is None else round_id
        out: dict[str, dict] = {}
        for r in self.conn.execute("SELECT * FROM checks WHERE round=? ORDER BY id", (rid,)):
            r = dict(r)
            prev = out.get(r["slot_id"])
            if r["result"] != "unread" or prev is None or prev["result"] == "unread":
                out[r["slot_id"]] = r
        return out

    # ------------------------------------------------------------ writes
    def set_status(self, asset_id: str, status: str) -> None:
        with self.conn:
            self.conn.execute("UPDATE assets SET status=? WHERE asset_id=?", (status, asset_id))

    def relocate(self, asset_id: str, to_slot: str, note: str) -> tuple[Optional[str], list[str]]:
        """Register asset_id at to_slot. Whoever was registered there becomes
        '위치 확인 필요' (slot unknown) instead of being guessed somewhere.
        Returns (previous slot of asset_id, displaced asset ids)."""
        a = self.asset(asset_id)
        if a is None:
            raise KeyError(asset_id)
        with self.conn:
            displaced = [r["asset_id"] for r in self.conn.execute(
                "SELECT asset_id FROM assets WHERE slot_id=? AND asset_id<>?", (to_slot, asset_id))]
            self.conn.execute(
                "UPDATE assets SET last_slot=slot_id, slot_id=NULL, status='check_needed' "
                "WHERE slot_id=? AND asset_id<>?", (to_slot, asset_id))
            self.conn.execute(
                "UPDATE assets SET last_slot=slot_id, slot_id=?, status='ok' WHERE asset_id=?",
                (to_slot, asset_id))
            self.conn.execute(
                "INSERT INTO changes(ts,asset_id,from_slot,to_slot,note) VALUES(?,?,?,?,?)",
                (time.time(), asset_id, a["slot_id"], to_slot, note))
        return a["slot_id"], displaced
