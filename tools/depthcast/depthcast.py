"""ブラウザなどのウィンドウを取り込み、Depth Anything V2 Small で深度を出して共有メモリに置く。
SRDDepth.exe（depth/ の Unity プロジェクト）がそれを読んで ELF-MN1 に凹凸のある板として出す。

  python depthcast.py                       # 自動: TikTok / Instagram / YouTube の Chrome / Edge を探す
  python depthcast.py --window "TikTok"     # タイトルの一部で選ぶ
  python depthcast.py --crop 100,200,540,960  # 取り込む範囲をウィンドウ内の座標で固定（既定は動いている範囲を自動で探す）
  python depthcast.py --image foo.jpg       # 1 枚の画像（確認用）

共有メモリ "SRDDepthCast"（ヘッダー 64 バイト + 色 RGBA8 + 深度 float16、0=奥 1=手前）。
ヘッダー: magic 'SDC1', seq (int64, 書いている間は奇数), color w/h, depth w/h, 時刻 [ms]
モデル: depth-anything/Depth-Anything-V2-Small-hf（Apache-2.0）。Base/Large は CC-BY-NC なので既定にしない。
"""
import argparse
import ctypes
import mmap
import struct
import sys
import threading
import time

import cv2
import numpy as np
import torch

sys.path.insert(0, __import__('os').path.dirname(__import__('os').path.abspath(__file__)))

SHM_NAME = "SRDDepthCast"
HEADER = 64
MAX_COLOR = 1920 * 1920 * 4
MAX_DEPTH = 1024 * 1024 * 2
SHM_SIZE = HEADER + MAX_COLOR + MAX_DEPTH
MEAN = np.array([0.485, 0.456, 0.406], np.float32)
STD = np.array([0.229, 0.224, 0.225], np.float32)
AUTO_TITLES = ("TikTok", "Instagram", "YouTube")


class Shm:
    def __init__(self):
        self.m = mmap.mmap(-1, SHM_SIZE, tagname=SHM_NAME)
        self.seq = 0

    def write(self, rgba: np.ndarray, depth: np.ndarray):
        ch, cw = rgba.shape[:2]
        dh, dw = depth.shape
        self.seq += 1  # 奇数 = 書いている
        self.m[0:16] = struct.pack("<4sq", b"SDC1", self.seq) + b"\0" * 4
        self.m[HEADER:HEADER + rgba.nbytes] = rgba.tobytes()
        d = depth.astype(np.float16)
        o = HEADER + MAX_COLOR
        self.m[o:o + d.nbytes] = d.tobytes()
        self.m[16:40] = struct.pack("<iiiiq", cw, ch, dw, dh, int(time.time() * 1000))
        self.seq += 1  # 偶数 = 書き終わり
        self.m[4:12] = struct.pack("<q", self.seq)


def find_window(sub: str | None):
    import win32gui
    found = []

    def cb(h, _):
        if not win32gui.IsWindowVisible(h):
            return
        t = win32gui.GetWindowText(h)
        if not t or not win32gui.GetClassName(h).startswith("Chrome_WidgetWin"):
            if not (sub and t and sub.lower() in t.lower()):
                return
        found.append((h, t))

    win32gui.EnumWindows(cb, None)
    keys = [sub] if sub else list(AUTO_TITLES)
    for k in keys:
        for h, t in found:
            if k.lower() in t.lower():
                return h, t
    return None, None


class Grabber:
    """Windows Graphics Capture。最新の 1 枚だけ持つ。"""

    def __init__(self, hwnd: int):
        from windows_capture import WindowsCapture
        self.frame = None
        self.count = 0
        self.closed = False
        self.lock = threading.Lock()
        cap = WindowsCapture(cursor_capture=False, draw_border=False, window_hwnd=hwnd)

        @cap.event
        def on_frame_arrived(frame, control):
            buf = frame.frame_buffer  # BGRA (h, w, 4)
            with self.lock:
                self.frame = buf.copy()
                self.count += 1

        @cap.event
        def on_closed():
            self.closed = True

        self.hwnd = hwnd
        self.control = cap.start_free_threaded()

    def latest(self):
        with self.lock:
            return self.frame


class AutoCrop:
    """動画の枠を探す。
    1. 動いた画素を長め（約 10 秒）に覚え、一番大きいかたまりを「動画の中のどこか」とする
       （広告や字幕だけの動画では動くのは一部だけ）。
    2. そこから上下左右へ、ページの地の色だけの行・列に当たるまで広げる → 再生枠の矩形。
       地の色はウィンドウの縁の色の中央値（YouTube・TikTok・Instagram は動画の周りに地の余白がある）。
    ページを送った時（画面のほとんどが一度に動いた時）は覚えをやり直す。
    矩形は 16px に丸め、はっきり変わった時だけ差し替える（推論の大きさを頻繁に変えない）。"""

    def __init__(self, scale=0.25):
        self.s = scale
        self.prev = None
        self.heat = None
        self.box = None  # x, y, w, h（元の座標）
        self.n = 0

    def _grow(self, small: np.ndarray, x0, y0, x1, y1):
        h, w = small.shape[:2]
        rgb = small[..., :3].astype(np.int16)
        edge = np.concatenate([rgb[2, :], rgb[-3, :], rgb[:, 2], rgb[:, -3]])
        bg = np.median(edge, axis=0)
        fg = np.abs(rgb - bg).max(axis=2) > 14
        busy = lambda line: line.mean() > 0.03
        for _ in range(max(w, h)):
            moved = False
            if x0 > 0 and busy(fg[y0:y1, x0 - 1]): x0 -= 1; moved = True
            if x1 < w and busy(fg[y0:y1, x1]): x1 += 1; moved = True
            if y0 > 0 and busy(fg[y0 - 1, x0:x1]): y0 -= 1; moved = True
            if y1 < h and busy(fg[y1, x0:x1]): y1 += 1; moved = True
            if not moved:
                break
        return x0, y0, x1, y1

    def update(self, bgra: np.ndarray):
        h, w = bgra.shape[:2]
        small = cv2.resize(bgra, (int(w * self.s), int(h * self.s)), interpolation=cv2.INTER_AREA)
        g = cv2.cvtColor(small, cv2.COLOR_BGRA2GRAY).astype(np.float32)
        if self.prev is None or self.prev.shape != g.shape:
            self.prev, self.heat = g, np.zeros_like(g)
            return self.box
        moving = np.abs(g - self.prev) > 6
        self.prev = g
        if moving.mean() > 0.6:  # スクロール・ページ送り
            self.heat[:] = 0
        self.heat = self.heat * 0.995
        self.heat[moving] = 1.0
        self.n += 1
        if self.box is not None and self.n % 5:
            return self.box
        m = (self.heat > 0.05).astype(np.uint8)
        m = cv2.morphologyEx(m, cv2.MORPH_CLOSE, np.ones((15, 15), np.uint8))
        n, lab, st, _ = cv2.connectedComponentsWithStats(m)
        if n <= 1:
            return self.box
        i = 1 + int(np.argmax(st[1:, cv2.CC_STAT_AREA]))
        x, y, bw, bh = st[i, :4]
        if bw * bh < 0.002 * m.size:
            return self.box
        x0, y0, x1, y1 = self._grow(small, x, y, x + bw, y + bh)
        x, y, bw, bh = x0 / self.s, y0 / self.s, (x1 - x0) / self.s, (y1 - y0) / self.s
        q = lambda v: int(round(v / 16)) * 16
        new = np.array([q(x), q(y), max(16, q(bw)), max(16, q(bh))])
        if self.box is None or np.abs(new - self.box).max() > 0.03 * max(w, h):
            self.box = new
        return self.box


class Depth:
    def __init__(self, short_side=364, fp16=True, dilate=2):
        self.dilate = dilate
        from transformers import AutoModelForDepthEstimation
        self.dev = "cuda" if torch.cuda.is_available() else "cpu"
        self.dtype = torch.float16 if fp16 and self.dev == "cuda" else torch.float32
        self.m = AutoModelForDepthEstimation.from_pretrained("depth-anything/Depth-Anything-V2-Small-hf").to(self.dev, self.dtype).eval()
        self.short = short_side
        self.lo = self.hi = None
        self.k = None
        self.mean = torch.tensor(MEAN, device=self.dev).view(1, 3, 1, 1)
        self.std = torch.tensor(STD, device=self.dev).view(1, 3, 1, 1)
        self.prev = None

    def size_for(self, w, h):
        s = min(self.short / min(w, h), 1008 / max(w, h))  # 長い辺は 1008 まで（共有メモリの深度は 1024 まで）
        r = lambda v: max(14, int(round(v * s / 14)) * 14)
        return r(w), r(h)

    @torch.no_grad()
    def run(self, rgb: np.ndarray, temporal=0.0):
        h, w = rgb.shape[:2]
        iw, ih = self.size_for(w, h)
        # 縮小と正規化は GPU で（縦動画 1080×1920 だと CPU の縮小だけで 10ms 近くかかる）
        t = torch.from_numpy(np.ascontiguousarray(rgb)).to(self.dev).permute(2, 0, 1)[None].float() / 255.0
        t = torch.nn.functional.interpolate(t, size=(ih, iw), mode="bilinear", antialias=True, align_corners=False)
        t = ((t - self.mean) / self.std).to(self.dtype)
        disp = self.m(pixel_values=t).predicted_depth[0].float()  # 相対の逆深度（大きいほど手前）
        v = disp.flatten()[::7]
        q = [v.kthvalue(max(1, int(v.numel() * 0.02))).values.item(), v.kthvalue(int(v.numel() * 0.98)).values.item()]
        if self.lo is None:
            self.lo, self.hi = q
        else:  # 範囲はゆっくり追う（明るさのような急な変化でちらつかせない）
            self.lo += (q[0] - self.lo) * 0.1
            self.hi += (q[1] - self.hi) * 0.1
        d = ((disp - self.lo) / max(1e-6, self.hi - self.lo)).clamp(0, 1)
        # 奥行きの少ない絵（文字だけ・正面の壁など）は、範囲を広げると無い凹凸が強調されるので弱める。
        # 逆深度の広がり (hi-lo)/hi: 侍の胸像 0.97、白地に文字の広告 0.53（2026-12-13 測定）
        spread = (self.hi - self.lo) / max(1e-6, abs(self.hi))
        k = min(1.0, max(0.25, (spread - 0.3) / 0.5))
        self.k = k if self.k is None else self.k + (k - self.k) * 0.1
        d = 0.5 + (d - 0.5) * self.k
        if self.dilate > 0:
            # 手前の物の輪郭を少し外へ広げてからぼかす。輪郭で引き伸ばされる三角形が背景の色になり、
            # 手前の物の色が奥へ引きずられて見えるのを減らす
            k = 2 * self.dilate + 1
            t4 = d[None, None]
            t4 = torch.nn.functional.max_pool2d(t4, k, 1, self.dilate)
            t4 = torch.nn.functional.avg_pool2d(t4, k, 1, self.dilate, count_include_pad=False)
            d = t4[0, 0]
        d = d.cpu().numpy()
        if temporal > 0 and self.prev is not None and self.prev.shape == d.shape:
            d = self.prev * temporal + d * (1 - temporal)
        self.prev = d
        return d


CMD_PORT = 9334


def start_command_listener(tracker):
    """SRDDepth.exe（ホイール・PageUp/Down・Space・M）からの UDP（127.0.0.1:9334、"next" など）を受けてページへ送る。"""
    import socket
    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    sock.bind(("127.0.0.1", CMD_PORT))

    def loop():
        while True:
            try:
                cmd = sock.recv(64).decode("ascii", "ignore").strip()
                tracker.command(cmd)
                print(f"[depthcast] 操作: {cmd}", flush=True)
            except Exception as e:
                print(f"[depthcast] 操作の失敗: {e}", flush=True)
    threading.Thread(target=loop, daemon=True, name="cmd").start()


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--url", default="https://www.tiktok.com/", help="専用 Chrome で最初に開くページ（既定のモード）")
    ap.add_argument("--window", help="専用 Chrome を使わず、タイトルの一部で選んだウィンドウを取り込む（動画の枠は動きから推測）")
    ap.add_argument("--crop", help="x,y,w,h（ウィンドウ内のピクセル）。既定は自動")
    ap.add_argument("--image", help="1 枚の画像を流す（確認用）")
    ap.add_argument("--size", type=int, default=364, help="推論の短辺（14 の倍数に丸める）")
    ap.add_argument("--fp32", action="store_true")
    ap.add_argument("--dilate", type=int, default=2, help="手前の輪郭を広げる画素数（深度の解像度で）。0 でしない")
    ap.add_argument("--temporal", type=float, default=0.0, help="前の深度を混ぜる割合 0〜0.9（ちらつき対策、動きは遅れる）")
    ap.add_argument("--max-color", type=int, default=1920, help="色の長辺の上限")
    ap.add_argument("--dump", help="終わる時の 1 組を png に書き出す（確認用、拡張子なしの名前）")
    ap.add_argument("--seconds", type=float, default=0, help="この秒数で終わる（測定用）")
    a = ap.parse_args()
    import browser
    browser.set_dpi_aware()

    shm = Shm()
    depth = Depth(a.size, not a.fp32, a.dilate)
    print(f"[depthcast] model on {depth.dev} {depth.dtype}, shm={SHM_NAME}", flush=True)

    grab = None
    still = None
    tracker = None
    if a.image:
        still = cv2.imread(a.image, cv2.IMREAD_UNCHANGED)
        if still.shape[2] == 3:
            still = cv2.cvtColor(still, cv2.COLOR_BGR2BGRA)
    elif a.window:
        hwnd, title = find_window(a.window)
        while hwnd is None:
            print("[depthcast] ウィンドウが見つからない。待っています…", flush=True)
            time.sleep(2)
            hwnd, title = find_window(a.window)
        print(f"[depthcast] 取り込み: {title}", flush=True)
        grab = Grabber(hwnd)
    else:
        if browser.launch_chrome(a.url):
            print(f"[depthcast] 専用 Chrome を起動（{browser.PROFILE}）", flush=True)
        else:
            print("[depthcast] 起動中の専用 Chrome を使う", flush=True)
        tracker = browser.BrowserTracker()
        start_command_listener(tracker)

    fixed = tuple(int(v) for v in a.crop.split(",")) if a.crop else None
    auto = AutoCrop()
    t0 = time.perf_counter()
    stat_t, n, lastcount, inf_ms = t0, 0, 0, 0.0
    last = None
    capn0 = 0
    note = ""
    while True:
        if a.seconds and time.perf_counter() - t0 > a.seconds:
            break
        box = None
        if tracker is not None:
            hwnd, box, info = tracker.latest()
            msg = info.get("error") or (info.get("title") if box else "動画なし: " + str(info.get("title")))
            if msg != note:
                note = msg
                print(f"[depthcast] {msg}", flush=True)
            if hwnd and (grab is None or grab.hwnd != hwnd or grab.closed):
                if grab is not None:
                    grab.control.stop()
                grab = Grabber(hwnd)
                lastcount = capn0 = 0
            if grab is None or box is None:
                time.sleep(0.05)
                continue
        if grab is not None:
            if grab.closed:
                if tracker is not None:
                    time.sleep(0.1)
                    continue
                print("[depthcast] ウィンドウが閉じた", flush=True)
                break
            f = grab.latest()
            if f is None or grab.count == lastcount:
                time.sleep(0.003)
                continue
            lastcount = grab.count
        else:
            f = still
        if fixed:
            x, y, w, h = fixed
        elif box is not None:
            x, y, w, h = box
            x, y = max(0, x), max(0, y)
            w, h = min(w, f.shape[1] - x), min(h, f.shape[0] - y)
        else:
            box = auto.update(f) if grab is not None else None
            x, y, w, h = (0, 0, f.shape[1], f.shape[0]) if box is None else [int(v) for v in box]
        crop = f[y:y + h, x:x + w]
        if crop.size == 0 or min(crop.shape[:2]) < 32:
            time.sleep(0.01)
            continue
        s = min(1.0, a.max_color / max(crop.shape[:2]))
        if s < 1:
            crop = cv2.resize(crop, (int(crop.shape[1] * s), int(crop.shape[0] * s)), interpolation=cv2.INTER_AREA)
        rgba = cv2.cvtColor(crop, cv2.COLOR_BGRA2RGBA)
        rgba[..., 3] = 255
        ti = time.perf_counter()
        d = depth.run(rgba[..., :3], a.temporal)
        inf_ms += (time.perf_counter() - ti) * 1000
        # Unity のテクスチャは下の行から → 上下を返して書く
        shm.write(np.ascontiguousarray(rgba[::-1]), np.ascontiguousarray(d[::-1]))
        n += 1
        last = (rgba, d)
        now = time.perf_counter()
        if now - stat_t >= 2:
            cap = (grab.count - capn0) / (now - stat_t) if grab else 0
            capn0 = grab.count if grab else 0
            print(f"[depthcast] {n / (now - stat_t):.1f} fps（取り込み {cap:.0f} fps）, 推論 {inf_ms / max(1, n):.1f} ms, 範囲 {x},{y} {w}x{h}, 深度 {d.shape[1]}x{d.shape[0]} 逆深度 {depth.lo:.2f}〜{depth.hi:.2f} 強さ {depth.k:.2f}", flush=True)
            stat_t, n, inf_ms = now, 0, 0.0
        if still is not None:
            time.sleep(0.03)
    if a.dump and last is not None:  # 最後の 1 組
        cv2.imwrite(a.dump + "_color.png", cv2.cvtColor(last[0], cv2.COLOR_RGBA2BGR))
        cv2.imwrite(a.dump + "_depth.png", (last[1] * 255).astype(np.uint8))
    if grab is not None:
        grab.control.stop()


if __name__ == "__main__":
    main()
