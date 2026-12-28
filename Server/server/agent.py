"""Agent slot: anything Fast-Path does not recognise goes here.

The contract is the only thing the rest of the server depends on:
    async run(text, session) -> list[Action]
MockAgent fills the slot now (no GPU box). A LangGraph agent replaces it later
by implementing the same method; its raw output must pass actions_adapter
validation before it is returned, so the headset never receives free-form LLM text.
"""
from __future__ import annotations

import asyncio
import datetime as dt
import re
from typing import Optional, Protocol

from .protocol import Action, Card, Highlight, Say
from .service import Classroom, Session


class Agent(Protocol):
    async def run(self, text: str, s: Session) -> list[Action]: ...


def _today_start() -> float:
    return dt.datetime.combine(dt.date.today(), dt.time()).timestamp()


class MockAgent:
    """Keyword stand-in that exercises the same tools a real agent would call."""

    def __init__(self, svc: Classroom, delay: float = 0.3):
        self.svc = svc
        self.delay = delay            # pretend inference time, to test UI waiting states

    async def run(self, text: str, s: Session) -> list[Action]:
        await asyncio.sleep(self.delay)
        db = self.svc.db
        if re.search(r"바뀐|변경|옮긴|이동", text):
            rows = db.changes_since(_today_start())
            lines = [f"{r['asset_id']}: {r['from_slot'] or '?'} → {r['to_slot']}" for r in rows]
            return [Card(title="오늘 바뀐 자리", lines=lines or ["바뀐 게 없어요"]),
                    Say(text=f"오늘 {len(rows)}건 바뀌었어요")]
        if re.search(r"확인\s*필요|못\s*찾|없어진", text):
            rows = db.assets_with_status("check_needed")
            acts: list[Action] = [
                Card(title="위치 확인 필요",
                     lines=[f"{r['asset_id']} (마지막: {r['last_slot']})" for r in rows]
                     or ["없어요"])]
            acts += [Highlight(objectId=r["last_slot"], color="amber")
                     for r in rows if r["last_slot"]]
            return acts + [Say(text=f"확인이 필요한 PC는 {len(rows)}대예요")]
        return [Say(text=f"(mock) 아직 이해 못 하는 말이에요: {text}")]


def make_agent(name: str, svc: Classroom, delay: float, llm: Optional[str] = None,
               llm_url: Optional[str] = None) -> Agent:
    if name == "mock":
        return MockAgent(svc, delay)
    if name == "langgraph":
        # imported here so the server runs without langgraph installed
        from .lg_agent import LangGraphAgent, get_llm
        return LangGraphAgent(svc, get_llm(llm, llm_url))   # --llm ollama:<model> [--llm-url http://<pc>:11434]
    raise ValueError(f"unknown agent '{name}' (available: mock, langgraph)")
