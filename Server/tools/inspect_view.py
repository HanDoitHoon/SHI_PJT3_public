"""점검 이력 화면: the 선주 / manager view of what the glasses recorded.

Reads the room's SQLite (the same file the server writes) read-only and serves it through
tools.agent_dashboard at /inspect:
  - 마감 점검 이력: every checklist run, item by item (grade per run), with trend warnings
    (the same item at 주의 or worse in the last runs, or a grade that got worse).

    .venv\\Scripts\\python -m tools.agent_dashboard --db data/301.objects.db     -> http://127.0.0.1:8766/inspect
    .venv\\Scripts\\python -m tools.inspect_view --demo data/demo_inspect.db     (sample data, to try the page)
"""
from __future__ import annotations

import argparse
import json
import random
import sqlite3
import time
from pathlib import Path
from typing import Optional

from server.memo import recent as recent_memos

ROOT = Path(__file__).resolve().parents[1]
CHECKLISTS = ROOT / "checklists"
FLOORS = ROOT / "fixtures" / "floors.json"          # rooms of 3F/4F on jun's map (px), exported from Unity
DEFAULT_DB = ROOT / "data" / "301.objects.db"

RANK = {"정상": 0, "확인 필요": 1, "주의": 2, "위험": 3}
SKIPPED = "건너뜀"
STREAK = 3                        # this many runs in a row at 주의 or worse -> warning


def _checklists() -> dict[str, dict]:
    out = {}
    for p in sorted(CHECKLISTS.glob("*.json")):
        try:
            d = json.loads(p.read_text(encoding="utf-8"))
            out[d["id"]] = {"title": d["title"], "room": d.get("room"),
                            "items": [{"id": i["id"], "name": i["name"], "action": i.get("action", {}),
                                       "spot": i.get("spot")} for i in d["items"]]}
        except (OSError, KeyError, ValueError):
            continue
    return out


def _floors() -> dict:
    try:
        return json.loads(FLOORS.read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return {}


# ---------------------------------------------------------------- 점검표 등록 (web editor)
DEVICE_CHECKLISTS = ROOT.parent / "Assets" / "Classroom" / "Resources" / "Checklists"   # the glasses' built-in copy
ROOM_OBJECTS = {"301호": ROOT.parent / "Assets" / "Classroom" / "Resources" / "TwinMap" / "301.objects.json"}
ID_RE = __import__("re").compile(r"^[a-z][a-z0-9_]{1,40}$")
# a new item has no word table yet: these cover plain answers; the LLM reads the rest
DEFAULT_STATES = [
    {"name": "이상", "grade": "주의",
     "say": ["이상\\s*(있|해|함)", "고장", "문제\\s*(있|가|생)", "안\\s*(돼|됨|되)", "망가", "깨(졌|짐|진)", "새(요|고|네|는)"]},
    {"name": "정상", "grade": "정상",
     "say": ["정상", "괜찮", "이상\\s*(없|무)", "문제\\s*없", "잘\\s*(돼|됨|되)", "확인했", "됐어"]},
]


def checklists_api() -> bytes:
    """Every checklist file, as it is (the page keeps the parts it does not edit), the rooms and 301호's objects."""
    lists = []
    for f in sorted(CHECKLISTS.glob("*.json")):
        try:
            lists.append(json.loads(f.read_text(encoding="utf-8")))
        except (OSError, ValueError):
            continue
    rooms = {}
    for name, f in ROOM_OBJECTS.items():
        try:
            d = json.loads(f.read_text(encoding="utf-8"))
            rooms[name] = [{"type": o["type"], "x": o["position"]["x"], "z": o["position"]["z"],
                            "w": o["size"]["x"], "d": o["size"]["z"], "rot": o.get("rotationY", 0)}
                           for o in d["objects"] if o["type"] in ("WALL", "DESK", "DOOR", "WINDOW", "BOARD")]
        except (OSError, ValueError, KeyError):
            continue
    return json.dumps({"checklists": lists, "floors": _floors(), "rooms": rooms}, ensure_ascii=False).encode("utf-8")


def save_checklist(d: dict) -> dict:
    """Check and write one checklist (server copy and the glasses' built-in copy). {"ok"} or {"error"}."""
    from server.checklist import Checklist
    cid = str(d.get("id") or "")
    if not ID_RE.match(cid):
        return {"error": "점검표 ID는 영어 소문자·숫자·_ 로 (예: room_302)"}
    if not str(d.get("title") or "").strip():
        return {"error": "제목을 넣어 주세요"}
    items = d.get("items") or []
    if not items:
        return {"error": "항목이 하나는 있어야 해요"}
    seen = set()
    for i, it in enumerate(items, 1):
        it["name"] = str(it.get("name") or "").strip()
        it["ask"] = str(it.get("ask") or "").strip()
        if not it["name"] or not it["ask"]:
            return {"error": f"{i}번 항목: 이름과 질문을 넣어 주세요"}
        if not it.get("id"):
            n = 1
            while f"item{n}" in seen or any(x.get("id") == f"item{n}" for x in items):
                n += 1
            it["id"] = f"item{n}"
        if it["id"] in seen:
            return {"error": f"항목 ID가 겹쳐요: {it['id']}"}
        seen.add(it["id"])
        it["aliases"] = [a.strip() for a in it.get("aliases") or [] if a and a.strip()] or [it["name"]]
        if not it.get("states"):
            it["states"] = json.loads(json.dumps(DEFAULT_STATES))
        if not it.get("spot"):
            it.pop("spot", None)
        it["action"] = {k: v for k, v in (it.get("action") or {}).items() if v}
    spots = [sp for sp in d.get("spots") or [] if str(sp.get("name") or "").strip()]
    names = {sp["name"] for sp in spots}
    for it in items:
        if it.get("spot") and it["spot"] not in names:
            return {"error": f"{it['name']}: 없는 위치 '{it['spot']}'"}
    order = ["id", "title", "room", "about", "spots", "items"]
    out = {k: d[k] for k in order if d.get(k) not in (None, "", [])}
    out["spots"] = spots
    out["items"] = items
    out.update({k: v for k, v in d.items() if k not in out and k not in order})
    text = json.dumps(out, indent=1, ensure_ascii=False) + "\n"
    tmp = CHECKLISTS / f".{cid}.json.tmp"
    try:
        tmp.write_text(text, encoding="utf-8", newline="\n")
        Checklist.load(tmp)                                    # the server must be able to read it
    except Exception as e:                                     # noqa: BLE001
        tmp.unlink(missing_ok=True)
        return {"error": f"저장 못 했어요: {e}"}
    tmp.replace(CHECKLISTS / f"{cid}.json")
    if DEVICE_CHECKLISTS.is_dir():
        (DEVICE_CHECKLISTS / f"{cid}.json").write_text(text, encoding="utf-8", newline="\n")
    return {"ok": True, "id": cid, "items": len(items)}


# ---------------------------------------------------------------- 명령어 (rules/commands.json)
ACTION_KO = {"say": "문장 말하기", "go": "길 안내", "checklist": "점검표 시작", "lang": "언어 바꾸기"}


POSE = ROOT / "data" / "pose.json"                 # the glasses' last pose (server/app.py writes it)
POSE_FRESH_S = 5.0


def pose_api() -> bytes:
    """Where the glasses are now: {floor, x, y, heading, room, t} on the map, or {} when none is fresh."""
    try:
        p = json.loads(POSE.read_text(encoding="utf-8"))
    except (OSError, ValueError):
        return b"{}"
    if time.time() - float(p.get("t", 0)) > POSE_FRESH_S:
        return b"{}"
    return json.dumps(p, ensure_ascii=False).encode("utf-8")


def commands_api() -> bytes:
    from server import fastpath
    try:
        doc = json.loads(fastpath.COMMANDS.read_text(encoding="utf-8"))
    except (OSError, ValueError) as e:
        doc = {"commands": [], "error": str(e)}
    builtin = sorted(fastpath.HANDLERS)
    lists = [{"id": k, "title": v["title"], "room": v["room"]} for k, v in _checklists().items()]
    return json.dumps({"doc": doc, "builtin": builtin, "actions": ACTION_KO, "checklists": lists},
                      ensure_ascii=False).encode("utf-8")


def save_commands(doc: dict) -> dict:
    """Check and write the command list. Built-in actions keep their code; fixed ones keep their pattern."""
    import re as _re
    from server import fastpath
    try:
        old = {c["id"]: c for c in json.loads(fastpath.COMMANDS.read_text(encoding="utf-8"))["commands"]}
    except (OSError, ValueError, KeyError):
        old = {}
    cmds, ids = [], set()
    for i, c in enumerate(doc.get("commands") or [], 1):
        cid = str(c.get("id") or "").strip()
        name = str(c.get("name") or "").strip()
        act = c.get("action")
        if not cid or cid in ids:
            return {"error": f"{i}번: ID가 비었거나 겹쳐요"}
        ids.add(cid)
        if not name:
            return {"error": f"{i}번: 이름을 넣어 주세요"}
        if act not in fastpath.HANDLERS and act not in fastpath.ARG_ACTIONS and act != "checklist":
            return {"error": f"{name}: 모르는 동작 '{act}'"}
        if cid in old and old[cid].get("fixed"):
            c = {**old[cid], "off": bool(c.get("off"))}      # only on/off for these
        phrases = [str(x).strip() for x in c.get("phrases") or [] if str(x).strip()]
        patterns = [str(x) for x in c.get("patterns") or [] if str(x).strip()]
        for pat in patterns:
            try:
                _re.compile(pat)
            except _re.error as e:
                return {"error": f"{name}: 정규식 오류 ({e})"}
        if not phrases and not patterns and not c.get("fixed"):
            return {"error": f"{name}: 말을 하나는 넣어 주세요"}
        if act in ("say", "go") and not str(c.get("arg") or "").strip():
            return {"error": f"{name}: {'말할 문장' if act == 'say' else '갈 곳'}을 넣어 주세요"}
        if act == "checklist" and c.get("arg") and not (CHECKLISTS / f"{c['arg']}.json").exists():
            return {"error": f"{name}: 없는 점검표 '{c['arg']}'"}
        out = {"id": cid, "name": name, "action": act}
        if act in fastpath.ARG_ACTIONS or act == "checklist":
            out["arg"] = str(c.get("arg") or "").strip()
        out.update(phrases=phrases, patterns=patterns, examples=c.get("examples") or [])
        if c.get("fixed"):
            out["fixed"] = True
        if c.get("off"):
            out["off"] = True
        cmds.append(out)
    if not cmds:
        return {"error": "명령이 하나도 없어요"}
    base = {k: v for k, v in (json.loads(fastpath.COMMANDS.read_text(encoding="utf-8")) if fastpath.COMMANDS.exists()
                                else {}).items() if k != "commands"}
    text = json.dumps({**base, "commands": cmds}, indent=1, ensure_ascii=False) + "\n"
    tmp = fastpath.COMMANDS.with_suffix(".json.tmp")
    tmp.write_text(text, encoding="utf-8", newline="\n")
    tmp.replace(fastpath.COMMANDS)
    return {"ok": True, "count": len(cmds)}


def try_command(text: str) -> bytes:
    """Which command an utterance would run (the first match), for the page's 시험 box."""
    from server import fastpath
    out = {"text": text, "hit": None}
    cl = fastpath.checklist_start(text)
    hit = fastpath.match(text)
    try:
        cmds = {c["id"]: c for c in json.loads(fastpath.COMMANDS.read_text(encoding="utf-8"))["commands"]}
    except (OSError, ValueError, KeyError):
        cmds = {}
    if cl is not None:
        c = next((c for c in cmds.values() if c.get("action") == "checklist" and (c.get("arg") or "") == cl), None)
        out["hit"] = {"id": c["id"] if c else "checklist", "name": c["name"] if c else "점검표 시작"}
    elif hit:
        c = cmds.get(hit[0], {})
        out["hit"] = {"id": hit[0], "name": c.get("name", hit[0])}
        if hit[0] == "nav_go":
            out["detail"] = "갈 곳: " + fastpath.destination(text)
    return json.dumps(out, ensure_ascii=False).encode("utf-8")


def _tables(conn: sqlite3.Connection) -> set[str]:
    return {r[0] for r in conn.execute("SELECT name FROM sqlite_master WHERE type='table'")}


def _alerts(cl: dict, runs: list[dict]) -> list[dict]:
    """Trend warnings over the finished-or-answered runs, newest last."""
    out = []
    for it in cl["items"]:
        seq = [r["results"][it["id"]]["grade"] for r in runs
               if it["id"] in r["results"] and r["results"][it["id"]]["grade"] != SKIPPED]
        if not seq:
            continue
        tail = 0
        for g in reversed(seq):
            if RANK.get(g, 0) >= RANK["주의"]:
                tail += 1
            else:
                break
        last = seq[-1]
        if tail >= STREAK:
            out.append({"item": it["name"], "grade": last, "kind": "streak",
                        "text": f"{tail}회 연속 {last} 이상", "action": it["action"].get(last, "")})
        elif len(seq) >= 2 and RANK.get(last, 0) > RANK.get(seq[-2], 0) and RANK.get(last, 0) >= RANK["주의"]:
            out.append({"item": it["name"], "grade": last, "kind": "worse",
                        "text": f"{seq[-2]} → {last} 악화", "action": it["action"].get(last, "")})
    out.sort(key=lambda a: -RANK.get(a["grade"], 0))
    return out


def load(db_path: Path, max_runs: int = 30) -> dict:
    if not db_path.exists():
        return {"db": str(db_path), "error": "DB 파일이 없어요", "checklists": [],
                "floors": _floors(), "plans": []}
    conn = sqlite3.connect(f"file:{db_path.as_posix()}?mode=ro", uri=True)
    conn.row_factory = sqlite3.Row
    try:
        tables = _tables(conn)
        defs = _checklists()
        lists = []
        if {"checklist_runs", "checklist_readings"} <= tables:
            # one table per room: the same checklist is kept apart room by room
            by_room = "room" in [r[1] for r in conn.execute("PRAGMA table_info(checklist_runs)")]
            pairs = conn.execute("SELECT DISTINCT checklist, room FROM checklist_runs ORDER BY room" if by_room
                                 else "SELECT DISTINCT checklist, '' FROM checklist_runs").fetchall()
            for cid, room in pairs:
                cl = defs.get(cid, {"title": cid, "items": []})
                rows = conn.execute("SELECT * FROM checklist_runs WHERE checklist=? AND room=? ORDER BY id DESC LIMIT ?"
                                    if by_room else "SELECT * FROM checklist_runs WHERE checklist=? AND ?='' "
                                    "ORDER BY id DESC LIMIT ?", (cid, room, max_runs)).fetchall()
                runs = []
                for run in reversed(rows):
                    res = {}
                    for r in conn.execute("SELECT * FROM checklist_readings WHERE run=? ORDER BY id", (run["id"],)):
                        res[r["item"]] = {"grade": r["grade"], "measured": r["measured"], "said": r["said"],
                                          "state": r["state"], "ts": r["ts"]}
                    if not res:
                        continue
                    graded = [v["grade"] for v in res.values() if v["grade"] in RANK]
                    counts = {g: sum(1 for v in res.values() if v["grade"] == g) for g in (*RANK, SKIPPED)}
                    runs.append({"id": run["id"], "ts": run["ts"], "finished": run["finished"], "results": res,
                                 "counts": counts, "worst": max(graded, key=RANK.get) if graded else None})
                known = {i["id"] for i in cl["items"]}
                extra = [{"id": k, "name": k, "action": {}} for r in runs for k in r["results"] if k not in known]
                items = cl["items"] + list({e["id"]: e for e in extra}.values())
                base = cl["title"]
                cl = {"title": f"{room} · {base}" if room else base, "items": items}
                lists.append({"id": f"{cid}@{room}" if room else cid, "checklist": cid, "room": room, "base": base,
                              "title": cl["title"],
                              "items": [{"id": i["id"], "name": i["name"], "action": i.get("action", {})} for i in items],
                              "runs": runs, "alerts": _alerts(cl, runs)})
        plans = [{"id": k, "title": v["title"], "room": v["room"],
                  "items": [{"id": i["id"], "name": i["name"], "spot": i["spot"]} for i in v["items"]]}
                 for k, v in defs.items() if v.get("room")]
        return {"db": str(db_path), "now": time.time(), "streak": STREAK, "checklists": lists, "memos": recent_memos(conn),
                "floors": _floors(), "plans": plans}
    finally:
        conn.close()


# ---------------------------------------------------------------- sample data
def seed_demo(path: Path, days: int = 10) -> None:
    """A separate DB with made-up runs, only to see the page (marked 예시 in the page)."""
    from server.checklist import Checklist, Store, judge, parse
    if path.exists():
        path.unlink()
    conn = sqlite3.connect(path)
    conn.execute("CREATE TABLE demo(note TEXT)")
    conn.execute("INSERT INTO demo VALUES('예시 데이터')")
    store = Store(conn)
    cl = Checklist.load()
    rnd = random.Random(7)
    answers = {"pc": ["꺼졌어", "꺼졌어", "켜져 있어"], "projector": ["꺼졌어", "꺼졌어", "켜져 있어"],
               "aircon": ["꺼졌어"], "power_strip": ["껐고 뽑았어", "껐고 뽑았어", "켜져 있어"],
               "window": ["닫고 잠갔어"], "people": ["없어"], "lights": ["꺼졌어"], "door": ["잠갔어"]}
    start = time.time() - days * 86400
    for d in range(days):
        ts = start + d * 86400 + 18 * 3600
        run = store.start(cl.id, ts=ts)
        for k, it in enumerate(cl.items):
            said = rnd.choice(answers.get(it.id, ["정상"]))
            if it.id == "power_strip" and d >= days - 3:
                said = "켜져 있어"                     # a streak, to show the warning
            if it.id == "window" and d == days - 1:
                said = "열려 있어"                     # got worse today
            reads = [r for r in parse(cl, f"{it.name} {said}", it) if r.item == it.id and r.heard]
            if reads:
                v = judge(it, reads[0], store.history(it.id, run))
                store.record(run, v, said, ts=ts + k * 30)
        store.finish(run)
    conn.close()


def main() -> None:
    p = argparse.ArgumentParser(description="점검 이력 데이터 (JSON) / 예시 DB 만들기")
    p.add_argument("--db", default=str(DEFAULT_DB))
    p.add_argument("--demo", metavar="PATH", help="write a sample DB here (made-up runs) and exit")
    a = p.parse_args()
    if a.demo:
        seed_demo(Path(a.demo))
        print(f"예시 DB: {a.demo}")
        return
    print(json.dumps(load(Path(a.db)), ensure_ascii=False, indent=1)[:4000])


PAGE = r"""<!doctype html>
<html lang="ko"><head><meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>HoloClassroom 점검 이력</title>
<style>
  :root { --bg:#0b0f17; --panel:#131a26; --panel2:#192233; --border:#243047; --text:#e6edf7; --muted:#8ea0bc;
          --ok:#34d399; --check:#94a3b8; --warn:#fbbf24; --bad:#f87171; --accent:#a78bfa; }
  * { box-sizing:border-box; }
  body { margin:0; font-family:"Pretendard","Malgun Gothic",-apple-system,"Segoe UI",sans-serif; background:var(--bg);
         color:var(--text); line-height:1.5; }
  header { position:sticky; top:0; z-index:5; display:flex; flex-wrap:wrap; gap:12px; align-items:center;
           justify-content:space-between; padding:14px 24px; background:rgba(11,15,23,.94); border-bottom:1px solid var(--border); }
  h1 { margin:0; font-size:18px; } h2 { margin:0 0 12px; font-size:15px; }
  a { color:var(--accent); text-decoration:none; }
  .controls { display:flex; gap:8px; align-items:center; flex-wrap:wrap; }
  button, select { background:var(--panel2); color:var(--text); border:1px solid var(--border); border-radius:8px;
                   padding:7px 12px; font:inherit; font-size:13px; cursor:pointer; }
  button.on { border-color:var(--accent); color:var(--accent); }
  main { padding:20px 24px 40px; max-width:1400px; margin:0 auto; }
  .card { background:var(--panel); border:1px solid var(--border); border-radius:12px; padding:18px; margin-bottom:16px; }
  .muted { color:var(--muted); font-size:12px; }
  .kpis { display:grid; grid-template-columns:repeat(4,1fr); gap:12px; margin-bottom:16px; }
  .kpi { background:var(--panel); border:1px solid var(--border); border-radius:12px; padding:14px 16px; }
  .kpi .v { font-size:26px; font-weight:700; } .kpi .l { color:var(--muted); font-size:12px; }
  .pill { display:inline-block; padding:1px 9px; border-radius:999px; font-size:12px; font-weight:700; color:#0b0f17; }
  .g-정상 { background:var(--ok); } .g-확인 { background:var(--check); } .g-주의 { background:var(--warn); }
  .g-위험 { background:var(--bad); } .g-건너뜀 { background:#475569; color:var(--text); }
  .alert { display:flex; gap:12px; align-items:flex-start; padding:10px 0; border-top:1px solid var(--border); }
  .alert:first-of-type { border-top:0; }
  .grid { overflow-x:auto; }
  table { border-collapse:collapse; width:100%; font-size:13px; }
  th, td { padding:7px 8px; border-bottom:1px solid var(--border); text-align:left; white-space:nowrap; }
  th { color:var(--muted); font-weight:600; font-size:12px; }
  td.cell { text-align:center; padding:4px; }
  .sq { display:inline-block; width:26px; height:20px; border-radius:5px; vertical-align:middle; }
  .sq.empty { background:var(--panel2); }
  .t-ok { color:var(--ok); } .t-bad { color:var(--bad); } .t-warn { color:var(--warn); }
  .hidden { display:none; }
  .empty { color:var(--muted); padding:24px; text-align:center; }
  .floorbar { display:flex; gap:8px; align-items:center; margin-bottom:12px; flex-wrap:wrap; }
  .plan { position:relative; }
  .plan svg { display:block; margin:0 auto; height:78vh; max-width:100%; }
  .me { pointer-events:none; }
  .me .halo { fill:#3ea6ff; opacity:.25; animation: mepulse 1.6s ease-out infinite; transform-box: fill-box; transform-origin: center; }
  .me .dot { fill:#3ea6ff; stroke:#fff; stroke-width:2; }
  .me .cone { fill:#3ea6ff; opacity:.55; }
  @keyframes mepulse { from { transform: scale(.6); opacity:.45; } to { transform: scale(1.8); opacity:0; } }
  .room { fill:#1a2333; stroke:#2c3a55; stroke-width:1.5; }
  .room.has { cursor:pointer; }
  .room.s-done { fill:rgba(52,211,153,.28); stroke:var(--ok); }
  .room.s-bad { fill:rgba(248,113,113,.28); stroke:var(--bad); }
  .room.s-warn { fill:rgba(251,191,36,.25); stroke:var(--warn); }
  .room.s-doing { fill:rgba(96,165,250,.25); stroke:#60a5fa; }
  .room.s-none { fill:#1f2a3d; stroke:#64748b; stroke-dasharray:5 4; }
  .room.hall { fill:#111827; stroke:none; }
  .rg { transform-box:fill-box; transform-origin:center;
        transition:transform .32s cubic-bezier(.34,1.56,.64,1), filter .25s ease; }
  .rg.has { cursor:pointer; }
  .rg.up.has { transform:scale(1.12); filter:drop-shadow(0 8px 18px rgba(0,0,0,.65)); }
  .rg.up.has .room { stroke-width:3; }
  .rg.up.has .rlabel { font-weight:700; }
  .rg.up:not(.has) { transform:scale(1.04); }
  @media (prefers-reduced-motion: reduce) { .rg { transition:none; } }
  .rlabel { fill:var(--text); font-size:13px; text-anchor:middle; pointer-events:none; }
  .rsub { fill:var(--muted); font-size:11px; text-anchor:middle; pointer-events:none; }
  .wall { fill:none; stroke:#3b4a66; stroke-width:2; pointer-events:none; }
  .tip { position:fixed; z-index:20; pointer-events:none; background:#0f1522; border:1px solid var(--border);
         border-radius:10px; padding:12px 14px; min-width:220px; max-width:320px; font-size:13px;
         box-shadow:0 10px 30px rgba(0,0,0,.5); }
  .tip h3 { margin:0 0 2px; font-size:15px; }
  .tip .row { display:flex; justify-content:space-between; gap:12px; padding:3px 0; border-top:1px solid var(--border); }
  .tip .row:first-of-type { border-top:0; }
  .legend span { margin-right:14px; }
  .dot { display:inline-block; width:10px; height:10px; border-radius:3px; margin-right:5px; vertical-align:middle; }
  .ed { display:grid; grid-template-columns: 1fr 380px; gap:16px; align-items:start; }
  .field { display:flex; flex-direction:column; gap:4px; margin-bottom:10px; }
  .field label { color:var(--muted); font-size:12px; }
  input, textarea { background:var(--panel2); color:var(--text); border:1px solid var(--border); border-radius:8px;
                    padding:7px 10px; font:inherit; font-size:13px; width:100%; }
  input:focus, textarea:focus, select:focus { outline:2px solid var(--accent); outline-offset:1px; }
  .row2 { display:grid; grid-template-columns:1fr 1fr; gap:10px; }
  .it { display:grid; grid-template-columns: 28px 1.1fr 1.2fr 2fr 1.6fr 110px 76px; gap:6px; align-items:center;
        padding:6px 0; border-top:1px solid var(--border); }
  .it.head { color:var(--muted); font-size:12px; border-top:0; }
  .it .n { color:var(--muted); text-align:center; }
  .ib { display:flex; gap:2px; } .ib button { padding:4px 7px; }
  .primary { background:var(--accent); color:#0b0f17; border-color:var(--accent); font-weight:700; }
  .msg { font-size:13px; margin-left:8px; }
  .room2d svg { width:100%; height:auto; display:block; background:#0e1420; border-radius:10px; cursor:crosshair; }
  .obj { fill:#243047; } .obj.WALL { fill:#3b4a66; } .obj.DOOR { fill:#a78bfa; } .obj.WINDOW { fill:#38bdf8; }
  .obj.BOARD { fill:#94a3b8; }
  .spot { fill:rgba(167,139,250,.22); stroke:var(--accent); stroke-width:.05; cursor:pointer; }
  .spot:hover { fill:rgba(167,139,250,.45); }
  .spotl { fill:var(--text); font-size:.42px; text-anchor:middle; pointer-events:none; font-weight:700; }
  .chips { display:flex; flex-wrap:wrap; gap:6px; margin-top:8px; }
  .chip { background:var(--panel2); border:1px solid var(--border); border-radius:999px; padding:2px 10px; font-size:12px; }
  .cm { display:grid; grid-template-columns: 26px 44px 1.1fr 1fr 1.2fr 2.2fr 92px; gap:6px; align-items:start;
        padding:8px 0; border-top:1px solid var(--border); }
  .cm.head { color:var(--muted); font-size:12px; border-top:0; }
  .cm.off { opacity:.45; }
  .cm .tag { font-size:11px; color:var(--muted); }
  .cm details summary { color:var(--muted); font-size:12px; cursor:pointer; }
  .cm textarea { font-family:Consolas,monospace; font-size:12px; min-height:52px; }
  .hit { padding:8px 12px; border-radius:8px; background:var(--panel2); margin-left:8px; font-size:13px; }
  .demo { background:var(--warn); color:#0b0f17; font-weight:700; border-radius:6px; padding:2px 8px; font-size:12px; }
</style></head>
<body>
<header>
  <div class="controls"><h1>점검 이력</h1><span id="demo" class="demo hidden">예시 데이터</span>
    <span class="muted" id="dbPath"></span></div>
  <div class="controls">
    <button id="tabFl">층 도면</button><button id="tabCl" class="on">마감 점검</button><button id="tabEd">점검표 등록</button><button id="tabCm">명령어</button>
    <select id="clSel"></select>
    <button id="live">자동 새로고침: ON</button>
    <a href="/report" target="_blank"><button>점검 보고서</button></a>
    <a href="/">에이전트 대시보드 →</a>
  </div>
</header>
<main>
  <section id="flView" class="hidden">
    <div class="card">
      <div class="floorbar"><h2 style="margin:0 12px 0 0">오늘 방별 점검</h2>
        <button id="f3" class="on">3층</button><button id="f4">4층</button>
        <span class="muted legend" style="margin-left:auto">
          <span><i class="dot" style="background:var(--ok)"></i>완료</span>
          <span><i class="dot" style="background:#60a5fa"></i>진행 중</span>
          <span><i class="dot" style="background:var(--warn)"></i>주의 있음</span>
          <span><i class="dot" style="background:var(--bad)"></i>위험 있음</span>
          <span><i class="dot" style="border:1px dashed #64748b"></i>오늘 안 함</span>
          <span>방에 마우스를 올리면 항목이 보여요</span></span></div>
      <div class="plan" id="plan"></div>
    </div>
  </section>
  <section id="edView" class="hidden">
    <div class="ed">
      <div class="card">
        <div class="floorbar"><h2 style="margin:0">점검표</h2>
          <select id="edSel"></select><button id="edNew">새 점검표</button>
          <span style="margin-left:auto"></span>
          <button id="edSave" class="primary">저장</button><span class="msg" id="edMsg"></span></div>
        <div class="row2">
          <div class="field"><label for="edTitle">제목</label><input id="edTitle" placeholder="예: 302호 마감 점검"></div>
          <div class="field"><label for="edRoom">방</label><select id="edRoom"></select></div>
        </div>
        <div class="row2">
          <div class="field"><label for="edId">점검표 ID (영어, 파일 이름)</label><input id="edId" placeholder="room_302_closing"></div>
          <div class="field"><label for="edAbout">설명</label><input id="edAbout" placeholder="무엇을 언제 점검하는지"></div>
        </div>
        <h2 style="margin-top:8px">항목</h2>
        <div class="it head"><span></span><span>이름</span><span>부르는 말 (쉼표)</span><span>안경이 묻는 말</span>
          <span>주의일 때 할 일</span><span>위치</span><span></span></div>
        <div id="edItems"></div>
        <button id="edAdd" style="margin-top:10px">+ 항목 추가</button>
        <div class="muted" style="margin-top:10px">새 항목은 "정상/이상" 기본 말 규칙으로 판정하고, 모르는 말은 로컬 LLM이 읽어요.
          저장하면 서버가 바로 다시 읽고, 안경은 다음에 연결될 때 받아 기기에 저장해요.</div>
      </div>
      <div class="card room2d">
        <h2>점검 위치</h2>
        <div id="edRoomMap"></div>
        <div class="muted" style="margin-top:8px">방 그림을 클릭하면 위치가 생겨요 · 위치를 클릭하면 지워요.
          그 근처에 가면 안경이 그 위치 항목을 먼저 물어요.</div>
        <div class="chips" id="edSpots"></div>
      </div>
    </div>
  </section>
  <section id="cmView" class="hidden">
    <div class="card">
      <div class="floorbar"><h2 style="margin:0">명령어</h2>
        <span class="muted">위에서부터 처음 맞는 명령 하나만 실행해요 · 없으면 LLM이 받아요</span>
        <span style="margin-left:auto"></span>
        <button id="cmAdd">+ 명령 추가</button><button id="cmSave" class="primary">저장</button><span class="msg" id="cmMsg"></span></div>
      <div class="floorbar"><input id="cmTry" placeholder="시험해 볼 말 (예: 탕비실 가자)" style="max-width:420px">
        <span class="hit" id="cmHit">말을 넣으면 어떤 명령이 실행될지 보여요</span></div>
      <div class="cm head"><span></span><span>켜기</span><span>이름</span><span>동작</span><span>값</span><span>말 (쉼표로 여러 개)</span><span></span></div>
      <div id="cmList"></div>
      <div class="muted" style="margin-top:10px">기본 명령은 동작을 바꿀 수 없고 말만 더할 수 있어요. 잠긴 명령(🔒)은 말에서 장소·번호를 뽑아 쓰는 규칙이라 켜고 끄기만 돼요.
        저장하면 서버가 바로 다시 읽어요.</div>
    </div>
  </section>
  <section id="clView">
    <div class="kpis">
      <div class="kpi"><div class="l">점검 횟수</div><div class="v" id="kRuns">-</div><div class="muted" id="kLast"></div></div>
      <div class="kpi"><div class="l">최근 점검 결과</div><div class="v" id="kWorst">-</div><div class="muted" id="kCounts"></div></div>
      <div class="kpi"><div class="l">추세 경고</div><div class="v" id="kAlerts">-</div><div class="muted" id="kStreak"></div></div>
      <div class="kpi"><div class="l">최근 주의·위험 항목</div><div class="v" id="kBad">-</div><div class="muted">최근 회차 기준</div></div>
    </div>
    <div class="card"><h2>추세 경고</h2><div id="alerts"></div></div>
    <div class="card"><h2>항목별 등급 변화</h2><div class="grid"><table id="heat"></table></div>
      <div class="muted" style="margin-top:8px">
        <span class="sq g-정상"></span> 정상 &nbsp; <span class="sq g-확인"></span> 확인 필요 &nbsp;
        <span class="sq g-주의"></span> 주의 &nbsp; <span class="sq g-위험"></span> 위험 &nbsp;
        <span class="sq g-건너뜀"></span> 건너뜀 &nbsp; 칸에 마우스를 올리면 작업자 대답이 보여요</div></div>
    <div class="card"><h2>최근 점검 상세</h2><div id="lastRun"></div></div>
    <div class="card"><h2>음성 메모</h2><div id="memos"></div></div>
  </section>
</main>
<div class="tip hidden" id="tip"></div>
<script>
const $ = (id) => document.getElementById(id);
const esc = (s) => String(s ?? "").replace(/[&<>"]/g, (c) => ({"&":"&amp;","<":"&lt;",">":"&gt;",'"':"&quot;"}[c]));
const cls = (g) => "g-" + (g === "확인 필요" ? "확인" : g);
const day = (ts) => { const d = new Date(ts * 1000); return `${d.getMonth()+1}/${d.getDate()}`; };
const when = (ts) => { const d = new Date(ts * 1000); return `${d.getMonth()+1}/${d.getDate()} ${String(d.getHours()).padStart(2,"0")}:${String(d.getMinutes()).padStart(2,"0")}`; };
let data = null, live = true, tab = "cl";

function drawMemos() {
  const m = data.memos || [];
  $("memos").innerHTML = m.length ? "<table><tr><th>시각</th><th>장소</th><th>내용</th></tr>" + m.map((x) =>
    `<tr><td style="white-space:nowrap">${when(x.ts)}</td><td style="white-space:nowrap">${esc(x.room || "-")}${x.spot ? " · " + esc(x.spot) : ""}</td>
     <td>${x.lines.map(esc).join("<br>")}</td></tr>`).join("") + "</table>"
    : '<div class="muted">아직 없어요. 안경에서 "홀로야, 기록해줘" 하고 말한 뒤 "기록 종료"로 끝내면 여기에 쌓여요.</div>';
}
function drawChecklist() {
  const sel = $("clSel"), lists = data.checklists;
  if (!lists.length) {
    ["kRuns","kWorst","kAlerts","kBad"].forEach((k) => $(k).textContent = "0");
    $("alerts").innerHTML = $("lastRun").innerHTML = "";
    $("heat").innerHTML = '<tr><td class="empty">아직 점검 기록이 없어요. 안경에서 "마감 점검 시작"으로 점검하면 여기에 쌓여요.</td></tr>';
    return;
  }
  const keep = sel.value;
  sel.innerHTML = lists.map((c) => `<option value="${esc(c.id)}">${esc(c.title)}</option>`).join("");
  if (keep && lists.some((c) => c.id === keep)) sel.value = keep;
  const cl = lists.find((c) => c.id === sel.value) || lists[0];
  const runs = cl.runs, last = runs[runs.length - 1];
  $("kRuns").textContent = runs.length;
  $("kLast").textContent = last ? "마지막 " + when(last.ts) : "";
  $("kWorst").innerHTML = last && last.worst ? `<span class="pill ${cls(last.worst)}">${esc(last.worst)}</span>` : "-";
  $("kCounts").textContent = last ? Object.entries(last.counts).filter(([, n]) => n).map(([g, n]) => `${g} ${n}`).join(" · ") : "";
  $("kAlerts").textContent = cl.alerts.length;
  $("kStreak").textContent = `${data.streak}회 연속 주의 이상, 또는 악화`;
  $("kBad").textContent = last ? Object.values(last.results).filter((r) => r.grade === "주의" || r.grade === "위험").length : "-";
  $("alerts").innerHTML = cl.alerts.length ? cl.alerts.map((a) => `<div class="alert"><span class="pill ${cls(a.grade)}">${esc(a.grade)}</span>
      <div><b>${esc(a.item)}</b> · ${esc(a.text)}<div class="muted">${esc(a.action)}</div></div></div>`).join("")
    : '<div class="muted">경고 없음</div>';
  const head = "<tr><th>항목</th>" + runs.map((r) => `<th style="text-align:center">${day(r.ts)}</th>`).join("") + "</tr>";
  const body = cl.items.map((it) => "<tr><td>" + esc(it.name) + "</td>" + runs.map((r) => {
      const x = r.results[it.id];
      return x ? `<td class="cell"><span class="sq ${cls(x.grade)}" title="${esc(x.grade)} · ${esc(x.measured || "")} · “${esc(x.said || "")}”"></span></td>`
               : '<td class="cell"><span class="sq empty" title="기록 없음"></span></td>';
    }).join("") + "</tr>").join("");
  $("heat").innerHTML = head + body;
  $("lastRun").innerHTML = last ? `<div class="muted" style="margin-bottom:8px">${when(last.ts)} · ${last.finished ? "완료" : "진행 중"}</div>
    <table><tr><th>항목</th><th>등급</th><th>판정</th><th>작업자 대답</th></tr>` +
    cl.items.filter((it) => last.results[it.id]).map((it) => { const x = last.results[it.id];
      return `<tr><td>${esc(it.name)}</td><td><span class="pill ${cls(x.grade)}">${esc(x.grade)}</span></td>
              <td>${esc(x.measured || "")}</td><td>“${esc(x.said || "")}”</td></tr>`; }).join("") + "</table>" : "";
}

let floor = "3F";
const isToday = (ts) => new Date(ts * 1000).toDateString() === new Date().toDateString();

// a room's checklist today: which run, done / left items, and how it stands
function roomState(name) {
  // runs are kept per room ("dt_closing@302호"): any room checked today shows, with or without its own file
  const mine = data.checklists.find((c) => c.room === name);
  const plans = data.plans || [];
  const plan = plans.find((p) => p.room === name) || (mine && plans.find((p) => p.id === mine.checklist));
  if (!plan) return null;
  const cl = mine || data.checklists.find((c) => c.checklist === plan.id && !c.room);
  const runs = cl ? cl.runs.filter((r) => isToday(r.ts)) : [];
  const run = runs[runs.length - 1];
  const res = run ? run.results : {};
  const done = plan.items.filter((i) => res[i.id]);
  const worst = done.map((i) => res[i.id].grade).reduce((w, g) => (({정상:0,"확인 필요":1,주의:2,위험:3})[g] ?? -1) > (({정상:0,"확인 필요":1,주의:2,위험:3})[w] ?? -1) ? g : w, null);
  let s = "none";
  if (run) s = worst === "위험" ? "bad" : worst === "주의" ? "warn" : (run.finished || done.length === plan.items.length) ? "done" : "doing";
  return { plan, run, res, done: done.length, total: plan.items.length, worst, s };
}
const LABEL = { none: "오늘 안 함", done: "완료", doing: "진행 중", warn: "주의 있음", bad: "위험 있음" };

function drawFloor() {
  const f = (data.floors || {})[floor];
  if (!f) { $("plan").innerHTML = '<div class="empty">도면 데이터가 없어요 (fixtures/floors.json)</div>'; return; }
  const xs = f.rooms.flatMap((r) => [r.x, r.x + r.w]), ys = f.rooms.flatMap((r) => [r.y, r.y + r.h]);
  const x0 = Math.min(...xs) - 10, y0 = Math.min(...ys) - 10, W = Math.max(...xs) - x0 + 10, H = Math.max(...ys) - y0 + 10;
  let svg = `<svg viewBox="${x0} ${y0} ${W} ${H}" xmlns="http://www.w3.org/2000/svg">`;
  f.rooms.forEach((r) => { if (r.name === "복도")
    svg += `<rect class="room hall" x="${r.x}" y="${r.y}" width="${r.w}" height="${r.h}"/>`; });
  svg += f.walls.map((w) => `<polyline class="wall" points="${w.map((p) => p.join(",")).join(" ")}"/>`).join("");
  // one group per room (box + its labels): it grows from its own middle on hover
  f.rooms.forEach((r, i) => {
    if (r.name === "복도") return;
    const st = roomState(r.name), cx = r.x + r.w / 2, cy = r.y + r.h / 2;
    const big = r.w > 90 && r.h > 50;
    svg += `<g class="rg${st ? " has" : ""}" data-i="${i}">` +
      `<rect class="room${st ? " s-" + st.s : ""}" x="${r.x}" y="${r.y}" width="${r.w}" height="${r.h}" rx="3"/>` +
      `<text class="rlabel" x="${cx}" y="${cy + (st ? -2 : 4)}" style="font-size:${big ? 14 : 10}px">${esc(r.name)}</text>` +
      (st ? `<text class="rsub" x="${cx}" y="${cy + 15}">${LABEL[st.s]} ${st.done}/${st.total}</text>` : "") + "</g>";
  });
  // the glasses, live (moved by pollPose, not redrawn)
  svg += '<g id="me" class="me hidden"><g id="meRot"><path class="cone" d="M0,0 L-9,-24 L9,-24 Z"/></g>' +
         '<circle class="halo" r="10"/><circle class="dot" r="6"/></g>';
  $("plan").innerHTML = svg + "</svg>";
  showPose();
  $("plan").querySelectorAll("g.rg").forEach((g) => {
    const r = f.rooms[+g.dataset.i];
    // on top of its neighbours first, then grow (a class, not :hover: moving the node drops :hover)
    g.onmouseenter = () => { if (g.nextSibling) g.parentNode.appendChild(g); requestAnimationFrame(() => g.classList.add("up")); };
    g.onmousemove = (e) => tip(e, r.name);
    g.onmouseleave = () => { g.classList.remove("up"); $("tip").classList.add("hidden"); };
  });
}

function tip(e, name) {
  const st = roomState(name), t = $("tip");
  let h = `<h3>${esc(name)}</h3>`;
  if (!st) h += '<div class="muted">등록된 점검표 없음</div>';
  else {
    h += `<div class="muted" style="margin-bottom:8px">${esc(st.plan.title)} · ${LABEL[st.s]} ${st.done}/${st.total}` +
         (st.run ? ` · ${when(st.run.ts)}` : "") + "</div>";
    h += st.plan.items.map((i) => { const x = st.res[i.id];
      return `<div class="row"><span>${x ? "✓" : "○"} ${esc(i.name)}${i.spot ? ` <span class="muted">${esc(i.spot)}</span>` : ""}</span>` +
             (x ? `<span class="pill ${cls(x.grade)}">${esc(x.grade)}</span>` : '<span class="muted">아직</span>') + "</div>"; }).join("");
  }
  t.innerHTML = h; t.classList.remove("hidden");
  const w = t.offsetWidth, hh = t.offsetHeight;
  t.style.left = Math.min(e.clientX + 16, innerWidth - w - 8) + "px";
  t.style.top = Math.min(e.clientY + 16, innerHeight - hh - 8) + "px";
}

// ---------------------------------------------------------------- 점검표 등록
let ed = null, edAll = null, edFloors = null, edRooms = {};
const copy = (x) => JSON.parse(JSON.stringify(x));
async function edLoad(pick) {
  const d = await (await fetch("/api/checklists")).json();
  edAll = d.checklists; edFloors = d.floors; edRooms = d.rooms;
  const names = [...new Set(Object.values(edFloors).flatMap((f) => f.rooms.map((r) => r.name)).filter((n) => n !== "복도"))];
  $("edRoom").innerHTML = '<option value="">(방 없음)</option>' + names.map((n) => `<option>${esc(n)}</option>`).join("");
  $("edSel").innerHTML = edAll.map((c) => `<option value="${esc(c.id)}">${esc(c.title)}</option>`).join("");
  const id = pick || (ed && ed.id) || (edAll.find((c) => c.room) || edAll[0] || {}).id;
  if (id) { $("edSel").value = id; edOpen(id); }
}
function edOpen(id) {
  ed = copy(edAll.find((c) => c.id === id) || { id: "", title: "", items: [], spots: [] });
  ed.spots = ed.spots || [];
  $("edTitle").value = ed.title || ""; $("edRoom").value = ed.room || ""; $("edId").value = ed.id || "";
  $("edAbout").value = ed.about || ""; $("edId").disabled = !!edAll.find((c) => c.id === ed.id);
  $("edMsg").textContent = "";
  edItems(); edMap();
}
function edItems() {
  const opts = (v) => '<option value="">-</option>' + ed.spots.map((s) => `<option ${s.name === v ? "selected" : ""}>${esc(s.name)}</option>`).join("");
  $("edItems").innerHTML = ed.items.map((it, i) => `<div class="it" data-i="${i}">
      <span class="n">${i + 1}</span>
      <input data-k="name" value="${esc(it.name)}" aria-label="이름">
      <input data-k="aliases" value="${esc((it.aliases || []).join(", "))}" aria-label="부르는 말">
      <input data-k="ask" value="${esc(it.ask)}" aria-label="묻는 말">
      <input data-k="act" value="${esc((it.action || {})["주의"] || "")}" aria-label="주의일 때 할 일">
      <select data-k="spot" aria-label="위치">${opts(it.spot)}</select>
      <span class="ib"><button data-a="up" title="위로">↑</button><button data-a="down" title="아래로">↓</button><button data-a="del" title="지우기">✕</button></span>
    </div>`).join("") || '<div class="muted" style="padding:10px 0">항목이 없어요</div>';
  $("edItems").querySelectorAll(".it[data-i]").forEach((row) => {
    const it = ed.items[+row.dataset.i];
    row.querySelectorAll("[data-k]").forEach((el) => el.oninput = el.onchange = () => {
      const k = el.dataset.k, v = el.value;
      if (k === "aliases") it.aliases = v.split(",").map((x) => x.trim()).filter(Boolean);
      else if (k === "act") { it.action = it.action || {}; it.action["주의"] = v; }
      else if (k === "spot") { if (v) it.spot = v; else delete it.spot; edMap(); }
      else it[k] = v;
    });
    row.querySelectorAll("[data-a]").forEach((b) => b.onclick = () => {
      const i = +row.dataset.i, a = b.dataset.a;
      if (a === "del" && !confirm(`'${it.name || "새 항목"}' 항목을 지울까요?`)) return;
      if (a === "del") ed.items.splice(i, 1);
      if (a === "up" && i > 0) [ed.items[i - 1], ed.items[i]] = [ed.items[i], ed.items[i - 1]];
      if (a === "down" && i < ed.items.length - 1) [ed.items[i + 1], ed.items[i]] = [ed.items[i], ed.items[i + 1]];
      edItems();
    });
  });
}
function edMap() {
  const objs = edRooms[ed.room || $("edRoom").value];
  if (!objs) { $("edRoomMap").innerHTML = '<div class="empty">이 방은 실측 그림이 없어요 (지금은 301호만)</div>'; $("edSpots").innerHTML = ""; return; }
  const xs = objs.flatMap((o) => [o.x - o.w / 2, o.x + o.w / 2]), zs = objs.flatMap((o) => [-o.z - o.d / 2, -o.z + o.d / 2]);
  const x0 = Math.min(...xs) - .3, y0 = Math.min(...zs) - .3, W = Math.max(...xs) - x0 + .3, H = Math.max(...zs) - y0 + .3;
  let svg = `<svg id="edSvg" viewBox="${x0} ${y0} ${W} ${H}">`;
  objs.forEach((o) => { const w = Math.max(o.w, .05), d = Math.max(o.d, .05);
    svg += `<rect class="obj ${o.type}" x="${o.x - w / 2}" y="${-o.z - d / 2}" width="${w}" height="${d}" rx=".04"/>`; });
  ed.spots.forEach((s, i) => { const n = ed.items.filter((it) => it.spot === s.name).length;
    svg += `<circle class="spot" data-s="${i}" cx="${s.x}" cy="${-s.z}" r="${s.r || 1.5}"><title>${esc(s.name)}: 항목 ${n}개 · 클릭하면 지워요</title></circle>`;
    svg += `<text class="spotl" x="${s.x}" y="${-s.z + .15}">${esc(s.name)}</text>`; });
  $("edRoomMap").innerHTML = svg + "</svg>";
  $("edSpots").innerHTML = ed.spots.map((s) => `<span class="chip">${esc(s.name)} · ${ed.items.filter((it) => it.spot === s.name).map((it) => esc(it.name)).join(", ") || "항목 없음"}</span>`).join("");
  const el = $("edSvg");
  el.onclick = (e) => {
    if (e.target.classList.contains("spot")) {
      const s = ed.spots[+e.target.dataset.s];
      if (!confirm(`'${s.name}' 위치를 지울까요? 이 위치를 쓰는 항목은 위치 없음이 돼요.`)) return;
      ed.spots.splice(+e.target.dataset.s, 1);
      ed.items.forEach((it) => { if (it.spot === s.name) delete it.spot; });
      edItems(); edMap(); return;
    }
    const pt = el.createSVGPoint(); pt.x = e.clientX; pt.y = e.clientY;
    const p = pt.matrixTransform(el.getScreenCTM().inverse());
    const name = (prompt("위치 이름 (예: 교탁, 창가, 배전반)") || "").trim();
    if (!name) return;
    if (ed.spots.some((s) => s.name === name)) { alert("같은 이름이 있어요"); return; }
    ed.spots.push({ name, x: +p.x.toFixed(2), z: +(-p.y).toFixed(2), r: 1.5 });
    edItems(); edMap();
  };
}
async function edSave() {
  ed.title = $("edTitle").value.trim(); ed.room = $("edRoom").value; ed.about = $("edAbout").value.trim();
  ed.id = $("edId").value.trim();
  $("edMsg").textContent = "저장 중…"; $("edMsg").className = "msg muted";
  const r = await fetch("/api/checklists", { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(ed) });
  const out = await r.json();
  if (out.ok) { await edLoad(out.id); $("edMsg").textContent = `저장했어요 · 항목 ${out.items}개`; $("edMsg").className = "msg t-ok"; refresh(); }
  else { $("edMsg").textContent = out.error || "저장 못 했어요"; $("edMsg").className = "msg t-bad"; }
}
$("edSel").onchange = () => edOpen($("edSel").value);
$("edRoom").onchange = () => { ed.room = $("edRoom").value; edMap(); };
$("edNew").onclick = () => { edOpen(null); $("edId").disabled = false; $("edId").focus(); };
$("edAdd").onclick = () => { ed.items.push({ name: "", aliases: [], ask: "", action: {} }); edItems();
  const rows = $("edItems").querySelectorAll(".it[data-i]"); rows[rows.length - 1].querySelector("input").focus(); };
$("edSave").onclick = edSave;

// ---------------------------------------------------------------- 명령어
let cm = null, cmMeta = null;
async function cmLoad() {
  const d = await (await fetch("/api/commands")).json();
  cmMeta = d; cm = copy(d.doc.commands || []); cmDraw();
}
function cmDraw() {
  const isBuiltin = (c) => cmMeta.builtin.includes(c.action);
  const actSel = (c) => isBuiltin(c) ? '<span class="tag">기본 동작</span>'
    : `<select data-k="action">${Object.entries(cmMeta.actions).map(([k, v]) => `<option value="${k}" ${c.action === k ? "selected" : ""}>${v}</option>`).join("")}</select>`;
  const argIn = (c) => c.action === "checklist"
      ? `<select data-k="arg" ${c.fixed ? "disabled" : ""}><option value="">지금 있는 방의 점검표</option>${cmMeta.checklists.map((l) => `<option value="${esc(l.id)}" ${c.arg === l.id ? "selected" : ""}>${esc(l.title)}</option>`).join("")}</select>`
    : c.action === "say" ? `<input data-k="arg" value="${esc(c.arg || "")}" placeholder="말할 문장">`
    : c.action === "go" ? `<input data-k="arg" value="${esc(c.arg || "")}" placeholder="갈 곳 (예: 탕비실, 4층)">`
    : '<span class="tag">-</span>';
  $("cmList").innerHTML = cm.map((c, i) => `<div class="cm ${c.off ? "off" : ""}" data-i="${i}">
      <span class="n muted">${i + 1}</span>
      <input type="checkbox" data-k="on" ${c.off ? "" : "checked"} aria-label="켜기" style="width:auto">
      <div>${c.fixed ? `<b>🔒 ${esc(c.name)}</b>` : `<input data-k="name" value="${esc(c.name)}">`}
        <div class="tag">${esc((c.examples || []).join(" · "))}</div></div>
      <div>${actSel(c)}</div>
      <div>${argIn(c)}</div>
      <div>${c.fixed ? '<span class="tag">정해진 규칙</span>' : `<input data-k="phrases" value="${esc((c.phrases || []).join(", "))}" placeholder="${isBuiltin(c) ? "더할 말 (예시 말은 이미 알아들어요)" : "예: 탕비실 가자, 탕비실 안내"}">
        <details ${c.patterns && c.patterns.length && !isBuiltin(c) && c.action !== "checklist" ? "" : ""}><summary>고급: 정규식 ${(c.patterns || []).length}개</summary>
        <textarea data-k="patterns" aria-label="정규식">${esc((c.patterns || []).join("\n"))}</textarea></details>`}</div>
      <span class="ib"><button data-a="up" title="위로">↑</button><button data-a="down" title="아래로">↓</button>
        ${isBuiltin(c) || c.id === "checklist_start" ? "" : '<button data-a="del" title="지우기">✕</button>'}</span>
    </div>`).join("");
  $("cmList").querySelectorAll(".cm[data-i]").forEach((row) => {
    const c = cm[+row.dataset.i];
    row.querySelectorAll("[data-k]").forEach((el) => el.oninput = el.onchange = () => {
      const k = el.dataset.k;
      if (k === "on") { if (el.checked) delete c.off; else c.off = true; row.classList.toggle("off", !!c.off); }
      else if (k === "phrases") c.phrases = el.value.split(",").map((x) => x.trim()).filter(Boolean);
      else if (k === "patterns") c.patterns = el.value.split("\n").filter((x) => x.trim());
      else if (k === "action") { c.action = el.value; c.arg = ""; cmDraw(); }
      else c[k] = el.value;
    });
    row.querySelectorAll("[data-a]").forEach((b) => b.onclick = () => {
      const i = +row.dataset.i, a = b.dataset.a;
      if (a === "del" && !confirm(`'${c.name}' 명령을 지울까요?`)) return;
      if (a === "del") cm.splice(i, 1);
      if (a === "up" && i > 0) [cm[i - 1], cm[i]] = [cm[i], cm[i - 1]];
      if (a === "down" && i < cm.length - 1) [cm[i + 1], cm[i]] = [cm[i], cm[i + 1]];
      cmDraw();
    });
  });
}
async function cmSave() {
  $("cmMsg").textContent = "저장 중…"; $("cmMsg").className = "msg muted";
  const r = await fetch("/api/commands", { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ commands: cm }) });
  const out = await r.json();
  if (out.ok) { await cmLoad(); $("cmMsg").textContent = `저장했어요 · 명령 ${out.count}개`; $("cmMsg").className = "msg t-ok"; cmTry(); }
  else { $("cmMsg").textContent = out.error || "저장 못 했어요"; $("cmMsg").className = "msg t-bad"; }
}
let cmTimer = null;
async function cmTry() {
  const t = $("cmTry").value.trim();
  if (!t) { $("cmHit").textContent = "말을 넣으면 어떤 명령이 실행될지 보여요"; return; }
  const d = await (await fetch("/api/commands/test?text=" + encodeURIComponent(t))).json();
  $("cmHit").innerHTML = d.hit ? `→ <b>${esc(d.hit.name)}</b>${d.detail ? ` <span class="muted">(${esc(d.detail)})</span>` : ""} <span class="muted">· 저장된 목록 기준</span>`
                               : '→ 맞는 명령 없음 <span class="muted">(LLM이 받아요)</span>';
}
$("cmTry").oninput = () => { clearTimeout(cmTimer); cmTimer = setTimeout(cmTry, 200); };
$("cmAdd").onclick = () => { let n = 1; while (cm.some((c) => c.id === "custom_" + n)) n++;
  cm.unshift({ id: "custom_" + n, name: "새 명령", action: "say", arg: "", phrases: [], patterns: [] }); cmDraw();
  $("cmList").querySelector('[data-k="name"]').select(); };
$("cmSave").onclick = cmSave;

async function refresh() {
  try {
    data = await (await fetch("/api/inspect")).json();
    $("dbPath").textContent = data.db;
    $("demo").classList.toggle("hidden", !data.demo);
    if (data.error) { $("heat").innerHTML = `<tr><td class="empty">${esc(data.error)}: ${esc(data.db)}</td></tr>`; return; }
    drawChecklist(); drawMemos(); if (!$("plan").matches(":hover")) drawFloor();
  } catch (e) { console.error(e); }
}
function show(t) { tab = t; $("clView").classList.toggle("hidden", t !== "cl");
  $("flView").classList.toggle("hidden", t !== "fl"); $("tabFl").classList.toggle("on", t === "fl");
  $("edView").classList.toggle("hidden", t !== "ed"); $("tabEd").classList.toggle("on", t === "ed");
  if (t === "ed" && !edAll) edLoad();
  $("cmView").classList.toggle("hidden", t !== "cm"); $("tabCm").classList.toggle("on", t === "cm");
  if (t === "cm" && !cm) cmLoad();
  $("tabCl").classList.toggle("on", t === "cl"); $("clSel").classList.toggle("hidden", t !== "cl"); }
$("tabCl").onclick = () => show("cl"); $("tabFl").onclick = () => show("fl"); $("tabEd").onclick = () => show("ed"); $("tabCm").onclick = () => show("cm");
const pickFloor = (f) => { floor = f; $("f3").classList.toggle("on", f === "3F"); $("f4").classList.toggle("on", f === "4F"); if (data) drawFloor(); };
$("f3").onclick = () => pickFloor("3F"); $("f4").onclick = () => pickFloor("4F");
$("clSel").onchange = drawChecklist;
$("live").onclick = () => { live = !live; $("live").textContent = "자동 새로고침: " + (live ? "ON" : "OFF"); };
setInterval(() => live && refresh(), 4000);

// the glasses' position on the floor view, twice a second
let pose = {};
function showPose() {
  const me = document.getElementById("me");
  if (!me) return;
  const on = pose.floor && pose.floor === floor;
  me.classList.toggle("hidden", !on);
  if (!on) return;
  me.setAttribute("transform", `translate(${pose.x} ${pose.y})`);
  document.getElementById("meRot").setAttribute("transform", `rotate(${pose.heading || 0})`);
}
async function pollPose() {
  if (tab !== "fl" || document.hidden) return;          // the dot is only on the floor tab
  try { pose = await (await fetch("/api/pose")).json(); } catch (e) { pose = {}; }
  showPose();
}
setInterval(pollPose, 500);
show("fl");
refresh();
</script>
</body></html>
"""


def page() -> bytes:
    return PAGE.encode("utf-8")


def api(db_path: Path) -> bytes:
    d = load(db_path)
    try:
        conn = sqlite3.connect(f"file:{db_path.as_posix()}?mode=ro", uri=True)
        d["demo"] = "demo" in _tables(conn)
        conn.close()
    except sqlite3.Error:
        d["demo"] = False
    return json.dumps(d, ensure_ascii=False).encode("utf-8")


if __name__ == "__main__":
    main()
