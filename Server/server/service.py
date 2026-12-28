"""Classroom domain logic: the reverse digital twin.

Touch  -> which slot did the user touch, and what does the registry say is there?
Photo  -> what is *actually* there (asset tag)? Compare with the registry.
Move   -> make the registry match reality.
Round  -> an inspection (점검): every seat's tag read once, with progress, the seats
          still to do, and a result per seat for the report (tools/report.py).
Way    -> 길 안내: a walking line from where you stand to a room, the corridor, a saved
          place or the nearest exit (server/nav.py), drawn as the arrow action.
Every method returns a list of protocol actions; nothing here knows about sockets.
"""
from __future__ import annotations

import logging
import time
import uuid
from dataclasses import dataclass, field
from typing import Optional

from .db import DB, RESULT_KO
from .vision import STATE_KO
from .nav import FloorNav
from .protocol import (Action, Arrow, Card, Confirm, Fit, Ghost, Highlight, Move, Say,
                       Status, Vec3)
from .tag import TagInfo, parse_tag_no
from .tools import find_path

LOOK_SURE = 0.5          # below this the camera's answer is asked, not taken


def seat_no(slot_id: str) -> str:
    """"301-PC-011" -> "11" (what is said: "11번 PC")."""
    return slot_id.rsplit("-", 1)[-1].lstrip("0") or "0"

log = logging.getLogger(__name__)

STATUS_KO = {"ok": "정상", "check_needed": "위치 확인 필요", "misplaced": "자리 다름"}


def known_pos(p: Optional[Vec3]) -> Optional[Vec3]:
    """The position, when there is one. Unity's JsonUtility cannot send null, so the glasses
    send exactly (0, 0, 0) when they do not know where you stand (glasses mode: no room model)."""
    return p if p is not None and (p.x, p.y, p.z) != (0.0, 0.0, 0.0) else None


@dataclass
class Session:
    """Per-connection conversational state."""
    room: str = "DEMO"
    sid: str = field(default_factory=lambda: uuid.uuid4().hex)     # agent memory key
    last_slot: Optional[str] = None
    user_pos: Optional[Vec3] = None
    verified: dict[str, str] = field(default_factory=dict)          # slot -> asset seen there
    pending: dict[str, tuple[str, str]] = field(default_factory=dict)  # confirmId -> (asset, slot)
    lang: str = "ko"                   # "en": heard and shown in English (server/english.py); records stay Korean
    last_text: str = ""                # the utterance being handled (fast-path rules read it)
    awake_until: float = 0.0           # hands-free: speech without the wake word counts until then
    checklist: Optional[int] = None    # the 점검표 run being answered (lg_agent), None = none open
    spot: Optional[str] = None         # the checklist spot the glasses are at ("교탁"), from `near`
    place: Optional[str] = None        # the room the glasses are in ("302호"), from `near`
    ck_path: Optional[str] = None      # that room's checklist file (None: the default one)
    touring: bool = False              # a 점검표 round is on: walking into a room opens its checklist ("그만" ends it)
    host: str = ""                    # the glasses' address: the same one again = the same glasses back
    memo: Optional[int] = None         # the voice memo being written down (server/memo.py), None = none open
    said: list[tuple[float, str]] = field(default_factory=list)    # (time, text) the glasses said lately
    evac: Optional[str] = None         # EvacuationGuide glasses: their context session id (server/context.py)


class Classroom:
    def __init__(self, db: DB):
        self.db = db
        self.nav: Optional[FloorNav] = None     # set by the app when the room is part of a floor
        # glasses mode: the way is found on the glasses (TwinNav: the evacuation guide's route search
        # on the digital twin's map); here the request is only understood and passed on as an
        # `arrow` that names the place and has no path
        self.glasses_nav = False
        # 품목 코드 (ledger/item_codes.json): a tag number printed on every item of a kind
        # ("24K-032" on every monitor), so it says what the thing is, not which one; which one
        # is the monitor being looked at (its code in the room model, sent by the glasses)
        self.item_codes: dict[str, dict] = {}

    def _info(self, asset_no: Optional[str]) -> list[str]:
        """Card lines for this number: what the ledger says (품명, 위치, 제원, 비고), what its tag
        printed (if read)."""
        if not asset_no:
            return []
        led = self.db.ledger_info.get(asset_no)
        out = [f"{label}: {v}" for label, v in (("품명", led.name), ("제원", led.spec),
                                                ("위치", led.place), ("비고", led.note)) if v] if led else []
        i = self.db.info(asset_no)
        if i:
            out += TagInfo(no=asset_no, name=None if led and led.name else i["name"],
                           place=i["place"], price=i["price"], date=i["date"]).card_lines()
        return out                      # the PC itself only: no check history on the card

    def _pos(self, slot_id: str) -> Vec3:
        s = self.db.slot(slot_id)
        return Vec3(x=s["x"], y=s["y"], z=s["z"])

    def _path(self, s: Session, to_slot: str, from_slot: Optional[str]) -> list[Vec3]:
        mode = self.db.layout.get("path", "aisle")
        origin = self._pos(from_slot) if from_slot and self.db.slot(from_slot) else None
        extra = {}
        if "aisles" in self.db.layout:                      # measured room (tools/build_room.py)
            extra["aisles"] = self.db.layout["aisles"]
        if "seatOffsetZ" in self.db.layout:
            extra["seat_offset_z"] = self.db.layout["seatOffsetZ"]
        return find_path(s.user_pos, self._pos(to_slot), mode=mode, origin=origin, **extra)

    def set_layout(self, poses) -> list[Action]:
        """Adopt slot positions aligned on site; unknown ids are ignored."""
        n = 0
        for p in poses:
            if p.rotY is not None and p.scale is not None:
                n += self.db.set_slot_fit(p.id, p.pos.x, p.pos.y, p.pos.z, p.rotY,
                                          p.scale.x, p.scale.y, p.scale.z)
            else:
                n += self.db.set_slot_pos(p.id, p.pos.x, p.pos.y, p.pos.z)
        log.info("layout: %d/%d slot positions updated", n, len(poses))
        return []

    def fits(self) -> list[Action]:
        """Every slot fitted on site so far, for a client that just (re)connected."""
        return [Fit(objectId=f["slot_id"], pos=Vec3(x=f["x"], y=f["y"], z=f["z"]), rotY=f["rot_y"],
                    scale=Vec3(x=f["sx"], y=f["sy"], z=f["sz"])) for f in self.db.slot_fits()]

    def _room(self) -> str:
        r = self.db.room
        return f"{r}호" if r.isdigit() else r

    def focus(self, s: Session, object_id: Optional[str]) -> None:
        if object_id and self.db.slot(object_id):
            s.last_slot = object_id

    # ------------------------------------------------------------ touch
    def touch(self, s: Session, slot_id: str, user_pos: Optional[Vec3]) -> list[Action]:
        if known_pos(user_pos):
            s.user_pos = user_pos
        if not self.db.slot(slot_id):
            o = self.db.objects.get(slot_id)
            if o is None:
                return [Say(text="모르는 물체예요")]
            return [Highlight(objectId=slot_id),
                    Card(objectId=slot_id, title=slot_id,
                         lines=[f"종류: {o['type']}", "위치 추적 대상이 아니에요"])]
        s.last_slot = slot_id
        a = self.db.asset_at(slot_id)
        verdict = self.db.round_results().get(slot_id)
        if verdict and verdict["result"] == "unread":
            verdict = None
        if a is None:
            return [Status(objectId=slot_id, state="check_needed"),
                    Highlight(objectId=slot_id, color="amber"),
                    Card(objectId=slot_id, title="등록된 PC 없음",
                         lines=["재산표를 비추면 어떤 PC인지 확인해요"])]
        return [Status(objectId=slot_id, state="ok"),
                Highlight(objectId=slot_id),
                Card(objectId=slot_id, title=a["asset_id"],
                     lines=[f"재산번호 {a['asset_no']}", *self._info(a['asset_no'])])]   # the PC itself only

    # ------------------------------------------------------------ look: position + vision + QR
    def look(self, s: Session, slot_id: str, seen) -> list[Action]:
        """"이거 확인해줘": the seat comes from the position (the twin: the monitor you look at),
        the state from the camera (server.vision.Look), whether it is really that PC from its tag.
        Each answers its own question; unsure vision is asked, not guessed."""
        if not self.db.slot(slot_id or ""):
            # the glasses do not know where they are: the PC whose tag was read last, else no PC at all
            if s.last_slot and self.db.slot(s.last_slot):
                slot_id = s.last_slot
            else:
                return self._look_any(seen)
        s.last_slot = slot_id
        n = seat_no(slot_id)
        lines = [f"위치: {slot_id} (디지털 트윈)"]
        t = seen.target
        if t is None:
            result, say = "unseen", f"{n}번 PC 모니터가 안 보여요. 조금 더 가까이에서 다시 말해 주세요"
            lines.append(f"비전: 모니터 못 찾음 ({seen.model})")
        elif t.conf < LOOK_SURE:
            result, say = "unsure", f"{n}번 PC 화면이 잘 안 보여요. 직접 확인해 주세요"
            lines.append(f"비전: {t.label} 확신 낮음 {t.conf * 100:.0f}% → 직접 확인 필요")
        else:
            result = t.state
            say = f"{n}번 PC 모니터가 {'켜져' if t.state == 'on' else '꺼져'} 있어요"
            lines.append(f"비전: {t.label} {STATE_KO[t.state]} ({t.conf * 100:.0f}%, 밝기 {t.light:.0f})")
        # which PC it really is: this round's tag verdict for the seat (what touch shows too)
        verdict = self.db.round_results().get(slot_id)
        tag_ok = verdict is not None and verdict["result"] == "ok"
        if tag_ok:
            lines.append(f"재산표: 확인됨 ({verdict['asset_id']})")
        elif verdict is not None:
            lines.append(f"재산표: {RESULT_KO.get(verdict['result'], verdict['result'])}")
        else:
            here = self.db.asset_at(slot_id)
            lines.append(f"재산표: 미확인 · 대장상 {here['asset_no'] if here else '없음'}")
        self.db.add_look(slot_id, t, seen.model, tag_ok, result)
        color = {"on": "amber", "off": "green"}.get(result, "red")
        return [Highlight(objectId=slot_id, color=color),
                Card(objectId=slot_id, title=f"{n}번 PC 확인", lines=lines),
                Say(text=say)]

    @staticmethod
    def _look_any(seen) -> list[Action]:
        """"이거 확인해줘" with no PC known: the monitor in view is judged all the same; which PC it is
        comes from its asset-tag QR."""
        t = seen.target
        if t is None:
            return [Say(text="모니터가 안 보여요. 조금 더 가까이에서 다시 말해 주세요")]
        if t.conf < LOOK_SURE:
            return [Say(text="화면이 잘 안 보여요. 직접 확인해 주세요")]
        state = "켜져" if t.state == "on" else "꺼져"
        return [Card(title="모니터 확인",
                     lines=[f"비전: {t.label} {STATE_KO[t.state]} ({t.conf * 100:.0f}%, 밝기 {t.light:.0f})",
                            "어느 PC인지: 재산표 QR을 바라보면 알 수 있어요"]),
                Say(text=f"모니터가 {state} 있어요")]

    # ------------------------------------------------------------ photo
    def photo(self, s: Session, slot_id: str, decoded: Optional[str],
              info: Optional[TagInfo] = None) -> list[Action]:
        if not self.db.slot(slot_id or ""):
            # the glasses read a tag but do not know the seat (a QR on a tablet, away from the PCs): the
            # tag itself names the PC, so it is shown as "이 PC 정보 알려줘" shows it
            no = parse_tag_no(decoded or "")
            a = self.db.asset_by_no(no) if no else None
            if a is not None and a["slot_id"]:
                return [*self.touch(s, a["slot_id"], None), Say(text=f"{a['asset_id']} 정보예요")]
            return [Say(text="몇 번 자리인지 먼저 말해 주세요")]
        asset_no = parse_tag_no(decoded or "")     # what the QR said (app.Dispatcher reads the photo)
        here = self.db.asset_at(slot_id)
        expected = here["asset_no"] if here else None
        if asset_no is None:
            self.db.add_check(slot_id, expected, None, None, "unread")
            return [Say(text="재산표를 못 읽었어요. 조금 더 가까이 비춰 주세요")]
        if info is not None and info.as_dict():
            self.db.set_info(asset_no, info.as_dict())
        if asset_no in self.item_codes:
            return self._by_item_code(s, slot_id, asset_no, here, expected)
        a = self.db.asset_by_no(asset_no)
        if a is None:                       # not this seat's PC: the tag may be on anything (not only PCs)
            return self._no_asset(s, slot_id, expected, asset_no)

        s.last_slot = slot_id
        s.verified[slot_id] = a["asset_id"]
        aid = a["asset_id"]

        if a["slot_id"] == slot_id:                                   # in place
            if a["status"] != "ok":
                self.db.set_status(aid, "ok")
            card = next(x for x in self.touch(s, slot_id, None) if isinstance(x, Card))   # the PC info card
            card.title = f"{aid} · 제자리"
            return self._checked(s, slot_id, expected, asset_no, aid, "ok", [
                Status(objectId=slot_id, state="ok"),
                Highlight(objectId=slot_id, color="green"),
                card,
                Say(text=f"{aid}, 제자리예요")])

        if a["slot_id"] is None and here is None:                     # found a lost one
            self.db.relocate(aid, slot_id, note="auto: tag seen at empty slot")
            return self._checked(s, slot_id, expected, asset_no, aid, "found", [
                Move(assetId=aid, toSlot=slot_id),
                Status(objectId=slot_id, state="ok"),
                Highlight(objectId=slot_id, color="green"),
                Say(text=f"{aid} 위치를 찾았어요. 여기로 등록했어요")])

        home = a["slot_id"]                 # a PC away from its seat: to this seat it is a PC it does not have
        cid = uuid.uuid4().hex[:8]
        s.pending = {cid: (aid, slot_id)}
        acts: list[Action] = [
            Status(objectId=slot_id, state="misplaced"),
            Highlight(objectId=slot_id, color="red"),
            Card(objectId=slot_id, title="없는 PC",
                 lines=[f"재산번호 {asset_no}", *self._info(asset_no),
                        f"이 자리 대장에 없는 PC (원래 자리: {home or '알 수 없음'})"]),
        ]
        if home:
            acts += [Ghost(assetId=aid, at=home),
                     Arrow(to=home, path=self._path(s, home, slot_id))]
        acts += [Confirm(confirmId=cid, question=f"{aid}를 이 자리로 바꿀까요?"),
                 Say(text="이 자리에 없는 PC예요")]
        return self._checked(s, slot_id, expected, asset_no, aid, "misplaced", acts)

    def _no_asset(self, s: Session, slot_id: str, expected: Optional[str], seen: str) -> list[Action]:
        """A tag that is not this seat's PC: the ledger has no such asset here."""
        s.last_slot = slot_id
        return self._checked(s, slot_id, expected, seen, None, "unknown", [
            Status(objectId=slot_id, state="misplaced"),
            Highlight(objectId=slot_id, color="red"),
            Card(objectId=slot_id, title="없는 재산",
                 lines=[f"읽은 재산번호 {seen}", *self._info(seen),
                        f"대장상 이 자리: {expected or '없음'}"]),
            Say(text="대장에 없는 재산이에요")])

    def _by_item_code(self, s: Session, slot_id: str, code: str, here: Optional[dict],
                      expected: Optional[str]) -> list[Action]:
        """The tag shows a 품목 코드: the kind is checked against the seat, the seat names the PC."""
        item = self.item_codes[code]
        name = item.get("name") or code
        seat = self.db.slot(slot_id)
        s.last_slot = slot_id
        if item.get("type") and seat and item["type"] != seat["type"]:          # a different kind of thing
            return self._no_asset(s, slot_id, expected, code)
        if here is None:
            return self._checked(s, slot_id, expected, code, None, "unknown", [
                Status(objectId=slot_id, state="check_needed"),
                Highlight(objectId=slot_id, color="amber"),
                Card(objectId=slot_id, title=f"{slot_id} · 대장에 없음",
                     lines=[f"품목 코드 {code} ({name}) 확인", "이 자리에 등록된 PC가 없어요"]),
                Say(text=f"{name}는 맞는데 이 자리는 대장에 없어요")])
        aid = here["asset_id"]
        s.verified[slot_id] = aid
        if here["status"] != "ok":
            self.db.set_status(aid, "ok")
        n = seat_no(slot_id)
        return self._checked(s, slot_id, expected, code, aid, "ok", [
            Status(objectId=slot_id, state="ok"),
            Highlight(objectId=slot_id, color="green"),
            Card(objectId=slot_id, title=f"{slot_id} · 확인",
                 lines=[f"품목 코드 {code} ({name}) 확인", f"보고 있는 모니터: {slot_id}",
                        f"재산번호 {here['asset_no']}", *self._info(code)]),
            Say(text=f"{n}번 PC 맞아요")])

    # ------------------------------------------------------------ registry changes
    def relocate(self, s: Session, asset_id: str, slot_id: str, note: str) -> list[Action]:
        before = self.db.asset_at(slot_id)
        _, displaced = self.db.relocate(asset_id, slot_id, note=note)
        s.pending.clear()
        s.verified[slot_id] = asset_id
        acts: list[Action] = [Move(assetId=asset_id, toSlot=slot_id),
                              Status(objectId=slot_id, state="ok"),
                              Highlight(objectId=slot_id, color="green")]
        msg = f"{asset_id}를 이 자리로 바꿨어요."
        if displaced:
            msg += f" 원래 있던 {', '.join(displaced)}는 위치 확인 필요로 표시했어요."
        return self._checked(s, slot_id, before["asset_no"] if before else None,
                             self.db.asset(asset_id)["asset_no"], asset_id, "moved", acts + [Say(text=msg)])

    # ------------------------------------------------------------ verdicts
    def _checked(self, s: Session, slot_id: str, expected: Optional[str], seen: Optional[str],
                 asset_id: Optional[str], result: str, acts: list[Action]) -> list[Action]:
        """Record what the tag said at this seat (the dashboard and tools.report read it)."""
        self.db.add_check(slot_id, expected, seen, asset_id, result)
        return acts

    def relocate_here(self, s: Session) -> list[Action]:
        slot = s.last_slot
        asset_id = s.verified.get(slot) if slot else None
        if not slot or not asset_id:
            return [Say(text="먼저 그 자리 재산표를 읽어 주세요")]
        return self.relocate(s, asset_id, slot, note="voice")

    def accept(self, s: Session, confirm_id: Optional[str] = None) -> list[Action]:
        if confirm_id is None and len(s.pending) == 1:
            confirm_id = next(iter(s.pending))
        req = s.pending.get(confirm_id) if confirm_id else None
        if req is None:
            return [Say(text="확인할 요청이 없어요")]
        return self.relocate(s, req[0], req[1], note="confirm")

    def cancel(self, s: Session) -> list[Action]:
        s.pending.clear()
        return [Say(text="취소했어요")]

    def show_home(self, s: Session) -> list[Action]:
        slot = s.last_slot
        aid = s.verified.get(slot) if slot else None
        a = self.db.asset(aid) if aid else (self.db.asset_at(slot) if slot else None)
        if a is None:
            return [Say(text="어떤 PC인지 먼저 알려 주세요")]
        if a["slot_id"] is None:
            return [Say(text=f"{a['asset_id']}는 위치 확인 필요 상태예요")]
        return [Ghost(assetId=a["asset_id"], at=a["slot_id"]),
                Arrow(to=a["slot_id"], path=self._path(s, a["slot_id"], slot)),
                Say(text=f"{a['asset_id']}의 원래 자리를 표시했어요")]

    def info(self, s: Session) -> list[Action]:
        if not s.last_slot:
            return [Say(text="어느 PC를 보는지 아직 몰라요. 모니터를 바라보고 다시 말해 주세요")]   # not lined up yet, or not looking at a monitor
        return self.touch(s, s.last_slot, None)

    # ------------------------------------------------------------ 길 안내 (wayfinding)
    # One call each, the same for a voice rule, a button or an agent tool: where you stand
    # comes with the utterance (userPos, room coordinates).
    def _here(self, s: Session):
        return (s.user_pos.x, s.user_pos.z) if s.user_pos else None

    def _show(self, r) -> list[Action]:
        path = [Vec3(x=x, y=0, z=z) for x, z in r.path]
        log.info("route -> %s %.1fm: %s", r.to.name, r.meters, " ".join(f"({x:.1f},{z:.1f})" for x, z in r.path))
        return [Arrow(to=r.to.id, path=path), Say(text=r.say())]

    def navigate(self, s: Session, destination: str) -> list[Action]:
        """Walking line to a named place ("301호", "복도", "계단실 1"...)."""
        log.info("navigate %r from %s", destination, s.user_pos)
        if self.glasses_nav:
            dest = destination.strip()
            if not dest:
                return [Say(text="어디로 갈까요? 방 번호나 비상구를 말해 주세요")]
            return [Arrow(to=dest, path=[])]
        if self.nav is None:
            return [Say(text="이 방은 층 도면이 없어서 길 안내를 못 해요")]
        here = self._here(s)
        if here is None:
            return [Say(text="지금 위치를 몰라서 길을 못 찾아요")]
        dest = self.nav.find(destination)
        if dest is None:
            return [Say(text=f"'{destination.strip()}'은(는) 도면에 없어요. 갈 수 있는 곳: "
                            + ", ".join(self.nav.names()))]
        r = self.nav.route(here, dest)
        if r is None:
            return [Say(text=f"{dest.name}까지 길을 못 찾았어요")]
        return self._show(r)

    def navigate_exit(self, s: Session) -> list[Action]:
        """Walking line to the nearest saved exit (stairs, 비상구)."""
        if self.glasses_nav:
            return [Arrow(to="비상구", path=[])]
        if self.nav is None:
            return [Say(text="이 방은 층 도면이 없어서 길 안내를 못 해요")]
        here = self._here(s)
        if here is None:
            return [Say(text="지금 위치를 몰라서 길을 못 찾아요")]
        r = self.nav.nearest_exit(here)
        if r is None:
            return [Say(text="저장된 비상구가 없어요. 계단 앞에서 \"여기를 계단실 1로 저장\"이라고 말해 주세요")]
        return self._show(r)

    def save_place(self, s: Session, name: str) -> list[Action]:
        """Where you stand becomes a destination (and an exit if its name says 계단/비상구)."""
        if self.nav is None:
            return [Say(text="이 방은 층 도면이 없어서 장소를 저장 못 해요")]
        here = self._here(s)
        name = name.strip()
        if here is None or not name:
            return [Say(text="지금 위치나 이름을 몰라요")]
        p = self.nav.add_place(name, here)
        return [Say(text=f"여기를 '{p.name}'(으)로 저장했어요" + (" (비상구)" if p.is_exit else ""))]

    def stop_navigation(self, s: Session) -> list[Action]:
        return [Arrow(to="", path=[]), Say(text="길 안내를 껐어요")]

    def places(self, s: Session) -> list[Action]:
        if self.nav is None:
            return [Say(text="이 방은 층 도면이 없어요")]
        return [Card(title="갈 수 있는 곳", lines=self.nav.names())]
