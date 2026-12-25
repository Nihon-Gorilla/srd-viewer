"""ELF-MN1 のカメラ（IR）で手を見て SRDDepth を操作する。

ELF-MN1 は SRD のアプリが動いている間だけ USB カメラ「SR Display MN」として出てくる。
中身は 480x656 の 16bit（YUY2 と名乗る）で、IR（先頭 word の下 8bit = 0x04、12bit を 4bit 左詰め）と
深度（0x03）が 1 コマずつ交互に来る（60fps）。ここでは IR だけを使い、MediaPipe Hand Landmarker（Apache-2.0）で手の 21 点を取る。

誤認を減らすため「形を作って止める（モードに入る）→ その形のまま動かす（操作）」の 2 段にしている。
手を出しただけ・動かしただけでは何も起きない。向きは見ている人から見た向き。右手でも左手でも同じ。

  どの操作も、先にグーを 0.2 秒 → 1 秒以内に目的の形（グー 1 回で操作 1 回。グーを経ない形は何もしない）
  形（止める時間）            動き                                   操作
  指さし ☝（0.25 秒）         指を上に向けて止める / 下に向けて止める 前 / 次の動画（☝ = 前、👇 = 次）
  ピース ✌（0.2 秒）          左へ / 右へ                            次 / 前のサイト（TikTok → Shorts → 手元の動画）
  親指 👍（0.6 秒）            そのまま                               音のあり・なし
  パー ✋（3 秒、ほぼ動かさず）そのまま                               設定モードに入る
    設定中 パー ✋             押す / 引く                            奥へ / 手前へ
    設定中 L 字                手首を右へ回す / 左へ回す              3D を強く / 弱く
    設定中 グー ✊（2 秒）                                            決めて保存して出る（握り始める前の値）
    設定中 手を下ろす / 10 秒そのまま                                 やめる（入る前の値に戻す）

ピースの左右: 止まった所（基準）から 0.6 秒以内に手のひらの幅の 0.85 倍離れたら送る。向きは離れた向き。
送ったあとは指が止まるまで次を受け付けない（止まった所が新しい基準）。指を基準へ戻す動きは数えない。
形の一瞬の見誤り（速く動かした時のぶれ）でモードは抜けない（別の形が 0.3 秒続いたら抜ける）。

送り先: SRDDepth.exe（UDP 127.0.0.1:9335、DepthSurface.HandCommands）。
  next / prev / site +1 / site -1 / sound toggle / adjust begin / shift <cm> / strength <倍率> / adjust end / hud <文字>

使い方:
  depthcast.py --hand             SRDDepth と一緒に動かす
  python handnav.py               単体で動かし SRDDepth に送る（--dry: 送らずに表示だけ）
  python handnav.py --collect     形と動きの録画（SRDDepth の画面に指示を出す。手の画像は PC の中だけに保存）
"""
import collections
import json
import math
import os
import socket
import sys
import threading
import time

import numpy as np

W, H, HDR = 480, 656, 16
FB = W * H * 2
KIND_IR, KIND_DEPTH = 0x5804, 0x5803
# 先頭 word の上の桁は版や状態で変わる（2026-12-25 の再起動後は 0x5004 / 0x5003 だった）。下の 8bit で見分ける


def frame_kind(word0):
    return {0x04: KIND_IR, 0x03: KIND_DEPTH}.get(word0 & 0xFF)
HAND_PORT = 9335

SHAPES = ("fist", "open", "point", "peace", "rock", "gun", "thumb")
SHAPE_JA = {"fist": "グー", "open": "パー", "point": "指さし", "peace": "ピース", "rock": "コルナ", "gun": "L字",
            "thumb": "親指", "other": "?", None: "-"}

DEFAULTS = {
    "min_size": 28,           # 手のひらの幅（px）。これより小さい（約 75cm より遠い）手は使わない
    "shape_frames": 4,        # 形が決まるまでのコマ数（30fps）
    "leave_s": 0.3,           # 別の形がこれだけ続いたらモードを抜ける
    "still_move": 0.25,       # 止めているとみなす動き（手のひらの幅）
    # モードに入るまで止める時間
    "hold_point": 0.25, "hold_peace": 0.2, "hold_rock": 0.5, "hold_thumb": 0.6, "hold_open": 0.3, "hold_gun": 0.3,
    "tutorial_auto": True,    # 初回（hand_tutorial_done が無い時）に手の操作の練習を自動で出す
    "gate_fist_s": 0.2,       # グー経由: 操作の前にグーをこれだけ止める
    "gate_window_s": 1.0,     # グーを開いてから、目的の形になるまでの猶予
    "hold_settings": 3.0,     # パーをこれだけ止めたら設定モード（2026-12-25: L 字 1 秒は誤って入るのでやめた）
    "calm_move": 0.25,        # 止めている間に手のひらが動いてよい量（手のひらの幅に対して）
    "calm_size": 0.15,        # 手の幅（遠近）が変わってよい割合
    "calm_deg": 15.0,         # 手の傾きが変わってよい角度
    # スワイプ（指先の動き ÷ 手のひらの幅）
    "swipe_window_s": 0.45,
    "dir_up_deg": 35.0,       # 送り: 人差し指が真上からこの角度までなら ☝
    "dir_down_deg": 145.0,    # これより下向きなら 👇
    "dir_hold_s": 0.15,       # その向きでこれだけ続いたら送る
    "swipe_v": 1.2,           # 指さしの上下
    "swipe_h": 0.85,          # ピースの左右（カメラの端に近いと大きく動かせないので小さめ。斜めでも左右の分で数える）
    "swipe_axis_ratio": 1.2,  # 上下: 上下の動きが左右の何倍以上か
    "swipe_axis_ratio_h": 0.6,  # 左右: 左右の動きが上下の何倍以上か（腕を振ると弧を描いて下がる）
    "rearm_still_s": 0.25,    # 送ったあと、これだけ止まったら次を受け付ける（止まった所が新しい基準）
    "rearm_far_s": 1.0,       # 送った後、元の所へ戻らずにこれだけ止まったら、そこを新しい基準にする
    "nav_fist_s": 2.0,        # 送りのモード中、グーなどに見えてもこれだけは抜けない
    "stroke_s": 0.6,          # 基準を離れてからこの時間内に届かなければ、ゆっくり動いただけとみなす
    "return_s": 0.9,          # 送ってからこの時間内の反対向きの送りは数えない（向こう側で少し止まってから戻した時）
    # 2026-12-25: ☝ = 前、👇 = 次（ブラウザで下へ送る向きに合わせた）
    "up": "prev", "down": "next", "left": "site +1", "right": "site -1",
    # パーの押し引き
    "shift_cm_per_ln": 3.0,   # 手のひらの幅が e 倍になったら 3cm 奥へ
    "shift_dead": 0.06,       # 幅の比の対数の遊び（≒ 6%）
    # 設定モード（L 字を 1 秒止めて入る）。中ではパーの押し引き = 位置、L 字の回転 = 3D の強さ
    "rot_deg_per_double": 90.0,   # L 字をこれだけ回すと 3D が 2 倍（右回り = 強く）
    "rot_dead_deg": 8.0,          # 回転の遊び
    "settings_idle_s": 10.0,      # 何もしないままこれだけたったら、入る前の値に戻して抜ける（保存しない）
    "settings_lost_s": 0.8,       # 設定モードの中で手を見失っても、これだけは待つ（値は止めておく）。過ぎたら手を下ろした扱いで元の値に戻して抜ける
    "settings_exit_fist_s": 2.0,  # グーをこれだけ止めたら決定（保存）。これだけが保存
    "sound_repeat_s": 1.5,
    "log_points": False,      # 21 点の記録（%LOCALAPPDATA%\\SRDDepth\\hand_*.csv）
}


def find_hand_model():
    """手のモデル。ONNX 版（hand_palm.onnx と hand_lm.onnx、MediaPipe の本体は要らない）があればそのフォルダを、
    無ければ MediaPipe の hand_landmarker.task を返す。HANDNAV_BACKEND=mediapipe で MediaPipe を選ぶ（比べる時）"""
    here = os.path.dirname(os.path.abspath(sys.executable if getattr(sys, "frozen", False) else __file__))
    dirs = (os.path.join(here, "models"), os.path.join(here, "..", "..", "depth", "Models"))
    if os.environ.get("HANDNAV_BACKEND", "onnx") != "mediapipe":
        for d in dirs:
            if os.path.exists(os.path.join(d, "hand_palm.onnx")) and os.path.exists(os.path.join(d, "hand_lm.onnx")):
                return os.path.abspath(d)
    for d in dirs:
        p = os.path.join(d, "hand_landmarker.task")
        if os.path.exists(p):
            return os.path.abspath(p)
    return None


def runtime_running():
    """SRD のランタイムが動いているか（Windows 以外・調べられない時は動いているとみなす）"""
    if os.name != "nt":
        return True
    try:
        import subprocess
        r = subprocess.run(["tasklist", "/FI", "IMAGENAME eq xr_runtime_server.exe", "/NH"], capture_output=True,
                           text=True, timeout=5, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
        return "xr_runtime_server" in r.stdout
    except Exception:
        return True


class ElfCamera:
    """OpenCV（Media Foundation）で生のまま読む。ffmpeg は要らない。同時に開けるのは 1 つのアプリだけ。"""
    def __init__(self):
        import cv2
        self.cv2 = cv2
        self.cap = None

    def open(self):
        cv2 = self.cv2
        for i in range(5):
            cap = cv2.VideoCapture(i, cv2.CAP_MSMF)
            if not cap.isOpened():
                cap.release(); continue
            cap.set(cv2.CAP_PROP_CONVERT_RGB, 0)
            t_end = time.time() + 1.5          # 開いた直後は数コマ読めないことがある
            while time.time() < t_end:
                ok, f = cap.read()
                if ok and f is not None and f.size == FB:
                    k = frame_kind(int(np.frombuffer(f.tobytes()[:2], "<u2")[0]))
                    if k in (KIND_IR, KIND_DEPTH):
                        self.cap = cap
                        return i
            cap.release()
        return None

    def read(self):
        """(種類, 656x480 uint16) か None"""
        ok, f = self.cap.read()
        if not ok or f is None or f.size != FB:
            return None
        a = np.frombuffer(f.tobytes(), "<u2").reshape(H, W)
        return frame_kind(int(a[0, 0])), a

    def close(self):
        if self.cap is not None:
            self.cap.release(); self.cap = None


def classify(p):
    """21 点 → (形, 伸びた指 [親指, 人差し指, 中指, 薬指, 小指])"""
    n = lambda a, b: float(np.linalg.norm(p[a] - p[b]))
    w = max(n(5, 17), 1e-6)
    ext = [n(tip, 0) > n(pip, 0) * 1.1 and n(tip, 0) > n(mcp, 0) * 1.25
           for tip, pip, mcp in ((8, 6, 5), (12, 10, 9), (16, 14, 13), (20, 18, 17))]
    # 親指: 先と中指の付け根の間 ÷ 手のひらの幅。2026-12-16 の録画（右手）で グー 1.04〜1.27、指さし 1.15〜1.19、
    # L 字 1.35〜1.56、親指 1.31〜1.39
    thumb = n(4, 9) / w > 1.32
    i, m, r, k = ext
    if (i and m and r) or (m and r and k):
        shape = "open"
    elif not any(ext):
        # 親指を立てる 👍: 親指の先が人差し指の付け根より上（手のひらの幅の 0.4 倍以上）。横に出ただけならグー
        shape = "thumb" if thumb and (p[4][1] - p[5][1]) / w < -0.4 else "fist"
    elif i and not (m or r or k):
        shape = "gun" if thumb else "point"
    elif i and m and not (r or k):
        shape = "peace"
    elif i and k and not (m or r):
        shape = "rock"
    else:
        shape = "other"
    return shape, [thumb] + ext


def hand_from_points(p, side=None):
    """21 点（頭が上・カメラの見たままの画像の px）→ 手の情報。side: "right" / "left"（その人の手）"""
    shape, ext = classify(p)
    w = float(np.linalg.norm(p[5] - p[17]))
    return {"shape": shape, "ext": ext, "size": w, "side": side,
            "tip": (float(p[8][0]), float(p[8][1])),
            "palm": tuple(float(c) for c in p[[0, 5, 9, 13, 17]].mean(axis=0)),
            "pinch": float(np.linalg.norm(p[4] - p[8])) / max(w, 1e-6),
            # 手の傾き（度）: 手首 → 中指の付け根の向き。0 = 真上、+ = 画像の右（見ている人の左）へ倒れる
            "angle": math.degrees(math.atan2(float(p[9][0] - p[0][0]), float(p[0][1] - p[9][1]))),
            # 人差し指の向き（度）: 付け根 → 先。0 = 真上、180 = 真下
            "index_dir": math.degrees(math.atan2(float(p[8][0] - p[5][0]), float(p[5][1] - p[8][1])))}


def _stub_matplotlib():
    """MediaPipe は描画用の関数のためだけに matplotlib.pyplot を読み込む（手の推論では使わない）。
    配布版は matplotlib を同梱しない（約 40MB 増えるため）ので、無い時だけ空のモジュールで代わりにする。"""
    try:
        import matplotlib.pyplot  # noqa: F401
    except ImportError:
        import types
        mpl = types.ModuleType("matplotlib"); plt = types.ModuleType("matplotlib.pyplot")
        mpl.pyplot = plt
        sys.modules.setdefault("matplotlib", mpl); sys.modules.setdefault("matplotlib.pyplot", plt)


class HandTracker:
    """IR コマ → 手の情報（hand_from_points）。
    1. 全体を VIDEO モード（前のコマの手を追う）で見る
    2. 見つからなければ、前に手があった所の周りを切り出して拡大して見る
    3. それでも無ければ 4 コマに 1 回、画面を 13 の窓に分けて拡大して探す（1 回おきに左右反転も）
    ELF のカメラは広角で、腕を伸ばさない手は小さく暗いので、全体だけだとグー・コルナ・左手などを見落とした（2026-12-16 の録画）。"""
    RECENT = 15               # 見失ってからこのコマ数（0.5 秒）は密に探す
    WINS = [(x, y, 240, 320) for y in (100, 260, 320) for x in (0, 120, 240)] + \
           [(x, y, 320, 320) for y in (160, 320) for x in (0, 160)]

    def __init__(self, model):
        import cv2
        self.cv2, self.mp = cv2, None
        if os.path.isdir(model):
            # ONNX 版（handonnx.py）。MediaPipe と同じ形の結果を返すので、ここから先は同じ
            import handonnx
            pa, lm = os.path.join(model, "hand_palm.onnx"), os.path.join(model, "hand_lm.onnx")
            self.video = handonnx.HandLandmarkerOnnx(pa, lm, "video", 0.3, 0.3, 0.3)
            self.image = handonnx.HandLandmarkerOnnx(pa, lm, "image", 0.15, 0.15, 0.15)
            self.backend = "onnx"
        else:
            _stub_matplotlib()
            import mediapipe as mp
            from mediapipe.tasks import python as mpt
            from mediapipe.tasks.python import vision
            self.mp = mp

            def make(mode, conf):
                return vision.HandLandmarker.create_from_options(vision.HandLandmarkerOptions(
                    base_options=mpt.BaseOptions(model_asset_path=model), num_hands=1, running_mode=mode,
                    min_hand_detection_confidence=conf, min_hand_presence_confidence=conf, min_tracking_confidence=conf))
            self.video = make(vision.RunningMode.VIDEO, 0.3)
            self.image = make(vision.RunningMode.IMAGE, 0.15)
            self.backend = "mediapipe"
        self.lut = (255 * (np.arange(256) / 255.0) ** 0.5).astype(np.uint8)   # ガンマ 0.5（暗い IR を持ち上げる）
        k = int(os.environ.get("HANDNAV_K", "51"))
        self.kernel = cv2.getStructuringElement(cv2.MORPH_ELLIPSE, (k, k))
        self.mode = os.environ.get("HANDNAV_PRE", "tophat")
        # 手を見失っている間、何コマに 1 回、画面を 13 の窓に分けて探すか
        # ONNX 版は手のひら検出が MediaPipe より重い（1 回 約 9ms）ので 8 コマに 1 回。録画 44 区間で、検出・操作の結果は 4 の時と同じで、
        # 手が無い時の CPU は MediaPipe（4 コマに 1 回）より少し軽い。最初に手を見つけるまでの時間は 平均 0.06 秒で同じ、最大 1.0 → 1.2 秒
        self.search_every = int(os.environ.get("HANDNAV_SEARCH_EVERY", "8" if self.backend == "onnx" else "4"))
        self.pad = int(os.environ.get("HANDNAV_PAD", "0"))   # 試し: 96 で左手 ☝ は読めたが、右手 👇 を落とし誤送りが 1 つ出たので既定は 0
        self.last_ms = 0
        self.infer_ms = 0.0
        self.points = None
        self.raw_label = None
        self.roi = None
        self.miss = 0
        self.hit, self.dense = 0, False
        self.searches = 0
        self.how = None
        self.world = None

    def pre(self, g8):
        """手を周りより明るく浮かせる。
        tophat: 手より大きいもの（服・壁）の明るさを引いて、残りを 0〜255 に伸ばす。
        明るい服の前の手（左手など）が gamma だけでは見つからなかった（2026-12-16 の録画）。"""
        if self.mode == "gamma":
            return self.lut[g8]
        cv2 = self.cv2
        sm = cv2.resize(g8, None, fx=0.5, fy=0.5, interpolation=cv2.INTER_AREA)
        bg = cv2.resize(cv2.morphologyEx(sm, cv2.MORPH_OPEN, self.kernel), (g8.shape[1], g8.shape[0]))
        th = cv2.subtract(g8, bg)
        hi = max(float(np.percentile(th, 99.5)), 8.0)
        return np.clip(th.astype(np.float32) * (255.0 / hi), 0, 255).astype(np.uint8)

    def _img(self, g):
        rgb = np.ascontiguousarray(np.stack([g] * 3, -1))
        return rgb if self.mp is None else self.mp.Image(image_format=self.mp.ImageFormat.SRGB, data=rgb)

    def _take(self, r, scale=1.0, off=(0, 0), w=None, flip=False):
        if not r.hand_landmarks:
            return None
        p = np.array([[q.x * w[0], q.y * w[1]] for q in r.hand_landmarks[0]])
        label = r.handedness[0][0].category_name if r.handedness else None
        # 手の 3D の点（m、手の中心が原点、x 画像の右・y 画像の下・z 奥）。手のひらの向きに使う
        wl = np.array([[q.x, q.y, q.z] for q in r.hand_world_landmarks[0]]) if r.hand_world_landmarks else None
        if flip:
            p[:, 0] = w[0] - p[:, 0]
            label = {"Left": "Right", "Right": "Left"}.get(label)
            if wl is not None:
                wl[:, 0] = -wl[:, 0]
        self.world = wl
        return p / scale + off, label

    def _crop(self, g, box, flip=False):
        x, y, w, h = box
        c = g[y:y + h, x:x + w]
        s = 256 / max(w, h)
        if s > 1.05:
            c = self.cv2.resize(c, None, fx=s, fy=s)
        else:
            s = 1.0
        if flip:
            c = np.ascontiguousarray(c[:, ::-1])
        return self._take(self.image.detect(self._img(c)), s, (x, y), (c.shape[1], c.shape[0]), flip)

    def __call__(self, ir, t):
        g = self.cv2.rotate(self.pre((ir[HDR:] >> 8).astype(np.uint8)), self.cv2.ROTATE_90_COUNTERCLOCKWISE)  # 頭が上
        if self.pad:
            # 下に黒を足す。画面の下の端から出した手は手首が切れていて、MediaPipe が見つけられなかった
            # （2026-12-25 の録画、左手 ☝: 指さしと読めたコマ 11% → 88%。ただし右手 👇 の送りが出なくなった）
            g = self.cv2.copyMakeBorder(g, 0, self.pad, 0, 0, self.cv2.BORDER_CONSTANT, value=0)
        ms = max(int(t * 1000), self.last_ms + 1); self.last_ms = ms
        t0 = time.perf_counter()
        res = self._take(self.video.detect_for_video(self._img(g), ms), w=(g.shape[1], g.shape[0])); self.how = "video"
        # 見失った直後（RECENT コマ）は、最後に手があった所の切り出しを毎コマ見て、全体の窓も 2 コマに 1 回探す。
        # 長く見えない時だけ search_every に 1 回（手が無い時の CPU を抑える）。
        # 2026-12-25: ONNX 版で窓を 8 コマに 1 回にしたら、一瞬見失った手を 6 コマ（0.2 秒）以内につかみ直せず、
        # 設定モードが終わって練習が 6/9 に戻った（rc3）。見失った直後は MediaPipe 版（4 コマに 1 回）より密に探す
        # 密に探すのは、手を 10 コマ以上続けて追えていた後だけ（手が無い時の 1 コマだけの見誤りで密に探し続けない。
        # そうしないと、手が無い時の CPU が 1 コアの 174% → 343% に増えた）
        if self.miss == 0:
            self.dense = self.hit >= 10
        recent = self.dense and self.miss < self.RECENT
        if res is None and self.roi and (self.miss == 0 or recent):
            res = self._crop(g, self.roi); self.how = "roi"
        if res is None and self.miss % (2 if recent else self.search_every) == 0:
            self.how = "search"
            flip = self.searches % 2 == 1
            self.searches += 1
            for b in self.WINS:
                res = self._crop(g, b, flip)
                if res is not None:
                    break
        self.infer_ms = (time.perf_counter() - t0) * 1000
        if res is None:
            self.points = None
            self.hit = 0
            self.miss += 1
            if not recent:
                self.roi = None
            return None
        self.miss = 0
        self.hit += 1
        p, self.raw_label = res
        self.points = p
        H_, W_ = g.shape
        x0, y0 = p.min(0); x1, y1 = p.max(0)
        sz = max(max(x1 - x0, y1 - y0) * 2.2, 120)
        cx, cy = (x0 + x1) / 2, (y0 + y1) / 2
        self.roi = (int(max(0, min(W_ - sz, cx - sz / 2))), int(max(0, min(H_ - sz, cy - sz / 2))), int(min(sz, W_)), int(min(sz, H_)))
        # 左右: 録画（手のひらがカメラ向き・右手、親指が画像の右）で MediaPipe は "Right" と答えた。そのまま使う
        side = {"Left": "left", "Right": "right"}.get(self.raw_label)
        return hand_from_points(p, side)


OPP = {"up": "down", "down": "up", "left": "right", "right": "left"}
MODE_OF = {"point": "nav", "peace": "site", "thumb": "sound", "open": "settings"}
# 2026-12-25: 位置（パー）と 3D の強さ（L 字）は、設定モード（L 字を 1 秒止める）の中だけで変える。ピンチはやめて L 字の回転に
# 音は 2026-12-16 にコルナから親指 👍 に変えた（左手のコルナは IR で 21 点が取れなかった）
MODE_HUD = {"nav": "送り（上下）", "site": "サイト（左右）",
            "settings": "設定: パー押し引き=位置 / L字を回す=3D / グー2秒で保存"}
SUB_HUD = {"pos": "位置（パーで押し引き）", "depth": "3D の強さ（L字を回す）"}


class Gestures:
    """手の情報の列 → コマンドの列。step(t, hand or None) → [str]"""
    def __init__(self, cfg=None):
        self.c = dict(DEFAULTS, **(cfg or {}))
        self._reset()
        self.ret = None            # (向き, 期限): 送った向きと反対の最初の動きを数えない

    def _reset(self):
        self.lost, self.lost_t = 0, 0.0
        self.shape, self.shape_t = None, 0.0   # 決まった形と、そうなった時刻
        self.cand, self.cand_n = None, 0
        self.other_since = None    # モードと違う形が始まった時刻
        self.mode = None
        self.hist = collections.deque()    # (t, x, y, size, palm_x, palm_y, pinch)
        self.armed = False
        self.rest, self.left_at = None, None
        self.home = None           # 送った時の基準（戻ってきたら次を受け付ける）
        self.track = collections.deque()   # 形に関係なく指先の位置 (t, x, y, size)、2 秒分
        self.calm = collections.deque()    # 設定モードに入る判定用 (t, 形, palm_x, palm_y, size, angle)、4 秒分
        self.adj = None
        self.zone, self.zone_t, self.zone_done = None, 0.0, False   # 送り: 指の向き（up / down / None）
        self.gate = None           # グーを開いた時刻（グー経由の操作の起点）
        self.gate_block = False    # 設定の決定に使ったグーは、次の操作の起点にしない
        self.sound_done = False
        self.sound_at = -1e9

    def _leave(self, out, cancel=False):
        """設定モードなどを抜ける。cancel: 設定を入る前の値に戻してから終える（保存されるのは元の値）"""
        if self.adj is not None:
            if cancel:
                out += ["shift 0.0", "strength 1.0"]
            out.append("adjust end")
        self.adj = None
        self.mode = None
        self.armed = False
        self.hist.clear()
        self.calm.clear()          # 抜けた直後にパーのままでも、すぐまた入らない

    def _still(self, t, span, key=(1, 2)):
        """直近 span 秒、手（指先 or 手のひらの中心）が止まっているか"""
        if not self.hist or t - self.hist[0][0] < span * 0.9:
            return False
        a = np.array([e for e in self.hist if t - e[0] <= span])
        if len(a) < 3:
            return False
        s = float(np.median(a[:, 3]))
        return max(np.ptp(a[:, key[0]]), np.ptp(a[:, key[1]])) / s <= self.c["still_move"]

    def step(self, t, h):
        c, out = self.c, []
        if h is None or h["size"] < c["min_size"]:
            self.lost += 1
            if self.lost == 1:
                self.lost_t = t
            # 0.2 秒見えなければ手が離れた。設定モードの中は settings_lost_s まで待つ（2026-12-25: 一瞬の見失いで調整中の値が消えた）
            gone = self.lost >= 6 and (self.adj is None or t - self.lost_t >= c["settings_lost_s"])
            if gone:
                if self.adj is not None:
                    out.append("hud 設定をやめました（元の値）")
                self._leave(out, cancel=True)
                self._reset()
                self.ret = None
            return out
        if self.lost >= 2:
            self.armed = False     # 見失った後に見つけ直した所は位置が跳ぶので、止まるまで送らない
            if self.adj is not None:
                self.adj["sub"] = None   # 設定の中: 値はそのまま、手を止め直したらそこを新しい基準にして続ける
        self.lost = 0
        # 形はコマ数そろってから切り替える（一瞬の見誤りで切り替えない）
        if h["shape"] == self.cand:
            self.cand_n += 1
        else:
            self.cand, self.cand_n = h["shape"], 1
        if self.cand != self.shape and self.cand_n >= c["shape_frames"]:
            # グー経由: グーを gate_fist_s 以上止めてから開いた時だけ、次の形で 1 回操作できる
            if self.shape == "fist":
                if not self.gate_block and t - self.shape_t >= c["gate_fist_s"]:
                    self.gate = t
                self.gate_block = False
            elif self.gate is not None and self.cand not in ("other", "fist") and t - self.gate > c["gate_window_s"]:
                self.gate = None        # 猶予を過ぎてから形が変わった
            self.shape, self.shape_t = self.cand, t
            self.sound_done = False if self.shape != "thumb" else self.sound_done
            if self.mode is None:
                self.hist.clear()
        if self.ret and t > self.ret[1]:
            self.ret = None
        self.hist.append((t, h["tip"][0], h["tip"][1], h["size"], h["palm"][0], h["palm"][1], h["pinch"]))
        while self.hist and t - self.hist[0][0] > 1.0:
            self.hist.popleft()
        self.track.append((t, h["tip"][0], h["tip"][1], h["size"]))
        self.calm.append((t, h["shape"], h["palm"][0], h["palm"][1], h["size"], h["angle"]))
        while self.calm and t - self.calm[0][0] > 4.0:
            self.calm.popleft()
        while self.track and t - self.track[0][0] > 2.0:
            self.track.popleft()

        # モードの出入り
        if self.mode == "settings":
            return out + self._settings(t, h)
        if self.mode is not None:
            same = MODE_OF.get(self.shape) == self.mode
            if self.mode == "nav" and self.shape in ("fist", "gun", "thumb"):
                same = t - self.shape_t < c["nav_fist_s"]   # 指を下ろすとグーに見える人がいる（グーから指を突き出して送る）
            if same:
                self.other_since = None
            else:
                self.other_since = self.other_since or t
                if t - self.other_since >= c["leave_s"]:
                    self._leave(out)
        gated = self.gate is not None and self.shape_t - self.gate <= c["gate_window_s"]
        if self.mode is None and self.shape in MODE_OF and gated:
            m = MODE_OF[self.shape]
            held = (self._calm_for(t) >= c["hold_settings"]) if m == "settings" else self._still(t, c["hold_" + self.shape])
            if held:
                if m == "sound":
                    if not self.sound_done and t - self.sound_at >= c["sound_repeat_s"]:
                        out.append("sound toggle")
                        self.sound_done, self.sound_at = True, t   # 形を変えるまで 1 回だけ
                        self.gate = None                           # グー 1 回で操作 1 回
                else:
                    self.mode, self.other_since = m, None
                    self.armed = False
                    self.gate = None
                    if m in ("nav", "site"):
                        self._enter_rest(t, m)
                    out.append("hud " + MODE_HUD[m])
                    if m == "settings":
                        self.adj = {"sub": None, "shift": 0.0, "strength": 1.0, "base": None, "sent": {}, "t": -1e9,
                                    "active": t}
                        out.append("adjust begin")
                    self.hist.clear()
                    self.hist.append((t, h["tip"][0], h["tip"][1], h["size"], h["palm"][0], h["palm"][1], h["pinch"]))
            return out

        # 操作
        if self.mode == "nav":
            # 送り: 人差し指を上に向けて止める（☝）= 次、下に向けて止める（👇）= 前。1 回止めるごとに 1 回だけ。
            # 指を振る動きは、向きが変わる途中で上下を取り違えやすかった（12/16、12/25 の録画）ので、向きで決める
            dr = h["index_dir"]
            z = None
            if h["shape"] in ("point", "gun"):      # ☝ は親指が出て L字に見えることがある
                z = "up" if abs(dr) <= c["dir_up_deg"] else "down" if abs(dr) >= c["dir_down_deg"] else None
            if z != self.zone:
                self.zone, self.zone_t, self.zone_done = z, t, False
            elif z and not self.zone_done and t - self.zone_t >= c["dir_hold_s"]:
                self.zone_done = True
                if c.get(z):
                    out.append(c[z])
                self._leave(out)            # グー 1 回で 1 回。続けて送る時はもう一度グーから
            return out
        if self.mode == "site":
            # 止まった所（基準）からどれだけ離れたかで決める。戻す動きは基準へ近づく動きなので数えない
            if not self.armed:
                if self._still(t, c["rearm_still_s"]):
                    a = np.array([e for e in self.hist if t - e[0] <= c["rearm_still_s"]])
                    p = (float(np.median(a[:, 1])), float(np.median(a[:, 2])))
                    # 送った後は、元の所（基準）へ戻ってくるか、別の所で 1 秒止まったら次を受け付ける。
                    # 向こう側で少し止めてから戻す動きを、逆向きの送りにしないため
                    # 「戻ってきた」= 送った向きに、元の所から手のひらの幅の 0.6 倍より先にいない（元の所を越えて戻ったのは可）
                    near = self.home is None or ((p[0] - self.home[0]) * self.home[2] + (p[1] - self.home[1]) * self.home[3]) / float(np.median(a[:, 3])) < 0.6
                    if near or self._still(t, c["rearm_far_s"]):
                        self.rest, self.left_at, self.armed, self.home = p, None, True, None
                return out
            s = h["size"]
            dx, dy = (h["tip"][0] - self.rest[0]) / s, (h["tip"][1] - self.rest[1]) / s
            if math.hypot(dx, dy) < 0.3:
                self.left_at = None
                return out
            self.left_at = self.left_at or t
            if t - self.left_at > c["stroke_s"]:
                self.armed = False          # ゆっくり動いただけ。止まったら基準を取り直す
                return out
            d = None
            if self.mode == "nav" and abs(dy) >= c["swipe_v"] and abs(dy) >= abs(dx) * c["swipe_axis_ratio"]:
                d = "up" if dy < 0 else "down"
            elif self.mode == "site" and abs(dx) >= c["swipe_h"] and abs(dx) >= abs(dy) * c["swipe_axis_ratio_h"]:
                # 画像はカメラの見たまま（鏡ではない）→ 画像の右 = 見ている人の左。どちらの手でも同じ
                d = "left" if dx > 0 else "right"
            if d:
                self.armed = False          # 止まるまで次は受け付けない
                self.home = (*self.rest, *{"up": (0, -1), "down": (0, 1), "left": (1, 0), "right": (-1, 0)}[d])
                self.hist.clear()
                if self.ret and self.ret[0] == OPP[d]:
                    self.ret = None         # 向こう側で止まってから戻した
                else:
                    self.ret = (d, t + c["return_s"])
                    if c.get(d):
                        out.append(c[d])
                self._leave(out)            # グー 1 回で 1 回
        return out

    def enter_settings(self, t, h):
        """設定モードに入った状態にする（練習で、見失って抜けた後に入り直す時だけ使う。コマンドは出さない）"""
        self.mode, self.other_since, self.armed, self.gate = "settings", None, False, None
        self.adj = {"sub": None, "shift": 0.0, "strength": 1.0, "base": None, "sent": {}, "t": -1e9, "active": t}
        self.hist.clear()
        if h is not None:
            self.hist.append((t, h["tip"][0], h["tip"][1], h["size"], h["palm"][0], h["palm"][1], h["pinch"]))

    def _settings(self, t, h):
        """設定モードの中。パーを止める → 押し引きで位置。L 字 → 回して 3D の強さ。グー・5 秒何もしない・手を下ろすで決定。
        値は設定に入った時からの差で送る（SRDDepth は adjust begin の時の値に足す / 掛ける）。"""
        c, a, out = self.c, self.adj, []
        a.setdefault("vals", collections.deque()).append((t, a["shift"], a["strength"]))
        while a["vals"] and t - a["vals"][0][0] > 4.0:
            a["vals"].popleft()
        if self.shape == "fist" and t - self.shape_t >= c["settings_exit_fist_s"]:
            # 握る途中の動きで値が動くので、握り始める少し前の値で決める
            t0 = self.shape_t - 0.3
            v = [e for e in a["vals"] if e[0] <= t0]
            sh, st = (v[-1][1], v[-1][2]) if v else (a["shift"], a["strength"])
            out += [f"shift {sh}", f"strength {st}"]
            self._leave(out); out.append("hud 決定（保存しました）")
            self.gate_block = True
            return out
        if t - a["active"] >= c["settings_idle_s"]:
            self._leave(out, cancel=True); out.append("hud 設定をやめました（元の値）")
            return out
        if self.shape == "fist":
            return out             # グーを止めている間（決定待ち）は何も変えない
        want = {"open": "pos", "gun": "depth"}.get(self.shape)
        if want != a["sub"]:
            # パー / L 字を少し止めたら、その時の手を基準にして始める。ほかの形の間は何も変えない
            if want and self._still(t, c["hold_open"], (4, 5)):
                a["sub"] = want
                a["base"] = (h["size"], a["shift"]) if want == "pos" else (h["angle"], a["strength"])
                a.pop("prev_ang", None); a.pop("acc", None)
                a["active"] = t
                out.append("hud " + SUB_HUD[want])
            elif not want:
                a["sub"] = None
            return out
        if a["sub"] is None or h["shape"] != {"pos": "open", "depth": "gun"}[a["sub"]]:
            return out             # このコマの形が違う（グーへ変わる途中など）間は値を動かさない
        if a["sub"] == "pos":
            s0, v0 = a["base"]
            lr = math.log(h["size"] / s0)
            lr = math.copysign(max(0.0, abs(lr) - c["shift_dead"]), lr)
            cmd, val = "shift", round(min(6.0, max(-6.0, v0 + c["shift_cm_per_ln"] * lr)), 2)
            a["shift"] = val
        else:
            a0, v0 = a["base"]
            # 1 コマごとの差を足していく（±180° をまたいでも跳ばない）。1 コマで 60° より大きい差は見誤りとして捨てる
            step = (h["angle"] - a.get("prev_ang", a0) + 180) % 360 - 180
            a["prev_ang"] = h["angle"]
            if abs(step) <= 60:
                a["acc"] = a.get("acc", 0.0) + step
            d = max(-150.0, min(150.0, a.get("acc", 0.0)))
            a["acc"] = d
            # 画像はカメラの見たまま。その人から見て右回り（時計回り）だと、画像では手が左（angle が小さく）へ倒れる
            d = -d
            d = math.copysign(max(0.0, abs(d) - c["rot_dead_deg"]), d)
            cmd, val = "strength", round(min(4.0, max(0.25, v0 * 2 ** (d / c["rot_deg_per_double"]))), 2)
            a["strength"] = val
        if val != a["sent"].get(cmd) and t - a["t"] >= 1 / 15:
            if abs(val - a["sent"].get(cmd, val)) > 0.004:
                a["active"] = t
            a["sent"][cmd], a["t"] = val, t
            out.append(f"{cmd} {val}")
        return out

    def _calm_for(self, t):
        """パーのまま手がほぼ動かずにいる時間（秒）。位置・手の幅・傾きのどれかが動いたら、そこから数え直す。
        パー以外に見えたコマが 0.2 秒（6 コマ）続いたらそこで切る（1〜2 コマの見誤りは許す）"""
        c = self.c
        if not self.calm or self.calm[-1][1] != "open":
            return 0.0
        _, _, x, y, sz, ang = self.calm[-1]
        since, other = self.calm[-1][0], 0
        for e in reversed(self.calm):
            if e[1] != "open":
                other += 1
                if other >= 6:
                    break
                continue
            other = 0
            if (math.hypot(e[2] - x, e[3] - y) / sz > c["calm_move"] or abs(math.log(e[4] / sz)) > c["calm_size"]
                    or abs((e[5] - ang + 180) % 360 - 180) > c["calm_deg"]):
                break
            since = e[0]
        return t - since

    def _still_for(self, t):
        """今の形で、手がどれだけ止まっているか（秒）。止めるゲージ用"""
        if not self.hist:
            return 0.0
        s = self.hist[-1][3]
        x0 = x1 = self.hist[-1][4]; y0 = y1 = self.hist[-1][5]; since = self.hist[-1][0]
        for e in reversed(self.hist):
            if e[0] < self.shape_t:
                break
            x0, x1, y0, y1 = min(x0, e[4]), max(x1, e[4]), min(y0, e[5]), max(y1, e[5])
            if max(x1 - x0, y1 - y0) / s > self.c["still_move"]:
                break
            since = e[0]
        return t - since

    def status(self, t, h, events):
        """状態の板（SRDDepth の 3D 画面の横）に出す中身。{"g": 止めるゲージ 0〜1, "t": 文字}"""
        c = self.c
        if h is None:
            lines = ["手: 見えていない"]
        else:
            hand = {"right": "右手", "left": "左手"}.get(h["side"], "")
            lines = [f"手: {SHAPE_JA.get(self.shape, '?')}（{hand}）" + ("" if h["shape"] == self.shape else f" → {SHAPE_JA.get(h['shape'], '?')}?")]
        g, aim = 0.0, ""
        if self.mode is None and self.shape in MODE_OF and h is not None:
            m = MODE_OF[self.shape]
            g = min(1.0, (self._calm_for(t) / c["hold_settings"]) if m == "settings" else (self._still_for(t) / c["hold_" + self.shape]))
            aim = {"nav": "送り", "site": "サイト", "sound": "音", "settings": "設定"}[m]
            if m == "sound" and self.sound_done:
                aim, g = "音（済み）", 1.0
            if not (self.gate is not None and self.shape_t - self.gate <= c["gate_window_s"]):
                aim, g = aim + "（先にグーを 0.2 秒）", 0.0
            lines.append(f"止める: {aim}")
        if self.mode == "settings" and self.adj:
            a = self.adj
            left = max(0.0, c["settings_idle_s"] - (t - a["active"]))
            lines.append(f"モード: 設定 {SUB_HUD.get(a['sub'], '')}")
            lines.append(f"位置 {a['shift']:+.2f}cm  3D ×{a['strength']:.2f}  グー2秒で保存（あと{left:.0f}秒でやめる）")
        elif self.mode:
            lines.append(f"モード: {MODE_HUD[self.mode][:12]}" + ("" if self.mode not in ("nav", "site") or self.armed else "（止めて）"))
        else:
            lines.append("モード: なし")
        ja = {"next": "次", "prev": "前", "site +1": "サイト→", "site -1": "←サイト", "sound toggle": "音"}
        lines.append("直近: " + (" ".join(ja.get(e, e) for e in events[-4:]) or "-"))
        lines += ["", "どれも先にグー → 1 秒以内に形（グー 1 回で 1 回）",
                  "☝=前  ☟=次  ピース左右=サイト",
                  "親指を立てる=音  パー3秒=設定",
                  "設定中: パー押し引き=位置 L字回す=3D グー2秒=保存"]
        # 短い 2 行（SRDDepth の動画の上の余白に収める。動画に重ねない）
        recent = " ".join(ja.get(e, e) for e in events[-3:]) or "-"
        l1 = (lines[0] if h is not None else "手: 見えていない") + f"   直近: {recent}"
        if self.mode == "settings" and self.adj:
            a = self.adj
            left = max(0.0, c["settings_idle_s"] - (t - a["active"]))
            l2 = f"設定: 位置 {a['shift']:+.2f}  3D ×{a['strength']:.2f}  グー2秒=保存（残{left:.0f}秒）"
        elif aim:
            l2 = f"止める: {aim}"
        elif self.mode:
            l2 = f"モード: {MODE_HUD[self.mode][:16]}"
        else:
            l2 = "先にグー → 1 秒以内に形（T キーで練習）"
        # 板を出していない時の最小限（設定モードの中だけ）: 今どの値を変えているか
        m = ""
        if self.mode == "settings" and self.adj:
            a = self.adj
            if a["sub"] == "pos":
                m = f"設定: 位置 {a['shift']:+.2f}cm（グー2秒で保存）"
            elif a["sub"] == "depth":
                m = f"設定: 3D ×{a['strength']:.2f}（グー2秒で保存）"
            else:
                m = "設定: パー押し引き=位置 / L字=3D"
        return {"g": round(float(g), 2), "t": "\n".join(lines), "s": l1 + "\n" + l2, "m": m}

    def _enter_rest(self, t, m):
        """モードに入った時の基準。ふつうは今止まっている所。
        ただし直前（1 秒ほど前まで）に別の所で止まっていて、そこから素早く今の所へ来たなら、その前の所を基準にする。
        グーなど別の形で構えて、指を突き出してから止める人がいる（2026-12-16 の録画）。その突き出しを 1 回の送りとして数え、戻す動きは数えない"""
        c = self.c
        a = np.array(self.track)
        cur = a[a[:, 0] >= t - 0.25]
        rest = (float(np.median(cur[:, 1])), float(np.median(cur[:, 2])))
        s = float(np.median(cur[:, 3]))
        hold_start = t - c["hold_" + ("point" if m == "nav" else "peace")]
        for end in np.arange(hold_start - 0.05, hold_start - c["stroke_s"] - 0.05, -0.05):
            w = a[(a[:, 0] > end - 0.3) & (a[:, 0] <= end)]
            if len(w) >= 5 and max(np.ptp(w[:, 1]), np.ptp(w[:, 2])) / s <= c["still_move"]:
                p = (float(np.median(w[:, 1])), float(np.median(w[:, 2])))
                # その所に 0.6 秒以上いたか（構えていた所）。短く止まっただけなら、送りの先で止めて戻ってきた所
                near = a[(a[:, 0] <= end) & (np.hypot(a[:, 1] - p[0], a[:, 2] - p[1]) / s <= c["still_move"])]
                stay = end - near[0, 0] if len(near) else 0.0
                if math.hypot(p[0] - rest[0], p[1] - rest[1]) / s >= 0.8 and stay >= 0.6:
                    rest = p
                break
        self.rest, self.left_at, self.armed, self.home = rest, t, True, None

    def _trim(self, t, span):
        while self.hist and t - self.hist[0][0] > span:
            self.hist.popleft()



TUTORIAL_FLAG = "hand_tutorial_done"


class Tutorial:
    """最初の練習。1 操作ずつ、①形（グー → 目的の形）を認識したら「形 OK」、②操作ができたら「操作 OK」で次へ。①だけでは進まない。
    練習中の操作は SRDDepth へ送らない（status だけ送る）。終わるか飛ばすと %LOCALAPPDATA%\\SRDDepth\\hand_tutorial_done を作り、次からは出ない。
    icon は SRDDepth が図で描く手の名前（fist open point_up point_down peace thumb L）と、そのまま出す記号（→ ↔ ↕ ↻ 2秒）を空白で区切ったもの。"""
    STEPS = [
        ("place", "open", "手の置き場所", "画面から 20〜50cm、中ほどに手を出す（手首まで写るように）"),
        ("prev", "fist → point_up", "前の動画", "グーのあと、人差し指を上に向けて止める"),
        ("next", "fist → point_down", "次の動画", "グーのあと、人差し指を下に向けて止める"),
        ("site", "fist → peace ↔", "サイトの切り替え", "グーのあと、ピースを左か右へ動かす（手のひらは自分に向ける）"),
        ("sound", "fist → thumb", "音のあり・なし", "グーのあと、親指を立てて止める"),
        ("settings", "fist → open 3秒", "設定モードに入る", "グーのあと、パーを 3 秒動かさずに止める"),
        ("shift", "open ↕", "位置（設定の中）", "パーのまま、画面へ押す、手前へ引く（両方）"),
        ("strength", "L ↻", "3D の強さ（設定の中）", "L 字で、手首を右へ回す、左へ回す（両方）"),
        ("save", "fist 2秒", "保存して出る", "グーを 2 秒止める（手を下ろすと、やめて元に戻る）"),
    ]
    # 押し引き・回転の合格: 前と後ろ（右と左）それぞれ、この量を 0.3 秒続ける。
    # 2026-12-25 の録画: パーを止めている時の 0.3 秒平均のずれは最大 0.07cm（1 コマなら 0.59cm）、
    # L 字を止めている時は最大 2.3°（1 コマなら 9.5°）。一瞬のぶれでは満たせない量にしてある
    SHIFT_NEED = 0.45         # cm（手のひらの幅で約 ×1.23 / ×0.81。止めている時の 0.3 秒平均のずれの 6 倍）
    STRENGTH_NEED = 1.3       # 倍（遊び 8° + 約 34° 回す）
    HOLD = 0.3

    LOST_SHOW = 0.3           # これだけ手が見えなければ「手を戻して」と出す
    ARM_S = 0.5               # 使える大きさの手をこれだけ続けて見てから見失った時だけ「手を戻して」（遠くの小さな手・一瞬の誤検出では出さない）
    LOST_VOICE_GAP = 8.0      # 「手が見えません」の声は、これだけ空けてからでないと続けて鳴らさない

    def __init__(self, cfg):
        self.g = Gestures(cfg)     # 練習用（コマンドは捨てる）
        self.i, self.prog, self.done_at = 0, 0.0, None
        self.seen_t, self.lost_t = None, None   # 最後に手が見えた時刻 / 見えなくなった時刻（手を ARM_S 続けて見た後だけ）
        self.here_since, self.here_now = None, False
        self.lost_voice_t = -1e9
        self.cues = ["step1"]                 # 声・音の合図（HandNav が取り出して鳴らす）
        self._new_step()

    def _new_step(self):
        self.s1, self.prog, self.g2 = False, 0.0, None
        self.fist_ok = False                 # グー（①の前半）を認識した
        self.vals = collections.deque()      # (t, 値) 押し引き・回転
        self.v0 = None
        self.best = [0.0, 0.0]               # 前 / 後ろ（右 / 左）に続けた量

    def _gated(self):
        g = self.g
        return g.gate is not None and g.shape_t - g.gate <= g.c["gate_window_s"]

    def _two_way(self, t, v, need):
        """v の始めからの差が、+need 以上・-need 以下をそれぞれ HOLD 秒続いたか。（前のゲージ, 後ろのゲージ）"""
        if self.v0 is None:
            self.v0 = v
        self.vals.append((t, v - self.v0))
        while self.vals and self.vals[0][0] < t - self.HOLD:
            self.vals.popleft()
        if self.vals and t - self.vals[0][0] >= self.HOLD * 0.8:
            lo = min(x for _, x in self.vals); hi = max(x for _, x in self.vals)
            self.best[0] = max(self.best[0], lo)      # 0.3 秒ずっと + だった量
            self.best[1] = max(self.best[1], -hi)     # 0.3 秒ずっと - だった量
        return min(1.0, self.best[0] / need), min(1.0, self.best[1] / need)

    def step(self, t, h):
        """1 コマ進める。終わったら True"""
        cmds = self.g.step(t, h)
        g = self.g
        key = self.STEPS[self.i][0] if self.i < len(self.STEPS) else None
        ok = False
        here = h is not None and h["size"] >= g.c["min_size"]
        self.here_now = here
        if here:
            if self.here_since is None:
                self.here_since = t
            if t - self.here_since >= self.ARM_S:
                self.seen_t = t
            self.lost_t = None
        else:
            if self.lost_t is None and self.here_since is not None and self.seen_t is not None and self.seen_t >= self.here_since:
                self.lost_t = t          # 続けて見ていた手を見失った
            self.here_since = None
        s1_was = self.s1
        if key == "place":
            self.s1 = self.s1 or h is not None
            good = h is not None and h["size"] >= g.c["min_size"] and 0.15 < h["palm"][1] / 480.0 < 0.85
            self.prog = max(0.0, min(1.0, self.prog + (1 / 30 if good else -1 / 15)))   # 1 秒続けば OK
            ok = self.prog >= 1.0
        elif key in ("prev", "next", "site", "sound", "settings"):
            want = {"prev": "point", "next": "point", "site": "peace", "sound": "thumb", "settings": "open"}[key]
            if g.shape == "fist" and t - g.shape_t >= g.c["gate_fist_s"]:
                self.fist_ok = True
            if g.shape == want and (self._gated() or g.mode is not None):
                self.s1 = True
            if key in ("prev", "next"):
                ok = key in cmds
            elif key == "site":
                ok = any(c.startswith("site") for c in cmds)
            elif key == "sound":
                ok = "sound toggle" in cmds
            else:
                ok = "adjust begin" in cmds
            self.prog = 1.0 if ok else (g.status(t, h, [])["g"] if self.s1 else 0.0)
        elif key in ("shift", "strength", "save"):
            if g.mode != "settings":
                # 練習では、見失った・時間切れ・早めのグー 2 秒などで設定から出ても、6 に戻さない。
                # 手が見えたら設定に入り直して、このステップの続きから（済んだ側のゲージは残す）。実際の操作の動きは変えない
                if key == "save" and any(c.startswith("hud 決定") for c in cmds):
                    pass                             # 9: グー 2 秒の保存はこのステップの合格（下で数える）
                elif here:
                    g.enter_settings(t, h)
                    self.v0 = None
                    self.vals.clear()
                else:
                    return False                     # 手が戻るまで待つ（ゲージ・済んだ印はそのまま）
            a = g.adj or {}
            if key == "shift":
                self.s1 = self.s1 or a.get("sub") == "pos"
                f, b = self._two_way(t, a.get("shift", 0.0), self.SHIFT_NEED) if self.s1 else (0.0, 0.0)
                self.prog, self.g2 = f, b
                ok = f >= 1.0 and b >= 1.0
            elif key == "strength":
                self.s1 = self.s1 or a.get("sub") == "depth"
                v = math.log(max(a.get("strength", 1.0), 1e-3))
                f, b = self._two_way(t, v, math.log(self.STRENGTH_NEED)) if self.s1 else (0.0, 0.0)
                self.prog, self.g2 = f, b
                ok = f >= 1.0 and b >= 1.0
            else:
                self.s1 = self.s1 or (g.shape == "fist" and g.mode == "settings")
                ok = any(c.startswith("hud 決定") for c in cmds)
                self.prog = 1.0 if ok else (min(1.0, (t - g.shape_t) / g.c["settings_exit_fist_s"]) if g.shape == "fist" else 0.0)
        if self.s1 and not s1_was and not ok and key != "place":   # 置き場所は手が見えただけなので鳴らさない
            self.cues.append("ok1")
        if ok:
            self.i += 1
            self._new_step()
            self.ok_at = t
            self.cues.append("ok2")
            if self.i >= len(self.STEPS):
                self.done_at = t
                self.cues.append("end")
            else:
                self.cues.append(f"step{self.i + 1}")
        return self.done_at is not None and t - self.done_at > 2.5

    def _hands(self, k):
        """icon の手ごとの状態（数字の列）: 1 = いま認識している（色を変える）、2 = 済んだ（チェック）、3 = 両方、0 = どちらでもない"""
        g = self.g
        cur = g.shape if self.here_now else None
        want = {"prev": "point", "next": "point", "site": "peace", "sound": "thumb", "settings": "open",
                "place": "*", "shift": "open", "strength": "gun", "save": "fist"}[k]
        tgt = (cur is not None) if want == "*" else cur == want
        if k in ("prev", "next", "site", "sound", "settings"):
            return f"{int(cur == 'fist') + 2 * self.fist_ok}{int(tgt) + 2 * self.s1}"
        if k == "place":
            return f"{int(tgt)}"          # 置き場所は 1 秒続いたら済み（済んだ印はできた直後の画面で出す）
        return f"{int(tgt) + 2 * self.s1}"

    def view(self, t=None):
        n = len(self.STEPS)
        if self.i >= n:
            return {"i": n, "n": n, "icon": "thumb", "title": "おわり", "text": "これで全部です。T キーでいつでも見直せます",
                    "stage": "② 操作 OK", "s": 2, "g": 1.0, "g2": -1, "gl": "", "hs": "3"}
        just = getattr(self, "ok_at", None) is not None and t is not None and t - self.ok_at < 1.0 and self.i > 0
        if just:
            # できた直後の 1 秒は、できたステップを緑とチェックで見せる
            k, icon, title, text = self.STEPS[self.i - 1]
            gl = {"shift": "押す|引く", "strength": "右へ|左へ"}.get(k, "")
            nh = sum(1 for x in icon.split() if x in HAND_ICONS)
            return {"i": self.i, "n": n, "icon": icon, "title": title, "text": text, "stage": "② 操作 OK", "s": 2,
                    "g": 1.0, "g2": 1.0 if gl else -1, "gl": gl, "hs": "3" * nh}
        k, icon, title, text = self.STEPS[self.i]
        lost = self.lost_t is not None and t is not None and t - self.lost_t >= self.LOST_SHOW and self.seen_t is not None
        if lost:
            stage, st = "手を戻してください（続きから）", 3
        elif self.s1 and k == "place":
            stage, st = "① 手 OK → そのまま止めて", 1
        elif self.s1:
            stage, st = "① 形 OK → ② 操作して", 1
        else:
            stage, st = ("① 手を出して" if k == "place" else "① 形を作って"), 0
        gl = {"shift": "押す|引く", "strength": "右へ|左へ"}.get(k, "")
        return {"i": self.i + 1, "n": n, "icon": icon, "title": title, "text": text, "stage": stage, "s": st,
                "g": round(float(self.prog), 2), "g2": round(float(self.g2 or 0.0), 2) if gl else -1, "gl": gl,
                "hs": self._hands(k)}


HAND_ICONS = ("fist", "open", "point_up", "point_down", "peace", "thumb", "L")


def tutorial_flag_path():
    return os.path.join(os.environ.get("LOCALAPPDATA", "."), "SRDDepth", TUTORIAL_FLAG)


class HandNav:
    """カメラを読み、コマンドを on_cmd("next") などで知らせるスレッド。カメラが無い間は待つ。"""
    def __init__(self, on_cmd, cfg=None, model=None, log=print):
        self.on_cmd, self.cfg, self.log = on_cmd, dict(DEFAULTS, **(cfg or {})), log
        self.model = model or find_hand_model()
        self.stop_flag = False
        self.stats = {"ir_frames": 0, "infer_ms": 0.0, "shape": None, "mode": None, "side": None}
        # 最初の練習: 初回（hand_tutorial_done が無い）か、cfg の tutorial が true の時
        self.tut = None
        self.on_duck = None        # 声の間だけ動画の音を下げる（depthcast が入れる）
        self.voice = None          # 練習の声（tutvoice.Narrator、練習を始める時に作る）
        self.want_tut = bool(self.cfg.get("tutorial")) or (self.cfg.get("tutorial_auto") and not os.path.exists(tutorial_flag_path()))

    def tutorial_toggle(self):
        """操作バーの「練習」: 練習中なら飛ばす（次から出ない）、そうでなければ始める"""
        if self.tut is not None:
            self._tut_finish("飛ばしました")
        else:
            self.want_tut = True

    def _loss_log(self, t, h, tracker, g):
        """見失いの記録（画像は残さない）: 0.2 秒以上見失った時だけ、消える前の手の形・幅・位置・角度と、戻るまでの秒を 1 行。
        どんな手の時に見失うか（押し引きで近づきすぎ・L 字の角度・端に出た など）を後から分けるため"""
        # 使える大きさ（min_size 以上）の手を 0.5 秒続けて見た後に見失った時だけ（遠くの小さな手・一瞬の誤検出は記録しない）
        here = h is not None and h["size"] >= g.c["min_size"]
        if here and getattr(self, "_use_since", None) is None:
            self._use_since = t
        if not here and getattr(self, "_gone_t", None) is None and getattr(self, "_use_since", None) is not None and t - self._use_since < 0.5:
            self._last_h = None      # 続けて見ていなかったので記録しない
        if not here:
            self._use_since = None
        if here:
            if getattr(self, "_gone_t", None) is not None and t - self._gone_t >= 0.2 and self._last_h:
                lh = self._last_h
                where = "練習 %d" % (self.tut.i + 1) if self.tut is not None else ("設定中" if g.mode == "settings" else (g.mode or "-"))
                self.log(f"[hand] 見失い {t - self._gone_t:.2f}秒（{where}）: 形 {lh['shape']} 幅 {lh['size']:.0f}px "
                         f"位置 ({lh['palm'][0]:.0f},{lh['palm'][1]:.0f}) 角度 {lh['angle']:.0f}°")
            self._gone_t, self._last_h = None, h
        elif getattr(self, "_last_h", None) is not None and getattr(self, "_gone_t", None) is None:
            self._gone_t = t

    def voice_toggle(self):
        """V キー: 練習の声のあり・なし（動画の音とは別）"""
        v = self._narrator()
        on = v.toggle() if v else False
        self.log(f"[hand] 練習の声: {'あり' if on else 'なし'}")
        return on

    def _narrator(self):
        if self.voice is None:
            try:
                import tutvoice
                self.voice = tutvoice.Narrator(on_duck=lambda on: self.on_duck and self.on_duck(on), log=self.log)
                if not self.voice.available:
                    self.log("[hand] 練習の声のファイル（models/voice）が無いので、声なしで練習します")
            except Exception as e:
                self.log(f"[hand] 練習の声を使えません: {e}")
                self.voice = False
        return self.voice or None

    def _tut_cues(self, tut, t):
        """練習の合図を声へ。手が LOST_SHOW 秒見えなければ 1 回だけ「手を戻して」"""
        v = self._narrator()
        cues, tut.cues = tut.cues, []
        lost = tut.lost_t is not None and tut.seen_t is not None and t - tut.lost_t >= tut.LOST_SHOW
        if lost and not getattr(tut, "lost_said", False) and t - tut.lost_voice_t >= tut.LOST_VOICE_GAP:
            cues.append("lost")
            tut.lost_voice_t = t
        tut.lost_said = lost
        if v:
            for c in cues:
                v.cue(c)

    def _tut_finish(self, why):
        self.tut = None
        self.want_tut = False
        try:
            os.makedirs(os.path.dirname(tutorial_flag_path()), exist_ok=True)
            open(tutorial_flag_path(), "w").write(time.strftime("%Y-%m-%d %H:%M:%S"))
        except Exception:
            pass
        self.log(f"[hand] 練習を終えました（{why}）")

    def start(self):
        if not self.model:
            self.log("[hand] 手のモデル（models/hand_palm.onnx・hand_lm.onnx）が無いので手の操作は使えません")
            return False
        threading.Thread(target=self._run, daemon=True, name="hand").start()
        return True

    def stop(self):
        self.stop_flag = True

    def _run(self):
        try:
            tracker = HandTracker(self.model)
        except Exception as e:
            self.log(f"[hand] MediaPipe を読み込めません: {e}")
            return
        g = Gestures(self.cfg)
        cam = ElfCamera()
        events, last_status = [], 0.0
        plog = None
        seen = None
        if self.cfg.get("log_points"):
            d = os.path.join(os.environ.get("LOCALAPPDATA", "."), "SRDDepth")
            os.makedirs(d, exist_ok=True)
            plog = open(os.path.join(d, time.strftime("hand_%Y%m%d_%H%M%S.csv")), "w", encoding="utf-8")
            plog.write("t,shape,side,mode,cmds," + ",".join(f"x{i},y{i}" for i in range(21)) + "\n")
        while not self.stop_flag:
            # SRD のランタイム（xr_runtime_server）が立ち上がりきる前にカメラを開くと、数コマで絵が来なくなり、
            # そのあと開き直しても読めなかった（2026-12-25）。ランタイムが動いてから 5 秒待って開く
            if not runtime_running():
                seen = None
                time.sleep(1)
                continue
            seen = seen or time.time()
            if time.time() - seen < 5:
                time.sleep(0.5)
                continue
            idx = cam.open()
            if idx is None:
                time.sleep(2)   # SRD のアプリが動き出すとカメラが出てくる
                continue
            self.log(f"[hand] ELF-MN1 のカメラを開きました（{idx}）")
            t0 = time.perf_counter()
            while not self.stop_flag:
                fr = cam.read()
                if fr is None:
                    self.log("[hand] カメラが読めなくなりました。開き直します")
                    seen = time.time()          # 少し待ってから開き直す
                    break
                kind, a = fr
                if kind != KIND_IR:
                    continue
                t = time.perf_counter() - t0
                h = tracker(a, t)
                self._loss_log(t, h, tracker, g)
                if self.want_tut and self.tut is None:
                    self.tut = Tutorial(self.cfg)
                    g = Gestures(self.cfg)          # 練習のあとは新しく始める
                if self.tut is not None:
                    tut = self.tut
                    i0 = tut.i
                    done = tut.step(t, h)
                    self.stats.update(ir_frames=self.stats["ir_frames"] + 1, infer_ms=tracker.infer_ms,
                                      shape=tut.g.shape, mode="練習", side=h and h["side"])
                    if tut.i != i0:
                        self.log(f"[hand] 練習 {i0 + 1} → {tut.i + 1} / {len(tut.STEPS)}")
                    self._tut_cues(tut, t)
                    if done:
                        self._tut_finish("全部できた")
                    if t - last_status >= 0.1:
                        last_status = t
                        try:
                            st = tut.g.status(t, h, [])
                            st["tut"] = tut.view(t)
                            self.on_cmd("status " + json.dumps(st, ensure_ascii=False))
                        except Exception:
                            pass
                    continue
                cmds = g.step(t, h)
                self.stats.update(ir_frames=self.stats["ir_frames"] + 1, infer_ms=tracker.infer_ms,
                                  shape=g.shape, mode=g.mode, side=h and h["side"])
                if plog:
                    pts = ",".join(f"{v:.1f}" for v in tracker.points.reshape(-1)) if h else ""
                    plog.write(f"{t:.3f},{h and h['shape']},{h and h['side']},{g.mode},{'|'.join(cmds)},{pts}\n")
                events += [x for x in cmds if not x.startswith(("shift", "strength", "hud", "adjust"))]
                events = events[-8:]
                if t - last_status >= 0.1:          # 状態の板は 10 回 / 秒
                    last_status = t
                    try:
                        self.on_cmd("status " + json.dumps(g.status(t, h, events), ensure_ascii=False))
                    except Exception:
                        pass
                for cmd in cmds:
                    if not cmd.startswith(("shift", "strength", "hud")):
                        self.log(f"[hand] {time.strftime('%H:%M:%S')} {cmd}（形 {SHAPE_JA.get(g.shape)}、{h and h['side']}）")
                    try:
                        self.on_cmd(cmd)
                    except Exception as e:
                        self.log(f"[hand] 送れません: {e}")
            cam.close()
        if plog:
            plog.close()


def udp_sender(port=HAND_PORT):
    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    return lambda cmd: sock.sendto(cmd.encode("utf-8"), ("127.0.0.1", port))


# ---- 録画（形の判定を確かめる・直すため）----
COLLECT_STEPS = [
    # (秒, 指示, ラベル)
    (5, "準備: 手を下ろして待つ", "none"),
] + [(s, f"{hand} {ja} をそのまま（少し動かしてよい）", f"{hand_en}_{sh}")
     for hand, hand_en in (("右手", "right"), ("左手", "left"))
     for sh, ja in (("fist", "グー"), ("open", "パー"), ("point", "指さし"), ("peace", "ピース"),
                    ("rock", "コルナ"), ("gun", "L字"), ("thumb", "親指を立てる"))
     for s in (4,)] + [
    (8, "右手 指さし: 0.5 秒止めてから上へサッ、戻して止める ×3", "right_swipe_up"),
    (8, "右手 指さし: 0.5 秒止めてから下へサッ、戻して止める ×3", "right_swipe_down"),
    (8, "右手 ピース: 0.5 秒止めてから左へ ×2・右へ ×2（毎回戻して止める）", "right_swipe_lr"),
    (8, "右手 L字: 親指と人差し指を開いたり閉じたり", "right_pinch"),
    (8, "左手 指さし: 0.5 秒止めてから上へ ×3・下へ ×3（毎回戻して止める）", "left_swipe_ud"),
    (8, "左手 ピース: 0.5 秒止めてから左へ ×2・右へ ×2（毎回戻して止める）", "left_swipe_lr"),
    (10, "手をふつうに動かす（何も起きないのが正しい）", "free"),
]


COLLECT_RETRY = [
    (5, "準備: 手を下ろして待つ", "none"),
    (10, "右手 指さし: 0.5 秒止めてから上へサッ、戻して止める ×3", "right_swipe_up"),
    (10, "右手 指さし: 0.5 秒止めてから下へサッ、戻して止める ×3", "right_swipe_down"),
    (5, "左手 指さし をそのまま", "left_point"),
    (5, "左手 ピース をそのまま", "left_peace"),
    (5, "左手 コルナ をそのまま", "left_rock"),
    (5, "左手 L字 をそのまま", "left_gun"),
    (10, "左手 指さし: 0.5 秒止めてから上へ ×3・下へ ×3（毎回戻して止める）", "left_swipe_ud"),
]


COLLECT_PALM = [
    # 2026-12 の直し用: 手のひらの向き（上 / 下）、指の向き（☝ / 👇）、L字の回転
    (4, "準備: 手を下ろして待つ", "none"),
    (8, "右手 指さし・手のひらを上に向けて、指をクイッと 3 回", "right_palmup_wave"),
    (8, "右手 指さし・手のひらを下に向けて、指をクイッと 3 回", "right_palmdown_wave"),
    (4, "右手 ☝ 上を指してそのまま", "right_point_up"),
    (4, "右手 👇 下を指してそのまま", "right_point_down"),
    (8, "左手 指さし・手のひらを上に向けて、指をクイッと 3 回", "left_palmup_wave"),
    (8, "左手 指さし・手のひらを下に向けて、指をクイッと 3 回", "left_palmdown_wave"),
    (4, "左手 ☝ 上を指してそのまま", "left_point_up"),
    (4, "左手 👇 下を指してそのまま", "left_point_down"),
    (8, "右手 L字: 1 秒止めてから、右へ回す → 戻す → 左へ回す", "right_gun_rotate"),
    (8, "左手 L字: 1 秒止めてから、右へ回す → 戻す → 左へ回す", "left_gun_rotate"),
    (8, "手をふつうに動かす（何も起きないのが正しい）", "free"),
]


def collect(out_dir, steps=None):
    """SRDDepth の画面（hud）と端末に指示を出しながら IR を録る。手の画像は out_dir（この PC）にだけ保存。"""
    import cv2
    send = udp_sender()
    os.makedirs(out_dir, exist_ok=True)
    cam = ElfCamera()
    idx = cam.open()
    if idx is None:
        sys.exit("ELF-MN1 のカメラが見つからない（SRDDepth か Riko.exe を起動しておく。depthcast の --hand は止めておく）")
    print(f"カメラ {idx}。SRDDepth の画面と、この窓に出る指示に合わせて手を動かしてください", flush=True)
    # 録画中も今の判定を画面に出す（コマンドは送らない）。見えているか・どの形に見えているかが分かるように
    model = find_hand_model()
    tracker = HandTracker(model) if model else None
    seen = ""
    steps = steps or COLLECT_STEPS
    for k, (sec, msg, label) in enumerate(steps):
        for cd in (3, 2, 1):
            send(f"hud 次: {msg}（{cd}）"); print(f"  次: {msg} … {cd}", flush=True)
            t_end = time.perf_counter() + 1
            while time.perf_counter() < t_end:
                cam.read()
        print(f"[{k + 1}/{len(steps)}] {msg}（{sec} 秒）", flush=True)
        T, I = [], []
        gest = Gestures()
        last = []
        t0 = time.perf_counter()
        while time.perf_counter() - t0 < sec:
            send(f"hud ● {msg} {sec - int(time.perf_counter() - t0)}\n{seen}")
            fr = cam.read()
            if fr and fr[0] == KIND_IR:
                t = time.perf_counter() - t0
                T.append(t); I.append((fr[1] >> 8).astype(np.uint8))
                if tracker:
                    h = tracker(fr[1], t)
                    cmds = [c for c in gest.step(t, h) if not c.startswith(("hud", "shift", "strength", "adjust"))]
                    if int(t * 10) != int((t - 0.034) * 10):
                        send("status " + json.dumps(gest.status(t, h, last), ensure_ascii=False))
                    if cmds:
                        last = (last + cmds)[-3:]
                    seen = ("手なし" if not h else f"{SHAPE_JA.get(h['shape'], h['shape'])}（{'右' if h['side'] == 'right' else '左'}手）") + \
                        (f" / {MODE_HUD[gest.mode]}" if gest.mode else "") + (f" / 判定: {' '.join({'next': '次', 'prev': '前', 'site +1': 'サイト→', 'site -1': '←サイト', 'sound toggle': '音'}.get(x, x) for x in last)}" if last else "")
        np.savez_compressed(os.path.join(out_dir, f"{k:02d}_{label}.npz"), t=np.array(T), ir8=np.array(I), label=label)
    cam.close()
    send("hud 録画おわり")
    print("録画おわり: " + out_dir, flush=True)


def main():
    import argparse, json
    ap = argparse.ArgumentParser()
    ap.add_argument("--dry", action="store_true", help="SRDDepth に送らず表示だけ")
    ap.add_argument("--config", help="設定の JSON（DEFAULTS を上書き）")
    ap.add_argument("--retry", action="store_true", help="--collect で、指さしと左手の形だけ撮り直す（約 1 分）")
    ap.add_argument("--set", choices=("all", "retry", "palm"), default="all",
                    help="--collect で撮る組（palm: 手のひらの向き・指の向き・L字の回転、約 2 分）")
    ap.add_argument("--collect", nargs="?", const="", help="形と動きの録画（保存先のフォルダ。既定 %%LOCALAPPDATA%%\\SRDDepth\\hand_rec_<日時>）")
    a = ap.parse_args()
    if a.collect is not None:
        collect(a.collect or os.path.join(os.environ.get("LOCALAPPDATA", "."), "SRDDepth", time.strftime("hand_rec_%Y%m%d_%H%M%S")),
                COLLECT_RETRY if a.retry or a.set == "retry" else COLLECT_PALM if a.set == "palm" else None)
        return
    cfg = json.load(open(a.config, encoding="utf-8")) if a.config else None
    send = (lambda cmd: None) if a.dry else udp_sender()
    nav = HandNav(send, cfg, log=lambda s: print(s, flush=True))
    if not nav.start():
        sys.exit(1)
    try:
        while True:
            time.sleep(5)
            s = nav.stats
            print(f"[hand] IR {s['ir_frames']} コマ、推論 {s['infer_ms']:.1f}ms、形 {SHAPE_JA.get(s['shape'])}、モード {s['mode']}、手 {s['side']}", flush=True)
    except KeyboardInterrupt:
        nav.stop()


if __name__ == "__main__":
    main()
