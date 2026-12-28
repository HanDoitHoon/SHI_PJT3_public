"""Record the STT measurement sentences (fixtures/stt_eval.json), one at a time.

  홀로렌즈 마이크: the server keeps what the glasses hear (run it with --save-audio data/stt_eval/holo);
  this tool shows each sentence and tells the server which one it is (data/stt_eval/holo/label.txt).
  While label.txt exists the server only records: nothing said is carried out.
      .venv\\Scripts\\python -m tools.stt_record holo

  PC 마이크 (헤드셋 등): this tool records from the PC's default microphone itself.
      .venv\\Scripts\\python -m tools.stt_record pc            -> data/stt_eval/pc
      .venv\\Scripts\\python -m tools.stt_record pc --out headset

Each sentence: Enter = next, r = say it again (another take), q = stop.
Then: .venv\\Scripts\\python -m tools.stt_eval data/stt_eval/holo data/stt_eval/pc
"""
from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT))

from server.stt import write_wav  # noqa: E402

SENTENCES = ROOT / "fixtures" / "stt_eval.json"
RATE = 16000


def sentences() -> list[dict]:
    return json.loads(SENTENCES.read_text(encoding="utf-8"))["sentences"]


def walk(folder: Path, keys: str, take, show=None) -> None:
    """Each sentence in turn: show(s) before asking (holo: tell the server), then take(s, takes so far,
    key typed) says whether to go on to the next one. q stops."""
    folder.mkdir(parents=True, exist_ok=True)
    items = sentences()
    i = 0
    while i < len(items):
        s = items[i]
        if show:
            show(s)
        got = len(list(folder.glob(f"{s['id']}_*.wav")))
        k = input(f"[{i + 1}/{len(items)}] {s['id']}  \"{s['text']}\"  (녹음 {got}개)  {keys} q=끝 > ").strip().lower()
        if k == "q":
            break
        if take(s, got, k):
            i += 1
    print(f"\n끝. {len(list(folder.glob('*.wav')))}개 녹음: {folder}")


def holo(folder: Path) -> None:
    label = folder / "label.txt"
    print(f"서버를 --save-audio {folder.relative_to(ROOT)} 로 켠 상태여야 합니다.")
    print("문장이 나오면 홀로렌즈를 쓰고 그대로 말하세요. 녹음 중엔 명령이 실행되지 않습니다.\n")
    try:
        walk(folder, "Enter=다음 r=다시", lambda s, got, k: k != "r",
             show=lambda s: label.write_text(s["id"], encoding="utf-8"))
    finally:
        label.unlink(missing_ok=True)       # the server acts on speech again


def pc(folder: Path) -> None:
    import numpy as np
    import sounddevice as sd
    print(f"마이크: {sd.query_devices(kind='input')['name']}")
    print("Enter로 녹음 시작, 말한 뒤 Enter로 끝.\n")

    def take(s: dict, got: int, k: str) -> bool:
        if k == "s":
            return True
        chunks: list = []
        with sd.InputStream(samplerate=RATE, channels=1, dtype="int16",
                            callback=lambda data, *_: chunks.append(data.copy())):
            input("  ● 녹음 중... 말한 뒤 Enter ")
        pcm = np.concatenate(chunks).tobytes() if chunks else b""
        name = folder / f"{s['id']}_{got + 1}.wav"
        write_wav(name, pcm, RATE)
        print(f"  저장 {name.name} ({len(pcm) / 2 / RATE:.1f}초)")
        return input("  다시 녹음? r / Enter=다음 > ").strip().lower() != "r"

    walk(folder, "Enter=녹음 s=건너뛰기", take)


def main() -> None:
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    p = argparse.ArgumentParser(description="STT 측정 문장 녹음")
    p.add_argument("mic", choices=["holo", "pc"], help="holo: 홀로렌즈 마이크(서버가 저장), pc: 이 PC의 마이크")
    p.add_argument("--out", default=None, help="data/stt_eval/<이름> (기본: holo 또는 pc)")
    a = p.parse_args()
    folder = ROOT / "data" / "stt_eval" / (a.out or a.mic)
    (holo if a.mic == "holo" else pc)(folder)


if __name__ == "__main__":
    main()
