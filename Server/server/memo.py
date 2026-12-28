"""음성 메모: "홀로야, 기록해줘" ... "기록 종료".

While a memo is open every sentence heard is written down as it is, without "홀로야" and without the
LLM; pauses do not end it, only the closing words do (or MEMO_IDLE_S without a sentence). Each sentence is
stored the moment it is recognised, in the room's SQLite next to the checklist runs, so nothing is lost when
the link drops. The words that open and close it are the commands memo_start / memo_end of
rules/commands.json. Shown on the dashboard (/inspect) and in the day's report (/report).
"""
from __future__ import annotations

import sqlite3
import time
from typing import Optional

from . import fastpath
from .protocol import Action, Card, Say
from .service import Session

MEMO_IDLE_S = 120.0            # nobody closes a forgotten memo: it must not go on writing the room's talk down
SHOWN = 4                      # last sentences on the card
HOW_TO_END = "끝낼 때는 “기록 종료”"


class Memos:
    SCHEMA = """
    CREATE TABLE IF NOT EXISTS memos(
        id INTEGER PRIMARY KEY AUTOINCREMENT, ts REAL NOT NULL, finished REAL,
        room TEXT NOT NULL DEFAULT '', spot TEXT NOT NULL DEFAULT '');
    CREATE TABLE IF NOT EXISTS memo_lines(
        id INTEGER PRIMARY KEY AUTOINCREMENT, memo INTEGER NOT NULL REFERENCES memos(id),
        ts REAL NOT NULL, text TEXT NOT NULL);
    """

    def __init__(self, conn: sqlite3.Connection):
        self.conn = conn
        conn.executescript(self.SCHEMA)

    # ------------------------------------------------------------ stored
    def lines(self, memo: int) -> list[str]:
        return [r[0] for r in self.conn.execute("SELECT text FROM memo_lines WHERE memo=? ORDER BY id", (memo,))]

    def _open(self, room: str, spot: str) -> int:
        with self.conn:
            return self.conn.execute("INSERT INTO memos(ts, room, spot) VALUES(?,?,?)",
                                     (time.time(), room, spot)).lastrowid

    def _add(self, memo: int, text: str) -> None:
        with self.conn:
            self.conn.execute("INSERT INTO memo_lines(memo, ts, text) VALUES(?,?,?)", (memo, time.time(), text))

    # ------------------------------------------------------------ said
    def start(self, s: Session, first: str = "") -> list[Action]:
        if s.memo is None:
            s.memo = self._open(s.place or "", s.spot or "")
        if first:
            self._add(s.memo, first)
        # not the closing words themselves: the glasses' own mic may hear this line
        return [Say(text="지금부터 하시는 말씀을 기록할게요"), self.card(s)]

    def close(self, s: Session, last: str = "") -> list[Action]:
        """Finish the open memo; one with nothing in it is not kept."""
        memo, s.memo = s.memo, None
        if memo is None:
            return [Say(text="진행 중인 기록이 없어요")]
        if last:
            self._add(memo, last)
        lines = self.lines(memo)
        with self.conn:
            if lines:
                self.conn.execute("UPDATE memos SET finished=? WHERE id=?", (time.time(), memo))
            else:
                self.conn.execute("DELETE FROM memos WHERE id=?", (memo,))
        if not lines:
            return [Say(text="말씀하신 내용이 없어서 저장하지 않았어요"), Card(title="음성 메모", lines=["저장된 내용 없음"])]
        return [Say(text=f"메모를 저장했어요. 모두 {len(lines)}문장이에요"),
                Card(title="음성 메모 저장됨", lines=lines[-SHOWN:])]

    def command(self, text: str, s: Session) -> Optional[list[Action]]:
        """The opening or closing words, with what was said in the same breath; None = neither."""
        end = fastpath.find("memo_end", text)
        if end and (s.memo is not None or not text[:end.start()].strip(" ,.!?~")):
            return self.close(s, text[:end.start()].strip(" ,"))
        begin = fastpath.find("memo_start", text)
        return self.start(s, text[begin.end():].strip(" ,.")) if begin else None

    def hear(self, text: str, s: Session) -> list[Action]:
        """A sentence while the memo is open."""
        acts = self.command(text, s)
        if acts is not None:
            return acts
        self._add(s.memo, text.strip())
        return [self.card(s)]                      # shown, not said: a voice would end up in the memo

    def card(self, s: Session, missed: bool = False) -> Card:
        """`missed`: somebody spoke but it could not be made out, so nothing was written down."""
        lines = self.lines(s.memo)
        return Card(title=f"● 기록 중 · {len(lines)}문장",
                    lines=[*lines[-SHOWN:], *(["⚠ 방금 말은 못 알아들었어요. 다시 말해 주세요"] if missed else []), HOW_TO_END])

    def resume(self, s: Session, taken: set[int]) -> list[Action]:
        """The link dropped in the middle of a memo and the glasses are back: go on with it."""
        row = self.conn.execute(
            "SELECT m.id, m.room, m.spot FROM memos m WHERE m.finished IS NULL AND "
            "MAX(m.ts, COALESCE((SELECT MAX(ts) FROM memo_lines WHERE memo=m.id), 0)) > ? ORDER BY m.id DESC LIMIT 1",
            (time.time() - MEMO_IDLE_S,)).fetchone()
        if row is None or row[0] in taken:
            return []
        s.memo = row[0]
        return [self.card(s)]


def recent(conn: sqlite3.Connection, since: float = 0.0, until: float = float("inf"), limit: int = 50) -> list[dict]:
    """Memos with something in them, newest first, for the dashboard and the report (a read-only connection)."""
    if conn.execute("SELECT 1 FROM sqlite_master WHERE type='table' AND name='memos'").fetchone() is None:
        return []
    out = []
    for i, ts, fin, room, spot in conn.execute(
            "SELECT id, ts, finished, room, spot FROM memos m WHERE ts>=? AND ts<? "
            "AND EXISTS (SELECT 1 FROM memo_lines WHERE memo=m.id) ORDER BY id DESC LIMIT ?",
            (since, min(until, 1e12), limit)).fetchall():
        lines = [r[0] for r in conn.execute("SELECT text FROM memo_lines WHERE memo=? ORDER BY id", (i,))]
        out.append({"id": i, "ts": ts, "finished": fin, "room": room, "spot": spot, "lines": lines})
    return out
