"""Speech-to-text with faster-whisper on the laptop CPU (int8).

The headset streams raw PCM16 mono; this module turns one utterance into text.
Whisper is trained on subtitles, so on silence or noise it likes to invent stock
phrases ("시청해 주셔서 감사합니다"). Three guards against that:
  1. Silero VAD inside faster-whisper drops non-speech before decoding
  2. segments the model itself flags as probably-not-speech are discarded
  3. a short blacklist of known subtitle hallucinations
Words it mishears all the same ("점검표 뛰어줘", "창문 닮겼어") are fixed from rules/stt_fix.json.
"""
from __future__ import annotations

import json
import logging
import os
import re
import zlib
import threading
import time
import wave
from dataclasses import dataclass
from pathlib import Path
from typing import Callable, Optional

import numpy as np

log = logging.getLogger("holoclassroom.stt")

# Domain words bias decoding toward what people actually say in this app.
# words the glasses hear most: Whisper leans toward them on unclear audio
PROMPT = ("홀로야, 점검표 띄워줘, 마감 점검 시작, 점검 종료, 남은 거 뭐야, 다 꺼졌어, 켜져 있어, "
          "잠갔어, 닫혔어, 열려 있어, PC 모니터, 실내등, 출입문, 창문, 재산표 읽어줘, 12번 PC 어디야, "
          "이 자리, 여기로 바꿔, 원래 자리 어디야, 301호, 307호, 화장실, 비상구, 가는 길 알려줘, 안내 꺼줘, "
          "기록해줘, 기록 종료, 그만, 네, 아니요, 취소")

PROMPT_EN = ("Hey Holo, start the checklist. Finish the checklist. What's left? Skip. The PCs are off. The lights are off. "
             "The lights are still on. The door is locked. The windows are closed. Take me to room 301. Where is PC 12? "
             "Where is the emergency exit? Read the asset tag. Stop guidance. Stop. Yes. No. Cancel. Korean, please.")

FIXES = Path(__file__).resolve().parents[1] / "rules" / "stt_fix.json"
_fixes: tuple[float, list[tuple[re.Pattern, str]]] = (-1.0, [])


def correct(text: str) -> str:
    """Words Whisper mishears all the same, put right (rules/stt_fix.json, re-read when it changes)."""
    global _fixes
    try:
        mtime = FIXES.stat().st_mtime
    except OSError:
        return text
    if mtime != _fixes[0]:
        try:
            rules = [(re.compile(f["heard"]), f["say"]) for f in json.loads(FIXES.read_text(encoding="utf-8"))["fixes"]]
        except (OSError, ValueError, KeyError, re.error) as e:
            log.warning("stt_fix.json not used: %s", e)
            rules = []
        _fixes = (mtime, rules)
    out = text
    for pat, say in _fixes[1]:
        out = pat.sub(say, out)
    if out != text:
        log.info("stt fixed: %r -> %r", text, out)
    return out

HALLUCINATIONS = re.compile(
    r"시청\s*해\s*주셔서|구독|좋아요\s*와|MBC|KBS|SBS|자막|다음\s*영상|^\s*감사합니다\.?\s*$"
    r"|thanks?\s+(?:you\s+)?(?:so\s+much\s+)?for\s+watching|subscribe|^\W*(?:thank\s+you|bye|you)\W*$", re.IGNORECASE)

TARGET_RATE = 16000
VAD = {"min_silence_duration_ms": 300}


@dataclass
class Transcript:
    text: str
    audio_s: float
    ms: float
    lang: str = "ko"                   # what it was written down in
    raw: str = ""                      # before rules/stt_fix.json (tools.stt_eval compares the two)


class Transcriber:
    def __init__(self, model: str = "small", device: str = "cpu", compute_type: str = "int8"):
        self.model_name, self.device, self.compute_type = model, device, compute_type
        self.prompt: Optional[str] = PROMPT   # tools.stt_eval sets None to measure what the hint adds
        self._model = None
        self._load_lock = threading.Lock()
        self._run_lock = threading.Lock()     # one decode at a time; CTranslate2 already uses all cores

    def load(self) -> None:
        """Load (downloading on first use) and warm up. Call once at startup."""
        with self._load_lock:
            if self._model is not None:
                return
            from faster_whisper import WhisperModel

            class Model(WhisperModel):
                """Hands out `ready` once instead of encoding the same audio again: that is most of the time
                a decode takes, and telling the language needs it too."""
                ready = None

                def encode(self, features):
                    out, self.ready = self.ready, None
                    return super().encode(features) if out is None else out

            t0 = time.perf_counter()
            # more threads than ~8 stops helping on a laptop (measured: 8 -> 2.4 s, 14 -> 2.2 s)
            threads = min(8, max(4, (os.cpu_count() or 8) // 2))
            self._model = Model(self.model_name, device=self.device,
                                compute_type=self.compute_type, cpu_threads=threads)
            self._decode(np.zeros(TARGET_RATE // 2, dtype=np.float32))   # first call pays JIT/alloc costs
            log.info("whisper %s (%s/%s) ready in %.1fs", self.model_name, self.device,
                     self.compute_type, time.perf_counter() - t0)

    def transcribe(self, pcm16: bytes, sample_rate: int = TARGET_RATE, lang: str = "ko",
                   wake: Optional[Callable[[str], Optional[str]]] = None) -> Transcript:
        """`lang` is what is spoken now. `wake` tells the language a text's wake word asks for (None: it has
        none); with it, speech that opens with the other language's wake word is written down in that one."""
        self.load()
        audio = np.frombuffer(pcm16, dtype="<i2").astype(np.float32) / 32768.0
        if sample_rate != TARGET_RATE and audio.size:
            n = int(audio.size * TARGET_RATE / sample_rate)
            audio = np.interp(np.linspace(0, audio.size - 1, n), np.arange(audio.size), audio).astype(np.float32)
        t0 = time.perf_counter()
        raw = ""
        if audio.size >= TARGET_RATE // 5:
            with self._run_lock:
                raw, lang = self._by_wake(audio, lang, wake) if wake else (self._decode(audio, lang), lang)
        return Transcript(text=correct(raw), lang=lang, audio_s=round(audio.size / TARGET_RATE, 2),
                          ms=round((time.perf_counter() - t0) * 1000, 1), raw=raw)

    def _by_wake(self, audio: np.ndarray, lang: str, wake: Callable[[str], Optional[str]]) -> tuple[str, str]:
        """(text, language). The sound only suggests a language, the wake word decides: talk without one stays
        in `lang`, so Korean spoken next to someone on the English screen does not switch it."""
        from faster_whisper.audio import pad_or_trim
        from faster_whisper.vad import VadOptions, collect_chunks, get_speech_timestamps
        chunks = get_speech_timestamps(audio, VadOptions(**VAD))
        if not chunks:
            return "", lang
        audio = np.concatenate(collect_chunks(audio, chunks)[0])
        features = self._model.feature_extractor(audio)[..., :-1]        # cut as transcribe() cuts its first window
        encoded = self._model.encode(pad_or_trim(features[..., :self._model.feature_extractor.nb_max_frames]))
        p = dict(self._model.model.detect_language(encoded)[0])
        ko, en = p.get("<|ko|>", 0.0), p.get("<|en|>", 0.0)
        # of these two only: "홀로야, 화장실 어디야" was ko 0.23, en 0.00. Both near 0 tells nothing
        heard = lang if ko + en < 0.1 or max(ko, en) < 0.8 * (ko + en) else "ko" if ko > en else "en"

        def decode(as_lang: str) -> str:
            self._model.ready = encoded
            try:
                return self._decode(audio, as_lang, vad=False)
            finally:
                self._model.ready = None

        text = decode(heard)
        want = wake(correct(text)) or lang
        return (text if want == heard else decode(want)), want

    def _decode(self, audio: np.ndarray, lang: str = "ko", vad: bool = True) -> str:
        segments, _ = self._model.transcribe(
            audio, language=lang, beam_size=5, vad_filter=vad,   # 5 candidates: fewer misheard words, a bit slower
            # no temperature fallback: on unclear audio it re-decodes up to 5x (2.4 s -> 6 s)
            # and only produces a more confident wrong guess
            temperature=0.0,
            vad_parameters=VAD if vad else None,
            initial_prompt=PROMPT_EN if lang == "en" else self.prompt, condition_on_previous_text=False,
            without_timestamps=True)
        # compression_ratio > 2.4: the text repeats itself ("기능, 기능, 기능, …"),
        # Whisper's classic loop on noise
        parts = [s.text.strip() for s in segments
                 if s.no_speech_prob < 0.6 and s.avg_logprob > -1.0
                 and s.compression_ratio <= 2.4]
        text = " ".join(p for p in parts if p).strip()
        if HALLUCINATIONS.search(text) or _repetitive(text):
            log.info("dropped likely hallucination: %r", text)
            return ""
        return text


def _repetitive(text: str) -> bool:
    """Same few words looping (gzip squeezes it far more than real speech)."""
    raw = text.encode("utf-8")
    return len(raw) > 40 and len(raw) / len(zlib.compress(raw)) > 2.4


class Endpointer:
    """Finds where a sentence ends while it is still being streamed (Silero VAD, the same model as in
    transcribe()). The glasses judge by loudness alone, so in a noisy room their stream never goes quiet and a
    sentence waited for the length cap; this asks "is it a voice" instead.

    feed() a PCM16 chunk (16 kHz) -> None, "end" (a sentence is complete: audio()) or "idle" (nobody spoke)."""
    WINDOW, CONTEXT = 512, 64              # what Silero v6 takes at 16 kHz: 32 ms + the 4 ms before it
    ON, OFF = 0.5, 0.35                    # same thresholds as faster-whisper's VadOptions

    def __init__(self, silence_ms: int = 600, min_speech_ms: int = 120, max_speech_s: float = 8.0,
                 idle_s: float = 10.0, pad_ms: int = 400):
        ms = TARGET_RATE // 1000
        self.silence, self.min_speech, self.pad = silence_ms * ms, min_speech_ms * ms, pad_ms * ms
        self.max_speech, self.idle = int(max_speech_s * TARGET_RATE), int(idle_s * TARGET_RATE)
        self._pcm = bytearray()            # what is kept; its first sample is sample `_base` of the stream
        self._base = self._pos = 0         # `_pos`: samples judged so far
        self._start: Optional[int] = None  # where the voice began, None while nobody speaks
        self._last = self._voiced = 0      # end of the last voiced window; voiced samples since _start
        self._quiet_from = 0
        self._h = self._c = np.zeros((1, 1, 128), dtype=np.float32)
        self._context = np.zeros(self.CONTEXT, dtype=np.float32)

    @staticmethod
    def load() -> None:
        from faster_whisper.vad import get_vad_model
        get_vad_model()

    @property
    def speaking(self) -> bool:
        return self._start is not None

    def audio(self) -> bytes:
        """The sentence with a little before it; nothing when no voice was heard."""
        return bytes(self._pcm) if self.speaking else b""

    def _probs(self, x: np.ndarray) -> np.ndarray:
        """Voice probability of each window; the model's state goes on from the chunk before."""
        from faster_whisper.vad import get_vad_model
        joined = np.concatenate([self._context, x])
        n = len(x) // self.WINDOW
        batch = np.stack([joined[i * self.WINDOW:(i + 1) * self.WINDOW + self.CONTEXT] for i in range(n)])
        self._context = joined[-self.CONTEXT:]
        out, self._h, self._c = get_vad_model().session.run(None, {"input": batch, "h": self._h, "c": self._c})
        return np.asarray(out).reshape(-1)

    def feed(self, pcm16: bytes) -> Optional[str]:
        self._pcm.extend(pcm16)
        have = self._base + len(self._pcm) // 2 - self._pos
        n = have // self.WINDOW * self.WINDOW
        if n == 0:
            return None
        at = (self._pos - self._base) * 2
        x = np.frombuffer(bytes(self._pcm[at:at + n * 2]), dtype="<i2").astype(np.float32) / 32768.0
        for p in self._probs(x):
            begin, self._pos = self._pos, self._pos + self.WINDOW
            if p >= self.ON or (self.speaking and p >= self.OFF):
                if not self.speaking:
                    self._start, self._voiced = begin, 0
                self._last = self._pos
                self._voiced += self.WINDOW
            if not self.speaking:
                continue
            if self._pos - self._last >= self.silence:
                if self._voiced >= self.min_speech:
                    return "end"
                self._start, self._quiet_from = None, self._pos      # a click, not a word
            elif self._pos - self._start >= self.max_speech:
                return "end"
        if not self.speaking:
            if self._pos - self._quiet_from >= self.idle:
                return "idle"
            drop = self._pos - self.pad - self._base                 # noise before the sentence is not kept
            if drop > 0:
                del self._pcm[:drop * 2]
                self._base += drop
        return None


def write_wav(path: str | Path, pcm16: bytes, rate: int) -> None:
    """Mono PCM16 as a .wav: what the server keeps (--save-audio) and tools.stt_record writes alike."""
    with wave.open(str(path), "wb") as w:
        w.setnchannels(1)
        w.setsampwidth(2)
        w.setframerate(rate)
        w.writeframes(pcm16)


def read_wav(path: str | Path) -> tuple[bytes, int]:
    with wave.open(str(path), "rb") as w:
        return w.readframes(w.getnframes()), w.getframerate()


def make_transcriber(name: str) -> Optional[Transcriber]:
    """'none' disables STT; otherwise a faster-whisper model size (tiny/base/small/medium)."""
    return None if name == "none" else Transcriber(name)
