"""Local web dashboard for HoloClassroom LangGraph agent interactions.

Reads data/agent_trace.jsonl written by server.lg_agent.LangGraphAgent and serves
a live, offline-first HTML dashboard on http://127.0.0.1:8766 (no external deps).

Usage:
    .venv\\Scripts\\python -m tools.agent_dashboard
    .venv\\Scripts\\python -m tools.agent_dashboard --port 8766 --trace data/agent_trace.jsonl
"""
from __future__ import annotations

import argparse
import json
import os
import sys
import webbrowser
from collections import Counter
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from typing import Optional
from urllib.parse import parse_qs, urlparse

ROOT = Path(__file__).resolve().parents[1]
DEFAULT_TRACE = ROOT / "data" / "agent_trace.jsonl"
DEMO_OBJECTS = ROOT / "fixtures" / "demo.objects.json"
DEFAULT_DB = ROOT / "data" / "301.objects.db"


def inspect_graph() -> dict:
    """Introspect the real compiled LangGraph topology and bound tools."""
    fallback = {
        "nodes": ["__start__", "classify", "lookup", "llm", "guard", "tools",
                  "checklist", "extract", "judge", "explain", "emit", "__end__"],
        "edges": [
            {"source": "__start__", "target": "classify", "conditional": False},
            {"source": "classify", "target": "lookup", "conditional": True},
            {"source": "classify", "target": "llm", "conditional": True},
            {"source": "classify", "target": "emit", "conditional": True},
            {"source": "classify", "target": "checklist", "conditional": True},
            {"source": "classify", "target": "extract", "conditional": True},
            {"source": "lookup", "target": "llm", "conditional": False},
            {"source": "llm", "target": "guard", "conditional": True},
            {"source": "llm", "target": "emit", "conditional": True},
            {"source": "guard", "target": "tools", "conditional": True},
            {"source": "guard", "target": "emit", "conditional": True},
            {"source": "tools", "target": "emit", "conditional": False},
            {"source": "checklist", "target": "emit", "conditional": False},
            {"source": "extract", "target": "judge", "conditional": True},
            {"source": "extract", "target": "explain", "conditional": True},
            {"source": "extract", "target": "emit", "conditional": True},
            {"source": "judge", "target": "explain", "conditional": False},
            {"source": "explain", "target": "emit", "conditional": False},
            {"source": "emit", "target": "__end__", "conditional": False},
        ],
        "mermaid": "",
        "tools": [],
    }
    try:
        from server.db import DB
        from server.lg_agent import LangGraphAgent
        from server.service import Classroom

        db = DB(":memory:", DEMO_OBJECTS)
        try:
            agent = LangGraphAgent(Classroom(db), llm=None)
            g = agent.graph.get_graph()
            tools = []
            for t in agent.tools:
                fields = list(t.args_schema.model_fields.keys()) if getattr(t, "args_schema", None) else []
                tools.append({
                    "name": t.name,
                    "args": fields,
                    "description": (t.description or "").strip(),
                })
            return {
                "nodes": list(g.nodes.keys()),
                "edges": [
                    {"source": e.source, "target": e.target, "conditional": bool(e.conditional)}
                    for e in g.edges
                ],
                "mermaid": g.draw_mermaid(),
                "tools": tools,
            }
        finally:
            db.conn.close()
    except Exception:
        return fallback


def load_traces(path: Path, limit: int = 300, sid: Optional[str] = None) -> list[dict]:
    """Load up to `limit` most recent trace entries from a JSONL file (newest last)."""
    if not path.exists():
        return []
    rows: list[dict] = []
    try:
        with path.open("r", encoding="utf-8") as f:
            for line in f:
                line = line.strip()
                if not line:
                    continue
                try:
                    item = json.loads(line)
                except json.JSONDecodeError:
                    continue
                if sid and item.get("sid") != sid:
                    continue
                rows.append(item)
    except OSError:
        return []
    return rows[-limit:] if limit > 0 else rows


def summarize_traces(rows: list[dict]) -> dict:
    """Compute KPI and chart summaries from trace rows."""
    total = len(rows)
    if not total:
        return {
            "total": 0,
            "avg_ms": 0.0,
            "avg_llm_ms": 0.0,
            "tool_rate": 0.0,
            "errors": 0,
            "sessions": [],
            "tools": [],
            "intents": [],
            "statuses": {},
            "latencies": [],
        }

    total_ms_vals = [float(r["total_ms"]) for r in rows if r.get("total_ms") is not None]
    llm_ms_vals = [float(r["llm_ms"]) for r in rows if r.get("llm_ms") is not None]
    with_tools = sum(1 for r in rows if r.get("tool_calls"))
    errors = sum(1 for r in rows if r.get("status") in ("error", "fallback"))

    tool_counts: Counter[str] = Counter()
    intent_counts: Counter[str] = Counter()
    status_counts: Counter[str] = Counter()
    sessions: list[str] = []
    seen_sids: set[str] = set()

    for r in rows:
        sid = r.get("sid")
        if sid and sid not in seen_sids:
            seen_sids.add(sid)
            sessions.append(sid)
        intent_counts[r.get("intent") or "unknown"] += 1
        status_counts[r.get("status") or "ok"] += 1
        for tc in r.get("tool_calls") or []:
            name = tc.get("name")
            if name:
                tool_counts[name] += 1

    latencies = [
        {
            "ts": r.get("ts", ""),
            "text": r.get("text", ""),
            "total_ms": r.get("total_ms") or 0,
            "llm_ms": r.get("llm_ms"),
            "status": r.get("status", "ok"),
        }
        for r in rows[-30:]
    ]

    return {
        "total": total,
        "avg_ms": round(sum(total_ms_vals) / len(total_ms_vals), 1) if total_ms_vals else 0.0,
        "avg_llm_ms": round(sum(llm_ms_vals) / len(llm_ms_vals), 1) if llm_ms_vals else 0.0,
        "tool_rate": round(with_tools / total * 100, 1),
        "errors": errors,
        "sessions": sessions[-20:][::-1],
        "tools": tool_counts.most_common(12),
        "intents": intent_counts.most_common(10),
        "statuses": dict(status_counts),
        "latencies": latencies,
    }


HTML_PAGE = r"""<!DOCTYPE html>
<html lang="ko">
<head>
<meta charset="utf-8" />
<meta name="viewport" content="width=device-width, initial-scale=1" />
<title>HoloClassroom Agent Dashboard</title>
<style>
  :root {
    --bg: #0b0f17;
    --panel: #131a26;
    --panel2: #192233;
    --border: #243047;
    --text: #e6edf7;
    --muted: #8ea0bc;
    --accent: #38bdf8;
    --green: #34d399;
    --amber: #fbbf24;
    --red: #f87171;
    --purple: #a78bfa;
  }
  * { box-sizing: border-box; }
  body {
    margin: 0;
    font-family: "Pretendard", "Malgun Gothic", -apple-system, BlinkMacSystemFont, "Segoe UI", sans-serif;
    background: var(--bg);
    color: var(--text);
    line-height: 1.5;
  }
  header {
    position: sticky; top: 0; z-index: 10;
    display: flex; flex-wrap: wrap; align-items: center; justify-content: space-between; gap: 12px;
    padding: 14px 24px;
    background: rgba(11, 15, 23, 0.92);
    backdrop-filter: blur(8px);
    border-bottom: 1px solid var(--border);
  }
  .brand { display: flex; align-items: center; gap: 10px; }
  .brand h1 { margin: 0; font-size: 18px; font-weight: 700; letter-spacing: -0.01em; }
  .dot { width: 10px; height: 10px; border-radius: 50%; background: var(--green); box-shadow: 0 0 10px var(--green); }
  .dot.paused { background: var(--muted); box-shadow: none; }
  .controls { display: flex; flex-wrap: wrap; align-items: center; gap: 8px; }
  select, input[type="search"], button {
    background: var(--panel);
    color: var(--text);
    border: 1px solid var(--border);
    border-radius: 8px;
    padding: 7px 11px;
    font-size: 13px;
  }
  input[type="search"] { width: 210px; }
  button { cursor: pointer; transition: background 0.15s, border-color 0.15s; }
  button:hover { background: var(--panel2); border-color: var(--accent); }
  button.danger:hover { border-color: var(--red); color: var(--red); }
  main { max-width: 1320px; margin: 0 auto; padding: 20px 24px 48px; }

  .kpis { display: grid; grid-template-columns: repeat(auto-fit, minmax(200px, 1fr)); gap: 14px; margin-bottom: 18px; }
  .kpi {
    background: var(--panel); border: 1px solid var(--border); border-radius: 12px; padding: 14px 16px;
  }
  .kpi .label { font-size: 12px; color: var(--muted); margin-bottom: 4px; }
  .kpi .val { font-size: 26px; font-weight: 700; }
  .kpi .sub { font-size: 12px; color: var(--muted); margin-top: 2px; }

  .charts { display: grid; grid-template-columns: repeat(auto-fit, minmax(320px, 1fr)); gap: 14px; margin-bottom: 22px; }
  .card {
    background: var(--panel); border: 1px solid var(--border); border-radius: 12px; padding: 16px;
  }
  .card h2 { margin: 0 0 12px; font-size: 14px; color: var(--muted); font-weight: 600; text-transform: uppercase; letter-spacing: 0.04em; }

  .bar-row { display: grid; grid-template-columns: 120px 1fr 40px; align-items: center; gap: 10px; margin-bottom: 8px; font-size: 13px; }
  .bar-name { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; font-family: ui-monospace, Consolas, monospace; }
  .bar-track { height: 10px; background: var(--panel2); border-radius: 99px; overflow: hidden; }
  .bar-fill { height: 100%; background: linear-gradient(90deg, var(--accent), var(--purple)); border-radius: 99px; }
  .bar-fill.intent { background: linear-gradient(90deg, var(--green), var(--accent)); }
  .bar-val { text-align: right; color: var(--muted); font-variant-numeric: tabular-nums; }

  .spark { display: flex; align-items: flex-end; gap: 4px; height: 110px; padding-top: 10px; border-bottom: 1px solid var(--border); }
  .spark-bar {
    flex: 1; min-width: 6px; border-radius: 4px 4px 0 0; background: var(--accent);
    position: relative; transition: opacity 0.15s;
  }
  .spark-bar.warn { background: var(--amber); }
  .spark-bar.err { background: var(--red); }
  .spark-bar:hover { opacity: 0.75; }
  .spark-meta { display: flex; justify-content: space-between; font-size: 11px; color: var(--muted); margin-top: 6px; }

  .timeline { display: flex; flex-direction: column; gap: 12px; }
  .turn {
    background: var(--panel); border: 1px solid var(--border); border-radius: 12px; padding: 14px 16px;
    cursor: pointer; transition: border-color 0.15s, box-shadow 0.15s;
  }
  .turn:hover { border-color: rgba(56,189,248,0.45); }
  .turn.selected { border-color: var(--accent); box-shadow: 0 0 0 1px rgba(56,189,248,0.35); }

  .graph-card { margin-bottom: 18px; }
  .graph-head { display: flex; flex-wrap: wrap; align-items: center; justify-content: space-between; gap: 10px; margin-bottom: 12px; }
  .graph-head h2 { margin: 0; }
  .tabs { display: flex; gap: 6px; }
  .tab-btn { padding: 5px 10px; font-size: 12px; border-radius: 7px; }
  .tab-btn.active { background: var(--panel2); border-color: var(--accent); color: var(--accent); }
  .graph-wrap { width: 100%; overflow-x: auto; background: #0c121e; border: 1px solid var(--border); border-radius: 10px; padding: 10px; }
  .graph-svg { width: 100%; min-width: 880px; height: 390px; display: block; }
  .graph-hint { margin-top: 8px; font-size: 12px; color: var(--muted); display: flex; justify-content: space-between; flex-wrap: wrap; gap: 8px; }
  .tools-grid { display: grid; grid-template-columns: repeat(auto-fill, minmax(260px, 1fr)); gap: 8px; }
  .tool-item { background: #0c121e; border: 1px solid var(--border); border-radius: 8px; padding: 9px 11px; font-size: 12px; }
  .tool-item .tname { font-family: ui-monospace, Consolas, monospace; font-weight: 700; color: var(--purple); }
  .tool-item .targs { font-family: ui-monospace, Consolas, monospace; color: var(--accent); }
  .tool-item .tdesc { color: var(--muted); margin-top: 3px; }
  .turn-head {
    display: flex; flex-wrap: wrap; align-items: center; justify-content: space-between; gap: 8px;
    margin-bottom: 10px; font-size: 12px; color: var(--muted);
  }
  .pills { display: flex; flex-wrap: wrap; align-items: center; gap: 6px; }
  .pill {
    display: inline-flex; align-items: center; gap: 4px;
    padding: 2px 8px; border-radius: 99px; font-size: 11px; font-weight: 600;
    background: var(--panel2); border: 1px solid var(--border); color: var(--text);
    font-family: ui-monospace, Consolas, monospace;
  }
  .pill.ok { color: var(--green); border-color: rgba(52,211,153,0.35); }
  .pill.template { color: var(--accent); border-color: rgba(56,189,248,0.35); }
  .pill.fallback { color: var(--amber); border-color: rgba(251,191,36,0.35); }
  .pill.error { color: var(--red); border-color: rgba(248,113,113,0.45); }
  .pill.tool { color: var(--purple); border-color: rgba(167,139,250,0.4); }
  .pill.node { color: var(--muted); font-weight: 500; }

  .utterance {
    font-size: 16px; font-weight: 600; margin-bottom: 10px; color: #fff;
  }
  .utterance::before { content: "🎤 "; }
  .flow { display: flex; flex-wrap: wrap; align-items: center; gap: 6px; margin-bottom: 10px; font-size: 12px; }
  .arrow-sep { color: var(--muted); }

  .actions { display: flex; flex-direction: column; gap: 6px; }
  .act {
    display: flex; flex-wrap: wrap; align-items: baseline; gap: 8px;
    background: var(--panel2); border-radius: 8px; padding: 7px 10px; font-size: 13px;
  }
  .act-kind {
    font-family: ui-monospace, Consolas, monospace; font-size: 11px; font-weight: 700;
    text-transform: uppercase; padding: 1px 6px; border-radius: 4px;
    background: rgba(56,189,248,0.15); color: var(--accent);
  }
  .act-kind.say { background: rgba(52,211,153,0.15); color: var(--green); }
  .act-kind.confirm { background: rgba(251,191,36,0.18); color: var(--amber); }
  .act-kind.arrow { background: rgba(167,139,250,0.18); color: var(--purple); }
  .act-kind.highlight { background: rgba(248,113,113,0.18); color: var(--red); }

  .err-box {
    margin-top: 8px; padding: 6px 10px; border-radius: 6px; font-size: 12px;
    background: rgba(248,113,113,0.12); color: var(--red); border: 1px solid rgba(248,113,113,0.3);
    font-family: ui-monospace, Consolas, monospace;
  }
  details { margin-top: 8px; }
  summary { cursor: pointer; font-size: 12px; color: var(--muted); user-select: none; }
  pre {
    margin: 6px 0 0; padding: 10px; border-radius: 8px; overflow-x: auto;
    background: #080c13; border: 1px solid var(--border); font-size: 12px; color: #cbd5e1;
  }
  .empty {
    text-align: center; padding: 48px 20px; color: var(--muted);
    background: var(--panel); border: 1px dashed var(--border); border-radius: 12px;
  }
  .empty code {
    display: inline-block; margin-top: 10px; padding: 6px 10px; border-radius: 6px;
    background: #080c13; color: var(--accent); font-size: 12px;
  }
</style>
</head>
<body>
<header>
  <div class="brand">
    <div id="liveDot" class="dot"></div>
    <h1>HoloClassroom Agent Dashboard</h1>
  </div>
  <div class="controls">
    <select id="sidFilter"><option value="">전체 세션</option></select>
    <input id="searchBox" type="search" placeholder="발화 / 도구 / 액션 검색…" />
    <button id="toggleLive">자동 새로고침: ON</button>
    <button id="refreshBtn">새로고침</button>
    <button id="clearBtn" class="danger">로그 비우기</button>
    <a href="/inspect" style="color:var(--purple);text-decoration:none;font-size:13px">점검 이력 →</a>
  </div>
</header>

<main>
  <section class="kpis">
    <div class="kpi"><div class="label">총 대화 턴</div><div class="val" id="kpiTotal">0</div><div class="sub" id="kpiSessions">세션 0개</div></div>
    <div class="kpi"><div class="label">평균 응답 시간</div><div class="val" id="kpiAvgMs">-</div><div class="sub" id="kpiLlmMs">LLM 평균 -</div></div>
    <div class="kpi"><div class="label">도구 호출 비율</div><div class="val" id="kpiToolRate">0%</div><div class="sub">tool_calls 실행 비중</div></div>
    <div class="kpi"><div class="label">폴백 / 오류</div><div class="val" id="kpiErrors">0</div><div class="sub">fallback + error</div></div>
  </section>

  <section class="card graph-card">
    <div class="graph-head">
      <h2>LangGraph 노드 구조</h2>
      <div class="tabs">
        <button class="tab-btn active" data-tab="svg">노드 그래프</button>
        <button class="tab-btn" data-tab="mermaid">Mermaid 코드</button>
        <button class="tab-btn" data-tab="tools" id="toolsTabBtn">연결된 도구</button>
      </div>
    </div>
    <div id="tabSvg">
      <div class="graph-wrap"><svg id="graphSvg" class="graph-svg" viewBox="0 0 1080 390"></svg></div>
      <div class="graph-hint">
        <span id="graphActiveLabel">타임라인에서 대화를 클릭하면 실행 경로가 하이라이트됩니다.</span>
        <span>실선: 고정 엣지 · 점선: 조건부 분기 · 숫자: 누적 통과 횟수</span>
      </div>
    </div>
    <div id="tabMermaid" style="display:none;">
      <div style="display:flex; justify-content:flex-end; margin-bottom:6px;">
        <button id="copyMermaidBtn">Mermaid 복사</button>
      </div>
      <pre id="mermaidCode"></pre>
    </div>
    <div id="tabTools" style="display:none;">
      <div id="toolsGrid" class="tools-grid"></div>
    </div>
  </section>

  <section class="charts">
    <div class="card"><h2>도구별 호출 횟수</h2><div id="toolChart"></div></div>
    <div class="card"><h2>Intent 분포</h2><div id="intentChart"></div></div>
    <div class="card"><h2>최근 응답 시간 (ms)</h2><div id="latencyChart" class="spark"></div><div class="spark-meta"><span>오래됨</span><span>목표 ≤ 3000ms (주황: &gt;3s, 빨강: 오류)</span><span>최신</span></div></div>
  </section>

  <section class="card" style="margin-bottom: 12px; padding: 12px 16px; display:flex; justify-content:space-between; align-items:center;">
    <h2 style="margin:0;">대화 상호작용 타임라인</h2>
    <span id="tracePath" style="font-size:12px; color:var(--muted); font-family:ui-monospace,Consolas,monospace;"></span>
  </section>
  <section id="timeline" class="timeline"></section>
</main>

<script>
let live = true;
let timer = null;
let cachedRows = [];
let graphSpec = null;
let selectedIdx = null;   // index into cachedRows (null = latest)

const esc = (s) => String(s ?? "").replace(/[&<>"']/g, (c) => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));

const NODE_META = {
  __start__: { x: 56,   y: 148, w: 78,  h: 38, rx: 19, title: "START",     sub: "STT 입력" },
  classify:  { x: 192,  y: 148, w: 118, h: 54, rx: 12, title: "classify",  sub: "의도 분류" },
  lookup:    { x: 360,  y: 56,  w: 118, h: 52, rx: 12, title: "lookup",    sub: "DB 조회" },
  llm:       { x: 422,  y: 148, w: 124, h: 54, rx: 12, title: "llm",       sub: "JSON 라우터" },
  guard:     { x: 590,  y: 148, w: 118, h: 54, rx: 12, title: "guard",     sub: "근거 검증" },
  tools:     { x: 752,  y: 148, w: 118, h: 54, rx: 12, title: "tools",     sub: "도구 실행" },
  checklist: { x: 540,  y: 244, w: 126, h: 52, rx: 12, title: "checklist", sub: "점검표 제어" },
  extract:   { x: 392,  y: 334, w: 118, h: 52, rx: 12, title: "extract",   sub: "답변 추출" },
  judge:     { x: 575,  y: 334, w: 118, h: 52, rx: 12, title: "judge",     sub: "규칙 판정" },
  explain:   { x: 752,  y: 334, w: 118, h: 52, rx: 12, title: "explain",   sub: "결과 설명" },
  emit:      { x: 908,  y: 148, w: 108, h: 54, rx: 12, title: "emit",      sub: "액션 출력" },
  __end__:   { x: 1024, y: 148, w: 74,  h: 38, rx: 19, title: "END",       sub: "HoloLens" },
};

const EDGE_LABELS = {
  "classify->lookup":    "DB 조회",
  "classify->llm":       "cmd / chat",
  "classify->emit":      "wake",
  "classify->checklist": "점검표",
  "classify->extract":   "점검 답변",
  "llm->guard":          "tool",
  "llm->emit":           "Say / 무시",
  "guard->tools":        "통과",
  "guard->emit":         "차단",
  "extract->judge":      "판정",
  "extract->explain":    "되묻기",
};

function renderGraph() {
  const svg = document.getElementById("graphSvg");
  if (!graphSpec || !svg) return;

  // Count node visits across all loaded rows
  const hits = {};
  for (const r of cachedRows) {
    for (const n of (r.path || [])) hits[n] = (hits[n] || 0) + 1;
  }

  // Active turn to highlight (selected or latest)
  const activeRow = selectedIdx != null && cachedRows[selectedIdx]
    ? cachedRows[selectedIdx]
    : (cachedRows.length ? cachedRows[cachedRows.length - 1] : null);
  const fullPath = activeRow ? ["__start__", ...(activeRow.path || []), "__end__"] : [];
  const activeNodes = new Set(fullPath);
  const activeEdges = new Set();
  for (let i = 0; i < fullPath.length - 1; i++) {
    activeEdges.add(`${fullPath[i]}->${fullPath[i + 1]}`);
  }

  const labelEl = document.getElementById("graphActiveLabel");
  if (activeRow) {
    const tc = (activeRow.tool_calls || []).map((t) => t.name).join(", ");
    labelEl.textContent = `하이라이트: "${activeRow.text}" (${(activeRow.path || []).join(" → ")}` + (tc ? ` · 도구: ${tc}` : "") + ")";
  } else {
    labelEl.textContent = "타임라인에서 대화를 클릭하면 실행 경로가 하이라이트됩니다.";
  }

  const defs = `
    <defs>
      <marker id="arr" viewBox="0 0 10 10" refX="9" refY="5" markerWidth="6" markerHeight="6" orient="auto-start-reverse">
        <path d="M 0 1 L 10 5 L 0 9 z" fill="#475569"/>
      </marker>
      <marker id="arrActive" viewBox="0 0 10 10" refX="9" refY="5" markerWidth="6" markerHeight="6" orient="auto-start-reverse">
        <path d="M 0 1 L 10 5 L 0 9 z" fill="#38bdf8"/>
      </marker>
    </defs>`;

  function edgePath(sId, tId) {
    const s = NODE_META[sId], t = NODE_META[tId];
    if (!s || !t) return { d: "", lx: 0, ly: 0 };
    if (sId === "classify" && tId === "emit") {
      const x1 = s.x, y1 = s.y - s.h / 2;
      const x2 = t.x, y2 = t.y - t.h / 2;
      return { d: `M ${x1} ${y1} C ${x1} 10, ${x2} 10, ${x2} ${y2}`, lx: 550, ly: 18 };
    }
    if (sId === "classify" && tId === "lookup") {
      const x1 = s.x + s.w / 2, y1 = s.y - 14;
      const x2 = t.x - t.w / 2, y2 = t.y;
      return { d: `M ${x1} ${y1} C ${x1 + 25} ${y1}, ${x2 - 25} ${y2}, ${x2} ${y2}`, lx: (x1 + x2) / 2 - 4, ly: y2 - 12 };
    }
    if (sId === "lookup" && tId === "llm") {
      const x1 = s.x + s.w / 2, y1 = s.y;
      const x2 = t.x - 10, y2 = t.y - t.h / 2;
      return { d: `M ${x1} ${y1} C ${x2} ${y1}, ${x2} ${y2 - 16}, ${x2} ${y2}`, lx: x2 + 12, ly: y1 + 14 };
    }
    if (sId === "llm" && tId === "emit") {
      const x1 = s.x + 20, y1 = s.y - s.h / 2;
      const x2 = t.x - 22, y2 = t.y - t.h / 2;
      return { d: `M ${x1} ${y1} C ${x1 + 30} 58, ${x2 - 30} 58, ${x2} ${y2}`, lx: (x1 + x2) / 2, ly: 62 };
    }
    if (sId === "guard" && tId === "emit") {
      const x1 = s.x + 10, y1 = s.y - s.h / 2;
      const x2 = t.x - 36, y2 = t.y - t.h / 2;
      return { d: `M ${x1} ${y1} C ${x1 + 20} 86, ${x2 - 20} 86, ${x2} ${y2}`, lx: (x1 + x2) / 2, ly: 92 };
    }
    if (sId === "classify" && tId === "checklist") {
      const x1 = s.x + 18, y1 = s.y + s.h / 2;
      const x2 = t.x - t.w / 2, y2 = t.y;
      return { d: `M ${x1} ${y1} C ${x1} ${y2}, ${x2 - 40} ${y2}, ${x2} ${y2}`, lx: x1 + 95, ly: y2 - 9 };
    }
    if (sId === "checklist" && tId === "emit") {
      const x1 = s.x + s.w / 2, y1 = s.y;
      const x2 = t.x - 12, y2 = t.y + t.h / 2;
      return { d: `M ${x1} ${y1} C ${x2} ${y1}, ${x2} ${y2 + 24}, ${x2} ${y2}`, lx: x2 - 26, ly: y1 - 10 };
    }
    if (sId === "classify" && tId === "extract") {
      const x1 = s.x - 12, y1 = s.y + s.h / 2;
      const x2 = t.x - t.w / 2, y2 = t.y;
      return { d: `M ${x1} ${y1} C ${x1} ${y2}, ${x2 - 35} ${y2}, ${x2} ${y2}`, lx: x1 + 65, ly: y2 - 10 };
    }
    if (sId === "extract" && tId === "explain") {
      const x1 = s.x, y1 = s.y + s.h / 2;
      const x2 = t.x, y2 = t.y + t.h / 2;
      return { d: `M ${x1} ${y1} C ${x1} 384, ${x2} 384, ${x2} ${y2}`, lx: (x1 + x2) / 2, ly: 382 };
    }
    if (sId === "extract" && tId === "emit") {
      const x1 = s.x + 28, y1 = s.y - s.h / 2;
      const x2 = t.x - 28, y2 = t.y + t.h / 2;
      return { d: `M ${x1} ${y1} C ${x1 + 40} 290, ${x2 - 20} 290, ${x2} ${y2}`, lx: 0, ly: 0 };
    }
    if (sId === "explain" && tId === "emit") {
      const x1 = s.x + s.w / 2, y1 = s.y;
      const x2 = t.x + 12, y2 = t.y + t.h / 2;
      return { d: `M ${x1} ${y1} C ${x2} ${y1}, ${x2} ${y2 + 30}, ${x2} ${y2}`, lx: 0, ly: 0 };
    }
    const x1 = s.x + s.w / 2, y1 = s.y;
    const x2 = t.x - t.w / 2, y2 = t.y;
    return { d: `M ${x1} ${y1} L ${x2} ${y2}`, lx: (x1 + x2) / 2, ly: (y1 + y2) / 2 - 8 };
  }

  const edgesSvg = (graphSpec.edges || []).map((e) => {
    const key = `${e.source}->${e.target}`;
    const active = activeEdges.has(key);
    const { d, lx, ly } = edgePath(e.source, e.target);
    if (!d) return "";
    const stroke = active ? "#38bdf8" : "#475569";
    const width = active ? 2.6 : 1.5;
    const dash = e.conditional ? 'stroke-dasharray="5 4"' : "";
    const lbl = EDGE_LABELS[key] || "";
    return `
      <path d="${d}" fill="none" stroke="${stroke}" stroke-width="${width}" ${dash} marker-end="url(#${active ? "arrActive" : "arr"})"/>
      ${lbl ? `<text x="${lx}" y="${ly}" text-anchor="middle" fill="${active ? "#38bdf8" : "#8ea0bc"}" font-size="11" font-family="ui-monospace,Consolas,monospace">${esc(lbl)}</text>` : ""}
    `;
  }).join("");

  const nodesSvg = (graphSpec.nodes || []).map((id) => {
    const m = NODE_META[id];
    if (!m) return "";
    const active = activeNodes.has(id);
    const isEnd = id === "__start__" || id === "__end__";
    const fill = active ? (id === "tools" ? "#261b47" : "#122b3e") : (isEnd ? "#111827" : "#162033");
    const stroke = active ? (id === "tools" ? "#a78bfa" : "#38bdf8") : "#334155";
    const count = hits[id];
    const badge = (!isEnd && count != null)
      ? `<g transform="translate(${m.x + m.w / 2 - 14}, ${m.y - m.h / 2 - 8})">
           <rect x="-12" y="-8" width="28" height="16" rx="8" fill="${active ? "#38bdf8" : "#1e293b"}" stroke="#0b0f17" stroke-width="1.5"/>
           <text x="2" y="4" text-anchor="middle" fill="${active ? "#0b0f17" : "#cbd5e1"}" font-size="10" font-weight="700" font-family="ui-monospace,Consolas,monospace">${count}</text>
         </g>` : "";
    return `
      <g>
        <rect x="${m.x - m.w / 2}" y="${m.y - m.h / 2}" width="${m.w}" height="${m.h}" rx="${m.rx}" fill="${fill}" stroke="${stroke}" stroke-width="${active ? 2.2 : 1.4}"/>
        <text x="${m.x}" y="${isEnd ? m.y + 4 : m.y - 3}" text-anchor="middle" fill="${active ? "#fff" : "#e6edf7"}" font-size="13" font-weight="700" font-family="ui-monospace,Consolas,monospace">${esc(m.title)}</text>
        ${isEnd ? "" : `<text x="${m.x}" y="${m.y + 15}" text-anchor="middle" fill="${active ? "#93c5fd" : "#8ea0bc"}" font-size="11">${esc(m.sub)}</text>`}
        ${badge}
      </g>`;
  }).join("");

  svg.innerHTML = defs + edgesSvg + nodesSvg;
}

async function fetchGraph() {
  try {
    const res = await fetch("/api/graph");
    graphSpec = await res.json();
    document.getElementById("mermaidCode").textContent = graphSpec.mermaid || "(Mermaid 정보 없음)";
    const tools = graphSpec.tools || [];
    document.getElementById("toolsTabBtn").textContent = `연결된 도구 (${tools.length})`;
    document.getElementById("toolsGrid").innerHTML = tools.map((t) => `
      <div class="tool-item">
        <div><span class="tname">${esc(t.name)}</span><span class="targs">(${esc((t.args || []).join(", "))})</span></div>
        <div class="tdesc">${esc(t.description)}</div>
      </div>
    `).join("") || '<div style="color:var(--muted);font-size:13px;">도구 정보 없음</div>';
    renderGraph();
  } catch (e) {
    console.error("graph fetch failed", e);
  }
}

function renderBars(el, pairs, cls = "") {
  if (!pairs || !pairs.length) {
    el.innerHTML = '<div style="color:var(--muted);font-size:13px;">데이터 없음</div>';
    return;
  }
  const max = Math.max(...pairs.map((p) => p[1]), 1);
  el.innerHTML = pairs.map(([name, count]) => `
    <div class="bar-row">
      <div class="bar-name" title="${esc(name)}">${esc(name)}</div>
      <div class="bar-track"><div class="bar-fill ${cls}" style="width:${(count / max * 100).toFixed(1)}%"></div></div>
      <div class="bar-val">${count}</div>
    </div>
  `).join("");
}

function renderLatency(el, items) {
  if (!items || !items.length) {
    el.innerHTML = '<div style="color:var(--muted);font-size:13px;align-self:center;width:100%;text-align:center;">데이터 없음</div>';
    return;
  }
  const max = Math.max(...items.map((x) => x.total_ms || 0), 100);
  el.innerHTML = items.map((x) => {
    const h = Math.max(6, Math.round((x.total_ms || 0) / max * 96));
    const cls = x.status === "error" ? "err" : ((x.total_ms || 0) > 3000 ? "warn" : "");
    const title = `${x.ts}\n${x.text}\ntotal: ${x.total_ms}ms` + (x.llm_ms != null ? ` (llm: ${x.llm_ms}ms)` : "");
    return `<div class="spark-bar ${cls}" style="height:${h}px" title="${esc(title)}"></div>`;
  }).join("");
}

function describeAction(a) {
  const k = a.kind || "unknown";
  if (k === "say") return esc(a.text || "");
  if (k === "arrow") return a.to ? `목적지 <b>${esc(a.to)}</b> (경유점 ${(a.path || []).length}개)` : "길 안내 화살표 끄기";
  if (k === "card") return `<b>${esc(a.title || "")}</b> — ${esc((a.lines || []).join(" · "))}`;
  if (k === "confirm") return `<b>${esc(a.question || "")}</b> (id: ${esc(a.confirmId || "")})`;
  if (k === "highlight") return `${esc(a.objectId || "")} (${esc(a.color || "teal")})`;
  if (k === "status") return `${esc(a.objectId || "")} → ${esc(a.state || "")}`;
  if (k === "ghost") return `${esc(a.assetId || "")} @ ${esc(a.at || "")}`;
  if (k === "move") return `${esc(a.assetId || "")} → ${esc(a.toSlot || "")}`;
  return esc(JSON.stringify(a));
}

function renderTimeline(rows) {
  const q = document.getElementById("searchBox").value.trim().toLowerCase();
  const indexed = rows.map((r, idx) => ({ r, idx })).filter(({ r }) => {
    if (!q) return true;
    return JSON.stringify(r).toLowerCase().includes(q);
  }).reverse();

  const el = document.getElementById("timeline");
  if (!indexed.length) {
    el.innerHTML = `
      <div class="empty">
        <div>아직 기록된 에이전트 대화가 없습니다.</div>
        <div>서버를 <code>--agent langgraph</code>로 실행하고 발화를 보내면 실시간으로 표시됩니다.</div>
        <code>.venv\\Scripts\\python -m server.app --agent langgraph --llm ollama:exaone3.5:7.8b</code>
      </div>`;
    return;
  }

  const activeIdx = selectedIdx != null ? selectedIdx : (rows.length - 1);
  el.innerHTML = indexed.map(({ r, idx }) => {
    const flow = (r.path || []).map((n) => `<span class="pill node">${esc(n)}</span>`).join('<span class="arrow-sep">→</span>');
    const tools = (r.tool_calls || []).map((tc) => {
      const args = Object.entries(tc.args || {}).map(([k, v]) => `${k}=${JSON.stringify(v)}`).join(", ");
      return `<span class="pill tool">⚙ ${esc(tc.name)}(${esc(args)})</span>`;
    }).join("");
    const blocked = (r.blocked || []).map((b) => `<span class="pill fallback">🛡 차단: ${esc(b.name)} (${esc(b.why)})</span>`).join("");
    const verdicts = (r.verdicts || []).map((v) => {
      const cls = v.grade === "위험" ? "error" : (v.grade === "정상" ? "ok" : "fallback");
      return `<span class="pill ${cls}">📋 ${esc(v.item)}: ${esc(v.grade)}</span>`;
    }).join("");
    const extras = [tools, blocked, verdicts].filter(Boolean).join("");
    const acts = (r.actions || []).map((a) => `
      <div class="act">
        <span class="act-kind ${esc(a.kind || "")}">${esc(a.kind || "action")}</span>
        <span>${describeAction(a)}</span>
      </div>`).join("");
    const st = r.status || "ok";
    const msText = r.llm_ms != null ? `${r.total_ms}ms (LLM ${r.llm_ms}ms)` : `${r.total_ms}ms`;
    const errHtml = r.error ? `<div class="err-box">${esc(r.error)}</div>` : "";
    return `
      <article class="turn${idx === activeIdx ? " selected" : ""}" data-idx="${idx}">
        <div class="turn-head">
          <div class="pills">
            <span>${esc(r.ts || "")}</span>
            <span class="pill">sid:${esc((r.sid || "").slice(0, 8))}</span>
            ${r.room ? `<span class="pill">${esc(r.room)}</span>` : ""}
            ${r.focus ? `<span class="pill">focus:${esc(r.focus)}</span>` : ""}
          </div>
          <div class="pills">
            <span class="pill">${esc(r.intent || "-")}</span>
            <span class="pill ${esc(st)}">${esc(st)}</span>
            <span class="pill">${esc(msText)}</span>
          </div>
        </div>
        <div class="utterance">${esc(r.text || "")}</div>
        <div class="flow">${flow}${extras ? '<span class="arrow-sep">|</span>' + extras : ""}</div>
        <div class="actions">${acts}</div>
        ${errHtml}
        <details><summary>원본 JSON 보기</summary><pre>${esc(JSON.stringify(r, null, 2))}</pre></details>
      </article>`;
  }).join("");

  el.querySelectorAll(".turn").forEach((card) => {
    card.addEventListener("click", (ev) => {
      if (ev.target.closest("details")) return;
      selectedIdx = Number(card.dataset.idx);
      renderGraph();
      renderTimeline(cachedRows);
    });
  });
}

async function fetchData() {
  const sid = document.getElementById("sidFilter").value;
  const qs = sid ? `?sid=${encodeURIComponent(sid)}` : "";
  try {
    const res = await fetch(`/api/traces${qs}`);
    const data = await res.json();
    cachedRows = data.rows || [];
    const s = data.summary || {};

    document.getElementById("tracePath").textContent = data.trace_path || "";
    document.getElementById("kpiTotal").textContent = s.total ?? 0;
    document.getElementById("kpiSessions").textContent = `세션 ${(s.sessions || []).length}개`;
    document.getElementById("kpiAvgMs").textContent = s.total ? `${s.avg_ms} ms` : "-";
    document.getElementById("kpiLlmMs").textContent = s.avg_llm_ms ? `LLM 평균 ${s.avg_llm_ms} ms` : "LLM 호출 없음";
    document.getElementById("kpiToolRate").textContent = `${s.tool_rate ?? 0}%`;
    document.getElementById("kpiErrors").textContent = s.errors ?? 0;

    // Preserve session filter dropdown options
    const sel = document.getElementById("sidFilter");
    const cur = sel.value;
    const allSids = data.all_sessions || s.sessions || [];
    sel.innerHTML = '<option value="">전체 세션</option>' +
      allSids.map((id) => `<option value="${esc(id)}"${id === cur ? " selected" : ""}>${esc(id.slice(0, 8))}…</option>`).join("");

    renderBars(document.getElementById("toolChart"), s.tools);
    renderBars(document.getElementById("intentChart"), s.intents, "intent");
    renderLatency(document.getElementById("latencyChart"), s.latencies);
    if (selectedIdx != null && selectedIdx >= cachedRows.length) selectedIdx = null;
    renderGraph();
    renderTimeline(cachedRows);
  } catch (e) {
    console.error("fetch failed", e);
  }
}

document.querySelectorAll(".tab-btn").forEach((btn) => {
  btn.addEventListener("click", () => {
    document.querySelectorAll(".tab-btn").forEach((b) => b.classList.remove("active"));
    btn.classList.add("active");
    const t = btn.dataset.tab;
    document.getElementById("tabSvg").style.display = t === "svg" ? "" : "none";
    document.getElementById("tabMermaid").style.display = t === "mermaid" ? "" : "none";
    document.getElementById("tabTools").style.display = t === "tools" ? "" : "none";
  });
});
document.getElementById("copyMermaidBtn").addEventListener("click", async () => {
  try {
    await navigator.clipboard.writeText(document.getElementById("mermaidCode").textContent);
    document.getElementById("copyMermaidBtn").textContent = "복사됨!";
    setTimeout(() => { document.getElementById("copyMermaidBtn").textContent = "Mermaid 복사"; }, 1200);
  } catch (_) {}
});

document.getElementById("sidFilter").addEventListener("change", () => { selectedIdx = null; fetchData(); });
document.getElementById("searchBox").addEventListener("input", () => renderTimeline(cachedRows));
document.getElementById("refreshBtn").addEventListener("click", fetchData);
document.getElementById("toggleLive").addEventListener("click", (e) => {
  live = !live;
  e.target.textContent = `자동 새로고침: ${live ? "ON" : "OFF"}`;
  document.getElementById("liveDot").classList.toggle("paused", !live);
});
document.getElementById("clearBtn").addEventListener("click", async () => {
  if (!confirm("기록된 에이전트 로그를 모두 비울까요?")) return;
  selectedIdx = null;
  await fetch("/api/clear", { method: "POST" });
  fetchData();
});

fetchGraph();
fetchData();
timer = setInterval(() => { if (live) fetchData(); }, 2000);
</script>
</body>
</html>
"""


def make_handler(trace_path: Path, graph_spec: Optional[dict] = None, db_path: Path = DEFAULT_DB):
    from tools import checklist_report, inspect_view
    cached_graph = graph_spec if graph_spec is not None else inspect_graph()

    class DashboardHandler(BaseHTTPRequestHandler):
        def log_message(self, fmt, *args):
            pass

        def _send(self, code: int, body: bytes, ctype: str):
            self.send_response(code)
            self.send_header("Content-Type", ctype)
            self.send_header("Content-Length", str(len(body)))
            self.send_header("Cache-Control", "no-store")
            self.end_headers()
            self.wfile.write(body)

        def do_GET(self):
            parsed = urlparse(self.path)
            if parsed.path in ("/", "/index.html"):
                self._send(200, HTML_PAGE.encode("utf-8"), "text/html; charset=utf-8")
                return
            if parsed.path == "/inspect":                      # 점검 이력 (tools/inspect_view.py)
                self._send(200, inspect_view.page(), "text/html; charset=utf-8")
                return
            if parsed.path == "/report":                         # 점검 보고서 (A4, 브라우저에서 PDF로 저장)
                day = (parse_qs(parsed.query).get("date") or [None])[0]
                self._send(200, checklist_report.page(db_path, day), "text/html; charset=utf-8")
                return
            if parsed.path == "/api/pose":                       # 안경 위치 (층 도면)
                self._send(200, inspect_view.pose_api(), "application/json; charset=utf-8")
                return
            if parsed.path == "/api/commands":                   # 명령어
                self._send(200, inspect_view.commands_api(), "application/json; charset=utf-8")
                return
            if parsed.path == "/api/commands/test":
                text = (parse_qs(parsed.query).get("text") or [""])[0]
                self._send(200, inspect_view.try_command(text), "application/json; charset=utf-8")
                return
            if parsed.path == "/api/checklists":                 # 점검표 등록
                self._send(200, inspect_view.checklists_api(), "application/json; charset=utf-8")
                return
            if parsed.path == "/api/inspect":
                self._send(200, inspect_view.api(db_path), "application/json; charset=utf-8")
                return
            if parsed.path == "/api/graph":
                self._send(200, json.dumps(cached_graph, ensure_ascii=False).encode("utf-8"),
                           "application/json; charset=utf-8")
                return
            if parsed.path == "/api/traces":
                q = parse_qs(parsed.query)
                sid = (q.get("sid") or [None])[0] or None
                limit = int((q.get("limit") or ["300"])[0])
                all_rows = load_traces(trace_path, limit=limit)
                rows = [r for r in all_rows if r.get("sid") == sid] if sid else all_rows
                all_sessions = summarize_traces(all_rows)["sessions"]
                payload = {
                    "trace_path": str(trace_path),
                    "rows": rows,
                    "summary": summarize_traces(rows),
                    "all_sessions": all_sessions,
                }
                self._send(200, json.dumps(payload, ensure_ascii=False).encode("utf-8"),
                           "application/json; charset=utf-8")
                return
            self._send(404, b"Not Found", "text/plain; charset=utf-8")

        def _body(self) -> dict:
            n = int(self.headers.get("Content-Length") or 0)
            body = json.loads(self.rfile.read(n).decode("utf-8")) if n else {}
            return body if isinstance(body, dict) else {}

        def do_POST(self):
            save = {"/api/commands": inspect_view.save_commands,              # 명령어
                    "/api/checklists": inspect_view.save_checklist}.get(urlparse(self.path).path)   # 점검표 등록
            if save is not None:
                try:
                    out = save(self._body())
                except ValueError:
                    out = {"error": "JSON이 아니에요"}
                self._send(200 if out.get("ok") else 400, json.dumps(out, ensure_ascii=False).encode("utf-8"),
                           "application/json; charset=utf-8")
                return
            if urlparse(self.path).path == "/api/clear":
                if trace_path.exists():
                    trace_path.write_text("", encoding="utf-8")
                self._send(200, b'{"ok":true}', "application/json; charset=utf-8")
                return
            self._send(404, b"Not Found", "text/plain; charset=utf-8")

    return DashboardHandler


def main() -> None:
    p = argparse.ArgumentParser(description="HoloClassroom LangGraph agent local dashboard")
    p.add_argument("--host", default="127.0.0.1")
    p.add_argument("--port", type=int, default=8766)
    p.add_argument("--trace", default=os.getenv("HC_AGENT_TRACE") or str(DEFAULT_TRACE),
                   help="JSONL trace file path (default: data/agent_trace.jsonl)")
    p.add_argument("--db", default=os.getenv("HC_DB") or str(DEFAULT_DB),
                   help="room SQLite for the 점검 이력 page (/inspect), default data/301.objects.db")
    p.add_argument("--open", action="store_true", help="open browser automatically")
    a = p.parse_args()
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    trace_path = Path(a.trace).resolve()
    server = ThreadingHTTPServer((a.host, a.port), make_handler(trace_path, db_path=Path(a.db).resolve()))
    url = f"http://{a.host}:{a.port}"
    print(f"HoloClassroom Agent Dashboard: {url}")
    print(f"Reading trace log: {trace_path}")
    print(f"점검 이력: {url}/inspect  (DB {Path(a.db).resolve()})")
    print("Press Ctrl+C to stop.")
    if a.open:
        webbrowser.open(url)
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        server.server_close()


if __name__ == "__main__":
    main()
