"""Which way of handling commands works best: the same sentences through three pipelines.

    .venv\\Scripts\\python -m tools.eval_pipeline --llm-url http://<desktop>:11434
    .venv\\Scripts\\python -m tools.eval_pipeline --llms ollama:exaone3.5:7.8b,ollama:gemma3:4b --llm-url ...

    규칙만      Fast-Path (rules/commands.json) alone; what it does not know does nothing
    LLM만       the LangGraph agent alone (model + guard)
    혼합(현재)  what the server does: 혼잣말 filter -> Fast-Path -> agent for the rest

Sentences: fixtures/eval/pipeline.json, in three groups
    정해진 말   the phrases registered on the dashboard
    바꿔 말함   the same requests in other words
    잡담        overheard talk, where nothing may run
Scores: right tool (or nothing, for 잡담), median and slowest response time, share sent to the LLM.
Report: data/eval_pipeline_<time>.md (+ .json with every answer).
"""
from __future__ import annotations

import argparse
import asyncio
import json
import sys
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))

from server import fastpath                     # noqa: E402
from server.app import is_filler                # noqa: E402
from server.lg_agent import get_llm             # noqa: E402
from server.protocol import Vec3                # noqa: E402
from server.service import Session              # noqa: E402
from tools import evalfmt                       # noqa: E402
from tools.eval_agent import make               # noqa: E402

CASES = ROOT / "fixtures" / "eval" / "pipeline.json"
GROUPS = {"fixed": "정해진 말", "paraphrase": "바꿔 말함", "noise": "잡담"}
MODES = ["규칙만", "LLM만", "혼합(현재)"]

# Fast-Path command -> the agent tool that does the same
FAST_TO_TOOL = {"nav_go": "navigate", "nav_pc": "navigate", "nav_exit": "navigate_exit",
                "nav_save": "save_place", "nav_stop": "stop_navigation", "stop_all": "stop_navigation",
                "nav_places": "places"}


def fast(text: str) -> tuple[str, float]:
    """The tool Fast-Path would run ("none" when it does not know the words) and how long it took."""
    t0 = time.perf_counter()
    hit = fastpath.match_heard(text)
    ms = (time.perf_counter() - t0) * 1000
    if not hit:
        return "none", ms
    return FAST_TO_TOOL.get(hit[0], hit[0]), ms


def session(agent, case: dict) -> Session:
    """The state the words are said in: looking at a PC ("focus"), a 자리 변경 confirm on screen ("pending")."""
    db = agent.svc.db
    s = Session(room=db.room, user_pos=Vec3(x=-2.4, y=1.6, z=-2.6), last_slot=case.get("focus"))
    if case.get("pending"):
        asset = db.asset_at("DEMO-PC-002")
        s.pending = {"c1": (asset["asset_id"] if asset else "PC-002", "DEMO-PC-006")}
    return s


async def agent_tool(agent, rows: list[dict], case: dict) -> tuple[str, float]:
    """The tool the agent ran (after its guard) and how long the whole turn took."""
    text, s = case["text"], session(agent, case)
    t0 = time.perf_counter()
    await agent.run(text, s)
    ms = (time.perf_counter() - t0) * 1000
    ran = [t["name"] for t in rows[-1]["tool_calls"]]
    return (ran[0] if ran else "none"), ms


async def run_model(spec: str, url: str | None, cases: list[dict]) -> list[dict]:
    agent, rows = make(get_llm(spec, url))
    out = []
    for i, c in enumerate(cases, 1):
        f_tool, f_ms = fast(c["text"])
        l_tool, l_ms = await agent_tool(agent, rows, c)
        # the server's order (Dispatcher._handle): Fast-Path, then 혼잣말 dropped, then the agent
        if f_tool != "none":
            h_tool, h_ms, h_llm = f_tool, f_ms, False
        elif is_filler(c["text"]):
            h_tool, h_ms, h_llm = "none", 0.0, False
        else:
            h_tool, h_ms, h_llm = l_tool, l_ms, True
        row = {"group": c["group"], "text": c["text"], "want": c["tool"],
               "규칙만": {"tool": f_tool, "ms": f_ms, "llm": False},
               "LLM만": {"tool": l_tool, "ms": l_ms, "llm": True},
               "혼합(현재)": {"tool": h_tool, "ms": h_ms, "llm": h_llm}}
        out.append(row)
        print(f"  [{i}/{len(cases)}] {c['text']!r}: 정답 {c['tool']} | 규칙 {f_tool} | LLM {l_tool} ({l_ms:.0f} ms)")
    return out


def score(rows: list[dict], mode: str) -> dict:
    ms = [r[mode]["ms"] for r in rows]
    return {"ok": sum(r[mode]["tool"] == r["want"] for r in rows), "n": len(rows),
            "median": evalfmt.ms(ms), "max": evalfmt.ms([max(ms)] if ms else []),
            "llm": sum(r[mode]["llm"] for r in rows)}


def report(results: dict[str, list[dict]]) -> str:
    head = ["모델", "방식", *GROUPS.values(), "전체", "응답 중앙값", "가장 느림", "LLM 호출"]
    lines = ["| " + " | ".join(head) + " |", "|" + "---|" * len(head)]
    for spec, rows in results.items():
        for mode in MODES:
            cells = []
            for g in GROUPS:
                s = score([r for r in rows if r["group"] == g], mode)
                cells.append(f"{s['ok']}/{s['n']}")
            s = score(rows, mode)
            lines.append(f"| {spec.split(':', 1)[-1]} | {mode} | " + " | ".join(cells)
                         + f" | {100 * s['ok'] / s['n']:.0f}% | {s['median']} | {s['max']}"
                         + f" | {s['llm']}/{s['n']} |")
    miss = ["| 모델 | 방식 | 말 | 정답 | 결과 |", "|---|---|---|---|---|"]
    for spec, rows in results.items():
        for r in rows:
            for mode in MODES:
                if r[mode]["tool"] != r["want"]:
                    miss.append(f"| {spec.split(':', 1)[-1]} | {mode} | {r['text']} | {r['want']} | {r[mode]['tool']} |")
    return ("# 명령 처리 구조 비교\n\n" + "\n".join(lines)
            + "\n\n칸은 맞힌 수/문장 수. 잡담은 아무것도 실행하지 않아야 정답.\n\n## 틀린 것\n\n" + "\n".join(miss) + "\n")


async def main() -> None:
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    ap = argparse.ArgumentParser(description="규칙만 / LLM만 / 혼합 비교")
    ap.add_argument("--llms", default="ollama:exaone3.5:7.8b", help="쉼표로 여러 모델 (ollama:<이름>, fake)")
    ap.add_argument("--llm-url", default=None, help="Ollama 주소, 예: http://100.102.86.81:11434")
    a = ap.parse_args()
    cases = json.loads(CASES.read_text(encoding="utf-8"))["cases"]
    results = {}
    for spec in a.llms.split(","):
        print(f"\n{spec}: {len(cases)}문장")
        results[spec] = await run_model(spec, a.llm_url, cases)
    md = report(results)
    print("\n" + md.split("## 틀린 것")[0])
    stamp = time.strftime("%Y%m%d_%H%M")
    out = ROOT / "data" / f"eval_pipeline_{stamp}.md"
    out.write_text(md, encoding="utf-8")
    out.with_suffix(".json").write_text(json.dumps(results, ensure_ascii=False, indent=1), encoding="utf-8")
    print(f"보고서: {out}")


if __name__ == "__main__":
    asyncio.run(main())
