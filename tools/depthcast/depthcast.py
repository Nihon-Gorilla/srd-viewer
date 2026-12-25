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


class _Post:
    """推論の後: 範囲をそろえる・平らな絵は弱める・手前の輪郭を広げる（numpy、どの推論でも共通）。"""

    def __init__(self, dilate=2):
        self.dilate = dilate
        self.smooth = True  # 軽い補正（輪郭合わせ＋止まっている所の時間フィルタ）。--no-smooth で切る
        self.prevI = None
        self.lo = self.hi = None
        self.k = None
        self.prev = self.prevT = None
        self.prof = {}

    @staticmethod
    def _guided(I, p, r=8, eps=1e-3):
        """He の guided filter。グレーの絵を手がかりに、深度の輪郭を絵の輪郭へ寄せる（box filter だけなので軽い）。"""
        k = (2 * r + 1, 2 * r + 1)
        bf = lambda x: cv2.boxFilter(x, -1, k)
        mI, mp = bf(I), bf(p)
        a = (bf(I * p) - mI * mp) / (bf(I * I) - mI * mI + eps)
        b = mp - a * mI
        return bf(a) * I + bf(b)

    def _smooth(self, d, gray):
        """軽い補正（2026-12-16 測定: ちらつき 0.84→0.47 / 0.27→0.12、Video Depth Anything Small 並み。CPU 3ms）。
        1) guided filter で輪郭を絵に合わせる  2) 絵が変わっていない所だけ前のコマを 75% 残す（動いた所は遅れない）"""
        I = gray.astype(np.float32) * (1 / 255)
        if I.shape != d.shape:
            I = cv2.resize(I, (d.shape[1], d.shape[0]), interpolation=cv2.INTER_AREA)
        g = np.clip(self._guided(I, d), 0, 1)
        if self.prev is not None and self.prevI is not None and self.prev.shape == g.shape:
            ch = cv2.blur(np.abs(I - self.prevI), (7, 7))
            w = 0.75 * np.clip(1 - ch * (1 / 0.06), 0, 1)
            g = self.prev * w + g * (1 - w)
        self.prev, self.prevI = g, I
        return g

    def post(self, disp: np.ndarray, temporal=0.0, gray=None):
        v = disp.ravel()[::7]
        q = np.partition(v, [max(0, int(v.size * 0.02)), int(v.size * 0.98)])
        q = [float(q[max(0, int(v.size * 0.02))]), float(q[int(v.size * 0.98)])]
        if self.lo is None:
            self.lo, self.hi = q
        else:  # 範囲はゆっくり追う（明るさのような急な変化でちらつかせない）
            self.lo += (q[0] - self.lo) * 0.1
            self.hi += (q[1] - self.hi) * 0.1
        d = np.clip((disp - self.lo) / max(1e-6, self.hi - self.lo), 0, 1).astype(np.float32)
        # 奥行きの少ない絵（文字だけ・正面の壁など）は、範囲を広げると無い凹凸が強調されるので弱める。
        # 逆深度の広がり (hi-lo)/hi: 侍の胸像 0.97、白地に文字の広告 0.53（2026-12-13 測定）
        spread = (self.hi - self.lo) / max(1e-6, abs(self.hi))
        k = min(1.0, max(0.25, (spread - 0.3) / 0.5))
        self.k = k if self.k is None else self.k + (k - self.k) * 0.1
        d = 0.5 + (d - 0.5) * self.k
        if self.smooth and gray is not None:
            d = self._smooth(d.astype(np.float32), gray)
        if self.dilate > 0:
            # 手前の物の輪郭を少し外へ広げてからぼかす。輪郭で引き伸ばされる三角形が背景の色になり、
            # 手前の物の色が奥へ引きずられて見えるのを減らす
            ks = 2 * self.dilate + 1
            d = cv2.blur(cv2.dilate(d, np.ones((ks, ks), np.uint8)), (ks, ks))
        if temporal > 0 and self.prevT is not None and self.prevT.shape == d.shape:
            d = self.prevT * temporal + d * (1 - temporal)
        self.prevT = d
        return d

    @staticmethod
    def size_for(short, w, h):
        s = min(short / min(w, h), 1008 / max(w, h))  # 長い辺は 1008 まで（共有メモリの深度は 1024 まで）
        r = lambda v: max(14, int(round(v * s / 14)) * 14)
        return r(w), r(h)


class DepthOrt(_Post):
    """ONNX Runtime + DirectML（NVIDIA・AMD・Intel の GPU）。配布版はこちら。
    DirectML は入力の大きさが変わると遅い（可変のままだと 130ms、固定すると 20ms）ので、大きさごとにセッションを作って使い回す。"""

    def __init__(self, model, short_side=364, dilate=2, device=0):
        super().__init__(dilate)
        import onnxruntime as ort
        self.ort = ort
        self.model = model
        self.short = short_side
        self.device = device
        self.sessions = {}
        if device < 0:
            self.device = self._pick_device()
        self.dev = f"DirectML {self.device}"
        m, sd = np.asarray(MEAN, np.float32), np.asarray(STD, np.float32)
        self.lut = ((np.arange(256, dtype=np.float32)[None] / 255 - m[:, None]) / sd[:, None]).astype(np.float16)
        self.dtype = "fp16"

    def _pick_device(self):
        """GPU が複数ある PC（内蔵＋外付けなど）で、実際に一番速いものを選ぶ（表示や他のアプリが使っている分も込みで測る）。"""
        import time
        x = np.zeros((1, 3, 644, 364), np.float16)
        best, best_ms = 0, None
        for dev in range(4):
            try:
                so = self.ort.SessionOptions()
                so.add_free_dimension_override_by_name("h", 644)
                so.add_free_dimension_override_by_name("w", 364)
                s = self.ort.InferenceSession(self.model, so, providers=[("DmlExecutionProvider", {"device_id": dev})])
                if "DmlExecutionProvider" not in s.get_providers():
                    continue
                for _ in range(2):
                    s.run(None, {"image": x})
                t = time.perf_counter()
                for _ in range(5):
                    s.run(None, {"image": x})
                ms = (time.perf_counter() - t) / 5 * 1000
            except Exception:
                break  # 番号の GPU が無い
            print(f"[depthcast] GPU {dev}: {ms:.1f} ms", flush=True)
            if best_ms is None or ms < best_ms:
                best, best_ms = dev, ms
        return best

    def _session(self, iw, ih):
        key = (iw, ih)
        if key not in self.sessions:
            so = self.ort.SessionOptions()
            so.add_free_dimension_override_by_name("h", ih)
            so.add_free_dimension_override_by_name("w", iw)
            self.sessions[key] = self.ort.InferenceSession(self.model, so, providers=[("DmlExecutionProvider", {"device_id": self.device}), "CPUExecutionProvider"])
            if len(self.sessions) > 6:
                self.sessions.pop(next(iter(self.sessions)))
        return self.sessions[key]

    def prepare(self, rgba: np.ndarray):
        """CPU 側: 縮小と正規化。GPU の推論と重ねて動かす（Worker）。"""
        h, w = rgba.shape[:2]
        iw, ih = self.size_for(self.short, w, h)
        # 4ch のまま縮小する（rgba[..., :3] のような飛び飛びの配列を渡すと、全体の複写が入って 9ms かかる。4ch なら 1.5ms）
        sm = cv2.resize(rgba, (iw, ih), interpolation=cv2.INTER_AREA)
        x = np.empty((1, 3, ih, iw), np.float16)
        for c in range(3):  # 正規化は表引き（浮動小数の計算より速い: 4.7ms → 2.2ms）
            np.take(self.lut[c], sm[..., c], out=x[0, c])
        gray = cv2.cvtColor(sm, cv2.COLOR_RGBA2GRAY) if self.smooth else None
        return x, gray

    def finish(self, xg, temporal=0.0):
        x, gray = xg
        ih, iw = x.shape[2:]
        disp = self._session(iw, ih).run(None, {"image": x})[0][0].astype(np.float32)
        return self.post(disp, temporal, gray)

    def run(self, rgba: np.ndarray, temporal=0.0):
        return self.finish(self.prepare(rgba), temporal)


class Depth(_Post):
    """PyTorch（CUDA）。開発用。"""

    def __init__(self, short_side=364, fp16=True, dilate=2):
        super().__init__(dilate)
        import torch
        from transformers import AutoModelForDepthEstimation
        self.torch = torch
        self.dev = "cuda" if torch.cuda.is_available() else "cpu"
        self.dtype = torch.float16 if fp16 and self.dev == "cuda" else torch.float32
        self.m = AutoModelForDepthEstimation.from_pretrained("depth-anything/Depth-Anything-V2-Small-hf").to(self.dev, self.dtype).eval()
        self.short = short_side
        self.mean = torch.tensor(MEAN, device=self.dev).view(1, 3, 1, 1)
        self.std = torch.tensor(STD, device=self.dev).view(1, 3, 1, 1)

    def prepare(self, rgba):
        return rgba

    def finish(self, rgba, temporal=0.0):
        return self.run(rgba, temporal)

    def run(self, rgb: np.ndarray, temporal=0.0):
        torch = self.torch
        h, w = rgb.shape[:2]
        iw, ih = self.size_for(self.short, w, h)
        with torch.no_grad():
            # 縮小と正規化は GPU で（縦動画 1080×1920 だと CPU の縮小だけで 10ms 近くかかる）
            t = torch.from_numpy(rgb).to(self.dev)[..., :3].permute(2, 0, 1)[None].float() / 255.0
            t = torch.nn.functional.interpolate(t, size=(ih, iw), mode="bilinear", antialias=True, align_corners=False)
            t = ((t - self.mean) / self.std).to(self.dtype)
            disp = self.m(pixel_values=t).predicted_depth[0].float().cpu().numpy()
        gray = None
        if self.smooth:
            gray = cv2.cvtColor(cv2.resize(rgb, (disp.shape[1], disp.shape[0]), interpolation=cv2.INTER_AREA), cv2.COLOR_RGBA2GRAY if rgb.shape[2] == 4 else cv2.COLOR_RGB2GRAY)
        return self.post(disp, temporal, gray)


class Worker(threading.Thread):
    """推論と共有メモリへの書き込みを別のスレッドで。取り込み・切り抜き・縮小（CPU）と GPU の推論を重ねる。
    待ちは 1 枚だけ: 推論中に次の 1 枚を用意しておき、さらに次が来たら新しい方で置き換える。"""

    def __init__(self, depth, shm, temporal):
        super().__init__(daemon=True)
        self.depth, self.shm, self.temporal = depth, shm, temporal
        self.cv = threading.Condition()
        self.job = None
        self.done = 0
        self.ms = 0.0
        self.last = None
        self.error = None
        self.start()

    def submit(self, rgba, x):
        with self.cv:
            self.job = (rgba, x)
            self.cv.notify_all()

    def run(self):
        while True:
            with self.cv:
                while self.job is None:
                    self.cv.wait()
                rgba, x = self.job
                self.job = None
            t = time.perf_counter()
            try:
                d = self.depth.finish(x, self.temporal)
            except Exception as e:  # 次の 1 枚で続ける
                self.error = e
                continue
            # Unity のテクスチャは下の行から → 上下を返して書く
            self.shm.write(np.ascontiguousarray(rgba[::-1]), np.ascontiguousarray(d[::-1]))
            with self.cv:
                self.ms += (time.perf_counter() - t) * 1000
                self.done += 1
                self.last = (rgba, d)


def find_model():
    import os
    here = os.path.dirname(os.path.abspath(sys.executable if getattr(sys, "frozen", False) else __file__))
    for p in (os.path.join(here, "models", "da2s_fp16.onnx"), os.path.join(here, "..", "..", "depth", "Models", "da2s_fp16.onnx")):
        if os.path.exists(p):
            return os.path.abspath(p)
    return None


CMD_PORT = 9334
HAND = None   # 手の操作（start_hand の戻り値）


def start_command_listener(tracker):
    """SRDDepth.exe（ホイール・PageUp/Down・Space・M）からの UDP（127.0.0.1:9334、"next" など）を受けてページへ送る。"""
    import socket
    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    sock.bind(("127.0.0.1", CMD_PORT))

    def loop():
        while True:
            try:
                cmd = sock.recv(4096).decode("utf-8", "ignore").strip()
                if cmd == "tutvoice":          # V キー（練習の声のあり・なし）
                    if HAND is not None:
                        HAND.voice_toggle()
                    continue
                if cmd == "tutorial":          # 操作バーの「練習」（手の操作の練習を始める / 飛ばす）
                    if HAND is not None:
                        HAND.tutorial_toggle()
                    print("[depthcast] 操作: tutorial", flush=True)
                    continue
                tracker.command(cmd)
                print(f"[depthcast] 操作: {cmd}", flush=True)
            except Exception as e:
                print(f"[depthcast] 操作の失敗: {e}", flush=True)
    threading.Thread(target=loop, daemon=True, name="cmd").start()


def start_hand(flag, tutorial=False):
    """手の操作（handnav.py）。既定は切ってある。--hand か %LOCALAPPDATA%\\SRDDepth\\hand.json の enabled で入る。
    hand.json のほかの項目は handnav.DEFAULTS を上書きする（向きの割り当て、スワイプの量など）。"""
    import json
    import os
    path = os.path.join(os.environ.get("LOCALAPPDATA", "."), "SRDDepth", "hand.json")
    cfg = {}
    if os.path.exists(path):
        try:
            cfg = json.load(open(path, encoding="utf-8"))
        except Exception as e:
            print(f"[depthcast] hand.json が読めない: {e}", flush=True)
    if not (flag or cfg.get("enabled")):
        return None
    try:
        import handnav
    except Exception as e:
        print(f"[depthcast] 手の操作を使えません（MediaPipe が無い?）: {e}", flush=True)
        return None

    # 送り先は SRDDepth.exe（UDP 9335）。音・サイト・位置・3D の設定は SRDDepth が持っていて、next / prev はそこから 9334 で戻ってくる
    if tutorial:
        cfg["tutorial"] = True
    nav = handnav.HandNav(handnav.udp_sender(), {k: v for k, v in cfg.items() if k != "enabled"},
                          log=lambda m: print("[depthcast] " + m, flush=True))
    return nav if nav.start() else None


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--url", default="https://www.tiktok.com/", help="専用 Chrome で最初に開くページ（既定のモード）")
    ap.add_argument("--window", help="専用 Chrome を使わず、タイトルの一部で選んだウィンドウを取り込む（動画の枠は動きから推測）")
    ap.add_argument("--crop", help="x,y,w,h（ウィンドウ内のピクセル）。既定は自動")
    ap.add_argument("--image", help="1 枚の画像を流す（確認用）")
    ap.add_argument("--size", type=int, default=364, help="推論の短辺（14 の倍数に丸める）")
    ap.add_argument("--fp32", action="store_true", help="torch のみ")
    ap.add_argument("--prof", action="store_true", help="処理ごとの時間を出す")
    ap.add_argument("--backend", choices=["auto", "ort", "torch"], default="auto", help="auto: ONNX のモデルがあれば ONNX Runtime + DirectML")
    ap.add_argument("--model", help="ONNX のモデル（既定: exe / スクリプトの隣の models/da2s_fp16.onnx）")
    ap.add_argument("--device", type=int, default=-1, help="DirectML の GPU 番号（DXGI の順）。既定は測って一番速いもの")
    ap.add_argument("--dilate", type=int, default=2, help="手前の輪郭を広げる画素数（深度の解像度で）。0 でしない")
    ap.add_argument("--no-smooth", action="store_true", help="軽い補正（輪郭合わせ＋止まっている所の時間フィルタ）を切る")
    ap.add_argument("--temporal", type=float, default=0.0, help="前の深度を混ぜる割合 0〜0.9（ちらつき対策、動きは遅れる）")
    ap.add_argument("--max-color", type=int, default=1920, help="色の長辺の上限")
    ap.add_argument("--dump", help="終わる時の 1 組を png に書き出す（確認用、拡張子なしの名前）")
    ap.add_argument("--seconds", type=float, default=0, help="この秒数で終わる（測定用）")
    ap.add_argument("--hand-tutorial", action="store_true",
                    help="手の操作を、最初の練習から始める（練習は初回だけ自動で出る。SRDDepth の T キーでも出せる）")
    ap.add_argument("--hand", action="store_true",
                    help="ELF-MN1 のカメラの手で操作する（handnav.py。指さし上下 = 次/前、左右 = サイト、パー = 位置・3D、グーパー = 音）。%%LOCALAPPDATA%%\\SRDDepth\\hand.json の {\"enabled\": true} でも入る")
    ap.add_argument("--selftest-hand", action="store_true",
                    help="手のモデルが読めて推論できるかだけ確かめて終わる（配布版の確認用。カメラ・UDP は使わない）")
    a = ap.parse_args()
    if a.selftest_hand:
        import numpy as np
        import handnav
        m = handnav.find_hand_model()
        if not m:
            print("[depthcast] selftest-hand: 手のモデル（models/hand_palm.onnx・hand_lm.onnx）が無い", flush=True); sys.exit(1)
        t = handnav.HandTracker(m)
        g = np.zeros((480, 640), np.uint8)
        t.image.detect(t._img(g))
        r = t.image.detect(t._img(g))
        print(f"[depthcast] selftest-hand: OK {t.backend} {m}", flush=True)
        import os, tutvoice, winsound   # 練習の声（鳴らさない。読み込めるかとファイルの数だけ）
        vd = tutvoice.voice_dir()
        print(f"[depthcast] selftest-voice: {len([f for f in os.listdir(vd) if f.endswith('.wav')]) if vd else 0} wav {vd}", flush=True)
        __import__("os")._exit(0)   # MediaPipe の後片付けが終了時に例外を出すので、そのまま終わる
    if a.url == "clips":  # 手元の動画（ドキュメント\SRDViewer\Clips）
        import clips
        a.url = clips.write_page()[0]
    for f in (sys.stdout, sys.stderr):  # ログはファイルへ。ページのタイトルの絵文字などで落ちないように
        try:
            f.reconfigure(encoding="utf-8", errors="replace")
        except Exception:
            pass
    import browser
    browser.set_dpi_aware()

    shm = Shm()
    model = a.model or find_model()
    if a.backend == "torch" or (a.backend == "auto" and model is None):
        depth = Depth(a.size, not a.fp32, a.dilate)
    else:
        if model is None:
            sys.exit("ONNX のモデルが見つからない（models/da2s_fp16.onnx）")
        depth = DepthOrt(model, a.size, a.dilate, a.device)
    depth.smooth = not a.no_smooth
    print(f"[depthcast] model on {depth.dev} {depth.dtype}, shm={SHM_NAME}, 補正 {'あり' if depth.smooth else 'なし'}", flush=True)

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

    global HAND
    hand = HAND = start_hand(a.hand or a.hand_tutorial, a.hand_tutorial)
    if hand is not None and "tracker" in locals() and hasattr(tracker, "command"):
        hand.on_duck = lambda on: tracker.command("duck on" if on else "duck off")   # 練習の声の間だけ動画の音を下げる

    fixed = tuple(int(v) for v in a.crop.split(",")) if a.crop else None
    auto = AutoCrop()
    worker = Worker(depth, shm, a.temporal)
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
        tl = time.perf_counter()
        crop = f[y:y + h, x:x + w]
        if crop.size == 0 or min(crop.shape[:2]) < 32:
            time.sleep(0.01)
            continue
        s = min(1.0, a.max_color / max(crop.shape[:2]))
        if s < 1:
            crop = cv2.resize(crop, (int(crop.shape[1] * s), int(crop.shape[0] * s)), interpolation=cv2.INTER_AREA)
        rgba = cv2.cvtColor(crop, cv2.COLOR_BGRA2RGBA)
        rgba[..., 3] = 255
        tp = time.perf_counter()
        worker.submit(rgba, depth.prepare(rgba))
        P = depth.prof
        P["crop"] = P.get("crop", 0) + (tp - tl) * 1000
        P["prep"] = P.get("prep", 0) + (time.perf_counter() - tp) * 1000
        P["k"] = P.get("k", 0) + 1
        now = time.perf_counter()
        if now - stat_t >= 2:
            with worker.cv:
                n, inf_ms, last = worker.done, worker.ms, worker.last
                worker.done, worker.ms = 0, 0.0
            if worker.error:
                print(f"[depthcast] 推論の失敗: {worker.error}", flush=True)
                worker.error = None
            cap = (grab.count - capn0) / (now - stat_t) if grab else 0
            capn0 = grab.count if grab else 0
            dd = last[1] if last else np.zeros((0, 0))
            hs = f", 手 {hand.stats['ir_frames']} コマ {hand.stats['infer_ms']:.1f} ms" if hand else ""
            print(f"[depthcast] {n / (now - stat_t):.1f} fps（取り込み {cap:.0f} fps）, 推論 {inf_ms / max(1, n):.1f} ms{hs}, 範囲 {x},{y} {w}x{h}, 深度 {dd.shape[1]}x{dd.shape[0]} 逆深度 {depth.lo or 0:.2f}〜{depth.hi or 0:.2f} 強さ {depth.k or 0:.2f}", flush=True)
            if a.prof:
                k = max(1, P.pop("k", 1))
                print(f"[depthcast] 内訳 ms（1 枚あたり）: 切り抜き {P.get('crop', 0) / k:.1f}, 縮小・正規化 {P.get('prep', 0) / k:.1f}, 推論＋後処理＋書き込み {inf_ms / max(1, n):.1f}（別スレッド）", flush=True)
                P.clear()
            stat_t = now
        if still is not None:
            time.sleep(0.03)
    last = worker.last
    if a.dump and last is not None:  # 最後の 1 組
        cv2.imwrite(a.dump + "_color.png", cv2.cvtColor(last[0], cv2.COLOR_RGBA2BGR))
        cv2.imwrite(a.dump + "_depth.png", (last[1] * 255).astype(np.uint8))
    if grab is not None:
        grab.control.stop()


if __name__ == "__main__":
    main()
