"""Which YOLO model (and runtime) to use for "이거 확인해줘": accuracy and speed on our own photos.

Photos (HoloLens photos of 301호 monitors; any size) in three folders:
    data/vision/on/    a monitor in the middle, switched on
    data/vision/off/   a monitor in the middle, switched off
    data/vision/none/  no monitor in the middle (a wall, a desk, a person)

    .venv\\Scripts\\python -m tools.eval_vision
    .venv\\Scripts\\python -m tools.eval_vision --models yolo11n,yolo26n,yolo11s,yolo11n:openvino

name:openvino = the same model exported for Intel CPUs/GPUs (OpenVINO), to compare speed.
Scores per model:
    모니터 찾음    on/off photos where a monitor was found in the middle
    켜짐/꺼짐 정확 of those, the state right (screen light, server/vision.py screen_state)
    없음 정확      none photos where nothing was taken for a monitor
    확신 낮음      answers below the confidence the server acts on (asked to the person instead)
    처리 시간      median ms per photo on this laptop (first photo, loading, left out)
Report: data/vision/report_<time>.md (+ the misses).
"""
from __future__ import annotations

import argparse
import sys
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))

from server.service import LOOK_SURE                     # noqa: E402
from server.vision import ObjectDetector                  # noqa: E402
from tools import evalfmt                                 # noqa: E402

DATA = ROOT / "data" / "vision"
KINDS = ("on", "off", "none")
PHOTO = (".jpg", ".jpeg", ".png")


def photos(folder: Path) -> list[tuple[str, Path]]:
    out = []
    for kind in KINDS:
        d = folder / kind
        if d.is_dir():
            out += [(kind, p) for p in sorted(d.iterdir()) if p.suffix.lower() in PHOTO]
    return out


def detector(spec: str) -> ObjectDetector:
    """yolo11n -> the .pt; yolo11n:openvino -> exported once to models/yolo11n_openvino_model."""
    name, _, runtime = spec.partition(":")
    if runtime == "openvino":
        print(f"  {name} -> OpenVINO (처음 한 번 변환)…")
        name = ObjectDetector(name).export_openvino().name
    return ObjectDetector(name, label=spec).load()


def main() -> None:
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    ap = argparse.ArgumentParser(description="비전 모델 비교 (모니터 켜짐/꺼짐)")
    ap.add_argument("--models", default="yolo11n,yolo26n,yolo11s", help="쉼표로 여러 개, 이름:openvino 가능")
    ap.add_argument("--data", default=str(DATA), help="on/off/none 폴더가 든 곳")
    a = ap.parse_args()
    items = photos(Path(a.data))
    if not items:
        print(f"사진이 없어요: {a.data}\\{{on,off,none}}\\*.jpg")
        return
    print(f"사진 {len(items)}장: " + ", ".join(f"{k} {sum(1 for x, _ in items if x == k)}" for k in KINDS))
    rows, misses = [], []
    for spec in a.models.split(","):
        print(f"\n{spec}")
        d = detector(spec)
        d.look(items[0][1].read_bytes())                    # warm-up: not timed
        found = right = shown = none_ok = none_n = unsure = 0
        ms: list[float] = []
        for kind, p in items:
            look = d.look(p.read_bytes())
            ms.append(look.ms)
            t = look.target
            if kind == "none":
                none_n += 1
                ok = t is None or t.conf < LOOK_SURE
                none_ok += ok
                if not ok:
                    misses.append((spec, p.name, "없음", f"{t.label} {t.conf * 100:.0f}%"))
                continue
            shown += 1
            if t is None:
                misses.append((spec, p.name, kind, "못 찾음"))
                continue
            found += 1
            if t.conf < LOOK_SURE:
                unsure += 1
            if t.state == kind:
                right += 1
            else:
                misses.append((spec, p.name, kind, f"{t.state} (밝기 {t.light:.0f}, {t.conf * 100:.0f}%)"))
        pct = evalfmt.pct
        rows.append([spec, pct(found, shown), pct(right, found), pct(none_ok, none_n), pct(unsure, found),
                     evalfmt.ms(ms)])
        print("  " + " | ".join(rows[-1][1:]))

    head = ["모델", "모니터 찾음", "켜짐/꺼짐 정확", "없음 정확", "확신 낮음", "처리 시간"]
    table = ["| " + " | ".join(head) + " |", "|" + "---|" * len(head)] + ["| " + " | ".join(r) + " |" for r in rows]
    miss = ["| 모델 | 사진 | 정답 | 결과 |", "|---|---|---|---|"] + [f"| {m} | {f} | {w} | {g} |" for m, f, w, g in misses]
    DATA.mkdir(parents=True, exist_ok=True)
    out = DATA / f"report_{time.strftime('%Y%m%d_%H%M')}.md"
    out.write_text("# 비전 모델 비교 (모니터 켜짐/꺼짐)\n\n" + "\n".join(table)
                   + f"\n\n확신 기준 {LOOK_SURE:.0%}: 그보다 낮으면 서버가 판정하지 않고 사람에게 확인을 부탁함.\n\n"
                   + "## 틀린 것\n\n" + "\n".join(miss) + "\n", encoding="utf-8")
    print("\n" + "\n".join(table) + f"\n\n보고서: {out}")


if __name__ == "__main__":
    main()
