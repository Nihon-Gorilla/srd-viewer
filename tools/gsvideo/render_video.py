"""GS をそのまま Python（gsplat）で動かして描き、動画にする。Unity を使わず無人で完走する。

    python render_video.py <台本.json>

台本（例 shot_alive.json）:
  base       学習の work（cameras.json と gs.ply）
  expr       train_expr.py の expr.npz（目の表情。無くてもよい）
  face       face.json（首の支点、頭の範囲、目の位置。学習画像の画素）
  out        出力の mp4
  fps, seconds, width, height, bg（[r,g,b] か "dark"）
  cam        [[秒, 方位角(度), 仰角(度), 寄り]...]  寄り 1 = 学習のカメラの距離
  look       [[秒, "l"|"r"|"c", 保つ秒]...]        視線（目だけ先に、首は遅れて少し付いてくる）
  blink      [秒, ...]                             まばたき
  nod        [[秒, 下げる角度(度), 長さ(秒)]...]
  breath     [周期(秒), 深さ]

頭は首の支点まわりに回し、粒ごとの重み（頭の範囲からの距離でなだらかに）で回転の量を変える。
粒の向き（共分散）も同じ回転で回す。止める時は Ctrl+C、続きは書いたコマを飛ばして再開する。
"""
import json
import math
import subprocess
import sys
from pathlib import Path

import numpy as np
import torch
import torch.nn.functional as F
from gsplat import rasterization
from PIL import Image

from gsio import HERE, read_ply

dev = torch.device("cuda")
C0 = 0.28209479


def smooth(x):
    x = np.clip(x, 0, 1)
    return x * x * (3 - 2 * x)


def quat_mul(a, b):
    w1, x1, y1, z1 = a.unbind(-1)
    w2, x2, y2, z2 = b.unbind(-1)
    return torch.stack([w1 * w2 - x1 * x2 - y1 * y2 - z1 * z2, w1 * x2 + x1 * w2 + y1 * z2 - z1 * y2,
                        w1 * y2 - x1 * z2 + y1 * w2 + z1 * x2, w1 * z2 + x1 * y2 - y1 * x2 + z1 * w2], -1)


def rotvec_to(rv):
    """回転ベクトル [N,3] → 回転行列 [N,3,3] と四元数 [N,4]（w 先）。"""
    th = rv.norm(dim=-1, keepdim=True).clamp_min(1e-9)
    ax = rv / th
    h = th / 2
    q = torch.cat([torch.cos(h), ax * torch.sin(h)], -1)
    w, x, y, z = q.unbind(-1)
    R = torch.stack([1 - 2 * (y * y + z * z), 2 * (x * y - z * w), 2 * (x * z + y * w),
                     2 * (x * y + z * w), 1 - 2 * (x * x + z * z), 2 * (y * z - x * w),
                     2 * (x * z - y * w), 2 * (y * z + x * w), 1 - 2 * (x * x + y * y)], -1).reshape(-1, 3, 3)
    return R, q


def euler_rv(yaw, pitch, roll):
    """Y（左右）→ X（うなずき）→ Z（かしげ）の順の回転を 1 つの回転ベクトルにする。"""
    from scipy.spatial.transform import Rotation
    return Rotation.from_euler("YXZ", [yaw, pitch, roll], degrees=True).as_rotvec()


def keyframes(keys, t, idx):
    """[[秒, 値...]...] を秒でなめらかにつなぐ。"""
    if t <= keys[0][0]:
        return np.array(keys[0][1:], float)
    for a, b in zip(keys, keys[1:]):
        if t <= b[0]:
            s = smooth((t - a[0]) / (b[0] - a[0]))
            return (1 - s) * np.array(a[1:], float) + s * np.array(b[1:], float)
    return np.array(keys[-1][1:], float)


class Noise:
    """ゆっくり揺れる 1 次元のノイズ（値の格子を cos でつなぐ）。"""

    def __init__(self, seed, period):
        self.v = np.random.default_rng(seed).uniform(-1, 1, 512)
        self.p = period

    def __call__(self, t):
        x = t / self.p
        i = int(math.floor(x))
        f = smooth(x - i)
        return (1 - f) * self.v[i % 512] + f * self.v[(i + 1) % 512]


def main():
    shot = json.loads(Path(sys.argv[1]).read_text(encoding="utf-8"))
    face = json.loads((HERE / shot.get("face", "face.json")).read_text(encoding="utf-8"))
    work = HERE / shot["base"]
    meta = json.loads((work / "cameras.json").read_text(encoding="utf-8"))
    g = read_ply(work / "gs.ply")
    n0 = len(g["xyz"])
    d = lambda a: torch.from_numpy(np.asarray(a, np.float32).copy()).to(dev)

    # 表情（目）の差
    names, ex = [], None
    if shot.get("expr") and (HERE / shot["expr"]).exists():
        ex = np.load(HERE / shot["expr"])
        names = [str(s) for s in ex["names"]]
        nx = len(ex["ex_xyz"])
        k = g["sh"].shape[1]
        sh_x = np.zeros((nx, k, 3), np.float32)
        sh_x[:, 0] = (ex["ex_rgb"] - 0.5) / C0
        qx = np.zeros((nx, 4), np.float32)
        qx[:, 0] = 1
        g = {"xyz": np.r_[g["xyz"], ex["ex_xyz"]], "sh": np.r_[g["sh"], sh_x], "op": np.r_[g["op"], np.full(nx, -7.0, np.float32)],
             "scale": np.r_[g["scale"], np.full((nx, 3), math.log(0.0012), np.float32)], "quat": np.r_[g["quat"], qx]}
        T = torch.from_numpy(ex["T"]).long().to(dev)
        ED, EO, EC, ES = d(ex["D"]), d(ex["O"]), d(ex["C"]), d(ex["S"])
    # 白背景から入り込んだ白い粒（兜の前立ての内側・肩の縁）を消す。暗い背景で白く浮くため
    if shot.get("drop_white"):
        rgb = g["sh"][:, 0] * C0 + 0.5
        gray = rgb.max(1) - rgb.min(1) < 0.12
        white = (rgb.min(1) > shot["drop_white"]) & gray
        if shot.get("drop_gray_above"):  # 正面のコマで、この高さ（画素）より上の明るい灰色も消す（前立ての内側の背景の残り）
            cf = np.array(meta["frames"][0]["c2w"])
            vf = np.linalg.inv(cf)
            Pf = g["xyz"] @ vf[:3, :3].T + vf[:3, 3]
            vv_ = Pf[:, 1] / Pf[:, 2] * meta["fy"] + meta["cy"]
            white |= (vv_ < shot["drop_gray_above"]) & gray & (rgb.min(1) > 0.45)
        if shot.get("drop_green"):  # 甲冑に無い緑・水色の粒（切り抜いた肩の縁の浮き）
            white |= (rgb[:, 1] - rgb[:, 0]) > shot["drop_green"]
        g["op"] = np.where(white, -20.0, g["op"]).astype(np.float32)
        print("白い粒を消す", int(white.sum()), flush=True)
    print("粒", len(g["xyz"]), "表情", names, flush=True)
    means0, quats0 = d(g["xyz"]), F.normalize(d(g["quat"]), dim=1)
    scales0, ops0, sh0 = d(g["scale"]), d(g["op"]), d(g["sh"])

    # 正面のカメラへの投影で、粒ごとの頭の重みと胸の重みを決める
    c0 = np.array(meta["frames"][0]["c2w"])
    v0 = np.linalg.inv(c0)
    P = g["xyz"] @ v0[:3, :3].T + v0[:3, 3]
    u = P[:, 0] / P[:, 2] * meta["fx"] + meta["cx"]
    v = P[:, 1] / P[:, 2] * meta["fy"] + meta["cy"]
    hd = face["head"]  # {"y_cut": 首の切れ目の高さ, "feather": なだらかにする幅, "x0","x1": 頭の横の範囲, "chin": [cx, cy, rx, ry]}
    w_head = smooth((hd["y_cut"] + hd["feather"] / 2 - v) / hd["feather"])
    w_head *= smooth((u - hd["x0"]) / 20) * smooth((hd["x1"] - u) / 20)
    cx, cy, rx, ry = hd["chin"]
    chin = smooth((1 - np.hypot((u - cx) / rx, (v - cy) / ry)) / 0.3)
    w_head = np.maximum(w_head, chin)
    # 首の支点（3D）: 正面のコマの (neck_u, neck_v) を通る光線上、頭の粒の奥行きの中央
    zc = np.median(P[w_head > 0.9, 2])
    pv = np.array([(face["neck"][0] - meta["cx"]) / meta["fx"] * zc, (face["neck"][1] - meta["cy"]) / meta["fy"] * zc, zc])
    pivot = d(c0[:3, :3] @ pv + c0[:3, 3])
    w_head = d(w_head)
    # 胸（息で前後にふくらむ）: 首の下から胸の下まで
    ch = face["chest"]  # {"top": v, "bottom": v}
    w_chest = d(smooth((v - ch["top"]) / 40) * smooth((ch["bottom"] - v) / 120) * (1 - w_head.cpu().numpy()))
    y_body = float(np.percentile(g["xyz"][:, 1], 2))
    body_pivot = d([0, y_body, 0])
    z_mid = float(np.median(g["xyz"][:, 2]))

    fps, secs = shot.get("fps", 30), shot.get("seconds", 12)
    W, H = shot.get("width", 1080), shot.get("height", 1350)
    out = Path(shot["out"])
    frames_dir = HERE / "frames" / out.stem
    frames_dir.mkdir(parents=True, exist_ok=True)
    k = W / meta["width"]
    fx = meta["fx"] * k * shot.get("zoom", 1.0)
    K = torch.tensor([[fx, 0, W / 2], [0, fx, H / 2 + shot.get("shift_y", 0) * H], [0, 0, 1]], dtype=torch.float32, device=dev)
    deg = int(math.sqrt(g["sh"].shape[1])) - 1
    cam0 = c0[:3, 3]
    r0 = float(np.hypot(cam0[0], cam0[2]))
    # 見る所: 既定は首の支点から target_below だけ下（バストアップで顔が上 1/3 に来るように）
    py_ = float(pivot[1])
    target = np.array(shot.get("target", [0, py_ - shot.get("target_below", 0.1), 0]))
    bg = shot.get("bg", [1, 1, 1])
    yy, xx = np.mgrid[0:H, 0:W].astype(np.float32)
    if bg == "dark":
        rr = np.hypot((xx - W / 2) / W, (yy - H * 0.38) / H)
        base_c = np.array([0.13, 0.12, 0.115])
        bgimg = d(np.clip(base_c[None, None] * (1.25 - 1.1 * rr[..., None]), 0, 1))
    else:
        bgimg = d(np.tile(np.array(bg, np.float32), (H, W, 1)))

    nyaw, npitch, nroll = Noise(1, 2.7), Noise(2, 3.3), Noise(3, 4.1)
    look_keys = shot.get("look", [])
    blinks = shot.get("blink", [])
    nods = shot.get("nod", [])
    br_period, br_depth = shot.get("breath", [4.2, 1.0])

    def gaze(t):
        """視線の方向（-1 左 … +1 右）と、首が遅れて付いてくる量。"""
        def at(tt):
            val = 0.0
            for t0, side, hold in look_keys:
                s = {"l": -1.0, "r": 1.0, "c": 0.0}[side]
                a = smooth((tt - t0) / 0.12) * (1 - smooth((tt - t0 - hold) / 0.14))
                val += s * a
            return val
        return at(t), np.mean([at(t - 0.25 - 0.05 * i) for i in range(6)])

    tc, th, to = shot.get("blink_timing", [0.07, 0.04, 0.15])  # 閉じる・閉じたまま・開く（秒）

    def blink_amt(t):
        b = 0.0
        for t0 in blinks:
            x = t - t0
            if 0 <= x < tc:
                b = max(b, smooth(x / tc))
            elif tc <= x < tc + th:
                b = 1.0
            elif tc + th <= x < tc + th + to:
                b = max(b, 1 - smooth((x - tc - th) / to))
        return b

    def render_at(t):
        eye, neck_follow = gaze(t)
        yaw = shot.get("follow", 5.0) * neck_follow + 1.0 * nyaw(t)
        pitch = 0.7 * npitch(t)
        roll = 0.5 * nroll(t)
        for t0, ang, ln in nods:
            x = (t - t0) / ln
            if 0 <= x <= 1:
                pitch += ang * math.sin(math.pi * x) ** 2
        br = 0.5 - 0.5 * math.cos(2 * math.pi * t / br_period)

        m, s, o, c, q = means0.clone(), scales0.clone(), ops0.clone(), sh0.clone(), quats0.clone()
        if ex is not None:
            wts = torch.zeros(len(names), device=dev)
            b = blink_amt(t)
            if "closed" in names:
                wts[names.index("closed")] = b
            if "lookl" in names and eye < 0:
                wts[names.index("lookl")] = -eye * (1 - b)
            if "lookr" in names and eye > 0:
                wts[names.index("lookr")] = eye * (1 - b)
            wt = wts[:, None]
            m[T] = m[T] + (ED * wt[..., None]).sum(0)
            o[T] = o[T] + (EO * wt).sum(0)
            s[T] = s[T] + (ES * wt).sum(0)[:, None]
            c[T, 0] = c[T, 0] + (EC * wt[..., None]).sum(0)
        # 息: 胸を前へ少しふくらませ、上半身を少し持ち上げる
        dz = (m[:, 2] - z_mid) * (0.012 * br_depth * br) * w_chest
        m[:, 2] = m[:, 2] + dz
        lift = 0.0018 * br_depth * br
        m[:, 1] = m[:, 1] + lift * torch.clamp(w_chest + w_head, max=1)
        # 頭
        rv = d(euler_rv(yaw, pitch, roll))[None] * w_head[:, None]
        R, qr = rotvec_to(rv)
        pv_ = pivot + torch.tensor([0, lift, 0], device=dev)
        m = pv_ + torch.einsum("nij,nj->ni", R, m - pv_)
        q = quat_mul(qr, q)
        # 体ごとのわずかな揺れ（足元が支点）
        sway = d(euler_rv(0.6 * nyaw(t * 0.5 + 7), 0.0, 0.35 * math.sin(2 * math.pi * t / 7.3)))[None]
        Rb, qb = rotvec_to(sway)
        m = body_pivot + (m - body_pivot) @ Rb[0].T
        q = quat_mul(qb.expand_as(q), q)

        az, el, dist = keyframes(shot["cam"], t, 0)
        el_r, az_r = math.radians(el), math.radians(az)
        r = r0 * dist
        eye_pos = target + np.array([r * math.cos(el_r) * math.sin(az_r), r * math.sin(el_r), r * math.cos(el_r) * math.cos(az_r)])
        fwd = target - eye_pos
        fwd /= np.linalg.norm(fwd)
        right = np.cross(fwd, [0, 1, 0])  # OpenCV: x 右, y 下, z 前（right × down = fwd）
        right /= np.linalg.norm(right)
        down = np.cross(fwd, right)
        c2w = np.eye(4)
        c2w[:3, 0], c2w[:3, 1], c2w[:3, 2], c2w[:3, 3] = right, down, fwd, eye_pos
        vm = torch.linalg.inv(torch.tensor(c2w, dtype=torch.float32, device=dev))
        with torch.no_grad():
            img, alpha, _ = rasterization(m, q, torch.exp(s), torch.sigmoid(o), c, vm[None], K[None], W, H, sh_degree=deg, packed=False)
        a = alpha[0]
        return (img[0] + (1 - a) * bgimg).clamp(0, 1)

    # まばたき・視線が動いている間は、1 コマの間（shutter コマ分）の何時点かを描いて平均する（モーションブラー）。
    # 表情の途中の状態は粒が中間で重なってちらつくので、平均で目立たなくする
    nsub, shutter = shot.get("motion_blur", [1, 0.0])

    def moving(t):
        a0, a1 = t - shutter / fps / 2, t + shutter / fps / 2
        vals = [(blink_amt(x), gaze(x)[0]) for x in np.linspace(a0, a1, 4)]
        return max(abs(v[0] - vals[0][0]) + abs(v[1] - vals[0][1]) for v in vals) > 1e-4

    for fi in range(int(fps * secs)):
        path = frames_dir / f"{fi:05d}.png"
        if path.exists():
            continue
        t = fi / fps
        if nsub > 1 and moving(t):
            ts = t + (np.arange(nsub) + 0.5 - nsub / 2) / nsub * shutter / fps
            frame = sum(render_at(x) for x in ts) / nsub
        else:
            frame = render_at(t)
        Image.fromarray((frame.cpu().numpy() * 255 + 0.5).astype(np.uint8)).save(path)
        if fi % 30 == 0:
            print("コマ", fi, flush=True)
    out.parent.mkdir(parents=True, exist_ok=True)
    subprocess.run(["ffmpeg", "-v", "error", "-y", "-framerate", str(fps), "-i", str(frames_dir / "%05d.png"),
                    "-c:v", "libx264", "-pix_fmt", "yuv420p", "-crf", "16", "-preset", "slow", "-movflags", "+faststart", str(out)], check=True)
    print("VIDEO_DONE", out)


if __name__ == "__main__":
    main()
