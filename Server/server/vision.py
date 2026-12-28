"""Reading the asset tag (재산표) from a camera photo: a QR sticker that holds the 재산번호.

    photo bytes -> centre crop (where the user looks), then the whole frame -> QR (OpenCV)

The sticker holds the number exactly as the ledger has it (tools/qr_sheet.py prints them),
so what it says is the number. Blocking CPU work: call TagReader.read through asyncio.to_thread.
"""
from __future__ import annotations

import io
import logging
import threading
import time
from dataclasses import dataclass, field
from pathlib import Path
from typing import Optional

from .tag import TagInfo, parse_tag_no

log = logging.getLogger(__name__)


@dataclass
class TagRead:
    tag: Optional[str]                 # "301-PC-011" / "24K-032" or None
    conf: float = 0.0                  # 1.0 for a QR read
    how: str = ""                      # qr | ""
    ms: float = 0.0
    lines: list[str] = field(default_factory=list)   # what the QR said (for the HUD)
    info: TagInfo = field(default_factory=TagInfo)

    def summary(self) -> str:
        if self.tag:
            return f"재산표 판독: {self.tag} (QR, {self.ms / 1000:.1f}초)"
        return "재산표 판독 실패 (QR 없음)"


class TagReader:
    def __init__(self, crop: float = 0.55):
        self.crop = crop               # centre fraction tried first (PV camera ≈ where you face)

    def load(self) -> "TagReader":
        log.info("tag reader: QR stickers (OpenCV)")
        return self

    def read(self, image: bytes) -> TagRead:
        from PIL import Image
        t0 = time.perf_counter()
        img = Image.open(io.BytesIO(image)).convert("RGB")
        log.info("tag photo: %s", _photo_stats(img))
        res = self._qr(img) or TagRead(None)
        res.ms = (time.perf_counter() - t0) * 1000
        log.info("tag read: %s", res.summary())
        return res

    def _qr(self, img) -> Optional[TagRead]:
        """A QR sticker anywhere in the frame (centre first, then whole, then enlarged for far ones)."""
        import cv2
        import numpy as np
        det = cv2.QRCodeDetector()
        for c in self._crops(img):
            g = np.array(c.convert("L"))
            # as it is first; enlarged (a small, far sticker) only when that finds nothing
            for im in (g, None):
                if im is None:
                    im = cv2.resize(g, None, fx=2, fy=2, interpolation=cv2.INTER_CUBIC)
                text, _pts, _ = det.detectAndDecode(im)
                text = (text or "").strip()
                if text.startswith("HCPOS|"):        # a position QR (the glasses use it), not an asset tag
                    text = ""
                no = parse_tag_no(text)
                if no:
                    return TagRead(no, 1.0, "qr", lines=[text], info=TagInfo(no=no))
        return None

    def _crops(self, img) -> list:
        w, h = img.size
        crops = []
        if self.crop < 1.0:            # the tag is small in a full head-camera frame: look at the middle first
            cw, ch = int(w * self.crop), int(h * self.crop)
            crops.append(img.crop(((w - cw) // 2, (h - ch) // 2, (w + cw) // 2, (h + ch) // 2)))
        crops.append(img)
        return crops


def _photo_stats(img) -> str:
    """Size, brightness and sharpness of a tag photo, for the log (nothing is kept)."""
    from PIL import ImageFilter, ImageStat
    g = img.convert("L")
    small = g.resize((max(1, g.width // 2), max(1, g.height // 2)))
    edges = small.filter(ImageFilter.FIND_EDGES)
    return (f"{img.width}x{img.height} 밝기 {ImageStat.Stat(g).mean[0]:.0f}/255 "
            f"선명도 {ImageStat.Stat(edges).var[0]:.0f}")


# ------------------------------------------------------------ objects (YOLO): what is in the photo
# The position (digital twin) already says which seat you look at; the camera says what is there
# and in what state. A COCO-trained YOLO finds monitors ("tv") and laptops out of the box; the
# screen's own light says on / off. tools.eval_vision compares models on labelled photos.
MODELS = Path(__file__).resolve().parents[1] / "models"
WATCH = {"tv": "모니터", "laptop": "노트북"}        # COCO names -> what the card says
STATE_KO = {"on": "켜짐", "off": "꺼짐"}
ON_LIGHT = 95.0       # mean grey level of a lit screen (a dark one with room light on it: ~40-80)
ON_SPREAD = 50.0      # or this much contrast (text, windows) on it


@dataclass
class Seen:
    label: str                         # 모니터 / 노트북
    conf: float                        # detector confidence 0..1
    box: tuple[int, int, int, int]     # x1, y1, x2, y2 (px)
    state: str = "off"                 # on / off, from the screen's own light (screen_state)
    light: float = 0.0                 # how bright the screen is, 0..255


@dataclass
class Look:
    objects: list[Seen] = field(default_factory=list)
    target: Optional[Seen] = None      # the one in the middle of the view: what you look at
    ms: float = 0.0
    model: str = ""

    def summary(self) -> str:
        if self.target is None:
            return f"비전({self.model}): 모니터 없음 ({len(self.objects)}개 발견, {self.ms:.0f} ms)"
        t = self.target
        return (f"비전({self.model}): {t.label} {STATE_KO[t.state]} "
                f"{t.conf * 100:.0f}% · 밝기 {t.light:.0f} ({self.ms:.0f} ms)")


def screen_state(img, box: tuple[int, int, int, int]) -> tuple[str, float]:
    """on / off from the screen's own light: the inner part of the box (the bezel and the
    reflections at the edges left out); a lit screen is bright or busy, a dark one is neither."""
    from PIL import ImageStat
    x1, y1, x2, y2 = box
    dx, dy = (x2 - x1) * 0.15, (y2 - y1) * 0.15
    inner = img.crop((int(x1 + dx), int(y1 + dy), int(x2 - dx), int(y2 - dy))).convert("L")
    st = ImageStat.Stat(inner)
    mean, spread = st.mean[0], st.stddev[0]
    return ("on" if mean > ON_LIGHT or spread > ON_SPREAD else "off"), mean



class ObjectDetector:
    """YOLO on the laptop CPU. Loaded on first use (torch is slow to import)."""

    def __init__(self, model: str = "yolo11n", conf: float = 0.25, label: Optional[str] = None):
        self.model_name, self.conf = model, conf
        self.label = label or model            # what its answers are called (tools.eval_vision: "yolo11n:openvino")
        self._model = None
        self._lock = threading.Lock()

    def load(self) -> "ObjectDetector":
        with self._lock:
            if self._model is None:
                from ultralytics import YOLO
                MODELS.mkdir(exist_ok=True)
                name = self.model_name if self.model_name.endswith((".pt", "_openvino_model")) else self.model_name + ".pt"
                t0 = time.perf_counter()
                self._model = YOLO(str(MODELS / name))      # a known model name is downloaded right there
                log.info("detector %s ready in %.1fs", self.label, time.perf_counter() - t0)
        return self

    def export_openvino(self) -> Path:
        """models/<name>_openvino_model: the same model for Intel CPUs/GPUs (made once)."""
        out = MODELS / f"{Path(self.model_name).stem}_openvino_model"
        if not out.exists():
            self.load()._model.export(format="openvino", verbose=False)
        return out

    def look(self, image: bytes) -> Look:
        from PIL import Image
        self.load()
        img = Image.open(io.BytesIO(image)).convert("RGB")
        t0 = time.perf_counter()
        with self._lock:
            res = self._model.predict(img, conf=self.conf, verbose=False)[0]
        names = res.names
        out = Look(model=self.label)
        for b in res.boxes:
            label = WATCH.get(names[int(b.cls)])
            if label is None:
                continue
            box = tuple(int(v) for v in b.xyxy[0].tolist())
            state, light = screen_state(img, box)
            out.objects.append(Seen(label, float(b.conf), box, state, light))
        out.ms = (time.perf_counter() - t0) * 1000
        out.target = pick_target(out.objects, img.size)
        log.info("look: %s", out.summary())
        return out


def pick_target(objects: list[Seen], size: tuple[int, int]) -> Optional[Seen]:
    """The screen you look at: the camera points where the head does, so the one nearest the
    middle of the photo (a big near one wins over a small one that happens to be central)."""
    if not objects:
        return None
    w, h = size
    def cost(o: Seen) -> float:
        cx, cy = (o.box[0] + o.box[2]) / 2 / w - 0.5, (o.box[1] + o.box[3]) / 2 / h - 0.5
        area = (o.box[2] - o.box[0]) * (o.box[3] - o.box[1]) / (w * h)
        return (cx * cx + cy * cy) ** 0.5 - 0.5 * area ** 0.5
    return min(objects, key=cost)
