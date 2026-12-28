"""Score speech recognition on recorded sentences (tools.stt_record), so changes can be compared in numbers.

    .venv\\Scripts\\python -m tools.stt_eval data/stt_eval/holo data/stt_eval/pc
    .venv\\Scripts\\python -m tools.stt_eval data/stt_eval/holo --models small,medium

Each folder (one microphone) is decoded under four settings, to show what each part adds:
    기본 모델        Whisper only
    +힌트 문장       initial_prompt with the app's words (server/stt.py PROMPT)
    +교정 규칙       rules/stt_fix.json only
    현재 설정        both (what the server runs)
Scores, per folder and setting:
    글자 오류율(CER)  edits needed / letters in the sentence (spaces and punctuation ignored)
    문장 정확         heard exactly (same normalisation)
    호출어 인식       sentences that start with 홀로야: the wake word was found
    명령 일치         sentences Fast-Path knows: the same command came out
    처리 시간         decode time per utterance
A report goes to data/stt_eval/report_<time>.md with the worst sentences.
"""
from __future__ import annotations

import argparse
import json
import re
import sys
import time
from dataclasses import dataclass, field
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))

from server import fastpath  # noqa: E402
from server.stt import PROMPT, Transcriber, read_wav  # noqa: E402
from tools import evalfmt                            # noqa: E402

SENTENCES = ROOT / "fixtures" / "stt_eval.json"
# (whisper given the hint sentence, the correction table applied) -> what the report calls it
SETTINGS = {(False, False): "기본 모델", (True, False): "+힌트 문장",
            (False, True): "+교정 규칙", (True, True): "현재 설정"}


def norm(text: str) -> str:
    t = text.lower()
    t = re.sub(r"피씨|피시", "pc", t)
    return re.sub(r"[\s.,!?~…'\"·:;]+", "", t)


def edits(a: str, b: str) -> int:
    prev = list(range(len(b) + 1))
    for i, ca in enumerate(a, 1):
        cur = [i]
        for j, cb in enumerate(b, 1):
            cur.append(min(prev[j] + 1, cur[j - 1] + 1, prev[j - 1] + (ca != cb)))
        prev = cur
    return prev[-1]


def command(text: str):
    hit = fastpath.match_heard(text)
    return hit[0] if hit else None


@dataclass
class Score:
    err: int = 0
    letters: int = 0
    exact: int = 0
    n: int = 0
    wake_ok: int = 0
    wake_n: int = 0
    cmd_ok: int = 0
    cmd_n: int = 0
    ms: float = 0.0
    misses: list = field(default_factory=list)

    def add(self, ref: str, heard: str, ms: float, file: str) -> None:
        r, h = norm(ref), norm(heard)
        e = edits(r, h)
        self.err += e
        self.letters += len(r)
        self.exact += r == h
        self.n += 1
        self.ms += ms
        if fastpath.WAKE_RE.match(ref):
            self.wake_n += 1
            self.wake_ok += bool(fastpath.WAKE_RE.match(heard))
        want = command(ref)
        if want:
            self.cmd_n += 1
            self.cmd_ok += command(heard) == want
        if e:
            self.misses.append((e / max(1, len(r)), file, ref, heard))

    def row(self) -> list[str]:
        return [f"{100 * self.err / max(1, self.letters):.1f}%", evalfmt.pct(self.exact, self.n),
                evalfmt.pct(self.wake_ok, self.wake_n), evalfmt.pct(self.cmd_ok, self.cmd_n),
                f"{self.ms / max(1, self.n) / 1000:.2f}초"]


def recordings(folder: Path, refs: dict[str, str]) -> list[tuple[Path, str]]:
    out = []
    for f in sorted(folder.glob("*.wav")):
        sid = f.stem.split("_")[0]
        if sid in refs:
            out.append((f, refs[sid]))
    return out


def main() -> None:
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    p = argparse.ArgumentParser(description="음성 인식 측정")
    p.add_argument("folders", nargs="+", help="녹음 폴더 (마이크마다 하나)")
    p.add_argument("--models", default="small", help="faster-whisper 크기, 쉼표로 여러 개 (tiny,base,small,medium)")
    a = p.parse_args()
    refs = {s["id"]: s["text"] for s in json.loads(SENTENCES.read_text(encoding="utf-8"))["sentences"]}
    sets = [(Path(f), recordings(Path(f), refs)) for f in a.folders]
    for folder, recs in sets:
        print(f"{folder}: {len(recs)}개 녹음")
    rows, worst = [], []
    for model in a.models.split(","):
        stt = Transcriber(model)
        print(f"\nwhisper {model} 불러오는 중…")
        stt.load()
        for folder, recs in sets:
            if not recs:
                continue
            scores = {k: Score() for k in SETTINGS}
            for hint in (False, True):          # one decode per hint setting: raw and corrected both come of it
                stt.prompt = PROMPT if hint else None
                for f, ref in recs:
                    tr = stt.transcribe(*read_wav(f))
                    scores[hint, False].add(ref, tr.raw, tr.ms, f.name)
                    scores[hint, True].add(ref, tr.text, tr.ms, f.name)
                print(f"  {folder.name} 힌트 {'켬' if hint else '끔'}: {len(recs)}개 완료")
            for k, name in SETTINGS.items():
                rows.append([folder.name, model, name, *scores[k].row()])
            cur = scores[True, True]
            worst += [(folder.name, model, *m) for m in sorted(cur.misses, reverse=True)[:8]]

    head = ["마이크", "모델", "설정", "글자 오류율", "문장 정확", "호출어 인식", "명령 일치", "처리 시간"]
    lines = ["| " + " | ".join(head) + " |", "|" + "---|" * len(head)]
    lines += ["| " + " | ".join(r) + " |" for r in rows]
    table = "\n".join(lines)
    print("\n" + table)
    miss = ["| 마이크 | 모델 | 오류율 | 파일 | 정답 | 들은 말 |", "|---|---|---|---|---|---|"]
    miss += [f"| {m} | {mo} | {r * 100:.0f}% | {f} | {ref} | {h or '(없음)'} |" for m, mo, r, f, ref, h in worst]
    out = ROOT / "data" / "stt_eval" / f"report_{time.strftime('%Y%m%d_%H%M')}.md"
    out.parent.mkdir(parents=True, exist_ok=True)
    out.write_text("# 음성 인식 측정\n\n" + table + "\n\n## 많이 틀린 문장 (현재 설정)\n\n" + "\n".join(miss) + "\n",
                   encoding="utf-8")
    print(f"\n보고서: {out}")


if __name__ == "__main__":
    main()
