"""Spoken headset controls become command actions."""
import unittest

from server import fastpath
from server.protocol import actions_adapter
from server.service import Session


class FakeSvc:
    def cancel(self, s):
        from server.protocol import Say
        return [Say(text="취소했어요")]


def run(text):
    s = Session(last_text=text)
    hit = fastpath.match(text)
    assert hit, text
    acts = hit[1](FakeSvc(), s)
    actions_adapter.validate_python(acts)        # passes the schema gate
    return hit[0], acts


class CommandTest(unittest.TestCase):
    def test_listen_off(self):
        # glasses mode: the one control left on the glasses (no panels, boxes, room alignment
        # or tag camera to drive by voice any more)
        _, acts = run("듣기 꺼")
        self.assertEqual(acts[0].cmd, "listen_off")

    def test_cancel_also_closes_the_glasses(self):
        _, acts = run("취소")
        self.assertEqual(acts[0].cmd, "cancel")
        self.assertEqual(acts[1].text, "취소했어요")

    def test_stop_all(self):
        from server import fastpath as f
        from server.protocol import Arrow, Say

        class Svc(FakeSvc):
            def stop_navigation(self, s):
                return [Arrow(to="", path=[]), Say(text="길 안내를 껐어요")]
        s = Session(last_text="그만")
        s.pending["c1"] = ("A", "B")
        name, fn = f.match("그만해")
        acts = fn(Svc(), s)
        self.assertEqual(name, "stop_all")
        self.assertEqual([a.kind for a in acts], ["command", "command", "arrow", "say"])
        self.assertEqual([a.cmd for a in acts if a.kind == "command"], ["cancel", "card_off"])   # 그만 closes the 점검표 card too
        self.assertEqual(f.match("그만 들어")[0], "listen_off")

    def test_asset_card_goes_down_by_its_name(self):
        f = fastpath
        for t in ("PC 재산표 내려줘", "재산표 내려줘, 꺼줘", "재산표 꺼", "재산표 좀 닫아줘", "재산 표 치워", "제산표 내려",
                  "재산번호 꺼줘"):
            self.assertEqual((f.match(t) or ("",))[0], "card_off", t)
        for t in ("재산표 읽어줘", "재산표 보여줘", "3번 PC 재산표 읽어"):
            self.assertNotEqual((f.match(t) or ("",))[0], "card_off", t)

    def test_card_off_and_where_am_i(self):
        f = fastpath
        for t in ("점검표 꺼", "점검표 닫아줘", "Close the checklist"):
            self.assertEqual(f.match(t)[0], "card_off", t)
        for t in ("내 위치 어디야", "원래 내 위치 어디야", "나 지금 어디야", "여기 어디야", "Where am I?"):
            self.assertEqual(f.match(t)[0], "where_am_i", t)
        for t in ("창문 닫았어", "이거 제 위치에 있어"):
            self.assertNotIn((f.match(t) or ("",))[0], ("card_off", "where_am_i"), t)
        name, fn = f.match("내 위치 어디야")
        self.assertEqual([(a.kind, a.cmd) for a in fn(None, Session())], [("command", "where")])

    def test_navigation_is_not_a_command(self):
        self.assertEqual(fastpath.match("307호 가는 길 알려줘")[0], "nav_go")
        self.assertEqual(fastpath.match("안내 꺼줘")[0], "nav_stop")

    def test_casual_phrases_do_not_misfire_nav_go(self):
        self.assertIsNone(fastpath.match("집에 가고 싶다"))
        self.assertIsNone(fastpath.match("밖으로 나가려면 어디로 가"))
        self.assertEqual(fastpath.match("이거 원래 어디에 있어야 하는 거야")[0], "show_home")


if __name__ == "__main__":
    unittest.main()
