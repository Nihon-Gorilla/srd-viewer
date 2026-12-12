"""左右の目の画像（-srd-dumpeyes の eyes_*EyeCamera_0.png）どうしをブロックで照合し、視差（px、+ は奥）の分布を出す。
python eyedisp.py <dir>
"""
import sys, glob, cv2, numpy as np
d = sys.argv[1]
L = cv2.imread(glob.glob(d + '/eyes_Left*.png')[0], 0).astype(np.float32)
R = cv2.imread(glob.glob(d + '/eyes_Right*.png')[0], 0).astype(np.float32)
H, W = L.shape; B, S = 48, 100
res = []
for y in range(0, H - B, B):
    for x in range(S, W - B - S, B // 2):
        a = L[y:y + B, x:x + B]
        if a.std() < 6: continue
        best = (-1, 0)
        for dx in range(-S, S + 1):
            c = np.corrcoef(a.ravel(), R[y:y + B, x + dx:x + dx + B].ravel())[0, 1]
            if c > best[0]: best = (c, dx)
        if best[0] > 0.8: res.append((y, best[1]))
r = np.array(res)
print(f"blocks={len(r)} disparity px p5={np.percentile(r[:,1],5):.0f} median={np.median(r[:,1]):.0f} p95={np.percentile(r[:,1],95):.0f} min={r[:,1].min()} max={r[:,1].max()}")
for y0 in range(0, H, 360):
    m = (r[:,0] >= y0) & (r[:,0] < y0 + 360)
    if m.sum(): print(f"  rows {y0}-{y0+360}: median {np.median(r[m,1]):.0f} px (n={m.sum()})")
