"""점검 보고서: one day's checklist results, room by room, as a printable A4 page (the browser saves
it as PDF). Served by the dashboard at /report?date=YYYY-MM-DD (today when left out).

    python -m tools.checklist_report             # today -> data/checklist-report-YYYY-MM-DD.html

What goes in: every room checked that day (its last run of the day), what was said and how it was
judged, what needs doing (주의 / 위험 / 확인 필요, with the checklist's own action), and trend warnings
over the earlier runs of the same room (inspect_view._alerts).
"""
from __future__ import annotations

import datetime as dt
import html
import sqlite3
import sys
from pathlib import Path

from server.checklist import DEFAULT_ACTION, GRADES as CK_GRADES, day_start
from server.memo import recent as recent_memos
from tools import inspect_view as iv

ROOT = Path(__file__).resolve().parents[1]
GRADES = (*sorted(CK_GRADES, key=lambda g: -iv.RANK.get(g, 0)), iv.SKIPPED)   # worst first
BADGE = {"위험": "bad", "주의": "warn", "확인 필요": "chk", "정상": "ok", iv.SKIPPED: "skip"}


def _day_bounds(day: dt.date) -> tuple[float, float]:
    return day_start(day), day_start(day + dt.timedelta(days=1))


def _hm(ts: float | None) -> str:
    return dt.datetime.fromtimestamp(ts).strftime("%H:%M") if ts else "-"


def memos_of(db_path: Path, lo: float, hi: float) -> list[dict]:
    """That day's voice memos, in the order they were made."""
    if not db_path.exists():
        return []
    conn = sqlite3.connect(f"file:{db_path.as_posix()}?mode=ro", uri=True)
    try:
        return recent_memos(conn, lo, hi, limit=200)[::-1]
    finally:
        conn.close()


def collect(db_path: Path, day: dt.date) -> dict:
    """The day's rooms: [{room, title, run, items: [(name, result|None, action)], alerts}], and totals."""
    data = iv.load(db_path, max_runs=60)
    lo, hi = _day_bounds(day)
    rooms = []
    for cl in data.get("checklists", []):
        runs = [r for r in cl["runs"] if lo <= r["ts"] < hi]
        if not runs:
            continue
        run = runs[-1]
        items = []
        for it in cl["items"]:
            res = run["results"].get(it["id"])
            act = (it.get("action", {}).get(res["grade"]) or DEFAULT_ACTION.get(res["grade"], "")) if res else ""
            items.append({"name": it["name"], "res": res, "action": act})
        rooms.append({"room": cl.get("room") or "", "title": cl.get("base") or cl["title"], "run": run,
                      "times": len(runs), "items": items, "alerts": cl.get("alerts", []),
                      "done": run["finished"] is not None})
    rooms.sort(key=lambda r: r["room"])
    totals = {g: 0 for g in GRADES}
    todo = []
    for r in rooms:
        for it in r["items"]:
            g = it["res"]["grade"] if it["res"] else None
            if g in totals:
                totals[g] += 1
            if g in ("위험", "주의", "확인 필요"):
                todo.append({"room": r["room"], "item": it["name"], "grade": g,
                             "measured": it["res"].get("measured") or "", "action": it["action"]})
    todo.sort(key=lambda t: -iv.RANK.get(t["grade"], 0))
    unseen = sum(1 for r in rooms for it in r["items"] if it["res"] is None)
    memos = memos_of(db_path, lo, hi)
    return {"day": day, "memos": memos, "rooms": rooms, "totals": totals, "todo": todo, "unseen": unseen,
            "done": sum(1 for r in rooms if r["done"])}


CSS = """
@page { size: A4; margin: 14mm 12mm; }
* { box-sizing: border-box; }
body { font-family: "Malgun Gothic", "Apple SD Gothic Neo", sans-serif; color: #1d2330; margin: 0;
       background: #eef1f5; font-size: 13px; line-height: 1.45; }
.sheet { max-width: 210mm; margin: 16px auto; background: #fff; padding: 14mm 12mm;
         box-shadow: 0 2px 12px rgba(0,0,0,.08); }
.bar { max-width: 210mm; margin: 16px auto 0; display: flex; gap: 8px; align-items: center; }
.bar button, .bar input { font: inherit; padding: 6px 12px; border: 1px solid #c8cfdb; border-radius: 6px; background: #fff; }
.bar button.primary { background: #1f4fd1; color: #fff; border-color: #1f4fd1; }
h1 { font-size: 22px; margin: 0; letter-spacing: -0.3px; }
.sub { color: #5b6475; margin-top: 4px; }
.head { display: flex; justify-content: space-between; align-items: flex-end; border-bottom: 2px solid #1d2330;
        padding-bottom: 8px; }
.stats { display: grid; grid-template-columns: repeat(6, 1fr); gap: 6px; margin: 12px 0 4px; }
.stat { border: 1px solid #dde2ea; border-radius: 6px; padding: 6px 8px; }
.stat b { display: block; font-size: 20px; }
.stat span { color: #5b6475; font-size: 11px; }
.stat.bad b { color: #c62828; } .stat.warn b { color: #b26a00; } .stat.chk b { color: #3d5a80; }
h2 { font-size: 15px; margin: 18px 0 6px; }
table { width: 100%; border-collapse: collapse; }
table.fixed { table-layout: fixed; }
th, td { border-bottom: 1px solid #e3e7ee; padding: 5px 6px; text-align: left; vertical-align: top; }
th { background: #f4f6f9; font-weight: 600; font-size: 12px; color: #3a4252; }
td.t { white-space: nowrap; color: #5b6475; }
.badge { display: inline-block; padding: 1px 7px; border-radius: 10px; font-size: 11.5px; font-weight: 600; }
.badge.ok { background: #e3f4e6; color: #1e7b34; } .badge.warn { background: #fff1d6; color: #8a5300; }
.badge.bad { background: #fde3e3; color: #b71c1c; } .badge.chk { background: #e5ecf6; color: #34507a; }
.badge.skip, .badge.none { background: #eceff3; color: #6b7280; }
.room { break-inside: avoid; margin-top: 14px; }
.room h3 { font-size: 14px; margin: 0 0 4px; display: flex; gap: 8px; align-items: center; }
.room h3 small { color: #5b6475; font-weight: 400; }
.said { color: #5b6475; font-size: 12px; }
.alert { color: #8a5300; font-size: 12px; margin-top: 4px; }
.none-msg { color: #5b6475; padding: 18px 0; }
.foot { margin-top: 18px; color: #8a93a3; font-size: 11px; border-top: 1px solid #e3e7ee; padding-top: 6px; }
@media print { body { background: #fff; } .bar { display: none; } .sheet { margin: 0; padding: 0; box-shadow: none; max-width: none; } }
"""


def _badge(g: str | None) -> str:
    if not g:
        return '<span class="badge none">안 봄</span>'
    return f'<span class="badge {BADGE.get(g, "none")}">{html.escape(g)}</span>'


def render(rep: dict) -> str:
    e = html.escape
    day: dt.date = rep["day"]
    t = rep["totals"]
    out = [f"""<!DOCTYPE html><html lang="ko"><head><meta charset="utf-8">
<title>점검 보고서 {day.isoformat()}</title><style>{CSS}</style></head><body>
<div class="bar"><input type="date" id="d" value="{day.isoformat()}">
<button onclick="location.search='?date='+document.getElementById('d').value">이 날짜 보기</button>
<button class="primary" onclick="print()">PDF로 저장 / 인쇄</button></div>
<div class="sheet">
<div class="head"><div><h1>점검 보고서</h1>
<div class="sub">{day.year}년 {day.month}월 {day.day}일 · 음성 점검 기록(HoloLens)에서 자동 작성</div></div>
<div class="sub">작성 {dt.datetime.now().strftime("%Y-%m-%d %H:%M")}</div></div>
<div class="stats">
<div class="stat"><b>{len(rep["rooms"])}</b><span>점검한 방 (끝냄 {rep["done"]})</span></div>
<div class="stat bad"><b>{t["위험"]}</b><span>위험</span></div>
<div class="stat warn"><b>{t["주의"]}</b><span>주의</span></div>
<div class="stat chk"><b>{t["확인 필요"]}</b><span>확인 필요</span></div>
<div class="stat"><b>{t["정상"]}</b><span>정상</span></div>
<div class="stat"><b>{t[iv.SKIPPED] + rep["unseen"]}</b><span>건너뜀 · 안 봄</span></div>
</div>"""]
    if not rep["rooms"]:
        out.append('<div class="none-msg">이 날짜에는 점검 기록이 없어요.</div>')
    else:
        out.append("<h2>조치가 필요한 항목</h2>")
        if rep["todo"]:
            out.append('<table class="fixed"><colgroup><col style="width:12%"><col style="width:18%"><col style="width:13%">'
                       '<col style="width:17%"><col></colgroup><tr><th>방</th><th>항목</th><th>판정</th><th>상태</th><th>조치</th></tr>')
            for x in rep["todo"]:
                out.append(f"<tr><td>{e(x['room'] or '-')}</td><td>{e(x['item'])}</td><td class='g'>{_badge(x['grade'])}</td>"
                           f"<td>{e(x['measured'])}</td><td>{e(x['action'] or '-')}</td></tr>")
            out.append("</table>")
        else:
            out.append('<div class="said">없음: 본 항목이 모두 정상이에요.</div>')
        out.append("<h2>방별 결과</h2>")
        for r in rep["rooms"]:
            run = r["run"]
            state = "끝냄" if r["done"] else "진행 중"
            again = f" · 오늘 {r['times']}회 중 마지막" if r["times"] > 1 else ""
            when = f"{_hm(run['ts'])} ~ {_hm(run['finished'])}" if r["done"] else f"{_hm(run['ts'])} 시작"
            out.append(f"""<div class="room"><h3>{e(r['room'] or '방 미지정')} <small>{e(r['title'])} · {when}
· {state}{again}</small></h3>
<table class="fixed"><colgroup><col style="width:22%"><col style="width:13%"><col style="width:17%"><col><col style="width:9%"></colgroup>
<tr><th>항목</th><th>판정</th><th>상태</th><th>점검자가 말한 것</th><th>시각</th></tr>""")
            for it in r["items"]:
                res = it["res"]
                if res is None:
                    out.append(f"<tr><td>{e(it['name'])}</td><td class='g'>{_badge(None)}</td><td>-</td><td>-</td><td class='t'>-</td></tr>")
                    continue
                out.append(f"<tr><td>{e(it['name'])}</td><td class='g'>{_badge(res['grade'])}</td>"
                           f"<td>{e(res.get('measured') or '-')}</td><td class='said'>{e(res.get('said') or '-')}</td>"
                           f"<td class='t'>{_hm(res.get('ts'))}</td></tr>")
            out.append("</table>")
            for a in r["alerts"]:
                out.append(f"<div class='alert'>추세: {e(a['item'])} {e(a['text'])}"
                           + (f" · {e(a['action'])}" if a.get("action") else "") + "</div>")
            out.append("</div>")
    if rep["memos"]:
        out.append('<h2>음성 메모</h2><table class="fixed"><colgroup><col style="width:18%"><col><col style="width:16%"></colgroup>'
                   '<tr><th>장소</th><th>기록한 말 (받아 적은 그대로)</th><th>시각</th></tr>')
        for m in rep["memos"]:
            where = " · ".join(x for x in (m["room"], m["spot"]) if x) or "-"
            out.append(f"<tr><td>{e(where)}</td><td>{'<br>'.join(e(x) for x in m['lines'])}</td>"
                       f"<td class='t'>{_hm(m['ts'])}{' ~ ' + _hm(m['finished']) if m['finished'] else ''}</td></tr>")
        out.append("</table>")
    out.append('<div class="foot">판정은 점검표의 규칙(상태·수치 기준)으로 매겼어요. 추세는 같은 방의 지난 점검과 비교한 거예요.</div>')
    out.append("</div></body></html>")
    return "".join(out)


def page(db_path: Path, day: str | None = None) -> bytes:
    try:
        d = dt.date.fromisoformat(day) if day else dt.date.today()
    except ValueError:
        d = dt.date.today()
    return render(collect(db_path, d)).encode("utf-8")


def main() -> None:
    day = sys.argv[1] if len(sys.argv) > 1 else None
    db = ROOT / "data" / "301.objects.db"
    d = dt.date.fromisoformat(day) if day else dt.date.today()
    out = ROOT / "data" / f"checklist-report-{d.isoformat()}.html"
    out.write_bytes(page(db, d.isoformat()))
    print(f"보고서 -> {out}")


if __name__ == "__main__":
    main()
