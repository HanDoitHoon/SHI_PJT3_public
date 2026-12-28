"""HoloLens stand-in: talk to the server from a terminal.

    .venv\\Scripts\\python -m tools.sim_client [--url ws://localhost:8765] [--demo]

Commands
    t 6            touch slot DEMO-PC-006
    p 2023-0002    photo of the asset tag at the last touched slot (pretend-read)
    y / n          accept / reject the last confirm
    ping           measure round-trip time
    anything else  sent as speech, e.g.  여기로 바꿔 / 오늘 바뀐 거 정리해줘
"""
from __future__ import annotations

import argparse
import asyncio
import itertools
import json
import sys
import time

from websockets.asyncio.client import connect

DEMO = ["t 6", "p 2023-0002", "여기로 바꿔", "t 2", "p 2023-0006",
        "오늘 바뀐 거 정리해줘", "ping"]


class Client:
    def __init__(self, ws, room: str = "DEMO"):
        self.ws, self.room = ws, room
        self.ids = itertools.count(1)
        self.slot: str | None = None
        self.confirm: str | None = None
        self.waiting: dict[str, asyncio.Future] = {}

    def slot_id(self, arg: str) -> str:
        return f"{self.room}-PC-{int(arg):03d}" if arg.isdigit() else arg

    async def request(self, **msg) -> dict:
        rid = f"r{next(self.ids)}"
        fut = asyncio.get_running_loop().create_future()
        self.waiting[rid] = fut
        await self.ws.send(json.dumps({**msg, "reqId": rid}, ensure_ascii=False))
        return await fut

    async def reader(self) -> None:
        async for raw in self.ws:
            m = json.loads(raw)
            if m["type"] == "pong":
                print(f"  pong  rtt {(time.perf_counter() - m['t']) * 1000:.1f} ms")
                continue
            try:
                show(m)
                for a in m.get("actions", []):
                    if a["kind"] == "confirm":
                        self.confirm = a["confirmId"]
            except Exception as e:     # a display bug must not stall the request
                print(f"  ! client error: {e!r}")
            finally:
                fut = self.waiting.pop(m.get("reqId") or "", None)
                if fut and not fut.done():
                    fut.set_result(m)

    async def command(self, line: str) -> None:
        cmd, _, arg = line.strip().partition(" ")
        if cmd == "t" and arg:
            self.slot = self.slot_id(arg)
            await self.request(type="touch", objectId=self.slot,
                               userPos={"x": 4.0, "y": 1.6, "z": -2.2})   # near the door
        elif cmd == "p" and arg:
            if not self.slot:
                print("  먼저 t <번호>로 터치하세요")
                return
            await self.request(type="photo", objectId=self.slot, decoded=f"재산번호 {arg}")
        elif cmd in ("y", "n"):
            if not self.confirm:
                print("  확인 요청이 없어요")
                return
            await self.request(type="confirm_reply", confirmId=self.confirm, accept=cmd == "y")
            self.confirm = None
        elif cmd == "ping":
            await self.ws.send(json.dumps({"type": "ping", "t": time.perf_counter()}))
            await asyncio.sleep(0.2)
        elif line.strip():
            await self.request(type="utterance", text=line.strip(), gazeId=self.slot)


def show(m: dict) -> None:
    if m["type"] == "error":
        print(f"  ! {m['code']}: {m['message']}")
        return
    print(f"  <- {m['reqId']} [{m['source']}, {m['ms']} ms]")
    for a in m["actions"]:
        a = dict(a)
        k = a.pop("kind")
        if k == "say":
            print(f"     say      “{a['text']}”")
        elif k == "card":
            print(f"     card     {a['title']}  " + " / ".join(a["lines"]))
        elif k == "arrow":
            pts = " → ".join(f"({p['x']:g},{p['z']:g})" for p in a["path"])
            print(f"     arrow    to {a['to']}: {pts}")
        else:
            print(f"     {k:<8} " + ", ".join(f"{v}" for v in a.values()))


async def main() -> None:
    p = argparse.ArgumentParser()
    p.add_argument("--url", default="ws://localhost:8765")
    p.add_argument("--demo", action="store_true", help="run the scripted scenario and exit")
    a = p.parse_args()
    async with connect(a.url) as ws:
        c = Client(ws)
        rt = asyncio.create_task(c.reader())
        await c.request(type="hello")
        if a.demo:
            for line in DEMO:
                print(f"\n> {line}")
                await c.command(line)
        else:
            print(__doc__)
            while True:
                line = await asyncio.to_thread(input, "> ")
                if line.strip() in ("q", "quit", "exit"):
                    break
                await c.command(line)
        rt.cancel()


if __name__ == "__main__":
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    asyncio.run(main())
