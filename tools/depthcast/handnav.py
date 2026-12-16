"""ELF-MN1 のカメラ（IR）で手を見て SRDDepth を操作する。

ELF-MN1 は SRD のアプリが動いている間だけ USB カメラ「SR Display MN」として出てくる。
中身は 480x656 の 16bit（YUY2 と名乗る）で、IR（先頭 word = 0x5804、12bit を 4bit 左詰め）と
深度（0x5803）が 1 コマずつ交互に来る（60fps）。ここでは IR だけを使い、MediaPipe Hand Landmarker（Apache-2.0）で手の 21 点を取る。

手の形で操作を分ける（向きは見ている人から見た向き。右手でも左手でも同じ）:
  指さし（人差し指だけ立てる）  指先を上へ = 次の動画、下へ = 前の動画
                                 大きく左へ = 次のサイト（TikTok → Shorts → 手元の動画）、右へ = 前のサイト
  パー（手を開いて止める）      0.5 秒止めると調整に入る。押す（画面へ近づける）= 奥へ、引く = 手前へ
                                 手を外側へ傾ける = 3D を強く、内側へ = 弱く
                                 （右手は右へ = 時計回り、左手は左へ = 反時計回り。左右で鏡写し）
                                 手を離すか形を変えると決定
  グー → パー（1 回）           音のあり・なし
誤爆よけ: 手が出てから 0.4 秒は無視、動きは手のひらの幅で割って測る（遠くても近くても同じ）、
          送りのあと 0.8 秒は何もしない。送ったあとの最初の反対向きの動き（指を戻す動き）は数えない
          （ゆっくり戻した時は、元の所の近くまで戻った時点で戻しは済んだとみなす。3 秒たっても済んだとみなす）。

送り先: SRDDepth.exe（UDP 127.0.0.1:9335、DepthSurface.HandCommands）。
  next / prev / site +1 / site -1 / sound toggle / adjust begin / shift <cm> / strength <倍率> / adjust end

使い方:
  depthcast.py --hand             SRDDepth と一緒に動かす
  python handnav.py               単体で動かし SRDDepth に送る（--dry: 送らずに表示だけ）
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

DEFAULTS = {
    "settle_s": 0.4,          # 手が出てから この間は無視
    "shape_frames": 3,        # 形が決まるまでのコマ数（30fps）
    "min_size": 28,           # 手のひらの幅（px）。これより小さい（約 75cm より遠い）手は使わない
    # 指さしのスワイプ（指先の動き ÷ 手のひらの幅）
    "swipe_window_s": 0.45,
    "swipe_v": 1.2,           # 上下
    "swipe_h": 2.0,           # 左右（大きめ）
    "swipe_axis_ratio": 1.5,  # 主な向きが、もう一方の何倍以上か
    "cooldown_s": 0.8,
    "return_s": 3.0,          # 戻す動きを待つ時間
    "return_frac": 0.6,       # 送った動きのこの割合まで戻ったら、戻しは済んだとみなす
    "up": "next", "down": "prev", "left": "site +1", "right": "site -1",
    # パーの調整
    "adjust_hold_s": 0.5,     # 止めてから調整に入るまで
    "hold_move": 0.35,        # 止めているとみなす動き（手のひらの幅）
    "shift_cm_per_ln": 3.0,   # 手のひらの幅が e 倍になったら 3cm 奥へ
    "shift_dead": 0.06,       # 幅の比の対数の遊び（≒ 6%）
    "roll_deg_per_step": 15,  # 15°ひねるごとに 3D ×1.2
    "roll_dead": 8,
    # グー → パー
    "toggle_window_s": 1.0,   # グーをやめてからパーになるまで
    "fist_min_s": 0.2,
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


def hand_from_points(p, side=None):
    """21 点（頭が上・カメラの見たままの画像の px）→ 手の情報。side: "right" / "left"（その人の手）"""
    n = lambda a, b: float(np.linalg.norm(p[a] - p[b]))
    ext = [n(tip, 0) > n(pip, 0) * 1.1 for tip, pip in ((8, 6), (12, 10), (16, 14), (20, 18))]   # 人差し指〜小指
    thumb = n(4, 17) > n(3, 17) * 1.05
    fingers = sum(ext) + int(thumb)
    if ext[0] and not any(ext[1:]):
        shape = "point"
    elif fingers >= 4:
        shape = "open"
    elif fingers <= 1:
        shape = "fist"
    else:
        shape = "other"
    v = p[9] - p[0]
    return {"shape": shape, "fingers": fingers, "size": n(5, 17), "side": side,
            "tip": (float(p[8][0]), float(p[8][1])),
            "palm": tuple(float(c) for c in p[[0, 5, 9, 13, 17]].mean(axis=0)),
            "roll": math.degrees(math.atan2(v[1], v[0]))}


class HandTracker:
    """IR コマ → 手の情報（hand_from_points）"""
    def __init__(self, model):
        import cv2
        import mediapipe as mp
        from mediapipe.tasks import python as mpt
        from mediapipe.tasks.python import vision
        self.cv2, self.mp = cv2, mp
        self.lm = vision.HandLandmarker.create_from_options(vision.HandLandmarkerOptions(
            base_options=mpt.BaseOptions(model_asset_path=model), num_hands=1, running_mode=vision.RunningMode.VIDEO,
            min_hand_detection_confidence=0.4, min_hand_presence_confidence=0.4, min_tracking_confidence=0.4))
        self.lut = (255 * (np.arange(256) / 255.0) ** 0.5).astype(np.uint8)   # ガンマ 0.5（暗い IR を持ち上げる）
        self.last_ms = 0
        self.infer_ms = 0.0
        self.points = None
        self.raw_label = None

    def __call__(self, ir, t):
        g = self.cv2.rotate(self.lut[(ir[HDR:] >> 8).astype(np.uint8)], self.cv2.ROTATE_90_COUNTERCLOCKWISE)  # 頭が上
        ms = max(int(t * 1000), self.last_ms + 1); self.last_ms = ms
        t0 = time.perf_counter()
        r = self.lm.detect_for_video(self.mp.Image(image_format=self.mp.ImageFormat.SRGB,
                                                   data=np.ascontiguousarray(np.stack([g] * 3, -1))), ms)
        self.infer_ms = (time.perf_counter() - t0) * 1000
        if not r.hand_landmarks:
            self.points = None
            return None
        self.points = np.array([[q.x * g.shape[1], q.y * g.shape[0]] for q in r.hand_landmarks[0]])
        # 左右: 録画（手のひらがカメラ向き・右手、親指が画像の右）で MediaPipe は "Right" と答えた。そのまま使う
        self.raw_label = r.handedness[0][0].category_name if r.handedness else None
        side = {"Left": "left", "Right": "right"}.get(self.raw_label)
        return hand_from_points(self.points, side)


def _wrap(d):
    return (d + 180) % 360 - 180


class Gestures:
    """手の情報の列 → コマンドの列。step(t, hand or None) → [str]"""
    def __init__(self, cfg=None):
        self.c = dict(DEFAULTS, **(cfg or {}))
        self.seen_since = None
        self.lost = 0
        self.shape = None          # 決まった形
        self.cand, self.cand_n = None, 0
        self.trail = collections.deque()   # 指さしの (t, x, y, size)
        self.last_fire, self.last_dir = -1e9, None
        self.ret = None            # 戻す動きを待っている: (向き, 始め x, y, 終わり x, y, 期限)
        self.hold = collections.deque()    # パーの (t, x, y, size, roll, side)
        self.hold_block = -1e9
        self.adj = None            # 調整中
        self.adj_changed = False
        self.fist_ok_until = -1e9  # この時刻までにパーになれば音
        self.fist_since = None
        self.fist_after_adjust = False

    def _end_adjust(self, out):
        if self.adj is not None:
            out.append("adjust end")
            self.fist_after_adjust = self.adj_changed
            self.adj = None
        self.hold.clear()

    def step(self, t, h):
        c, out = self.c, []
        if h is None or h["size"] < c["min_size"]:
            self.lost += 1
            if self.lost >= 6:     # 0.2 秒見えなければ手が離れた
                if self.seen_since is not None:
                    self._end_adjust(out)
                self.seen_since, self.shape, self.cand = None, None, None
                self.trail.clear()
                self.fist_after_adjust = False
                self.fist_ok_until = -1e9
                self.ret = None
            return out
        self.lost = 0
        if self.seen_since is None:
            self.seen_since = t
        # 形はコマ数そろってから切り替える（一瞬の見誤りで切り替えない）
        if h["shape"] == self.cand:
            self.cand_n += 1
        else:
            self.cand, self.cand_n = h["shape"], 1
        if self.cand != self.shape and self.cand_n >= c["shape_frames"]:
            prev = self.shape
            self.shape = self.cand
            self.trail.clear()
            self.ret = None
            if prev == "open":
                self._end_adjust(out)
            if self.shape == "fist":
                self.fist_since = t
            if prev == "fist":
                if self.fist_since is not None and t - self.fist_since >= c["fist_min_s"]:
                    self.fist_ok_until = t + c["toggle_window_s"]
                self.fist_after_adjust = False
            if self.shape == "open" and t <= self.fist_ok_until and t - self.seen_since >= c["settle_s"]:
                out.append("sound toggle")
                self.fist_ok_until = -1e9
                self.hold_block = t + 0.8   # 開いた直後は調整に入らない
        settled = t - self.seen_since >= c["settle_s"]
        size = h["size"]
        if self.shape == "point" and settled:
            x, y = h["tip"]
            self.trail.append((t, x, y, size))
            while self.trail and t - self.trail[0][0] > c["swipe_window_s"]:
                self.trail.popleft()
            if self.ret is not None:
                # ゆっくり戻した: 元の所の近くまで戻って止まったら、戻しは済んだとみなす（速く戻すと下のスワイプで数えて捨てる）
                d0, sx, sy, ex, ey, until = self.ret
                span = math.hypot(ex - sx, ey - sy)
                back = ((x - ex) * (sx - ex) + (y - ey) * (sy - ey)) / max(span, 1e-6)   # 元の所へ戻った量
                tx, ty = self.trail[0][1], self.trail[0][2]
                still = math.hypot(x - tx, y - ty) / size < 0.3 and t - self.trail[0][0] > 0.3
                if t > until or (back >= c["return_frac"] * span and still):
                    self.ret = None
            if t - self.last_fire >= c["cooldown_s"] and len(self.trail) >= 3:
                t0, x0, y0, _ = self.trail[0]
                s = float(np.median([e[3] for e in self.trail]))
                dx, dy = (x - x0) / s, (y - y0) / s
                d = None
                if abs(dy) >= c["swipe_v"] and abs(dy) >= abs(dx) * c["swipe_axis_ratio"]:
                    d = "up" if dy < 0 else "down"
                elif abs(dx) >= c["swipe_h"] and abs(dx) >= abs(dy) * c["swipe_axis_ratio"]:
                    # 画像はカメラの見たまま（鏡ではない）→ 画像の右 = 見ている人の左。どちらの手でも同じ
                    d = "left" if dx > 0 else "right"
                if d:
                    opp = {"up": "down", "down": "up", "left": "right", "right": "left"}[d]
                    self.trail.clear()
                    if self.ret is not None and self.ret[0] == opp:
                        self.ret = None        # 戻す動き
                    else:
                        self.last_fire, self.last_dir = t, d
                        self.ret = (d, x0, y0, x, y, t + c["return_s"])
                        if c.get(d):
                            out.append(c[d])
        elif self.shape == "open" and settled and t >= self.hold_block:
            px, py = h["palm"]
            if self.adj is None:
                self.hold.append((t, px, py, size, h["roll"], h.get("side")))
                while self.hold and t - self.hold[0][0] > c["adjust_hold_s"]:
                    self.hold.popleft()
                if t - self.hold[0][0] >= c["adjust_hold_s"] * 0.9:
                    a = np.array([e[1:4] for e in self.hold])
                    s = float(np.median(a[:, 2]))
                    move = max(np.ptp(a[:, 0]), np.ptp(a[:, 1])) / s
                    if move <= c["hold_move"] and np.ptp(a[:, 2]) / s <= 0.12:
                        sides = [e[5] for e in self.hold]
                        side = "left" if sides.count("left") > len(sides) / 2 else "right"   # 調整の間は固定
                        self.adj = {"s0": s, "r0": float(np.median([e[4] for e in self.hold])), "side": side,
                                    "shift": 0.0, "strength": 1.0, "t": -1e9}
                        self.adj_changed = False
                        out.append("adjust begin")
            else:
                a = self.adj
                lr = math.log(size / a["s0"])
                lr = math.copysign(max(0.0, abs(lr) - c["shift_dead"]), lr)
                shift = round(c["shift_cm_per_ln"] * lr, 2)
                # 見ている人の時計回り = カメラの画像では反時計回り（y が下向きの座標で角度が減る）。
                # 右手は時計回り（親指が外へ）= 強く、左手は鏡写しで反時計回り = 強く
                dr = -_wrap(h["roll"] - a["r0"])
                if a["side"] == "left":
                    dr = -dr
                dr = math.copysign(max(0.0, abs(dr) - c["roll_dead"]), dr)
                strength = round(1.2 ** (dr / c["roll_deg_per_step"]), 2)
                if t - a["t"] >= 1 / 15:
                    if shift != a["shift"]:
                        a["shift"] = shift; out.append(f"shift {shift}"); a["t"] = t; self.adj_changed = True
                    if strength != a["strength"]:
                        a["strength"] = strength; out.append(f"strength {strength}"); a["t"] = t; self.adj_changed = True
        return out


class HandNav:
    """カメラを読み、コマンドを on_cmd("next") などで知らせるスレッド。カメラが無い間は待つ。"""
    def __init__(self, on_cmd, cfg=None, model=None, log=print):
        self.on_cmd, self.cfg, self.log = on_cmd, cfg, log
        self.model = model or find_hand_model()
        self.stop_flag = False
        self.stats = {"ir_frames": 0, "infer_ms": 0.0, "shape": None, "side": None}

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
                self.stats.update(ir_frames=self.stats["ir_frames"] + 1, infer_ms=tracker.infer_ms,
                                  shape=g.shape, side=h and h["side"])
                for cmd in g.step(t, h):
                    if not cmd.startswith(("shift", "strength")):
                        self.log(f"[hand] {cmd}")
                    try:
                        self.on_cmd(cmd)
                    except Exception as e:
                        self.log(f"[hand] 送れません: {e}")
            cam.close()


def udp_sender(port=HAND_PORT):
    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    return lambda cmd: sock.sendto(cmd.encode("utf-8"), ("127.0.0.1", port))


def main():
    import argparse, json
    ap = argparse.ArgumentParser()
    ap.add_argument("--dry", action="store_true", help="SRDDepth に送らず表示だけ")
    ap.add_argument("--config", help="設定の JSON（DEFAULTS を上書き）")
    a = ap.parse_args()
    cfg = json.load(open(a.config, encoding="utf-8")) if a.config else None
    send = (lambda cmd: None) if a.dry else udp_sender()
    nav = HandNav(send, cfg, log=lambda s: print(s, flush=True))
    if not nav.start():
        sys.exit(1)
    try:
        while True:
            time.sleep(5)
            s = nav.stats
            print(f"[hand] IR {s['ir_frames']} コマ、推論 {s['infer_ms']:.1f}ms、形 {s['shape']}、手 {s['side']}", flush=True)
    except KeyboardInterrupt:
        nav.stop()


if __name__ == "__main__":
    main()
