"""MediaPipe の HandLandmarker（num_hands=1）を ONNX Runtime で置き換える。MediaPipe 本体は使わない。
モデルは hand_landmarker.task の中の 2 つ（手のひら検出 192x192、21 点 224x224）を hand_tfl2onnx.py で ONNX にしたもの
（models/hand_palm.onnx, models/hand_lm.onnx）。MediaPipe Tasks は使っている間、利用状況の統計を Google に送るので、配布版はこちらを使う。
流れ（MediaPipe の hand_landmarker の graph と同じ考え方）:
  手のひら検出: 縦横比を保って 192x192 に入れる（余白は黒）→ 2016 個のアンカーで箱と 7 点を戻す → 重みつき NMS
  → 箱から回転した四角（手首 0 → 中指の付け根 2 が上を向く、2.6 倍、上へ 0.5 ずらす、正方形）
  21 点: その四角を 224x224 に切り出して推論 → 元の画像の座標へ戻す
  VIDEO（追跡）: 前のコマの 21 点から次の四角を作る（2.0 倍、上へ 0.1）。手が居る確からしさが下がったら検出からやり直す
返すもの: hand_landmarks（x, y, z 正規化）、handedness（category_name "Left"/"Right"）、hand_world_landmarks"""
import math
import os
from types import SimpleNamespace as NS

import cv2
import numpy as np


def _anchors():
    """SSD のアンカー（palm detection: 入力 192、層 4、stride 8,16,16,16、各層 2 個、固定サイズ）"""
    strides = [8, 16, 16, 16]
    out = []
    i = 0
    while i < len(strides):
        n = 0
        j = i
        while j < len(strides) and strides[j] == strides[i]:
            n += 2; j += 1
        fm = math.ceil(192 / strides[i])
        for y in range(fm):
            for x in range(fm):
                for _ in range(n):
                    out.append(((x + 0.5) / fm, (y + 0.5) / fm))
        i = j
    return np.array(out, np.float32)


ANCHORS = _anchors()
DET_TARGET = float(os.environ.get("HANDONNX_DET_TARGET", "90"))   # 手のひら検出から作る四角の目標の角度（ラジアン。下の _det_rect）


def _sess(path, threads):
    import onnxruntime as ort
    so = ort.SessionOptions()
    so.intra_op_num_threads = threads
    so.inter_op_num_threads = 1
    so.graph_optimization_level = ort.GraphOptimizationLevel.ORT_ENABLE_ALL
    so.log_severity_level = 3
    return ort.InferenceSession(path, so, providers=["CPUExecutionProvider"])


class Rect:
    __slots__ = ("cx", "cy", "w", "h", "rot")   # 画素、rot はラジアン

    def __init__(self, cx, cy, w, h, rot):
        self.cx, self.cy, self.w, self.h, self.rot = cx, cy, w, h, rot


def _norm_angle(a):
    return a - 2 * math.pi * math.floor((a + math.pi) / (2 * math.pi))


def _transform(r, sx, sy, shift_y, shift_x=0.0):
    """RectTransformation（square_long）: ずらしは四角の向きで、大きさは長い辺に合わせた正方形"""
    s, c = math.sin(r.rot), math.cos(r.rot)
    dx = r.w * shift_x; dy = r.h * shift_y
    cx = r.cx + dx * c - dy * s
    cy = r.cy + dx * s + dy * c
    L = max(r.w, r.h)
    return Rect(cx, cy, L * sx, L * sy, r.rot)


class HandLandmarkerOnnx:
    def __init__(self, palm_path, lm_path, mode="image", det_conf=0.5, presence_conf=0.5, track_conf=0.5, threads=1):
        self.palm = _sess(palm_path, threads)
        self.lm = _sess(lm_path, threads)
        self.mode = mode
        self.det_conf, self.presence_conf, self.track_conf = det_conf, presence_conf, track_conf
        self.prev = None   # VIDEO: 前のコマの 21 点から作った四角
        lo = [o.name for o in self.lm.get_outputs()]
        sh = [tuple(o.shape) for o in self.lm.get_outputs()]
        # 出力の並び: (1,63) が 2 つ（画素の 21 点・m の 21 点）と (1,1) が 2 つ（居る・左右）。値の範囲で見分けるので、初回に決める
        self._lm_out = lo
        self._lm_shape = sh
        self._map = None

    # ---- 手のひら検出 ----
    def _detect(self, rgb):
        H, W = rgb.shape[:2]
        s = 192 / max(H, W)
        nw, nh = int(round(W * s)), int(round(H * s))
        img = cv2.resize(rgb, (nw, nh), interpolation=cv2.INTER_LINEAR)
        px, py = (192 - nw) // 2, (192 - nh) // 2
        canvas = np.zeros((192, 192, 3), np.float32)
        canvas[py:py + nh, px:px + nw] = img.astype(np.float32) / 255.0
        reg, sc = self.palm.run(None, {"input": canvas[None]})
        reg = reg[0]; sc = sc[0, :, 0]
        score = 1.0 / (1.0 + np.exp(-np.clip(sc, -100, 100)))
        keep = np.nonzero(score >= self.det_conf)[0]
        if len(keep) == 0:
            return []
        r = reg[keep] / 192.0
        a = ANCHORS[keep]
        cx = r[:, 0] + a[:, 0]; cy = r[:, 1] + a[:, 1]
        w = r[:, 2]; h = r[:, 3]
        kp = r[:, 4:18].reshape(-1, 7, 2) + a[:, None, :]
        boxes = np.stack([cx - w / 2, cy - h / 2, cx + w / 2, cy + h / 2], 1)
        dets = self._wnms(boxes, kp, score[keep])
        # 余白を外して元の画素へ
        out = []
        for b, k, scv in dets:
            b = (b * 192 - [px, py, px, py]) / s
            k = (k * 192 - [px, py]) / s
            out.append((b, k, scv))
        return out

    @staticmethod
    def _wnms(boxes, kps, scores, thr=0.3):
        """重みつき NMS（MediaPipe の WEIGHTED）。重なりが thr を超える箱を、点数で重みをつけて平均する"""
        order = np.argsort(-scores)
        res = []
        used = np.zeros(len(order), bool)
        area = (boxes[:, 2] - boxes[:, 0]) * (boxes[:, 3] - boxes[:, 1])
        for ii, i in enumerate(order):
            if used[ii]:
                continue
            grp = []
            for jj in range(ii, len(order)):
                if used[jj]:
                    continue
                j = order[jj]
                xx0 = max(boxes[i, 0], boxes[j, 0]); yy0 = max(boxes[i, 1], boxes[j, 1])
                xx1 = min(boxes[i, 2], boxes[j, 2]); yy1 = min(boxes[i, 3], boxes[j, 3])
                inter = max(0.0, xx1 - xx0) * max(0.0, yy1 - yy0)
                iou = inter / max(area[i] + area[j] - inter, 1e-9)
                if iou > thr:
                    grp.append(j); used[jj] = True
            wts = scores[grp]
            b = (boxes[grp] * wts[:, None]).sum(0) / wts.sum()
            k = (kps[grp] * wts[:, None, None]).sum(0) / wts.sum()
            res.append((b, k, float(scores[i])))
            break   # 手は 1 つ（num_hands=1）
        return res

    @staticmethod
    def _det_rect(b, k):
        x0, y0 = k[0]; x1, y1 = k[2]
        # MediaPipe の hand_detector_graph.cc は rotation_vector_target_angle（ラジアンの欄）に 90 を入れているので、
        # 目標の角度は 90 ラジアン（= 約 116.6°）になっている。21 点のモデルはこの切り出しで使われているので、同じにする
        rot = _norm_angle(DET_TARGET - math.atan2(-(y1 - y0), x1 - x0))
        r = Rect((b[0] + b[2]) / 2, (b[1] + b[3]) / 2, b[2] - b[0], b[3] - b[1], rot)
        return _transform(r, 2.6, 2.6, -0.5)

    @staticmethod
    def _lm_rect(p):
        """21 点（画素）→ 次のコマの四角（HandLandmarksToRect + 2.0 倍、上へ 0.1）"""
        x0, y0 = p[0]
        x1 = ((p[5, 0] + p[13, 0]) / 2 + p[9, 0]) / 2
        y1 = ((p[5, 1] + p[13, 1]) / 2 + p[9, 1]) / 2
        rot = _norm_angle(math.pi / 2 - math.atan2(-(y1 - y0), x1 - x0))
        idx = [0, 1, 2, 3, 5, 6, 9, 10, 13, 14, 17, 18]   # 指先などを除いた、手のひらに近い点
        q = p[idx]
        c, s = math.cos(-rot), math.sin(-rot)
        ctr = q.mean(0)
        d = q - ctr
        rx = d[:, 0] * c - d[:, 1] * s; ry = d[:, 0] * s + d[:, 1] * c
        mnx, mxx, mny, mxy = rx.min(), rx.max(), ry.min(), ry.max()
        mx, my = (mnx + mxx) / 2, (mny + mxy) / 2
        c2, s2 = math.cos(rot), math.sin(rot)
        cx = ctr[0] + mx * c2 - my * s2; cy = ctr[1] + mx * s2 + my * c2
        r = Rect(cx, cy, mxx - mnx, mxy - mny, rot)
        return _transform(r, 2.0, 2.0, -0.1)

    # ---- 21 点 ----
    def _landmarks(self, rgb, r):
        c, s = math.cos(r.rot), math.sin(r.rot)
        # 224x224 の点 (u, v) → 元の画素: 中心 + 回転 ((u/224-0.5)*w, (v/224-0.5)*h)
        A = np.array([[c * r.w / 224, -s * r.h / 224, 0], [s * r.w / 224, c * r.h / 224, 0]], np.float64)
        A[:, 2] = [r.cx - (c * r.w / 2 - s * r.h / 2), r.cy - (s * r.w / 2 + c * r.h / 2)]
        Ainv = cv2.invertAffineTransform(A)
        crop = cv2.warpAffine(rgb, Ainv, (224, 224), flags=cv2.INTER_LINEAR, borderMode=cv2.BORDER_CONSTANT, borderValue=0)
        outs = self.lm.run(None, {"input": (crop.astype(np.float32) / 255.0)[None]})
        if self._map is None:
            big = [i for i, o in enumerate(outs) if o.size == 63]
            small = [i for i, o in enumerate(outs) if o.size == 1]
            # 画素の 21 点は 0〜224 くらい、m の点は ±0.1 くらい
            px = max(big, key=lambda i: float(np.abs(outs[i]).max()))
            wd = [i for i in big if i != px][0]
            self._map = {"px": px, "world": wd, "small": small}
        lm = outs[self._map["px"]].reshape(21, 3)
        wl = outs[self._map["world"]].reshape(21, 3)
        sm = [float(outs[i].reshape(-1)[0]) for i in self._map["small"]]
        u, v = lm[:, 0], lm[:, 1]
        P = np.stack([A[0, 0] * u + A[0, 1] * v + A[0, 2], A[1, 0] * u + A[1, 1] * v + A[1, 2]], 1)
        z = lm[:, 2] / 224 * r.w      # 画素（四角の幅に合わせる）
        # 手の 3D 点も四角の回転だけ回す
        wx = wl[:, 0] * c - wl[:, 1] * s; wy = wl[:, 0] * s + wl[:, 1] * c
        W3 = np.stack([wx, wy, wl[:, 2]], 1)
        return P, z, W3, sm

    def _result(self, P, z, W3, hand, H, W):
        lms = [NS(x=float(P[i, 0] / W), y=float(P[i, 1] / H), z=float(z[i] / W)) for i in range(21)]
        wls = [NS(x=float(W3[i, 0]), y=float(W3[i, 1]), z=float(W3[i, 2])) for i in range(21)]
        return NS(hand_landmarks=[lms], handedness=[[NS(category_name=hand[0], score=hand[1])]], hand_world_landmarks=[wls])

    def _run(self, rgb, use_prev):
        H, W = rgb.shape[:2]
        rect = self.prev if use_prev else None
        if rect is None:
            d = self._detect(rgb)
            if not d:
                return NS(hand_landmarks=[], handedness=[], hand_world_landmarks=[])
            rect = self._det_rect(d[0][0], d[0][1])
        P, z, W3, sm = self._landmarks(rgb, rect)
        presence, hand_score = sm[self.PRES], sm[1 - self.PRES]
        conf = self.track_conf if use_prev and self.prev is not None else self.presence_conf
        if presence < conf:
            self.prev = None
            if use_prev and rect is not None and self.mode == "video":
                return self._run(rgb, False) if self._retry else NS(hand_landmarks=[], handedness=[], hand_world_landmarks=[])
            return NS(hand_landmarks=[], handedness=[], hand_world_landmarks=[])
        if self.mode == "video":
            self.prev = self._lm_rect(P)
        hand = ("Right", hand_score) if hand_score > 0.5 else ("Left", 1 - hand_score)
        return self._result(P, z, W3, hand, H, W)

    PRES = 0          # (1,1) の 2 つのうち、どちらが「居る」か。もう一つが左右（0.5 より上で "Right"）。
                      # 録画 275 コマで MediaPipe と比べて決めた（左右の一致 88%。違ったコマの多くは録画の正解どおり）
    _retry = True     # 追跡で見失ったコマは、同じコマで検出からやり直す

    def detect(self, rgb):
        return self._run(rgb, False)

    def detect_for_video(self, rgb, ms=None):
        return self._run(rgb, True)
