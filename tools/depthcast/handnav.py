"""ELF-MN1 のカメラ（IR）で手を見て SRDDepth を操作する。

ELF-MN1 は SRD のアプリが動いている間だけ USB カメラ「SR Display MN」として出てくる。
中身は 480x656 の 16bit（YUY2 と名乗る）で、IR（先頭 word = 0x5804、12bit を 4bit 左詰め）と
深度（0x5803）が 1 コマずつ交互に来る（60fps）。ここでは IR だけを使い、MediaPipe Hand Landmarker（Apache-2.0）で手の 21 点を取る。

誤認を減らすため「形を作って止める（モードに入る）→ その形のまま動かす（操作）」の 2 段にしている。
手を出しただけ・動かしただけでは何も起きない。向きは見ている人から見た向き。右手でも左手でも同じ。

  形（止める時間）            動き                                   操作
  指さし ☝（0.3 秒）          指先を上へ / 下へサッと                次 / 前の動画
  ピース ✌（0.3 秒）          左へ / 右へ                            次 / 前のサイト（TikTok → Shorts → 手元の動画）
  親指 👍（0.8 秒）            そのまま                               音のあり・なし（形を変えるまで 1 回）
  パー ✋（0.8 秒）            押す / 引く                            奥へ / 手前へ
  L 字（親指＋人差し指、0.5 秒）親指と人差し指を開く / 閉じる（ピンチ）3D を強く / 弱く
  グー ✊                      調整を決めて終わる（位置はすぐ、3D は 1 秒。つまむとグーに見えるため）。手を下ろしても決まる

送り: 止まった所（基準）から 0.6 秒以内に手のひらの幅の 1.2 倍（左右は 0.85 倍）離れたら送る。向きは離れた向き。
送ったあとは指が止まるまで次を受け付けない（止まった所が新しい基準）。指を基準へ戻す動きは数えない。
向こう側で少し止まってから戻した時のために、送ってから 0.9 秒以内の反対向きの送りは数えない。
形の一瞬の見誤り（速く動かした時のぶれ）でモードは抜けない（別の形が 0.3 秒続いたら抜ける）。

送り先: SRDDepth.exe（UDP 127.0.0.1:9335、DepthSurface.HandCommands）。
  next / prev / site +1 / site -1 / sound toggle / adjust begin / shift <cm> / strength <倍率> / adjust end / hud <文字>

使い方:
  depthcast.py --hand             SRDDepth と一緒に動かす
  python handnav.py               単体で動かし SRDDepth に送る（--dry: 送らずに表示だけ）
  python handnav.py --collect     形と動きの録画（SRDDepth の画面に指示を出す。手の画像は PC の中だけに保存）
"""
import collections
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
    "hold_point": 0.4, "hold_peace": 0.3, "hold_rock": 0.5, "hold_thumb": 0.8, "hold_open": 0.8, "hold_gun": 0.5,
    # スワイプ（指先の動き ÷ 手のひらの幅）
    "swipe_window_s": 0.45,
    "swipe_v": 1.2,           # 指さしの上下
    "swipe_h": 0.85,          # ピースの左右（カメラの端に近いと大きく動かせないので小さめ。斜めでも左右の分で数える）
    "swipe_axis_ratio": 1.2,  # 上下: 上下の動きが左右の何倍以上か
    "swipe_axis_ratio_h": 0.6,  # 左右: 左右の動きが上下の何倍以上か（腕を振ると弧を描いて下がる）
    "rearm_still_s": 0.25,    # 送ったあと、これだけ止まったら次を受け付ける（止まった所が新しい基準）
    "rearm_far_s": 1.0,       # 送った後、元の所へ戻らずにこれだけ止まったら、そこを新しい基準にする
    "nav_fist_s": 2.0,        # 送りのモード中、グーなどに見えてもこれだけは抜けない
    "stroke_s": 0.6,          # 基準を離れてからこの時間内に届かなければ、ゆっくり動いただけとみなす
    "return_s": 0.9,          # 送ってからこの時間内の反対向きの送りは数えない（向こう側で少し止まってから戻した時）
    "up": "next", "down": "prev", "left": "site +1", "right": "site -1",
    # パーの押し引き
    "shift_cm_per_ln": 3.0,   # 手のひらの幅が e 倍になったら 3cm 奥へ
    "shift_dead": 0.06,       # 幅の比の対数の遊び（≒ 6%）
    # L 字のピンチ（親指の先と人差し指の先の間 ÷ 手のひらの幅、始めとの比）
    "pinch_gamma": 0.6,       # 3D の倍率 = (比) ^ これ
    "pinch_dead": 0.08,
    "sound_repeat_s": 1.5,
    "log_points": False,      # 21 点の記録（%LOCALAPPDATA%\\SRDDepth\\hand_*.csv）
}


def find_hand_model():
    here = os.path.dirname(os.path.abspath(sys.executable if getattr(sys, "frozen", False) else __file__))
    for p in (os.path.join(here, "models", "hand_landmarker.task"),
              os.path.join(here, "..", "..", "depth", "Models", "hand_landmarker.task")):
        if os.path.exists(p):
            return os.path.abspath(p)
    return None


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
            for _ in range(4):
                ok, f = cap.read()
                if ok and f is not None and f.size == FB:
                    k = int(np.frombuffer(f.tobytes()[:2], "<u2")[0])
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
        return int(a[0, 0]), a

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
            "pinch": float(np.linalg.norm(p[4] - p[8])) / max(w, 1e-6)}


class HandTracker:
    """IR コマ → 手の情報（hand_from_points）。
    1. 全体を VIDEO モード（前のコマの手を追う）で見る
    2. 見つからなければ、前に手があった所の周りを切り出して拡大して見る
    3. それでも無ければ 4 コマに 1 回、画面を 13 の窓に分けて拡大して探す（1 回おきに左右反転も）
    ELF のカメラは広角で、腕を伸ばさない手は小さく暗いので、全体だけだとグー・コルナ・左手などを見落とした（2026-12-16 の録画）。"""
    WINS = [(x, y, 240, 320) for y in (100, 260, 320) for x in (0, 120, 240)] + \
           [(x, y, 320, 320) for y in (160, 320) for x in (0, 160)]

    def __init__(self, model):
        import cv2
        import mediapipe as mp
        from mediapipe.tasks import python as mpt
        from mediapipe.tasks.python import vision
        self.cv2, self.mp = cv2, mp

        def make(mode, conf):
            return vision.HandLandmarker.create_from_options(vision.HandLandmarkerOptions(
                base_options=mpt.BaseOptions(model_asset_path=model), num_hands=1, running_mode=mode,
                min_hand_detection_confidence=conf, min_hand_presence_confidence=conf, min_tracking_confidence=conf))
        self.video = make(vision.RunningMode.VIDEO, 0.3)
        self.image = make(vision.RunningMode.IMAGE, 0.15)
        self.lut = (255 * (np.arange(256) / 255.0) ** 0.5).astype(np.uint8)   # ガンマ 0.5（暗い IR を持ち上げる）
        k = int(os.environ.get("HANDNAV_K", "51"))
        self.kernel = cv2.getStructuringElement(cv2.MORPH_ELLIPSE, (k, k))
        self.mode = os.environ.get("HANDNAV_PRE", "tophat")
        self.last_ms = 0
        self.infer_ms = 0.0
        self.points = None
        self.raw_label = None
        self.roi = None
        self.miss = 0
        self.searches = 0
        self.how = None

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
        return self.mp.Image(image_format=self.mp.ImageFormat.SRGB, data=np.ascontiguousarray(np.stack([g] * 3, -1)))

    def _take(self, r, scale=1.0, off=(0, 0), w=None, flip=False):
        if not r.hand_landmarks:
            return None
        p = np.array([[q.x * w[0], q.y * w[1]] for q in r.hand_landmarks[0]])
        label = r.handedness[0][0].category_name if r.handedness else None
        if flip:
            p[:, 0] = w[0] - p[:, 0]
            label = {"Left": "Right", "Right": "Left"}.get(label)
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
        ms = max(int(t * 1000), self.last_ms + 1); self.last_ms = ms
        t0 = time.perf_counter()
        res = self._take(self.video.detect_for_video(self._img(g), ms), w=(g.shape[1], g.shape[0])); self.how = "video"
        if res is None and self.roi:
            res = self._crop(g, self.roi); self.how = "roi"
        if res is None and self.miss % 4 == 0:
            self.how = "search"
            flip = self.searches % 2 == 1
            self.searches += 1
            for b in self.WINS:
                res = self._crop(g, b, flip)
                if res is not None:
                    break
        self.infer_ms = (time.perf_counter() - t0) * 1000
        if res is None:
            self.points, self.roi = None, None
            self.miss += 1
            return None
        self.miss = 0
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
MODE_OF = {"point": "nav", "peace": "site", "thumb": "sound", "open": "pos", "gun": "depth"}
# 音は 2026-12-16 にコルナから親指 👍 に変えた（左手のコルナは IR で 21 点が取れなかった）
MODE_HUD = {"nav": "送り（上下）", "site": "サイト（左右）", "pos": "位置（押し引き）", "depth": "3D（つまむ）"}


class Gestures:
    """手の情報の列 → コマンドの列。step(t, hand or None) → [str]"""
    def __init__(self, cfg=None):
        self.c = dict(DEFAULTS, **(cfg or {}))
        self._reset()
        self.ret = None            # (向き, 期限): 送った向きと反対の最初の動きを数えない

    def _reset(self):
        self.lost = 0
        self.shape, self.shape_t = None, 0.0   # 決まった形と、そうなった時刻
        self.cand, self.cand_n = None, 0
        self.other_since = None    # モードと違う形が始まった時刻
        self.mode = None
        self.hist = collections.deque()    # (t, x, y, size, palm_x, palm_y, pinch)
        self.armed = False
        self.rest, self.left_at = None, None
        self.home = None           # 送った時の基準（戻ってきたら次を受け付ける）
        self.track = collections.deque()   # 形に関係なく指先の位置 (t, x, y, size)、2 秒分
        self.adj = None
        self.sound_done = False
        self.sound_at = -1e9

    def _leave(self, out):
        if self.adj is not None:
            out.append("adjust end")
        self.adj = None
        self.mode = None
        self.armed = False
        self.hist.clear()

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
            if self.lost >= 6:     # 0.2 秒見えなければ手が離れた
                self._leave(out)
                self._reset()
                self.ret = None
            return out
        if self.lost >= 2:
            self.armed = False     # 見失った後に見つけ直した所は位置が跳ぶので、止まるまで送らない
        self.lost = 0
        # 形はコマ数そろってから切り替える（一瞬の見誤りで切り替えない）
        if h["shape"] == self.cand:
            self.cand_n += 1
        else:
            self.cand, self.cand_n = h["shape"], 1
        if self.cand != self.shape and self.cand_n >= c["shape_frames"]:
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
        while self.track and t - self.track[0][0] > 2.0:
            self.track.popleft()

        # モードの出入り
        if self.mode is not None:
            same = MODE_OF.get(self.shape) == self.mode
            if self.mode == "depth" and self.shape in ("gun", "point", "other", "thumb", "fist"):
                same = t - self.shape_t < 1.0 if self.shape == "fist" else True   # つまむと形が変わる。グーが 1 秒続いたら決定
            if self.shape == "fist" and self.mode == "pos":
                same = False
            if self.mode == "nav" and self.shape in ("fist", "gun", "thumb"):
                same = t - self.shape_t < c["nav_fist_s"]   # 指を下ろすとグーに見える人がいる（グーから指を突き出して送る）
            if same:
                self.other_since = None
            else:
                self.other_since = self.other_since or t
                if (self.shape == "fist" and self.mode == "pos") or t - self.other_since >= c["leave_s"]:
                    self._leave(out)
        if self.mode is None and self.shape in MODE_OF:
            m = MODE_OF[self.shape]
            key = (4, 5) if m in ("pos", "depth") else (1, 2)
            if self._still(t, c["hold_" + self.shape], key):
                if m == "sound":
                    if not self.sound_done and t - self.sound_at >= c["sound_repeat_s"]:
                        out.append("sound toggle")
                        self.sound_done, self.sound_at = True, t   # 形を変えるまで 1 回だけ
                else:
                    self.mode, self.other_since = m, None
                    self.armed = False
                    if m in ("nav", "site"):
                        self._enter_rest(t, m)
                    out.append("hud " + MODE_HUD[m])
                    if m in ("pos", "depth"):
                        a = np.array(self.hist)
                        self.adj = {"s0": float(np.median(a[-8:, 3])), "p0": float(np.median(a[-8:, 6])),
                                    "val": None, "t": -1e9}
                        out.append("adjust begin")
                    self.hist.clear()
                    self.hist.append((t, h["tip"][0], h["tip"][1], h["size"], h["palm"][0], h["palm"][1], h["pinch"]))
            return out

        # 操作
        if self.mode in ("nav", "site"):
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
        elif self.mode in ("pos", "depth") and self.adj is not None:
            a = self.adj
            if self.mode == "pos":
                lr = math.log(h["size"] / a["s0"])
                lr = math.copysign(max(0.0, abs(lr) - c["shift_dead"]), lr)
                cmd, val = "shift", round(c["shift_cm_per_ln"] * lr, 2)
            else:
                lr = math.log(max(h["pinch"], 0.05) / max(a["p0"], 0.05))
                lr = math.copysign(max(0.0, abs(lr) - c["pinch_dead"]), lr)
                cmd, val = "strength", round(math.exp(c["pinch_gamma"] * lr), 2)
            if val != a["val"] and t - a["t"] >= 1 / 15:
                a["val"], a["t"] = val, t
                out.append(f"{cmd} {val}")
        return out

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


class HandNav:
    """カメラを読み、コマンドを on_cmd("next") などで知らせるスレッド。カメラが無い間は待つ。"""
    def __init__(self, on_cmd, cfg=None, model=None, log=print):
        self.on_cmd, self.cfg, self.log = on_cmd, dict(DEFAULTS, **(cfg or {})), log
        self.model = model or find_hand_model()
        self.stop_flag = False
        self.stats = {"ir_frames": 0, "infer_ms": 0.0, "shape": None, "mode": None, "side": None}

    def start(self):
        if not self.model:
            self.log("[hand] 手のモデル（models/hand_landmarker.task）が無いので手の操作は使えません")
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
        plog = None
        if self.cfg.get("log_points"):
            d = os.path.join(os.environ.get("LOCALAPPDATA", "."), "SRDDepth")
            os.makedirs(d, exist_ok=True)
            plog = open(os.path.join(d, time.strftime("hand_%Y%m%d_%H%M%S.csv")), "w", encoding="utf-8")
            plog.write("t,shape,side,mode,cmds," + ",".join(f"x{i},y{i}" for i in range(21)) + "\n")
        while not self.stop_flag:
            idx = cam.open()
            if idx is None:
                time.sleep(2)   # SRD のアプリが動き出すとカメラが出てくる
                continue
            self.log(f"[hand] ELF-MN1 のカメラを開きました（{idx}）")
            t0 = time.perf_counter()
            while not self.stop_flag:
                fr = cam.read()
                if fr is None:
                    self.log("[hand] カメラが読めなくなりました。待ちます")
                    break
                kind, a = fr
                if kind != KIND_IR:
                    continue
                t = time.perf_counter() - t0
                h = tracker(a, t)
                cmds = g.step(t, h)
                self.stats.update(ir_frames=self.stats["ir_frames"] + 1, infer_ms=tracker.infer_ms,
                                  shape=g.shape, mode=g.mode, side=h and h["side"])
                if plog:
                    pts = ",".join(f"{v:.1f}" for v in tracker.points.reshape(-1)) if h else ""
                    plog.write(f"{t:.3f},{h and h['shape']},{h and h['side']},{g.mode},{'|'.join(cmds)},{pts}\n")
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
    ap.add_argument("--collect", nargs="?", const="", help="形と動きの録画（保存先のフォルダ。既定 %%LOCALAPPDATA%%\\SRDDepth\\hand_rec_<日時>）")
    a = ap.parse_args()
    if a.collect is not None:
        collect(a.collect or os.path.join(os.environ.get("LOCALAPPDATA", "."), "SRDDepth", time.strftime("hand_rec_%Y%m%d_%H%M%S")),
                COLLECT_RETRY if a.retry else None)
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
