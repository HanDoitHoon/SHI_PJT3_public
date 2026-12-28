"""LLM path of the LangGraph agent, against a fake Ollama HTTP server (no model needed):
    .venv\\Scripts\\python -m unittest tests.test_llm -v

The fake speaks the same /api/tags and /api/chat as Ollama, so what is tested is the
real chain: get_llm -> langchain-ollama -> HTTP -> answer -> HUD, plus what happens
when the desktop is off or the model is too slow (template answer, never a hang)."""
import io
import json
import os
import tempfile
import threading
import time
import unittest
import urllib.request
from contextlib import redirect_stdout
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from typing import Optional
from unittest import mock

try:
    import langchain_ollama  # noqa: F401
    HAVE = True
except ImportError:
    HAVE = False

from server.app import App, Config
from tests import test_e2e as base
from tests.test_e2e import first, kinds


class FakeOllama:
    """Enough of Ollama's API for langchain-ollama and tools.check_llm."""
    model = "gemma3:4b"

    def __init__(self):
        self.reply = "<think>생각 중</think>DEMO-PC-006에는 PC-006이 있어요."
        self.delay = 0.0
        self.requests: list[dict] = []
        fake = self

        class H(BaseHTTPRequestHandler):
            def log_message(self, *a):
                pass

            def _send(self, body: bytes, ctype="application/json"):
                self.send_response(200)
                self.send_header("Content-Type", ctype)
                self.send_header("Content-Length", str(len(body)))
                self.end_headers()
                self.wfile.write(body)

            def do_GET(self):
                if self.path == "/api/tags":
                    self._send(json.dumps({"models": [{"name": fake.model}]}).encode())
                else:
                    self._send(b'{"version":"0.0.0-fake"}')

            def do_POST(self):
                req = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
                fake.requests.append(req)
                time.sleep(fake.delay)
                assistant_msg = {"role": "assistant", "content": fake.reply}
                msg = {"model": req["model"], "created_at": "2026-12-06T00:00:00Z",
                       "message": assistant_msg}
                end = {"model": req["model"], "created_at": "2026-12-06T00:00:00Z",
                       "message": {"role": "assistant", "content": ""}, "done": True, "done_reason": "stop",
                       "total_duration": 1, "eval_count": 1, "prompt_eval_count": 1}
                if req.get("stream", True):
                    lines = [dict(msg, done=False), end]
                    self._send(b"".join(json.dumps(x, ensure_ascii=False).encode() + b"\n" for x in lines),
                               "application/x-ndjson")
                else:
                    self._send(json.dumps(dict(end, message=msg["message"]), ensure_ascii=False).encode())

        class Server(ThreadingHTTPServer):
            def handle_error(self, request, client_address):
                pass                       # the agent hung up on a slow answer: that is the test

        self.httpd = Server(("127.0.0.1", 0), H)
        self.url = f"http://127.0.0.1:{self.httpd.server_address[1]}"
        threading.Thread(target=self.httpd.serve_forever, daemon=True).start()

    def close(self):
        self.httpd.shutdown()
        self.httpd.server_close()


class WithLLM(base.E2E):
    llm_timeout = 3.0

    async def asyncSetUp(self):
        self.fake = FakeOllama()
        self.app = App(Config(host="127.0.0.1", port=0, db_path=":memory:", request_timeout=self.timeout,
                              agent="langgraph", llm=f"ollama:{FakeOllama.model}", llm_url=self.fake.url))
        self.app.dispatch.agent.llm_timeout = self.llm_timeout
        self.server = await self.app.start()
        port = self.server.sockets[0].getsockname()[1]
        from websockets.asyncio.client import connect
        self.ws = await connect(f"ws://127.0.0.1:{port}")
        self.n = 0

    async def asyncTearDown(self):
        await super().asyncTearDown()
        self.fake.close()


@unittest.skipUnless(HAVE, "needs langchain-ollama")
class OllamaAgent(WithLLM):
    async def test_answer_comes_from_the_model_with_the_facts(self):
        with self.assertLogs("server.lg_agent", "INFO") as logs:
            self.assertTrue(await self.app.dispatch.agent.warmup())
        self.assertTrue(any("LLM warmup: " in m for m in logs.output))
        await self.req(type="touch", objectId="DEMO-PC-006")
        m = await self.req(type="utterance", text="이 자리 PC 정보 알려줘")
        self.assertEqual(m["source"], "agent")
        self.assertEqual(first(m, "say")["text"], "DEMO-PC-006에는 PC-006이 있어요.")   # <think> stripped
        req = self.fake.requests[-1]
        self.assertEqual(req["model"], FakeOllama.model)
        system = req["messages"][0]
        self.assertEqual(system["role"], "system")
        self.assertIn("PC-006", system["content"])                  # DB facts reach the prompt
        self.assertEqual(req["options"]["num_predict"], 160)
        self.assertEqual(req["keep_alive"], "30m")

    async def test_follow_up_sends_the_earlier_turns(self):
        await self.req(type="utterance", text="오늘 바뀐 거 있어?")
        await self.req(type="utterance", text="그럼 뭐 하면 돼?")
        roles = [x["role"] for x in self.fake.requests[-1]["messages"]]
        self.assertEqual(roles, ["system", "user", "assistant", "user"])

    async def test_cards_do_not_depend_on_the_model(self):
        m = await self.req(type="utterance", text="오늘 바뀐 거 정리해줘")
        self.assertEqual(kinds(m), ["card", "say"])                  # card from the DB, say from the LLM

    async def test_json_route_over_ollama_http(self):
        """The model fills a JSON schema to pick a tool (works without tool calling, like gemma3)."""
        self.fake.reply = '{"tool": "stop_navigation", "destination": "", "name": "", "reply": ""}'
        m = await self.req(type="utterance", text="화면에 뜬 선 좀 치워줄래?")
        self.assertEqual(m["source"], "agent")
        self.assertEqual(kinds(m), ["arrow", "say"])
        self.assertEqual(first(m, "arrow")["path"], [])
        self.assertIn("껐어요", first(m, "say")["text"])
        req = self.fake.requests[-1]
        self.assertFalse(req.get("tools"))
        self.assertIn("stop_navigation", req["format"]["properties"]["tool"]["enum"])
        self.fake.reply = '{"tool": "none", "destination": "", "name": "", "reply": ""}'
        m = await self.req(type="utterance", text="뭔가, 뭔가 다름")           # overheard: nothing shown
        self.assertEqual(m["actions"], [])


class SlowModel(WithLLM):
    llm_timeout = 0.5

    async def test_too_slow_falls_back_to_the_template(self):
        self.fake.delay = 1.5
        await self.req(type="touch", objectId="DEMO-PC-006")
        t0 = time.perf_counter()
        m = await self.req(type="utterance", text="이 자리 PC 정보 알려줘")
        self.assertLess(time.perf_counter() - t0, 1.4)
        self.assertIn("재산번호", first(m, "say")["text"])           # template answer


@unittest.skipUnless(HAVE, "needs langchain-ollama")
class DesktopOff(base.E2E):
    async def asyncSetUp(self):
        self.app = App(Config(host="127.0.0.1", port=0, db_path=":memory:", request_timeout=self.timeout,
                              agent="langgraph", llm="ollama:gemma3:4b", llm_url="http://127.0.0.1:9"))
        self.server = await self.app.start()
        port = self.server.sockets[0].getsockname()[1]
        from websockets.asyncio.client import connect
        self.ws = await connect(f"ws://127.0.0.1:{port}")
        self.n = 0

    async def test_server_still_answers_without_waiting_each_time(self):
        agent = self.app.dispatch.agent
        self.assertFalse(await agent.warmup())
        await self.req(type="touch", objectId="DEMO-PC-006")
        for _ in range(2):
            t0 = time.perf_counter()
            m = await self.req(type="utterance", text="이 자리 PC 정보 알려줘")
            self.assertIn("PC-006", first(m, "say")["text"])
            self.assertLess(time.perf_counter() - t0, 0.5)          # skipped while marked down
        agent._down_until = 0                                       # retry window over
        with self.assertLogs("server.lg_agent", "WARNING"):
            await self.req(type="utterance", text="이 자리 PC 정보 알려줘")

    async def test_unroutable_desktop_gives_up_fast(self):
        from server.lg_agent import get_llm
        llm = get_llm("ollama:gemma3:4b", "http://10.255.255.1:11434")      # nothing answers there
        t0 = time.perf_counter()
        with self.assertRaises(Exception):
            await llm.ainvoke("안녕")
        self.assertLess(time.perf_counter() - t0, 6)


for cls in (WithLLM, OllamaAgent, SlowModel, DesktopOff):     # inherited E2E tests already run in test_e2e
    for name in [n for n in dir(base.E2E) if n.startswith("test_")]:
        if name not in cls.__dict__:
            setattr(cls, name, unittest.skip("covered by test_e2e")(getattr(base.E2E, name)))


@unittest.skipUnless(HAVE, "needs langchain-ollama")
class CheckScript(unittest.TestCase):
    def run_check(self, *args) -> tuple[int, str]:
        from tools import check_llm
        out = io.StringIO()
        with redirect_stdout(out), mock.patch("sys.argv", ["check_llm", *args]):
            code = check_llm.main()
        return code, out.getvalue()

    def test_passes_and_prints_the_server_command(self):
        fake = FakeOllama()
        fake.reply = "네, 확인했어요."
        try:
            code, out = self.run_check("--url", fake.url, "--model", FakeOllama.model)
        finally:
            fake.close()
        self.assertEqual(code, 0, out)
        self.assertIn(f"--llm ollama:{FakeOllama.model} --llm-url {fake.url}", out)
        self.assertEqual(out.count("A: 네, 확인했어요."), 4)

    def test_missing_model_says_what_to_pull(self):
        fake = FakeOllama()
        try:
            code, out = self.run_check("--url", fake.url, "--model", "exaone3.5:7.8b")
        finally:
            fake.close()
        self.assertEqual(code, 1)
        self.assertIn("ollama pull exaone3.5:7.8b", out)

    def test_unreachable(self):
        code, out = self.run_check("--url", "http://127.0.0.1:9")
        self.assertEqual(code, 1)
        self.assertIn("ollama_desktop_setup.ps1", out)


class Fallback(unittest.TestCase):
    def test_fake_spec_and_no_spec(self):
        from server.lg_agent import get_llm
        self.assertIsNone(get_llm(""))
        self.assertIsNotNone(get_llm("fake"))
        with self.assertRaises(ValueError):
            get_llm("gpt:4")


class Subtitle(unittest.TestCase):
    """Replies gemma3:4b actually gave (2026-12-07) -> what the HUD shows."""

    def setUp(self):
        from server.lg_agent import subtitle
        self.sub = subtitle

    def test_bullets_and_bold_become_two_plain_sentences(self):
        raw = ("이 시스템을 통해 다음과 같은 작업을 할 수 있습니다.\n\n"
               "*   **PC 자산 목록 확인**: 현재 강의실에 설치된 모든 PC의 정보를 볼 수 있습니다.\n"
               "*   **PC 상태 확인**: 각 PC의 작동 상태를 실시간으로 확인할 수 있습니다.\n")
        self.assertEqual(self.sub(raw), "이 시스템을 통해 다음과 같은 작업을 할 수 있습니다. "
                                        "PC 자산 목록 확인: 현재 강의실에 설치된 모든 PC의 정보를 볼 수 있습니다.")

    def test_numbered_steps_without_periods(self):
        raw = "1. PC를 찾습니다\n2. 관리자에게 연락합니다\n3. 관리자가 PC를 확인합니다"
        self.assertEqual(self.sub(raw), "PC를 찾습니다. 관리자에게 연락합니다.")

    def test_plain_answer_is_untouched(self):
        raw = "자리 번호는 DEMO-PC-006입니다. 등록된 PC는 PC-006이며, 현재 정상 상태입니다."
        self.assertEqual(self.sub(raw), raw)

    def test_numbers_and_decimals_survive(self):
        self.assertEqual(self.sub("재산번호는 2023-0002입니다. 2.5초 걸렸어요. 끝."),
                         "재산번호는 2023-0002입니다. 2.5초 걸렸어요.")

    def test_think_heading_link_and_emoji(self):
        raw = "<think>음</think>## 안내\n[재산표 읽기](http://x)를 말해 보세요 \U0001F600\n---"
        self.assertEqual(self.sub(raw), "안내. 재산표 읽기를 말해 보세요.")


def _real_ollama_target() -> tuple[Optional[str], Optional[str]]:
    """Return (url, model) if a real local Ollama server has a tool-capable model ready."""
    if not HAVE:
        return None, None
    url = os.getenv("HC_LLM_URL") or os.getenv("OLLAMA_HOST") or "http://localhost:11434"
    if not url.startswith("http"):
        url = "http://" + url
    url = url.rstrip("/")
    want = (os.getenv("HC_LLM") or "ollama:exaone3.5:7.8b").removeprefix("ollama:")
    try:
        with urllib.request.urlopen(f"{url}/api/tags", timeout=1.5) as r:
            models = [m["name"] for m in json.loads(r.read()).get("models", [])]
    except Exception:
        return None, None
    for cand in (want, "gemma3:4b"):
        for m in models:
            if m == cand or m == f"{cand}:latest":
                return url, cand
    return None, None


_REAL_URL, _REAL_MODEL = _real_ollama_target()
_ROOMS = Path(__file__).resolve().parents[2] / "Assets" / "Classroom" / "Data" / "Rooms"


@unittest.skipUnless(_REAL_URL and _REAL_MODEL, "real Ollama server/model not available")
class RealOllamaTools(unittest.IsolatedAsyncioTestCase):
    """Live Ollama tool-choice smoke tests (skipped automatically when Ollama is unavailable)."""

    def setUp(self):
        from server.db import DB
        from server.lg_agent import LangGraphAgent, get_llm
        from server.nav import FloorNav, floor_for
        from server.protocol import Vec3
        from server.service import Classroom, Session

        self.tmp = tempfile.TemporaryDirectory()
        objects = _ROOMS / "301.objects.json"
        self.db = DB(str(Path(self.tmp.name) / "t.db"), str(objects))
        self.svc = Classroom(self.db)
        floor = floor_for(objects)
        if floor is not None:
            self.svc.nav = FloorNav.load(floor).use_file(Path(self.tmp.name) / "3F.places.json")
            self.svc.nav.add_place("계단실 1", (-5.5, 2.5))
        self.agent = LangGraphAgent(self.svc, get_llm(f"ollama:{_REAL_MODEL}", _REAL_URL))
        self.s = Session(room=self.db.room, user_pos=Vec3(x=-2.43, y=1.6, z=-2.59))

    def tearDown(self):
        self.db.conn.close()
        self.tmp.cleanup()

    async def test_paraphrased_navigation_and_stop(self):
        from server.protocol import actions_adapter

        acts = actions_adapter.validate_python(await self.agent.run("저기 307 쪽으로 데려다줄래?", self.s))
        self.assertTrue(any(a.kind == "arrow" and a.to == "307" for a in acts), acts)

        acts_stop = actions_adapter.validate_python(await self.agent.run("길 안내 이제 꺼줄래?", self.s))
        self.assertTrue(any(a.kind == "arrow" and a.path == [] for a in acts_stop), acts_stop)


if __name__ == "__main__":
    unittest.main()
