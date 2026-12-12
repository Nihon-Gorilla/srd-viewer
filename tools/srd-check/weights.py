"""合成画像 C を左右の目の画像 L, R から C = w*L + (1-w)*R として、サブピクセルごとの重み w を求める。
使い方: python weights.py <dir with eyes_*.exr> <out dir>
"""
import os, sys
os.environ["OPENCV_IO_ENABLE_OPENEXR"] = "1"
import cv2
import numpy as np

src, out = sys.argv[1], sys.argv[2]
rd = lambda n: cv2.imread(os.path.join(src, n), cv2.IMREAD_UNCHANGED)[..., :3][..., ::-1].astype(np.float64)  # BGR->RGB
L, R, C = rd("eyes_LeftEyeCamera_0.exr"), rd("eyes_RightEyeCamera_0.exr"), rd("eyes_Composite.exr")
print("L", L.min(), L.max(), "R", R.min(), R.max(), "C", C.min(), C.max())
d = L - R
mask = np.abs(d) > 0.3
w = np.full(C.shape, np.nan)
w[mask] = (C[mask] - R[mask]) / d[mask]
v = w[mask]
print("pixels with L!=R:", mask.sum(), "of", mask.size)
print("w percentiles 1,10,25,50,75,90,99:", np.round(np.percentile(v, [1, 10, 25, 50, 75, 90, 99]), 3))
hist, edges = np.histogram(np.clip(v, -0.5, 1.5), bins=20, range=(-0.5, 1.5))
for h, e in zip(hist, edges):
    print(f"{e:5.2f} {h}")
# 重みの地図（サブピクセルを横に並べる: 幅 1080*3）
wm = w.reshape(C.shape[0], C.shape[1] * 3)
img = np.full(wm.shape + (3,), 128, np.uint8)
ok = ~np.isnan(wm)
g = (np.clip(wm[ok], 0, 1) * 255).astype(np.uint8)
img[ok] = np.stack([g, g, g], -1)
img[~ok] = (40, 0, 60)
cv2.imwrite(os.path.join(out, "wmap.png"), img[::-1])
# 左右が大きく違う所の、合成の値そのものが L/R どちらでもない（中間）割合
mid = (v > 0.15) & (v < 0.85)
print("fraction mixed (0.15<w<0.85):", round(mid.mean(), 3))
# 同じ値の C と L/R 一致: 左右が同じ場所で C がそれと一致するか（色の変換が入っていないか）
same = (np.abs(d) < 0.01).all(-1)
diff = C[same] - L[same]
print("where L==R: C-L mean", np.round(diff.mean(0), 4), "abs mean", np.round(np.abs(diff).mean(0), 4))
