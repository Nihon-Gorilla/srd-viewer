"""SRD に出ている画面（デスクトップ取り込み, 8bit）と、アプリ内の合成画像（RT）をピクセル単位で比べる。
python screencmp2.py <eyes dir> <screen png>
"""
import os, sys
os.environ["OPENCV_IO_ENABLE_OPENEXR"] = "1"
import cv2
import numpy as np

src, scr = sys.argv[1], sys.argv[2]
C0 = cv2.imread(os.path.join(src, "eyes_Composite.exr"), cv2.IMREAD_UNCHANGED)[..., :3][..., ::-1].astype(np.float64)
S = cv2.imread(scr)[..., ::-1].astype(np.float64) / 255.0
srgb = lambda x: np.where(x <= 0.0031308, 12.92 * x, 1.055 * np.power(np.clip(x, 0, None), 1 / 2.4) - 0.055)
for flip in (False, True):
    C = C0[::-1] if flip else C0
    for name, f in [("as is", lambda x: x), ("linear->sRGB", srgb)]:
        e = np.abs(f(C) - S)
        print(f"flip={flip} {name:13s} mean abs err={e.mean():.4f}  >2/255: {(e > 2/255).mean():.4f}")
# グレー段の行を画面側で探し、合成側の同じ行と比べる
band_s = int(2160 * (1 - 0.15))
for flip in (False, True):
    C = C0[::-1] if flip else C0
    print("flip", flip)
    for k in range(0, 16, 3):
        x = int((k + 0.5) / 16 * 1080)
        print(f"  gray{k:2d}: composite={C[band_s, x, 1]:.4f} srgb(comp)={float(srgb(C[band_s, x, 1])):.4f} screen={S[band_s, x, 1]:.4f}")
