"""Where the asset-tag photo comes from when the headset does not send one.

Under Holographic Remoting the app runs on the laptop and cannot open the HoloLens
photo/video camera itself, so the server asks the headset for a photo through the
Windows Device Portal (Mixed Reality Capture REST API), over the same Wi-Fi.

    --camera devportal:https://10.0.0.131    HoloLens Device Portal (needs HC_DP_USER / HC_DP_PASS)
    --camera folder:<dir>                    newest image in a folder (tests, phone photos dropped in)
    --camera screen                          the HoloLens view cast to this laptop (무선 디스플레이), no login

Device Portal credentials are the user's own: they are read from the environment
and never stored in the project.
"""
from __future__ import annotations

import asyncio
import base64
import http.cookiejar
import json
import logging
import os
import ssl
import time
import urllib.parse
import urllib.request
from pathlib import Path
from typing import Optional, Protocol

log = logging.getLogger(__name__)


class Camera(Protocol):
    name: str
    async def capture(self) -> bytes: ...


class FolderCamera:
    """The newest .jpg/.png in a folder."""

    def __init__(self, folder: str | Path):
        self.folder = Path(folder)
        self.name = f"folder:{self.folder}"

    async def capture(self) -> bytes:
        files = [p for p in self.folder.glob("*") if p.suffix.lower() in (".jpg", ".jpeg", ".png")]
        if not files:
            raise RuntimeError(f"no image in {self.folder}")
        return max(files, key=lambda p: p.stat().st_mtime).read_bytes()


class DevicePortalCamera:
    """HoloLens photo/video camera via the Device Portal MRC API (holograms left out)."""

    def __init__(self, base_url: str, user: str, password: str, timeout: float = 8.0):
        self.base = base_url.rstrip("/")
        self.name = f"devportal:{self.base}"
        self.timeout = timeout
        ctx = ssl.create_default_context()
        ctx.check_hostname = False             # the headset serves a self-signed certificate
        ctx.verify_mode = ssl.CERT_NONE
        self.jar = http.cookiejar.CookieJar()
        auth = urllib.request.HTTPBasicAuthHandler()
        auth.add_password(None, self.base, user, password)
        self.opener = urllib.request.build_opener(
            urllib.request.HTTPSHandler(context=ctx), urllib.request.HTTPCookieProcessor(self.jar), auth)

    def _req(self, method: str, path: str, **query) -> bytes:
        url = f"{self.base}{path}" + (f"?{urllib.parse.urlencode(query)}" if query else "")
        req = urllib.request.Request(url, method=method)
        csrf = next((c.value for c in self.jar if c.name == "CSRF-Token"), None)
        if csrf:
            req.add_header("X-CSRF-Token", csrf)   # Device Portal rejects writes without it
        with self.opener.open(req, timeout=self.timeout) as r:
            return r.read()

    def _capture(self) -> bytes:
        t0 = time.perf_counter()
        if not any(c.name == "CSRF-Token" for c in self.jar):
            self._req("GET", "/api/os/info")                    # sets the CSRF cookie
        info = json.loads(self._req("POST", "/api/holographic/mrc/photo", holo="false", pv="true") or b"{}")
        name = info.get("PhotoFileName")
        if not name:
            raise RuntimeError(f"Device Portal did not return a photo: {info}")
        enc = base64.b64encode(name.encode()).decode()
        data = self._req("GET", "/api/holographic/mrc/file", filename=enc, op="stream")
        try:
            self._req("DELETE", "/api/holographic/mrc/file", filename=enc)   # keep the headset clean
        except Exception as e:                                           # noqa: BLE001
            log.warning("could not delete %s on the headset: %s", name, e)
        log.info("photo from headset: %d KB in %.1fs", len(data) // 1024, time.perf_counter() - t0)
        return data

    async def capture(self) -> bytes:
        return await asyncio.to_thread(self._capture)


class ScreenCamera:
    """The HoloLens view cast to this laptop (HoloLens: 캐스트 -> Windows 무선 디스플레이 app).

    The cast is the headset's own camera with the holograms on top, so the asset tag the
    user looks at is in it, and no Device Portal login is needed. The window is drawn with
    PrintWindow, so it may be covered by other windows (not minimised). Frames stay in
    memory; pass `keep` (a folder) only to debug what the reader was given.
    """

    TITLES = ("무선 디스플레이", "Wireless Display")

    def __init__(self, title: str = "", keep: str | Path | None = None):
        self.titles = (title,) if title else self.TITLES
        self.name = f"screen:{'|'.join(self.titles)}"
        self.keep = Path(keep) if keep else None
        import ctypes
        try:
            ctypes.windll.shcore.SetProcessDpiAwareness(2)   # window sizes in real pixels
        except Exception:                                    # noqa: BLE001
            pass

    def _window(self) -> int:
        import ctypes
        from ctypes import wintypes
        user32 = ctypes.windll.user32
        found: list[int] = []

        @ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)
        def each(hwnd, _):
            if user32.IsWindowVisible(hwnd) and not user32.IsIconic(hwnd):
                n = user32.GetWindowTextLengthW(hwnd)
                buf = ctypes.create_unicode_buffer(n + 1)
                user32.GetWindowTextW(hwnd, buf, n + 1)
                if any(t in buf.value for t in self.titles):
                    found.append(hwnd)
            return True

        user32.EnumWindows(each, 0)
        if not found:
            raise RuntimeError("캐스트 창이 안 보여요: HoloLens에서 캐스트를 켜고 무선 디스플레이 창을 띄워 두세요"
                               " (최소화하면 안 돼요)")
        return found[0]

    @staticmethod
    def _print_window(hwnd: int):
        """The window's own drawing, even under other windows (PW_RENDERFULLCONTENT)."""
        import ctypes
        from ctypes import wintypes
        from PIL import Image
        user32, gdi32 = ctypes.windll.user32, ctypes.windll.gdi32
        r = wintypes.RECT()
        user32.GetWindowRect(hwnd, ctypes.byref(r))
        w, h = r.right - r.left, r.bottom - r.top

        class BIH(ctypes.Structure):
            _fields_ = [("biSize", wintypes.DWORD), ("biWidth", wintypes.LONG), ("biHeight", wintypes.LONG),
                        ("biPlanes", wintypes.WORD), ("biBitCount", wintypes.WORD),
                        ("biCompression", wintypes.DWORD), ("biSizeImage", wintypes.DWORD),
                        ("biXPelsPerMeter", wintypes.LONG), ("biYPelsPerMeter", wintypes.LONG),
                        ("biClrUsed", wintypes.DWORD), ("biClrImportant", wintypes.DWORD)]

        hdc = user32.GetWindowDC(hwnd)
        mdc = gdi32.CreateCompatibleDC(hdc)
        bmp = gdi32.CreateCompatibleBitmap(hdc, w, h)
        try:
            gdi32.SelectObject(mdc, bmp)
            if not user32.PrintWindow(hwnd, mdc, 2):
                raise RuntimeError("PrintWindow failed")
            bi = BIH(biSize=ctypes.sizeof(BIH), biWidth=w, biHeight=-h, biPlanes=1, biBitCount=32)
            buf = ctypes.create_string_buffer(w * h * 4)
            gdi32.GetDIBits(mdc, bmp, 0, h, buf, ctypes.byref(bi), 0)
            return Image.frombuffer("RGB", (w, h), buf, "raw", "BGRX", 0, 1)
        finally:
            gdi32.DeleteObject(bmp)
            gdi32.DeleteDC(mdc)
            user32.ReleaseDC(hwnd, hdc)

    @staticmethod
    def _video(img):
        """Just the picture: drop the title bar and the black bars around the video."""
        top = min(40, img.height // 10)                       # the window's title bar
        body = img.crop((0, top, img.width, img.height))
        box = body.convert("L").point(lambda v: 255 if v > 12 else 0).getbbox()
        return body.crop(box) if box else body

    def _capture(self) -> bytes:
        import io
        t0 = time.perf_counter()
        img = self._video(self._print_window(self._window()))
        out = io.BytesIO()
        img.save(out, format="PNG")
        data = out.getvalue()
        if self.keep:
            self.keep.mkdir(parents=True, exist_ok=True)
            (self.keep / time.strftime("cast-%Y%m%d-%H%M%S.png")).write_bytes(data)
        log.info("cast frame %dx%d in %.2fs", img.width, img.height, time.perf_counter() - t0)
        return data

    async def capture(self) -> bytes:
        return await asyncio.to_thread(self._capture)


def make_camera(spec: Optional[str]) -> Optional[Camera]:
    if not spec:
        return None
    kind, _, arg = spec.partition(":")
    if kind == "folder":
        return FolderCamera(arg)
    if kind == "screen":
        return ScreenCamera(arg)
    if kind == "devportal":
        user, pw = os.getenv("HC_DP_USER"), os.getenv("HC_DP_PASS")
        if not user or not pw:
            raise SystemExit("--camera devportal needs HC_DP_USER and HC_DP_PASS (your Device Portal login)")
        return DevicePortalCamera(arg, user, pw)
    raise SystemExit(f"unknown camera '{spec}' (screen | devportal:<https url> | folder:<dir>)")
