"""Wire protocol between the HoloLens client and the server.

Every message is one JSON object with a "type" field.
Client -> server requests carry a reqId; the server answers each with exactly
one "actions" or "error" message carrying the same reqId.
Server actions are a fixed, validated vocabulary: nothing else ever reaches the
headset, including whatever an LLM produces.
"""
from __future__ import annotations

from typing import Annotated, Literal, Optional, Union

from pydantic import BaseModel, Field, TypeAdapter


class Vec3(BaseModel):
    x: float
    y: float
    z: float


# ---------------------------------------------------------------- client -> server
class Hello(BaseModel):
    type: Literal["hello"]
    reqId: str
    device: str = "hololens2"
    room: str = "DEMO"
    lang: Optional[Literal["ko", "en"]] = None      # what the glasses are set to; None = an older app


class Ping(BaseModel):
    """App-level ping for RTT measurement (transport heartbeat is separate)."""
    type: Literal["ping"]
    t: float


class Touch(BaseModel):
    """User touched / air-tapped an invisible twin collider."""
    type: Literal["touch"]
    reqId: str
    objectId: str                      # twin object (slot) id, e.g. DEMO-PC-006
    userPos: Optional[Vec3] = None     # head position in room coordinates


class Photo(BaseModel):
    """Camera crop of the asset tag (재산표) at the touched slot."""
    type: Literal["photo"]
    reqId: str
    objectId: str
    image: Optional[str] = None        # base64 JPEG/PNG
    decoded: Optional[str] = None      # text already read (the glasses read the QR themselves)
    mode: Optional[str] = None         # None/"tag": the asset tag · "look": what the screen at the seat shows


class Utterance(BaseModel):
    """Recognised speech. Until STT is wired in, the client may send text directly."""
    type: Literal["utterance"]
    reqId: str
    text: str
    gazeId: Optional[str] = None       # object under gaze when speech started
    userPos: Optional[Vec3] = None


class AudioStart(BaseModel):
    """Begin one spoken utterance. Binary WebSocket frames that follow are raw
    PCM16 little-endian mono at sampleRate, until audio_end with the same reqId, or
    until the server's audio_stop when serverEnd is on."""
    type: Literal["audio_start"]
    reqId: str
    sampleRate: int = 16000
    serverEnd: bool = False            # the client understands audio_stop: the server finds where the sentence ends
    gazeId: Optional[str] = None
    userPos: Optional[Vec3] = None


class AudioEnd(BaseModel):
    type: Literal["audio_end"]
    reqId: str
    cancel: bool = False


class ConfirmReply(BaseModel):
    type: Literal["confirm_reply"]
    reqId: str
    confirmId: str
    accept: bool


class SlotPose(BaseModel):
    id: str
    pos: Vec3                          # box centre, room-local
    rotY: Optional[float] = None       # yaw relative to the room
    scale: Optional[Vec3] = None       # the slot box's local scale (real screen size + depth)


class Layout(BaseModel):
    """Slot positions as actually aligned on site (room-local). The desk test sends it
    when the user locks hand-placed boxes; the classroom will send measured ones."""
    type: Literal["layout"]
    reqId: str
    slots: list[SlotPose]


class Near(BaseModel):
    """The glasses walked into a checklist spot ("교탁"); "" = left every spot."""
    type: Literal["near"]
    reqId: str
    spot: str = ""
    room: str = ""                      # the room on the plan ("302호"); "" = not known / unchanged


class Pose(BaseModel):
    """Where the glasses are on the floor plan, a few times a second (no reply): drawn live on
    the dashboard's floor view and in Unity's 층 도면 window."""
    type: Literal["pose"]
    floor: str                          # plan name ("3F")
    x: float                            # map px on that plan
    y: float
    heading: float = 0.0                # degrees, 0 = map up, clockwise
    room: str = ""


class OfflineReading(BaseModel):
    item: str                          # checklist item id
    grade: Literal["정상", "확인 필요", "주의", "위험", "건너뜀"]
    ts: float                          # unix seconds, when it was answered on the glasses
    said: str = ""


class OfflineLog(BaseModel):
    """A checklist run done on the glasses while the server was out of reach (buttons, no
    speech), sent when the link is back. The same run sent twice is stored once."""
    type: Literal["offline_log"]
    reqId: str
    runId: str                         # made on the glasses
    checklist: str
    started: float                     # unix seconds
    finished: Optional[float] = None
    readings: list[OfflineReading]


class Context(BaseModel):
    """The evacuation/door-check app (EvacuationGuide, ContextRecorder.cs): what the wearer did and saw since
    the last batch, plus where they are and how the door checklist stands. Kept in server/context.py; the
    agent reads it as "안경 상황" when that app asks something."""
    type: Literal["context"]
    reqId: str
    session: Optional[str] = None
    snapshot: Optional[dict] = None
    events: list[dict] = []


ClientMsg = Annotated[
    Union[Hello, Ping, Touch, Photo, Utterance, AudioStart, AudioEnd, ConfirmReply, Layout, OfflineLog, Near, Pose,
          Context],
    Field(discriminator="type"),
]
client_adapter: TypeAdapter[ClientMsg] = TypeAdapter(ClientMsg)


# ---------------------------------------------------------------- server actions
SlotState = Literal["ok", "check_needed", "misplaced"]
Color = Literal["teal", "amber", "red", "green"]


class Status(BaseModel):
    kind: Literal["status"] = "status"
    objectId: str
    state: SlotState


class Highlight(BaseModel):
    kind: Literal["highlight"] = "highlight"
    objectId: str
    color: Color = "teal"


class Card(BaseModel):
    kind: Literal["card"] = "card"
    title: str
    lines: list[str] = []
    objectId: Optional[str] = None     # None = floating HUD panel


class Ghost(BaseModel):
    """Translucent copy of an asset drawn at its registered slot."""
    kind: Literal["ghost"] = "ghost"
    assetId: str
    at: str


class Arrow(BaseModel):
    kind: Literal["arrow"] = "arrow"
    to: str
    path: list[Vec3]


class Confirm(BaseModel):
    kind: Literal["confirm"] = "confirm"
    confirmId: str
    question: str


class Move(BaseModel):
    """Registry changed: assetId now belongs to slot toSlot."""
    kind: Literal["move"] = "move"
    assetId: str
    toSlot: str


class Say(BaseModel):
    kind: Literal["say"] = "say"
    text: str


class Fit(BaseModel):
    """A slot as last fitted on site (sent on hello): put the twin box back there."""
    kind: Literal["fit"] = "fit"
    objectId: str
    pos: Vec3
    rotY: float
    scale: Vec3


# Things only the headset can do (its camera, its panels): what you say runs them hands-free.
CommandName = Literal[
    "read_tag",        # frame the asset tag of slot `arg` and wait for "찍어"
    "capture",         # take the framed photo
    "cancel",          # close whatever is waiting on the headset (tag frame, room alignment)
    "panel_show", "panel_hide", "bigger", "smaller",
    "boxes_on", "boxes_off",
    "room_scan",       # align the room by scanning
    "checklist",       # bring the check list in front
    "tab",             # open console page `arg` (방 / 자리 / 점검 / 길 / 말 / 위치)
    "listen_off",      # stop hands-free listening (buttons again)
    "lang",            # show and hear `arg` ("ko" / "en") from now on
    "look",            # photo of the PC you look at (seat from the twin) for the camera to judge
    "qr_align",        # "위치 맞춰줘": line up to the position QR in view, now
    "here_is",         # "여기 복도야": you say where you are (arg: 301호 / 3층 복도 / 307호); the glasses line up to it
    "card_off",        # close the HUD cards (the pinned 점검표 too): "점검표 꺼"
    "where",           # show where the glasses put you now: "내 위치 어디야"
    "door_round",      # EvacuationGuide: the door-lock round, arg "start" / "stop" ("점검 시작" / "점검 끝")
    "door_answer",     # EvacuationGuide: the door in front, arg "pass" / "fail" / "skip" / "undo" ("잠겼어" / "열려 있어" …)
]


class Command(BaseModel):
    kind: Literal["command"] = "command"
    cmd: CommandName
    arg: Optional[str] = None


Action = Annotated[
    Union[Status, Highlight, Card, Ghost, Arrow, Confirm, Move, Say, Fit, Command],
    Field(discriminator="kind"),
]
actions_adapter: TypeAdapter[list[Action]] = TypeAdapter(list[Action])

Source = Literal["fastpath", "agent", "system", "vision"]


# ---------------------------------------------------------------- server -> client
class ActionsMsg(BaseModel):
    type: Literal["actions"] = "actions"
    reqId: str
    source: Source
    ms: float                          # server-side processing time
    actions: list[Action]
    transcript: Optional[str] = None   # what STT heard, for audio requests
    sttMs: Optional[float] = None
    seen: Optional[str] = None         # what the asset-tag reader read, e.g. "재산표 판독: 2023-0002 (QR, 0.1초)"
    checklist: Optional[str] = None    # hello reply: the checklist file (JSON text) the glasses keep


class AudioStop(BaseModel):
    """The server heard the end of the sentence: stop streaming this utterance, no audio_end needed.
    The answer follows under the same reqId, unless cancel (nobody spoke, only noise)."""
    type: Literal["audio_stop"] = "audio_stop"
    reqId: str
    cancel: bool = False


class ErrorMsg(BaseModel):
    type: Literal["error"] = "error"
    reqId: Optional[str] = None
    code: Literal["bad_request", "timeout", "internal"]
    message: str


class Pong(BaseModel):
    type: Literal["pong"] = "pong"
    t: float
