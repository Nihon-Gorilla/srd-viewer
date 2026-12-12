"""検証場面の左右の目の画像で、各奥行きの棒がどこに写っているかを測り、幾何学の理論値と比べる。
理論値: 目 E から棒の中心 P へ引いた線が画面の面と交わる所（画面のピクセル座標）。
python depthcheck.py <eyes dir> Lx Ly Lz Rx Ry Rz   （目の位置はランタイム座標、メートル）
"""
import os, sys
os.environ["OPENCV_IO_ENABLE_OPENEXR"] = "1"
import cv2
import numpy as np

src = sys.argv[1]
EL = np.array([float(v) for v in sys.argv[2:5]])
ER = np.array([float(v) for v in sys.argv[5:8]])
rd = lambda n: cv2.imread(os.path.join(src, n), cv2.IMREAD_UNCHANGED)[..., :3][..., ::-1].astype(np.float64)
L, R = rd("eyes_LeftEyeCamera_0.exr"), rd("eyes_RightEyeCamera_0.exr")
H, W = L.shape[:2]

# 画面の面（BodyBounds）
lb = np.array([-0.03402, 0.0, 0.0])
right = np.array([1.0, 0.0, 0.0])
up = np.array([0.0, 0.9063, 0.4226])
pw, ph = 0.06804, 0.13608
n = np.cross(up, right); n /= np.linalg.norm(n)

bars = [  # (名前, 色, 中心位置) SrdDepthTest のログより
    ("-3cm", (1, 0, 0), (-0.0298, 0.0805, 0.0044)),
    ("-2cm", (1, 0.5, 0), (-0.0213, 0.0763, 0.0135)),
    ("-1cm", (1, 1, 0), (-0.0128, 0.0721, 0.0226)),
    ("0cm", (1, 1, 1), (-0.0043, 0.0678, 0.0316)),
    ("+1cm", (0, 1, 0), (0.0043, 0.0636, 0.0407)),
    ("+2cm", (0, 1, 1), (0.0128, 0.0594, 0.0498)),
    ("+3cm", (0, 0.3, 1), (0.0213, 0.0552, 0.0588)),
    ("+5cm", (1, 0, 1), (0.0298, 0.0467, 0.0769)),
]

def screen_px(E, P):
    d = P - E
    t = np.dot(lb - E, n) / np.dot(d, n)
    X = E + t * d - lb
    return np.dot(X, right) / pw * W, np.dot(X, up) / ph * H  # 左下原点

def find(img, col):
    # Linear に変換された色でも区別できるよう、チャンネルの大小関係で判定
    c = np.array(col)
    tgt = c ** 2.2
    dist = np.abs(img - tgt).sum(-1)
    m = dist < 0.08
    # 帯（グレー段）を除くため上半分だけ
    ys, xs = np.nonzero(m)
    if len(xs) < 5:
        return None
    return xs.mean(), ys.mean(), len(xs)

print("eye sep (m):", np.round(ER - EL, 4), "|", round(float(np.linalg.norm(ER - EL)), 4))
print(f"{'bar':>5} | {'L meas x,y':>16} | {'L theo x,y':>16} | {'R meas x,y':>16} | {'R theo x,y':>16} | disp meas | disp theo")
for name, col, P in bars:
    P = np.array(P)
    fl, fr = find(L, col), find(R, col)
    tl, tr = screen_px(EL, P), screen_px(ER, P)
    if fl is None or fr is None:
        print(name, "not found", fl, fr)
        continue
    # EXR は下から上の行順（ReadPixels）。y=行番号 → そのまま左下原点の y として扱う
    print(f"{name:>5} | {fl[0]:7.1f},{fl[1]:7.1f} | {tl[0]:7.1f},{tl[1]:7.1f} | {fr[0]:7.1f},{fr[1]:7.1f} | {tr[0]:7.1f},{tr[1]:7.1f} | {fr[0]-fl[0]:8.2f} | {tr[0]-tl[0]:8.2f}")
