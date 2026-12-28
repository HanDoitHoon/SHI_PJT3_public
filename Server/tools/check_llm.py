"""Is the LLM ready for the demo?  Run before starting the server:

    .venv\\Scripts\\python -m tools.check_llm                                  # Ollama on this PC
    .venv\\Scripts\\python -m tools.check_llm --url http://192.168.0.20:11434  # Ollama on the desktop
    .venv\\Scripts\\python -m tools.check_llm --model exaone3.5:2.4b          # the smaller one

Checks, in order, and stops at the first failure with what to do about it:
  1. Ollama answers at the URL (network / firewall / OLLAMA_HOST)
  2. the model is pulled there
  3. the agent answers real questions through the graph (in-memory demo DB),
     with the time each answer took: the headset needs well under the server timeout.
"""
from __future__ import annotations

import argparse
import asyncio
import json
import os
import sys
import time
import urllib.request
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
DEFAULT_MODEL = "exaone3.5:7.8b"

QUESTIONS = [   # (touch this slot first, question) — one per graph branch
    ("DEMO-PC-006", "이 자리 PC 정보 알려줘"),          # slot_info: lookup -> llm
    (None, "오늘 바뀐 거 있어?"),                       # changes: card + llm
    (None, "그럼 내가 뭘 하면 돼?"),                    # chat: memory only
    (None, "재산표는 어떻게 읽어?"),                    # chat: should point at the feature, not invent
]


def ok(msg): print(f"  [OK]   {msg}")
def bad(msg): print(f"  [FAIL] {msg}")


def tags(url: str) -> list[str]:
    with urllib.request.urlopen(f"{url}/api/tags", timeout=5) as r:
        return [m["name"] for m in json.loads(r.read())["models"]]


async def ask_all(model: str, url: str, timeout: float) -> list[float]:
    from server.db import DB
    from server.lg_agent import LangGraphAgent, get_llm
    from server.service import Classroom, Session

    objects = ROOT / "fixtures" / "demo.objects.json"
    svc = Classroom(DB(":memory:", objects))
    agent = LangGraphAgent(svc, get_llm(f"ollama:{model}", url), llm_timeout=timeout)

    print(f"\n3) loading {model} (first load reads the model from disk: can take 10-60 s)…")
    t0 = time.perf_counter()
    if not await agent.warmup():
        bad("model did not answer: see the warning above")
        return []
    ok(f"loaded in {time.perf_counter() - t0:.1f}s")

    s, times = Session(), []
    for slot, q in QUESTIONS:
        if slot:
            s.last_slot = slot
        t0 = time.perf_counter()
        acts = await agent.run(q, s)
        dt = time.perf_counter() - t0
        times.append(dt)
        say = next((a["text"] for a in acts if a["kind"] == "say"), "")
        extra = [a["kind"] for a in acts if a["kind"] != "say"]
        print(f"\n  Q: {q}" + (f"   (보고 있는 자리 {slot})" if slot else ""))
        print(f"  A: {say}" + (f"   + {extra}" if extra else ""))
        print(f"     {dt:.1f}s" + ("   <- 시간 초과: 템플릿 답으로 대체됨" if dt >= timeout else ""))
    return times


def main() -> int:
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--url", default=os.getenv("HC_LLM_URL") or os.getenv("OLLAMA_HOST") or "http://localhost:11434")
    p.add_argument("--model", default=(os.getenv("HC_LLM") or f"ollama:{DEFAULT_MODEL}").removeprefix("ollama:"))
    p.add_argument("--timeout", type=float, default=20.0, help="same as the server's per-answer limit")
    a = p.parse_args()
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    url = a.url if a.url.startswith("http") else "http://" + a.url
    url = url.rstrip("/")
    print(f"LLM check: model {a.model} at {url}\n")

    print("1) Ollama reachable?")
    try:
        models = tags(url)
        ok(f"Ollama answers ({len(models)} models: {', '.join(models) or '-'})")
    except Exception as e:                                                    # noqa: BLE001
        bad(f"{url} did not answer ({e})")
        print("""
     - Ollama on this PC: is it running? (tray icon, or `ollama serve`)
     - Ollama on another PC: on that PC run Server\\tools\\ollama_desktop_setup.ps1
       (OLLAMA_HOST=0.0.0.0 + firewall 11434), then check its IP with `ipconfig`
     - same Wi-Fi/LAN? from here: Test-NetConnection <ip> -Port 11434""")
        return 1

    print("\n2) model pulled?")
    if not any(m == a.model or m == f"{a.model}:latest" for m in models):
        bad(f"{a.model} is not on that PC")
        print(f"\n     on the Ollama PC: ollama pull {a.model}")
        return 1
    ok(a.model)

    try:
        import langchain_ollama  # noqa: F401
    except ImportError:
        bad("langchain-ollama missing here: .venv\\Scripts\\pip install -r requirements.txt")
        return 1

    times = asyncio.run(ask_all(a.model, url, a.timeout))
    if not times:
        return 1
    worst = max(times[1:] or times)
    print(f"\nslowest answer {worst:.1f}s.", end=" ")
    if worst < 4:
        print("Good for the demo.")
    elif worst < a.timeout:
        print("Works, but feels slow on the headset: try the smaller model (exaone3.5:2.4b) or a GPU PC.")
    else:
        print("Too slow: answers fall back to templates. Use a smaller model or a GPU PC.")
    model_arg = f"ollama:{a.model}"
    url_arg = "" if url == "http://localhost:11434" else f" --llm-url {url}"
    print(f"\nstart the server with:\n  .venv\\Scripts\\python -m server.app --llm {model_arg}{url_arg}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
