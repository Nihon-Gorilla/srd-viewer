"""1 セットの粒で目の表情（閉じた目・左を見る・右を見る）を学習する（layered_gs/style/train_expr.py の侍版）。

元の GS の目の周りの粒と、普段は透明な追加粒に、表情ごとの 3D の移動量・不透明度・色・大きさの差を持たせ、
差分の周回（正面 ±MAX_AZ 度）に合うように最適化する。出力は expr/expr.npz と expr/check.png。

    python train_expr.py <ステップ数> <名前:work[:動画の番号]> ...   例 closed:joint:1 lookl:joint:2
nightsim-gsplat 環境。face.json（学習画像の画素で目の位置）を使う。
"""
import json
import os
import math
import sys
import time
from pathlib import Path

import numpy as np
import torch
import torch.nn.functional as F
from gsplat import rasterization
from PIL import Image
from scipy.spatial import cKDTree

from gsio import HERE, read_ply

OUT = HERE / "expr"
LIMIT = 0.012      # 粒が動ける距離の上限（高さ 1 に対して）
GROW_CAP = 0.006   # 表情で粒の長軸がこれを超えない（黒い線の対策、bust03 の GROW_CAP）
MAX_AZ = 60
dev = torch.device("cuda")


def regions(face):
    return [(e["cx"], (e["top"] + e["bottom"]) / 2, e["w"] * 0.9, (e["bottom"] - e["top"]) * 0.95) for e in face["eyes"]]


def load_views(work, sim, block=0):
    """block: 1 つの work に複数の動画を入れた時の動画の番号（コマ番号の千の位）。"""
    meta = json.loads((work / "cameras.json").read_text(encoding="utf-8"))
    drop = set(meta.get("auto_drop", []))
    frames = [f for f in meta["frames"] if int(Path(f["file"]).stem) not in drop and int(Path(f["file"]).stem) // 1000 == block]
    c0 = np.array(frames[0]["c2w"])[:3, 3]
    a0 = math.atan2(c0[0], c0[2])
    views = []
    for f in frames:
        c = np.array(f["c2w"])
        az = (math.degrees(math.atan2(c[0, 3], c[2, 3]) - a0) + 180) % 360 - 180
        if abs(az) > MAX_AZ:
            continue
        if sim is not None:
            s, R, t = sim["s"], np.array(sim["R"]), np.array(sim["t"])
            n = np.eye(4)
            n[:3, :3] = R @ c[:3, :3]
            n[:3, 3] = s * R @ c[:3, 3] + t
            c = n
        img = np.asarray(Image.open(work / f["file"]).convert("RGBA"), np.uint8)
        views.append((torch.from_numpy(img), torch.tensor(c, dtype=torch.float32)))
    return views


def cv_fill(z):
    import cv2
    m = np.isfinite(z)
    f = np.where(m, z, 1e6).astype(np.float32)
    f = cv2.erode(f, np.ones((7, 7), np.uint8))
    f[f > 1e5] = np.inf
    return f.astype(np.float64)


def main():
    steps = int(sys.argv[1])
    EXPR = [a.split(":") for a in sys.argv[2:]]
    OUT.mkdir(exist_ok=True)
    face = json.loads((HERE / os.environ.get("FACE_JSON", "face.json")).read_text(encoding="utf-8"))
    base = HERE / face.get("base", "bust_hi")
    g = read_ply(base / "gs.ply")
    meta = json.loads((base / "cameras.json").read_text(encoding="utf-8"))
    W, H, fx = meta["width"], meta["height"], meta["fx"]
    K = torch.tensor([[fx, 0, meta["cx"]], [0, fx, meta["cy"]], [0, 0, 1]], dtype=torch.float32, device=dev)
    c0 = np.array(meta["frames"][0]["c2w"])
    v0 = np.linalg.inv(c0)
    P = g["xyz"] @ v0[:3, :3].T + v0[:3, 3]
    u, v = P[:, 0] / P[:, 2] * fx + meta["cx"], P[:, 1] / P[:, 2] * fx + meta["cy"]
    op0 = 1 / (1 + np.exp(-g["op"]))
    zb = np.full((H // 2, W // 2), np.inf)
    ok = (op0 > 0.3) & (u >= 0) & (u < W) & (v >= 0) & (v < H)
    np.minimum.at(zb, (v[ok].astype(int) // 2, u[ok].astype(int) // 2), P[ok, 2])
    zb = cv_fill(zb)
    uu = np.clip(u.astype(int) // 2, 0, W // 2 - 1)
    vv = np.clip(v.astype(int) // 2, 0, H // 2 - 1)
    front = np.abs(P[:, 2] - zb[vv, uu]) < 0.04
    regs = regions(face)
    in_eye = np.zeros(len(u), bool)
    for cx, cy, rx, ry in regs:
        in_eye |= (np.hypot((u - cx) / rx, (v - cy) / ry) <= 1) & front
    idx = np.where(in_eye)[0]
    print("動かす粒", len(idx), "全体", len(u))

    # 普段は透明な粒: 目の面のすぐ後ろ（まぶたを下ろす時に使う）
    rng = np.random.default_rng(0)
    skin = face.get("skin", [0.62, 0.45, 0.36])
    ex_xyz, ex_rgb = [], []
    for cx, cy, rx, ry in regs:
        n = 4000
        t, r = rng.uniform(0, 2 * np.pi, n), np.sqrt(rng.uniform(0, 1, n))
        eu, ev = cx + rx * r * np.cos(t), cy + ry * r * np.sin(t)
        ez = zb[np.clip(ev.astype(int) // 2, 0, H // 2 - 1), np.clip(eu.astype(int) // 2, 0, W // 2 - 1)]
        m = np.isfinite(ez)
        cam = np.stack([(eu[m] - meta["cx"]) / fx * ez[m], (ev[m] - meta["cy"]) / fx * ez[m], ez[m]], 1)
        ex_xyz.append(cam @ c0[:3, :3].T + c0[:3, 3])
        ex_rgb.append(np.tile(skin, (m.sum(), 1)))
    ex_xyz, ex_rgb = np.concatenate(ex_xyz).astype(np.float32), np.concatenate(ex_rgb).astype(np.float32)
    nx = len(ex_xyz)
    k = g["sh"].shape[1]
    d = lambda a: torch.from_numpy(np.asarray(a).copy()).float().to(dev)
    means = torch.cat([d(g["xyz"]), d(ex_xyz)])
    quats = F.normalize(torch.cat([d(g["quat"]), torch.tensor([[1.0, 0, 0, 0]], device=dev).repeat(nx, 1)]), dim=1)
    scales = torch.cat([d(g["scale"]), torch.full((nx, 3), math.log(0.0012), device=dev)])
    ops = torch.cat([d(g["op"]), torch.full((nx,), -7.0, device=dev)])
    sh = torch.cat([d(g["sh"]), torch.zeros(nx, k, 3, device=dev)])
    sh[len(g["xyz"]):, 0] = (d(ex_rgb) - 0.5) / 0.28209479
    T = torch.from_numpy(np.r_[idx, len(g["xyz"]) + np.arange(nx)]).long().to(dev)
    n_t = len(T)
    E = len(EXPR)
    D = torch.nn.Parameter(torch.zeros(E, n_t, 3, device=dev))
    O = torch.nn.Parameter(torch.zeros(E, n_t, device=dev))
    C = torch.nn.Parameter(torch.zeros(E, n_t, 3, device=dev))
    S = torch.nn.Parameter(torch.zeros(E, n_t, device=dev))
    with torch.no_grad():
        O[:, len(idx):] = 3.0  # 足した粒は少し見える所から（-7 のままだと使われない）
    grow = (math.log(GROW_CAP) - scales[T].max(1).values)[None].expand(E, -1)

    def limit_scale():
        with torch.no_grad():
            S.data = torch.minimum(S.data, grow)

    opt = torch.optim.Adam([{"params": [D], "lr": 2.0e-4}, {"params": [O], "lr": 0.05}, {"params": [C], "lr": 0.02}, {"params": [S], "lr": 0.01}], eps=1e-15)
    sched = torch.optim.lr_scheduler.ExponentialLR(opt, 0.03 ** (1 / steps))
    tnp = means[T].cpu().numpy()
    nb = torch.from_numpy(cKDTree(tnp).query(tnp, k=7)[1][:, 1:]).long().to(dev)

    data = []
    for name, w, *blk in EXPR:
        sp = HERE / w / "sim3.json"
        sim = json.loads(sp.read_text()) if sp.exists() and not blk else None
        views = load_views(HERE / w, sim, int(blk[0]) if blk else 0)
        data.append(views)
        print(name, len(views), flush=True)
    # 元の絵（表情なし）も混ぜて、普段の見た目を崩さない
    base_views = load_views(base, None, 0)
    deg = int(math.sqrt(k)) - 1

    def render(wts, c2w, bg):
        m, o, s, c = means.clone(), ops.clone(), scales.clone(), sh.clone()
        wt = wts[:, None]
        m[T] = m[T] + (LIMIT * torch.tanh(D / LIMIT) * wt[..., None]).sum(0)
        o[T] = o[T] + (O * wt).sum(0)
        s[T] = s[T] + (S * wt).sum(0)[:, None]
        c[T, 0] = c[T, 0] + (C * wt[..., None]).sum(0)
        out, alpha, _ = rasterization(m, quats, torch.exp(s), torch.sigmoid(o), c, torch.linalg.inv(c2w)[None].to(dev), K[None], W, H,
                                      sh_degree=deg, backgrounds=bg[None], packed=False)
        return out[0], alpha[0, ..., 0], m

    t0 = time.time()
    for step in range(steps):
        e = int(rng.integers(E + 1)) - 1  # -1 = 表情なし
        wts = torch.zeros(E, device=dev)
        if e >= 0:
            wts[e] = 1
            img, c2w = data[e][int(rng.integers(len(data[e])))]
        else:
            img, c2w = base_views[int(rng.integers(len(base_views)))]
        bg = torch.rand(3, device=dev)
        out, alpha, m = render(wts, c2w, bg)
        with torch.no_grad():
            vm = torch.linalg.inv(c2w.to(dev))
            p = m[T] @ vm[:3, :3].T + vm[:3, 3]
            u_ = p[:, 0] / p[:, 2] * fx + meta["cx"]
            v_ = p[:, 1] / p[:, 2] * fx + meta["cy"]
            x0, x1 = int(u_.min().clamp(0, W - 2)) - 8, int(u_.max().clamp(1, W - 1)) + 8
            y0, y1 = int(v_.min().clamp(0, H - 2)) - 8, int(v_.max().clamp(1, H - 1)) + 8
            x0, y0 = max(x0, 0), max(y0, 0)
        gt = img[y0:y1, x0:x1].to(dev).float() / 255
        tgt = gt[..., :3] * gt[..., 3:] + bg * (1 - gt[..., 3:])
        loss = (out[y0:y1, x0:x1] - tgt).abs().mean()
        if e >= 0:
            de = D[e]
            loss = loss + 300 * (de[:, None] - de[nb]).pow(2).sum(-1).mean() + 4 * de.pow(2).sum(-1).mean()
            loss = loss + 0.002 * C[e].pow(2).sum(-1).mean() + 0.001 * S[e].pow(2).mean()
        opt.zero_grad(set_to_none=True)
        loss.backward()
        opt.step()
        limit_scale()
        sched.step()
        if step % 500 == 0 or step == steps - 1:
            print(step, e, round(loss.item(), 4), f"{time.time() - t0:.0f}s", flush=True)

    np.savez_compressed(OUT / "expr.npz", T=T.cpu().numpy(), D=(LIMIT * torch.tanh(D / LIMIT)).detach().cpu().numpy(),
                        O=O.detach().cpu().numpy(), C=C.detach().cpu().numpy(), S=S.detach().cpu().numpy(),
                        ex_xyz=ex_xyz, ex_rgb=ex_rgb, names=np.array([e[0] for e in EXPR]))
    # 確認: 正面・±20 度くらいで、表情なし・半分・全部
    views = [torch.tensor(np.array(meta["frames"][i]["c2w"]), dtype=torch.float32) for i in (0, 4, len(meta["frames"]) - 5)]
    cy = int(np.mean([r[1] for r in regs]))
    cx = int(np.mean([r[0] for r in regs]))
    rows = []
    with torch.no_grad():
        for e in range(-1, E):
            for a in ((1.0,) if e < 0 else (0.5, 1.0)):
                wts = torch.zeros(E, device=dev)
                if e >= 0:
                    wts[e] = a
                cells = []
                for c in views:
                    o, _, _ = render(wts, c, torch.ones(3, device=dev))
                    cells.append(o[cy - 90:cy + 90, cx - 200:cx + 200].clamp(0, 1).cpu().numpy())
                rows.append(np.hstack(cells))
    Image.fromarray((np.vstack(rows) * 255).astype(np.uint8)).save(OUT / "check.png")
    print("EXPR_DONE", time.time() - t0)


if __name__ == "__main__":
    main()
