"""Stateless helpers shared by Fast-Path and the agent: tag reading, paths, and
LangChain @tool wrappers around Classroom commands."""
from __future__ import annotations

import re
from typing import TYPE_CHECKING, Optional

from .protocol import Action, Command, Say, Vec3

if TYPE_CHECKING:
    from langchain_core.tools import BaseTool
    from .service import Classroom, Session

try:
    from langchain_core.runnables import RunnableConfig
except ImportError:                                      # optional: server runs without langchain installed
    RunnableConfig = None                                # type: ignore[assignment,misc]

# Room layout (DEMO model): desk columns at x=±2.9 (1.8 m wide), so x=0 is the
# centre aisle. Students sit on the -z side of their desk (they face the screen at z≈0).
AISLE_X = 0.0
SEAT_OFFSET_Z = -0.7


def find_path(start: Optional[Vec3], target: Vec3, mode: str = "aisle",
              origin: Optional[Vec3] = None, aisles: Optional[list[float]] = None,
              seat_offset_z: float = SEAT_OFFSET_Z) -> list[Vec3]:
    """Route for the guidance arrow.
    aisle    (classroom): along the row to the centre aisle, down the aisle, then
             along the target row to the seat in front of the target PC (floor level)
    straight (desk test): from the slot being looked at straight to the target slot"""
    if mode == "straight":
        a = origin or start or target
        return [Vec3(x=round(a.x, 3), y=round(a.y, 3), z=round(a.z, 3)),
                Vec3(x=round(target.x, 3), y=round(target.y, 3), z=round(target.z, 3))]
    seat_z = target.z + seat_offset_z
    # measured rooms list their aisles; take the one with the shortest walk sideways
    aisles = aisles or [AISLE_X]
    sx = start.x if start is not None else target.x
    aisle = min(aisles, key=lambda a: abs(sx - a) + abs(target.x - a))
    pts = []
    if start is not None:
        pts += [Vec3(x=start.x, y=0, z=start.z), Vec3(x=aisle, y=0, z=start.z)]
    pts += [Vec3(x=aisle, y=0, z=seat_z), Vec3(x=target.x, y=0, z=seat_z)]
    out: list[Vec3] = []
    for p in pts:                      # drop zero-length legs
        p = Vec3(x=round(p.x, 2), y=0, z=round(p.z, 2))
        if not out or abs(out[-1].x - p.x) + abs(out[-1].z - p.z) > 0.05:
            out.append(p)
    return out


# ---------------------------------------------------------------- LangChain tools
def _dump(actions: list[Action]) -> list[dict]:
    return [a.model_dump() for a in actions]


def make_classroom_tools(svc: Classroom) -> list[BaseTool]:
    """Wrap Classroom commands as LangChain @tool objects.

    Session is never exposed to the LLM schema: it is injected at call time through
    RunnableConfig (config['configurable']['session']).
    """
    from langchain_core.tools import tool

    def _session(config: RunnableConfig) -> Session:
        return config["configurable"]["session"]

    @tool
    def navigate(destination: str, config: RunnableConfig) -> list[dict]:
        """목적지(방·복도·저장한 장소·N번 PC/컴퓨터)까지 바닥 화살표로 길을 안내한다. '301호 가는 길', '5번 PC 어디야', '12번 컴퓨터 어디 있더라'처럼 번호가 있는 PC나 장소의 위치·길 안내에 쓴다. destination 예시: "307호", "301호", "4번 PC", "12번 PC"."""
        return _dump(svc.navigate(_session(config), destination))

    @tool
    def navigate_exit(config: RunnableConfig) -> list[dict]:
        """가장 가까운 비상구·계단·출구까지 길을 안내한다."""
        return _dump(svc.navigate_exit(_session(config)))

    @tool
    def save_place(name: str, config: RunnableConfig) -> list[dict]:
        """지금 서 있는 위치(여기·이 위치)에 이름을 붙여 장소로 저장·기억한다. '여기를 …로 저장', '지금 이 위치 …로 기억해 줘'에 쓰며 name에는 장소 이름만 넣는다(예: "계단실 1", "화장실", "탕비실")."""
        return _dump(svc.save_place(_session(config), name))

    @tool
    def stop_navigation(config: RunnableConfig) -> list[dict]:
        """진행 중인 길 안내와 바닥 화살표를 끈다. '안내 꺼', '안내 그만해', '그만', '화살표 안 보여줘도 돼'처럼 안내를 멈추거나 끌 때 사용한다."""
        return _dump(svc.stop_navigation(_session(config)))

    @tool
    def places(config: RunnableConfig) -> list[dict]:
        """길 안내로 갈 수 있는 장소 목록을 보여준다. '어디 갈 수 있어', '갈 수 있는 곳 목록 보여줘'처럼 이동 가능한 장소를 물을 때 사용한다."""
        return _dump(svc.places(_session(config)))

    @tool
    def relocate_here(config: RunnableConfig) -> list[dict]:
        """PC 자산의 자리를 지금 위치(여기·이 자리)로 변경·이동한다. '여기로 바꿔', '이 PC 자리 지금 위치로 옮겨 줘'처럼 자리 이동을 요청할 때 사용한다."""
        return _dump(svc.relocate_here(_session(config)))

    @tool
    def accept(config: RunnableConfig) -> list[dict]:
        """화면에 확인창('확인 대기 중')이 떠 있을 때 사용자가 '네', '응', '응 그렇게 해', '좋아 바꿔', '그래'처럼 긍정·승인하면 수락한다."""
        return _dump(svc.accept(_session(config)))

    @tool
    def cancel(config: RunnableConfig) -> list[dict]:
        """화면에 확인창('확인 대기 중')이 떠 있거나 요청이 진행 중일 때 사용자가 '취소', '아니', '아니 하지 마', '됐어 취소할게'처럼 거절·취소하면 취소한다."""
        return _dump(svc.cancel(_session(config)))

    @tool
    def show_home(config: RunnableConfig) -> list[dict]:
        """번호 없이 지금 보고 있는 PC('이거', '이 컴퓨터')가 원래 어느 자리에 있던 것인지(원래 자리·제자리) 찾아 표시한다. '5번 PC 어디야'처럼 특정 번호 PC를 찾는 말은 navigate를 쓴다."""
        return _dump(svc.show_home(_session(config)))

    @tool
    def info(config: RunnableConfig) -> list[dict]:
        """지금 바라보고 있는 PC·장비가 무엇인지(자산 번호·등록 정보) DB 카드를 보여준다. '이거 뭐야', '이 PC 정보', '이 장비 뭔지 알려줘'에만 쓰며, 원래 자리(show_home)·화면/전원 상태 확인(look)·QR/재산표 스캔(read_tag)에는 쓰지 않는다."""
        return _dump(svc.info(_session(config)))

    @tool
    def look(config: RunnableConfig) -> list[dict]:
        """지금 보고 있는 모니터·화면·장비의 실제 상태(켜짐/꺼짐·외관)를 카메라 비전으로 직접 확인한다. '이거 확인해줘', '화면 켜졌는지 봐줄래', '모니터 상태 체크해'처럼 눈앞 상태를 봐 달라고 할 때 사용한다."""
        return _dump([Command(cmd="look"), Say(text="볼게요")])

    @tool
    def read_tag(config: RunnableConfig) -> list[dict]:
        """지금 보고 있는 PC·장비에 붙은 재산표나 QR 코드를 카메라로 스캔해 읽는다. '재산표 읽어줘', 'QR/큐알 스캔해 줄래', '태그 읽어'처럼 표·코드를 읽을 때 사용한다."""
        s = _session(config)
        if not s.last_slot or not svc.db.slot(s.last_slot):
            return _dump([Say(text="몇 번 자리인지 먼저 말해 주세요")])
        return _dump([Command(cmd="read_tag", arg=s.last_slot)])

    return [
        navigate,
        navigate_exit,
        save_place,
        stop_navigation,
        places,
        relocate_here,
        accept,
        cancel,
        show_home,
        info,
        look,
        read_tag,
    ]
