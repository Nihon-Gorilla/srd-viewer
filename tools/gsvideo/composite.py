"""編集した絵の目の周りだけを元の絵に貼る（ほかは元の絵のまま）。

    python composite.py <edit_名前_raw.png> <出力 png>

編集の出力は大きさと位置が少しずれるので、顔の範囲で ECC（相似変換）で元の絵に合わせてから、
目の楕円の内側だけ、縁をぼかして貼る。貼る範囲の明るさ・色の平均は周りの差で補正する。
"""
import sys
from pathlib import Path

import cv2
import numpy as np

HERE = Path.cwd()
SRC = Path(__import__("os").environ.get("GSV_SRC", "src.png"))
EYES = [(1145, 1382), (1319, 1382)]  # 元の絵の目の中心（画素）。絵ごとに書き換える（下の FACE も）
RX, RY, FEATHER = 78, 46, 18
FACE = (980, 1200, 1500, 1800)  # 合わせる範囲 x0, y0, x1, y1


def main():
    src = cv2.imread(str(HERE / SRC)).astype(np.float32) / 255
    ed = cv2.imread(sys.argv[1]).astype(np.float32) / 255
    ed = cv2.resize(ed, (src.shape[1], src.shape[0]), interpolation=cv2.INTER_LANCZOS4)
    x0, y0, x1, y1 = FACE
    a = cv2.cvtColor(src[y0:y1, x0:x1], cv2.COLOR_BGR2GRAY)
    b = cv2.cvtColor(ed[y0:y1, x0:x1], cv2.COLOR_BGR2GRAY)
    # 目そのものは変わっているので、目の周りを外して合わせる
    mask = np.ones_like(a, np.uint8)
    for cx, cy in EYES:
        cv2.ellipse(mask, (cx - x0, cy - y0), (RX + 10, RY + 10), 0, 0, 360, 0, -1)
    warp = np.eye(2, 3, dtype=np.float32)
    crit = (cv2.TERM_CRITERIA_EPS | cv2.TERM_CRITERIA_COUNT, 200, 1e-6)
    _, warp = cv2.findTransformECC(a, b, warp, cv2.MOTION_AFFINE, crit, mask, 5)
    # warp は src の座標 → ed の座標。顔の切り出しの原点を全体の座標に直す
    full = np.eye(3, dtype=np.float32)
    full[:2] = warp
    T = np.array([[1, 0, x0], [0, 1, y0], [0, 0, 1]], np.float32)
    M = (T @ full @ np.linalg.inv(T))[:2]
    print("合わせの移動", M[:, 2].round(2), "倍率", np.sqrt(abs(np.linalg.det(M[:, :2]))).round(4))
    al = cv2.warpAffine(ed, M, (src.shape[1], src.shape[0]), flags=cv2.INTER_LANCZOS4 | cv2.WARP_INVERSE_MAP)
    if "--mirror" in sys.argv:
        # 両目の中点を軸に左右反転（左を見る絵から右を見る絵を作る）
        mid = (EYES[0][0] + EYES[1][0]) / 2
        F = np.array([[-1, 0, 2 * mid], [0, 1, 0]], np.float32)
        al = cv2.warpAffine(al, F, (src.shape[1], src.shape[0]), flags=cv2.INTER_LANCZOS4)
    m = np.zeros(src.shape[:2], np.float32)
    ring = np.zeros(src.shape[:2], np.uint8)
    for cx, cy in EYES:
        cv2.ellipse(m, (cx, cy), (RX, RY), 0, 0, 360, 1, -1)
        cv2.ellipse(ring, (cx, cy), (RX + 30, RY + 30), 0, 0, 360, 1, -1)
    ring = (ring > 0) & (m == 0)
    shift = (src[ring] - al[ring]).mean(0)
    print("色の補正", shift.round(4))
    m = cv2.GaussianBlur(m, (0, 0), FEATHER)[..., None]
    out = src * (1 - m) + np.clip(al + shift, 0, 1) * m
    cv2.imwrite(sys.argv[2], np.clip(out * 255 + 0.5, 0, 255).astype(np.uint8))


if __name__ == "__main__":
    main()
