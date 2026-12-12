"""縞が 1 行ごとに横へ何サブピクセルずれるかを、行どうしの相関で測る（FFT のエイリアスに頼らない）。
各領域で、行 y と行 y+k を横にずらして一番よく重なるずれ量を k=1..8 について出す。
python rowshift.py <png> x0 y0 w h [...]
"""
import sys
import cv2
import numpy as np

args = sys.argv[1:]
for i in range(0, len(args), 5):
    path, x0, y0, w, h = args[i], *map(int, args[i + 1:i + 5])
    img = cv2.imread(path)[..., ::-1].astype(np.float64)
    sub = img[y0:y0 + h, x0:x0 + w].reshape(h, w * 3)
    sub = sub - cv2.blur(sub, (31, 1))  # 横方向の低周波を除く（縞だけ）
    res = []
    for k in range(1, 9):
        best = None
        for s in range(-12, 13):
            a = sub[:-k, 12:-12]
            b = np.roll(sub[k:], -s, axis=1)[:, 12:-12]
            c = (a * b).sum() / np.sqrt((a * a).sum() * (b * b).sum() + 1e-9)
            if best is None or c > best[1]:
                best = (s, c)
        res.append(f"k={k}:{best[0]:+d}({best[1]:.2f})")
    print(path.split(chr(92))[-1], [x0, y0, w, h], " ".join(res))
