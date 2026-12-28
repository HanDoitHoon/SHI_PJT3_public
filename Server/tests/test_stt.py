"""Whisper STT tests on synthesized Korean speech (tests/audio/*.wav, 16 kHz mono).
Slow: loads faster-whisper 'small' (downloads it on first run).
    .venv\\Scripts\\python -m unittest tests.test_stt -v
"""
import asyncio
import json
import time
import unittest
import wave
from pathlib import Path

import numpy as np
from websockets.asyncio.client import connect

from server import fastpath
from server.app import App, Config
from server.stt import Endpointer, Transcriber

AUDIO = Path(__file__).parent / "audio"
STT: Transcriber


def setUpModule():
    global STT
    STT = Transcriber("small")
    t0 = time.perf_counter()
    STT.load()
    print(f"\n  model load {time.perf_counter() - t0:.1f}s")


def pcm(name: str) -> bytes:
    with wave.open(str(AUDIO / f"{name}.wav")) as w:
        assert (w.getframerate(), w.getnchannels(), w.getsampwidth()) == (16000, 1, 2)
        return w.readframes(w.getnframes())


class Recognition(unittest.TestCase):
    def check(self, name, expect_rule):
        tr = STT.transcribe(pcm(name))
        rule = fastpath.match(tr.text)
        print(f"  {name:9s} {tr.audio_s:4.1f}s audio -> {tr.text!r}  ({tr.ms:.0f} ms, rule={rule and rule[0]})")
        self.assertEqual(rule and rule[0], expect_rule)
        return tr

    def test_relocate(self):
        self.check("relocate", "relocate_here")

    def test_show_home(self):
        self.check("home", "show_home")

    def test_confirm_phrase(self):
        self.check("confirm", "accept")             # "네, 바꿔줘"

    def test_bare_eung_is_not_trusted(self):
        # "응" comes back as "음" (a hesitation); it must not confirm a registry change
        self.check("yes", None)

    def test_open_question_goes_to_agent(self):
        tr = self.check("changes", None)
        self.assertIn("바뀐", tr.text)

    def test_silence_and_noise_give_nothing(self):
        rng = np.random.default_rng(0)
        silence = np.zeros(16000 * 2, dtype="<i2").tobytes()
        noise = (rng.normal(0, 600, 16000 * 2)).astype("<i2").tobytes()
        self.assertEqual(STT.transcribe(silence).text, "")
        self.assertEqual(STT.transcribe(noise).text, "")


def fan(samples: int, rms: float, seed: int = 0) -> np.ndarray:
    """Engine-room-like noise: low and steady."""
    x = np.convolve(np.random.default_rng(seed).standard_normal(samples), np.ones(12) / 12, "same")
    return x / np.sqrt((x * x).mean()) * rms


def in_noise(name: str, rms: float, before: float = 3.0, after: float = 4.0) -> tuple[bytes, float]:
    """The sentence in the middle of steady noise -> (PCM16, second it ends at)."""
    s = np.frombuffer(pcm(name), dtype="<i2").astype(np.float32) / 32768
    loud = np.flatnonzero(np.abs(s) > 0.01)
    s = s[loud[0]:loud[-1] + 1]
    s = s * (0.1 / np.sqrt((s * s).mean()))
    a = int(before * 16000)
    x = fan(a + s.size + int(after * 16000), rms) if rms else np.zeros(a + s.size + int(after * 16000))
    x[a:a + s.size] += s
    return (np.clip(x, -1, 1) * 32767).astype("<i2").tobytes(), (a + s.size) / 16000


def stream(e: Endpointer, data: bytes, chunk: int = 3200):
    """Fed as the glasses send it (~100 ms) -> (what ended it, second in the stream)."""
    for i in range(0, len(data), chunk):
        got = e.feed(data[i:i + chunk])
        if got:
            return got, (i + chunk) / 32000
    return None, len(data) / 32000


class SentenceEnd(unittest.TestCase):
    def test_found_soon_after_the_voice_stops_in_any_noise(self):
        for rms in (0, 0.01, 0.03, 0.05):
            with self.subTest(noise=rms):
                data, end = in_noise("home", rms)
                e = Endpointer()
                got, at = stream(e, data)
                self.assertEqual(got, "end")
                self.assertGreater(at, end - 0.1)               # not cut short
                self.assertLess(at - end, 1.1)                  # was: up to the 8 s cap
                self.assertEqual(fastpath.match(STT.transcribe(e.audio()).text)[0], "show_home")

    def test_noise_alone_is_idle_and_kept_short(self):
        e = Endpointer()
        got, at = stream(e, (np.clip(fan(16000 * 12, 0.05), -1, 1) * 32767).astype("<i2").tobytes())
        self.assertEqual(got, "idle")
        self.assertAlmostEqual(at, 10.0, delta=0.3)
        self.assertEqual(e.audio(), b"")
        self.assertLess(len(e._pcm), 32000)

    def test_same_probabilities_as_the_whole_clip_at_once(self):
        from faster_whisper.vad import get_vad_model
        x = np.frombuffer(pcm("home"), dtype="<i2").astype(np.float32) / 32768
        x = x[:x.size // 512 * 512]
        e = Endpointer()
        parts = [e._probs(x[i:i + 512 * 3]) for i in range(0, x.size, 512 * 3)]
        np.testing.assert_allclose(np.concatenate(parts), get_vad_model()(x.copy()).reshape(-1), atol=1e-3)


class SpeechOverSocket(unittest.IsolatedAsyncioTestCase):
    async def asyncSetUp(self):
        self.app = App(Config(host="127.0.0.1", port=0, db_path=":memory:", stt="none", agent_delay=0.05))
        self.app.dispatch.stt = STT                       # share the loaded model
        self.server = await self.app.start()
        self.ws = await connect(f"ws://127.0.0.1:{self.server.sockets[0].getsockname()[1]}")

    async def asyncTearDown(self):
        await self.ws.close()
        self.server.close()
        await self.server.wait_closed()

    async def send(self, **m):
        await self.ws.send(json.dumps(m, ensure_ascii=False))

    async def recv(self):
        return json.loads(await asyncio.wait_for(self.ws.recv(), 30))

    async def speak(self, rid, name, gaze=None):
        await self.send(type="audio_start", reqId=rid, sampleRate=16000, gazeId=gaze)
        data = pcm(name)
        for i in range(0, len(data), 3200):              # 100 ms chunks, like the headset
            await self.ws.send(data[i:i + 3200])
        t0 = time.perf_counter()
        await self.send(type="audio_end", reqId=rid)
        m = await self.recv()
        print(f"  {name}: end-of-speech -> reply {(time.perf_counter() - t0) * 1000:.0f} ms "
              f"(stt {m.get('sttMs')} ms) heard {m.get('transcript')!r}")
        return m

    async def test_spoken_relocate(self):
        await self.send(type="touch", reqId="a", objectId="DEMO-PC-006")
        await self.recv()
        await self.send(type="photo", reqId="b", objectId="DEMO-PC-006", decoded="2023-0002")
        await self.recv()
        m = await self.speak("c", "relocate", gaze="DEMO-PC-006")
        self.assertEqual((m["reqId"], m["source"]), ("c", "fastpath"))
        self.assertIn({"kind": "move", "assetId": "PC-002", "toSlot": "DEMO-PC-006"}, m["actions"])

    async def test_cancelled_stream_gets_no_reply(self):
        await self.send(type="audio_start", reqId="x")
        await self.ws.send(pcm("yes"))
        await self.send(type="audio_end", reqId="x", cancel=True)
        await self.send(type="touch", reqId="y", objectId="DEMO-PC-001")
        self.assertEqual((await self.recv())["reqId"], "y")

    async def test_server_ends_the_sentence_in_noise(self):
        data, _ = in_noise("home", 0.05, before=1.0)
        await self.send(type="audio_start", reqId="n1", sampleRate=16000, serverEnd=True)
        for i in range(0, len(data), 3200):
            await self.ws.send(data[i:i + 3200])
        await self.send(type="audio_end", reqId="n1")            # crossed with audio_stop: no error comes back
        stop = json.loads(await asyncio.wait_for(self.ws.recv(), 20))
        self.assertEqual((stop["type"], stop["reqId"], stop["cancel"]), ("audio_stop", "n1", False))
        reply = json.loads(await asyncio.wait_for(self.ws.recv(), 20))
        self.assertEqual((reply["type"], reply["reqId"]), ("actions", "n1"))
        self.assertTrue(reply["transcript"])

    async def test_older_glasses_get_no_audio_stop(self):
        data, _ = in_noise("home", 0, before=0.5, after=1.5)
        await self.send(type="audio_start", reqId="o1", sampleRate=16000)
        for i in range(0, len(data), 3200):
            await self.ws.send(data[i:i + 3200])
        await self.send(type="audio_end", reqId="o1")
        reply = json.loads(await asyncio.wait_for(self.ws.recv(), 20))
        self.assertEqual((reply["type"], reply["reqId"]), ("actions", "o1"))


if __name__ == "__main__":
    unittest.main()