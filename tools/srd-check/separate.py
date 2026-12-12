"""SRD への出力画像（1080x2160, 左右の像が縞で混ざったもの）から、左右の像を分け戻して視差を測る。
振り分けの地図（-srd-test -srd-wmap で書き出した eyes_Composite.exr: 左目の重み）を横にずらして当て、
分けた像が一番なめらかになるずれを、その画像の振り分けの位相とみなす。

python separate.py <wmap exr> <screen png (パネル部分 1080x2160)> <out prefix> [x0 y0 w h]
出力: 分けた左右の像 (<out>_L.png, <out>_R.png) と、ブロックごとの視差の分布
"""
import os, sys
os.environ["OPENCV_IO_ENABLE_OPENEXR"] = "1"
import cv2
import numpy as np

wpath, spath, out = sys.argv[1:4]
roi = list(map(int, sys.argv[4:8])) if len(sys.argv) >= 8 else None
W = cv2.imread(wpath, cv2.IMREAD_UNCHANGED)[..., :3][..., ::-1].astype(np.float64)  # RGB, 左目の重み
S = cv2.imread(spath)[..., ::-1].astype(np.float64) / 255.0
H, Wd = S.shape[:2]
w_sub = W.reshape(H, Wd * 3)
s_sub = S.reshape(H, Wd * 3)


def split(w, s):
    """各行・各色で、重みが大きい所だけ残して横に補間し、左右の像を作る。"""
    h, n = s.shape
    Lv = np.zeros((h, n // 3, 3)); Rv = np.zeros((h, n // 3, 3))
    xs = np.arange(n // 3)
    for c in range(3):
        wc = w[:, c::3]; sc = s[:, c::3]
        for y in range(h):
            ml = wc[y] > 0.85; mr = wc[y] < 0.15
            if ml.sum() > 4:
                Lv[y, :, c] = np.interp(xs, xs[ml], sc[y][ml])
            if mr.sum() > 4:
                Rv[y, :, c] = np.interp(xs, xs[mr], sc[y][mr])
    return Lv, Rv


def roughness(img):
    return np.abs(np.diff(img, axis=1)).mean()


ys = slice(roi[1], roi[1] + roi[3]) if roi else slice(0, H, 4)
xs_ = slice(roi[0] * 3, (roi[0] + roi[2]) * 3) if roi else slice(None)
best = None
for shift in range(-15, 16):  # サブピクセル単位で地図をずらす
    w = np.roll(w_sub, shift, axis=1)
    Lv, Rv = split(w[ys, xs_], s_sub[ys, xs_])
    r = roughness(Lv) + roughness(Rv)
    if best is None or r < best[1]:
        best = (shift, r)
print("best phase shift (subpx):", best[0], "roughness:", round(best[1], 5))
w = np.roll(w_sub, best[0], axis=1)
Lv, Rv = split(w, s_sub)
cv2.imwrite(out + "_L.png", (np.clip(Lv, 0, 1)[..., ::-1] * 255).astype(np.uint8))
cv2.imwrite(out + "_R.png", (np.clip(Rv, 0, 1)[..., ::-1] * 255).astype(np.uint8))

# ブロックごとの視差（R が L に対して右へ何 px か）
gL = cv2.cvtColor((np.clip(Lv, 0, 1) * 255).astype(np.uint8)[..., ::-1], cv2.COLOR_BGR2GRAY).astype(np.float32)
gR = cv2.cvtColor((np.clip(Rv, 0, 1) * 255).astype(np.uint8)[..., ::-1], cv2.COLOR_BGR2GRAY).astype(np.float32)
B, R = 48, 90
res = []
for y in range(0, H - B, B):
    for x in range(R, Wd - B - R, B // 2):
        a = gL[y:y + B, x:x + B]
        if a.std() < 8:
            continue  # 模様のない所は測れない
        bestd, bestc = 0, -1
        for d in range(-R, R + 1):
            b = gR[y:y + B, x + d:x + d + B]
            c = np.corrcoef(a.ravel(), b.ravel())[0, 1]
            if c > bestc:
                bestc, bestd = c, d
        if bestc > 0.8:
            res.append((x, y, bestd, bestc))
res = np.array(res)
if len(res):
    d = res[:, 2]
    print(f"blocks={len(res)} disparity px: p5={np.percentile(d,5):.0f} p25={np.percentile(d,25):.0f} median={np.median(d):.0f} p75={np.percentile(d,75):.0f} p95={np.percentile(d,95):.0f} max|d|={np.abs(d).max():.0f}")
    print("fraction |d|>=30px:", round((np.abs(d) >= 30).mean(), 3), " |d|>=15px:", round((np.abs(d) >= 15).mean(), 3))
    np.savetxt(out + "_disp.txt", res, fmt="%.3f")
