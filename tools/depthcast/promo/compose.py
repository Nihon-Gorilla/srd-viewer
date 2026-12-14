import sys, subprocess, numpy as np, cv2
from PIL import Image, ImageDraw, ImageFont, ImageFilter
src, dst = sys.argv[1], sys.argv[2]
W, H, FPS = 1080, 1920, 30
F = "C:/Windows/Fonts/"
def noto(sz, w=900):
    f = ImageFont.truetype(F + "NotoSansJP-VF.ttf", sz); f.set_variation_by_axes([w]); return f
def seg(sz): return ImageFont.truetype(F + "seguibl.ttf", sz)
ACC = (255, 44, 85)

# 背景（紫のグラデーション＋光）
yy, xx = np.mgrid[0:H, 0:W].astype(np.float32)
bg = np.zeros((H, W, 3), np.float32)
bg[..., 0] = 40 + 30 * yy / H; bg[..., 1] = 12 + 10 * yy / H; bg[..., 2] = 95 + 40 * yy / H
for cx, cy, r, col, a in ((850, 700, 650, (140, 70, 230), .55), (200, 1600, 600, (60, 30, 160), .5)):
    g = np.exp(-((xx - cx) ** 2 + (yy - cy) ** 2) / (2 * r * r))[..., None]; bg += g * np.array(col) * a
bg = np.clip(bg, 0, 255)[..., ::-1].astype(np.float32)  # BGR

# 文字の層
def layer(draw_fn):
    l = Image.new("RGBA", (W, H), (0, 0, 0, 0)); draw_fn(ImageDraw.Draw(l), l)
    sh = Image.new("RGBA", (W, H), (0, 0, 0, 0)); sh.paste((0, 0, 0, 170), (0, 0), l.split()[3])
    out = Image.new("RGBA", (W, H), (0, 0, 0, 0)); out.alpha_composite(sh.filter(ImageFilter.GaussianBlur(7)), (2, 5)); out.alpha_composite(l)
    a = np.asarray(out).astype(np.float32); return a[..., [2, 1, 0]], a[..., 3:] / 255
def runs(d, l, rs, cx, base, track=-1):
    tw = sum(d.textlength(ch, font=f) + track for s, f, _ in rs for ch in s) - track; x = cx - tw / 2
    for s, f, col in rs:
        for ch in s:
            d.text((x, base), ch, font=f, fill=col, anchor="ls"); x += d.textlength(ch, font=f) + track
def main_text(d, l):
    runs(d, l, [("いつもの縦動画が、", noto(50, 700), (235, 232, 245))], W / 2, 150, 1)
    runs(d, l, [("ELF-MN1", seg(84), (255, 255, 255)), (" で", noto(70), (255, 255, 255)), ("飛び出す", noto(90), (255, 120, 90)), ("。", noto(70), (255, 255, 255))], W / 2, 262)
    f = noto(32, 700); y = H - 175; chips = ["TikTok", "YouTube Shorts", "手元の動画"]
    tw = sum(d.textlength(s, font=f) + 44 for s in chips) + 16 * 2; x = (W - tw) / 2
    for s in chips:
        w = d.textlength(s, font=f); d.rounded_rectangle((x, y, x + w + 44, y + 60), radius=30, fill=(255, 255, 255, 30), outline=(255, 255, 255, 210), width=2)
        d.text((x + 22 + w / 2, y + 30), s, font=f, fill=(255, 255, 255), anchor="mm"); x += w + 60
    d.text((W / 2, H - 80), "※ アプリの表示を斜めから見たプレビュー。実機では裸眼で立体に見えます", font=noto(24, 400), fill=(205, 200, 228), anchor="mm")
T_rgb, T_a = layer(main_text)
def outro(d, l):
    d.text((W / 2, 760), "SRDDepth", font=seg(150), fill=(255, 255, 255), anchor="mm")
    d.text((W / 2, 900), "ELF-MN1 用・Windows", font=noto(46, 700), fill=(225, 220, 240), anchor="mm")
    f = noto(54); s = "BOOTH で無料配布中"; w = d.textlength(s, font=f)
    d.rounded_rectangle((W / 2 - w / 2 - 50, 1030, W / 2 + w / 2 + 50, 1140), radius=55, fill=ACC)
    d.text((W / 2, 1085), s, font=f, fill=(255, 255, 255), anchor="mm")
O_rgb, O_a = layer(outro)

cap = cv2.VideoCapture(src); N = int(cap.get(cv2.CAP_PROP_FRAME_COUNT))
OUT_N = N + int(3.0 * FPS)  # 最後に 3 秒の締め
ff = subprocess.Popen(["ffmpeg", "-y", "-loglevel", "error", "-f", "rawvideo", "-pix_fmt", "bgr24", "-s", f"{W}x{H}", "-r", str(FPS), "-i", "-",
                       "-c:v", "libx264", "-preset", "slow", "-crf", "19", "-pix_fmt", "yuv420p", "-movflags", "+faststart", dst], stdin=subprocess.PIPE)
KEY = np.array([57, 54, 55], np.float32); S = 0.80; OY = 330
last = None
for i in range(OUT_N):
    if i < N:
        ok, fr = cap.read()
        if not ok: fr = last
        last = fr
        f = fr.astype(np.float32)
        m = (np.abs(f - KEY).sum(2) > 14).astype(np.uint8) * 255
        m = cv2.morphologyEx(m, cv2.MORPH_OPEN, np.ones((3, 3), np.uint8)); m = cv2.GaussianBlur(m, (3, 3), 0)
        sw, shh = int(W * S), int(H * S)
        fs = cv2.resize(f, (sw, shh), interpolation=cv2.INTER_AREA); ms = cv2.resize(m, (sw, shh), interpolation=cv2.INTER_AREA).astype(np.float32) / 255
        x0 = (W - sw) // 2; y0 = OY
        canvas = bg.copy()
        # 影
        sh = np.zeros((H, W), np.float32); sh[y0 + 30:y0 + 30 + shh, x0 + 10:x0 + 10 + sw] = ms[:min(shh, H - y0 - 30)]
        sh = cv2.GaussianBlur(sh, (0, 0), 28)[..., None] * 0.55
        canvas = canvas * (1 - sh) + np.array([30, 5, 12]) * sh
        h2 = min(shh, H - y0); a = ms[:h2, :, None]
        canvas[y0:y0 + h2, x0:x0 + sw] = canvas[y0:y0 + h2, x0:x0 + sw] * (1 - a) + fs[:h2] * a
        canvas = canvas * (1 - T_a) + T_rgb * T_a
        scene = canvas
    t = (i - (N - 15)) / 20.0  # 締めへのフェード
    k = float(np.clip(t, 0, 1))
    if k > 0:
        o = bg * (1 - O_a) + O_rgb * O_a
        out = scene * (1 - k) + o * k
    else:
        out = scene
    if i == 0:  # 冒頭 0.5 秒のフェードイン
        pass
    fin = min(1.0, (i + 1) / 15)
    out = out * fin
    ff.stdin.write(np.clip(out, 0, 255).astype(np.uint8).tobytes())
ff.stdin.close(); ff.wait(); print("frames", OUT_N)
