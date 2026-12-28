"""The glasses' live pose: a "pose" message lands in data/pose.json, the dashboard serves it while fresh."""
import json
import time
import unittest
from pathlib import Path
from unittest import mock

from server import app
from server.protocol import Pose, client_adapter
from tools import inspect_view


class PoseTest(unittest.TestCase):
    def setUp(self):
        import tempfile
        self.tmp = Path(tempfile.mkdtemp()) / "pose.json"
        self.p1 = mock.patch.object(app, "POSE_FILE", self.tmp)
        self.p2 = mock.patch.object(inspect_view, "POSE", self.tmp)
        self.p1.start(); self.p2.start()

    def tearDown(self):
        self.p1.stop(); self.p2.stop()

    def test_parses_without_reqid(self):
        m = client_adapter.validate_json('{"type":"pose","floor":"3F","x":420.5,"y":790,"heading":-30,"room":"301호"}')
        self.assertIsInstance(m, Pose)
        self.assertEqual(m.floor, "3F")

    def test_written_and_served(self):
        app.write_pose(Pose(type="pose", floor="3F", x=420.54, y=790, heading=-29.6, room="301호"))
        got = json.loads(inspect_view.pose_api())
        self.assertEqual((got["floor"], got["x"], got["y"], got["heading"], got["room"]), ("3F", 420.5, 790, -30, "301호"))

    def test_stale_is_empty(self):
        self.tmp.write_text(json.dumps({"floor": "3F", "x": 1, "y": 2, "t": time.time() - 60}), encoding="utf-8")
        self.assertEqual(inspect_view.pose_api(), b"{}")

    def test_none_is_empty(self):
        self.assertEqual(inspect_view.pose_api(), b"{}")


if __name__ == "__main__":
    unittest.main()
