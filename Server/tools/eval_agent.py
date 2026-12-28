"""Accuracy of the LangGraph agent with a real model (no Fast-Path: the agent alone).

    .venv\\Scripts\\python -X utf8 tools\\eval_agent.py --llm ollama:exaone3.5:7.8b --llm-url http://<desktop>:11434

route      fixtures/eval/route.json: the tool that ran (after the guard) vs the expected one;
           "none" cases are overheard talk, where nothing may run
checklist  fixtures/eval/checklist.json: item and grade, rules only vs rules + model
"""
from __future__ import annotations

import argparse
import asyncio
import json
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))

from server.checklist import DEFAULT as CLOSING, FACILITY  # noqa: E402
from server.db import DB                       # noqa: E402
from server.lg_agent import LangGraphAgent, get_llm   # noqa: E402
from server.protocol import Vec3               # noqa: E402
from server.service import Classroom, Session  # noqa: E402
from tools import evalfmt                      # noqa: E402

DEMO = ROOT / "fixtures" / "demo.objects.json"
EVAL = ROOT / "fixtures" / "eval"


def make(llm, checklist=FACILITY) -> tuple[LangGraphAgent, list[dict]]:
    db = DB(":memory:", DEMO)
    agent = LangGraphAgent(Classroom(db), llm, llm_timeout=60, trace_path="", checklist=checklist)
    rows: list[dict] = []
    agent._write_trace = rows.append
    return agent, rows


async def eval_route(llm) -> dict:
    agent, rows = make(llm)
    cases = json.loads((EVAL / "route.json").read_text(encoding="utf-8"))["cases"]
    out = []
    for c in cases:
        s = Session(room=agent.svc.db.room, user_pos=Vec3(x=-2.4, y=1.6, z=-2.6))
        acts = await agent.run(c["text"], s)
        tr = rows[-1]
        ran = [t["name"] for t in tr["tool_calls"]]
        chose = ran + [b["name"] for b in tr["blocked"]]
        ok = ran == ([] if c["tool"] == "none" else [c["tool"]])
        if c["tool"] == "none":
            ok = ok and not acts                               # overheard: nothing on the glasses
        out.append({"text": c["text"], "want": c["tool"], "model": chose or ["none"], "ran": ran or ["none"],
                    "shown": [a.get("text") or a.get("kind") for a in acts], "ok": ok, "ms": tr["llm_ms"]})
    return {"cases": out}


async def eval_checklist(llm, checklist_path=FACILITY, eval_file: str = "checklist.json") -> dict:
    agent, rows = make(llm, checklist=checklist_path)
    cl = agent.checklist
    cases = json.loads((EVAL / eval_file).read_text(encoding="utf-8"))["cases"]
    out = []
    for c in cases:
        s = Session(room=agent.svc.db.room)
        s.checklist = agent.ck_store.start(cl.id)
        if c["current"]:                                   # earlier items done: this one is asked
            for it in cl.items:
                if it.id == c["current"]:
                    break
                agent.ck_store.record(s.checklist, None, "", item=it.id)
        await agent.run(c["text"], s)
        tr = rows[-1]
        got = {v["item"]: v["grade"] for v in tr["verdicts"]}
        out.append({"text": c["text"], "rules": c["rules"], "want": c["expect"], "got": got,
                    "ok": got == c["expect"], "ms": tr["llm_ms"],
                    "explain_rejected": "explain_rejected" in tr})
    return {"cases": out}


def pct(cases) -> str:
    return evalfmt.pct(sum(c["ok"] for c in cases), len(cases))


def ms(cases) -> str:
    return evalfmt.ms(c["ms"] for c in cases if c["ms"])


async def main() -> None:
    ap = argparse.ArgumentParser()
    ap.add_argument("--llm", default="ollama:exaone3.5:7.8b")
    ap.add_argument("--llm-url", default=None)
    ap.add_argument("--out", default=str(ROOT / "data" / "eval_agent.json"))
    a = ap.parse_args()
    llm = get_llm(a.llm, a.llm_url)

    r = await eval_route(llm)
    cmd = [c for c in r["cases"] if c["want"] != "none"]
    noise = [c for c in r["cases"] if c["want"] == "none"]
    caught = sum(1 for c in noise if c["model"] != ["none"] and c["ran"] == ["none"])
    print(f"[도구 선택] {a.llm}  중앙값 {ms(r['cases'])}")
    print(f"  명령 {pct(cmd)} · 잡음 무시 {pct(noise)} (모델이 골랐지만 안전 검사가 막은 것 {caught})")
    for c in r["cases"]:
        if not c["ok"]:
            print(f"  X {c['text']!r}: 정답 {c['want']}, 모델 {c['model']}, 실행 {c['ran']}, 화면 {c['shown']}")

    closing_rules = await eval_checklist(None, CLOSING, "closing.json")
    closing_full = await eval_checklist(llm, CLOSING, "closing.json")
    for title, res in (("규칙만", closing_rules), ("규칙+모델", closing_full)):
        a_rule = [c for c in res["cases"] if c["rules"]]
        a_llm = [c for c in res["cases"] if not c["rules"]]
        print(f"[마감 점검표 · {title}] 전체 {pct(res['cases'])} · 규칙 문장 {pct(a_rule)} · 모델 필요 문장 {pct(a_llm)}")
    rej_c = sum(c["explain_rejected"] for c in closing_full["cases"])
    print(f"  설명 거부 {rej_c}건 · 중앙값 {ms(closing_full['cases'])}")
    for c in closing_full["cases"]:
        if not c["ok"]:
            print(f"  X {c['text']!r}: 정답 {c['want']}, 결과 {c['got']}")

    rules = await eval_checklist(None, FACILITY, "checklist.json")
    full = await eval_checklist(llm, FACILITY, "checklist.json")
    for title, res in (("규칙만", rules), ("규칙+모델", full)):
        a_rule = [c for c in res["cases"] if c["rules"]]
        a_llm = [c for c in res["cases"] if not c["rules"]]
        print(f"[시설 점검표 · {title}] 전체 {pct(res['cases'])} · 규칙 문장 {pct(a_rule)} · 모델 필요 문장 {pct(a_llm)}")
    rej = sum(c["explain_rejected"] for c in full["cases"])
    print(f"  설명 거부(등급과 다르거나 숫자 지어냄) {rej}건 · 중앙값 {ms(full['cases'])}")
    for c in full["cases"]:
        if not c["ok"]:
            print(f"  X {c['text']!r}: 정답 {c['want']}, 결과 {c['got']}")

    Path(a.out).parent.mkdir(parents=True, exist_ok=True)
    Path(a.out).write_text(json.dumps({"llm": a.llm, "route": r,
                                       "closing_rules": closing_rules, "closing": closing_full,
                                       "checklist_rules": rules, "checklist": full},
                                      ensure_ascii=False, indent=1), encoding="utf-8")
    print(f"자세한 결과: {a.out}")


if __name__ == "__main__":
    asyncio.run(main())
