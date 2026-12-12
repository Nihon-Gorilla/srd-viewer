"""prepare.py の出力（cameras.json・points.npy・images/）から 3D Gaussian Splatting を学習して .ply を書く。

    python tools/orbit/train_gs.py work/chara                       # → work/chara/gs.ply
    python tools/orbit/train_gs.py work/chara --steps 15000 --sh 3
    python tools/orbit/train_gs.py work/chara --drop 55-88 --out work/chara/gs_drop.ply   # 重なった周回の片方を外す

書き出す .ply は元の 3DGS と同じ並び（x y z nx ny nz f_dc_* f_rest_* opacity scale_* rot_*）。
UnityGaussianSplatting（aras-p、MIT）の「Create Gaussian Splat Asset」でそのまま読める。

背景を抜いた RGBA で学習する。毎ステップ背景の色を変えて重ねるので、背景に溶けた
浮きゴミ（floater）が残りにくい。生成した動画はコマ同士で細部が少し食い違うので、
SSIM の比重は元の 3DGS より下げてある。

依存: torch（CUDA）, gsplat >= 1.0, numpy, pillow。nightsim の nightsim-gsplat 環境で動く想定。
"""
import argparse
import json
import math
import time
from pathlib import Path

import numpy as np
import torch
import torch.nn.functional as F
from PIL import Image

C0 = 0.28209479177387814


def load(work, device, drop=()):
    meta = json.loads((work / "cameras.json").read_text())
    imgs, c2ws = [], []
    for fr in meta["frames"]:
        if int(Path(fr["file"]).stem) in drop:
            continue
        a = np.asarray(Image.open(work / fr["file"]).convert("RGBA"), np.uint8)
        imgs.append(torch.from_numpy(a))
        c2ws.append(fr["c2w"])
    imgs = torch.stack(imgs).to(device)  # [N, H, W, 4] uint8
    c2w = torch.tensor(c2ws, dtype=torch.float32, device=device)
    K = torch.tensor([[meta["fx"], 0, meta["cx"]], [0, meta["fy"], meta["cy"]], [0, 0, 1]],
                     dtype=torch.float32, device=device)
    pts = np.load(work / "points.npy")
    return meta, imgs, c2w, K, pts


def knn_scale(xyz, k=3):
    d = []
    for i in range(0, len(xyz), 4096):
        dist = torch.cdist(xyz[i:i + 4096], xyz)
        d.append(dist.topk(k + 1, largest=False).values[:, 1:].mean(1))
    return torch.cat(d)


def init_params(pts, sh_deg, device, extent, n_random):
    pts = torch.from_numpy(pts).float().to(device)
    xyz, rgb = pts[:, :3], pts[:, 3:6]
    # 対象の範囲（高さ 1、中心 x=z=0）の外に飛んだ COLMAP の点は捨てる
    keep = (xyz[:, 1] > -0.1) & (xyz[:, 1] < 1.2) & (xyz[:, [0, 2]].norm(dim=1) < 0.8)
    xyz, rgb = xyz[keep], rgb[keep]
    if n_random:  # 疎な所（髪の内側など）を埋める乱数の点
        r = torch.rand(n_random, 3, device=device)
        rx = torch.stack([(r[:, 0] - 0.5) * 0.8, r[:, 1] * 1.05, (r[:, 2] - 0.5) * 0.8], 1)
        xyz = torch.cat([xyz, rx])
        rgb = torch.cat([rgb, torch.full_like(rx, 0.5)])
    n = len(xyz)
    scales = torch.log(knn_scale(xyz).clamp(1e-4, extent * 0.05)).unsqueeze(1).repeat(1, 3)
    quats = torch.zeros(n, 4, device=device)
    quats[:, 0] = 1
    k = (sh_deg + 1) ** 2
    sh = torch.zeros(n, k, 3, device=device)
    sh[:, 0] = (rgb - 0.5) / C0
    return torch.nn.ParameterDict({
        "means": torch.nn.Parameter(xyz),
        "scales": torch.nn.Parameter(scales),
        "quats": torch.nn.Parameter(quats),
        "opacities": torch.nn.Parameter(torch.logit(torch.full((n,), 0.1, device=device))),
        "sh0": torch.nn.Parameter(sh[:, :1].contiguous()),
        "shN": torch.nn.Parameter(sh[:, 1:].contiguous()),
    })


def ssim(a, b, win=11):
    """a, b: [B, 3, H, W]。ガウス窓の SSIM（fused-ssim を入れなくて済むように）。"""
    g = torch.exp(-((torch.arange(win, device=a.device) - win // 2) ** 2) / (2 * 1.5 ** 2))
    g = (g / g.sum()).float()
    w = (g[:, None] * g[None, :]).expand(3, 1, win, win)
    f = lambda x: F.conv2d(x, w, padding=win // 2, groups=3)
    mu_a, mu_b = f(a), f(b)
    va, vb, cov = f(a * a) - mu_a ** 2, f(b * b) - mu_b ** 2, f(a * b) - mu_a * mu_b
    c1, c2 = 0.01 ** 2, 0.03 ** 2
    s = ((2 * mu_a * mu_b + c1) * (2 * cov + c2)) / ((mu_a ** 2 + mu_b ** 2 + c1) * (va + vb + c2))
    return s.mean()


def write_ply(path, p):
    xyz = p["means"].detach().cpu().numpy()
    n = len(xyz)
    f_dc = p["sh0"].detach().squeeze(1).cpu().numpy()
    # 元の 3DGS は [N, 3, K-1] を平たくした並び
    f_rest = p["shN"].detach().transpose(1, 2).reshape(n, -1).cpu().numpy()
    op = p["opacities"].detach().cpu().numpy()[:, None]
    sc = p["scales"].detach().cpu().numpy()
    rot = F.normalize(p["quats"].detach(), dim=1).cpu().numpy()
    cols = ["x", "y", "z", "nx", "ny", "nz"] + [f"f_dc_{i}" for i in range(3)] + \
           [f"f_rest_{i}" for i in range(f_rest.shape[1])] + ["opacity"] + \
           [f"scale_{i}" for i in range(3)] + [f"rot_{i}" for i in range(4)]
    data = np.concatenate([xyz, np.zeros_like(xyz), f_dc, f_rest, op, sc, rot], 1).astype("<f4")
    head = "ply\nformat binary_little_endian 1.0\nelement vertex %d\n" % n + \
           "".join(f"property float {c}\n" for c in cols) + "end_header\n"
    with open(path, "wb") as fh:
        fh.write(head.encode())
        fh.write(data.tobytes())


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("work")
    ap.add_argument("--out", default=None, help="既定は <work>/gs.ply")
    ap.add_argument("--steps", type=int, default=10000)
    ap.add_argument("--sh", type=int, default=3, help="球面調和の次数（見る角度で変わる色）")
    ap.add_argument("--ssim", type=float, default=0.1)
    ap.add_argument("--random-points", type=int, default=20000)
    ap.add_argument("--hold", type=int, default=8, help="この間隔のコマを学習に使わず確認用にする（0 で全部使う）")
    ap.add_argument("--seed", type=int, default=0)
    ap.add_argument("--keep-overlap", action="store_true", help="prepare.py が外した重なった周回（auto_drop）も使う")
    ap.add_argument("--drop", default="", help="使わないコマ（1 始まり、例 55-88）。生成動画の重なった周回の片方を外す時に")
    args = ap.parse_args()

    from gsplat import rasterization
    from gsplat.strategy import DefaultStrategy

    torch.manual_seed(args.seed)
    dev = torch.device("cuda")
    work = Path(args.work)
    drop = set()
    for part in filter(None, args.drop.split(",")):
        a, _, b = part.partition("-")
        drop.update(range(int(a), int(b or a) + 1))
    if not args.keep_overlap:
        drop.update(json.loads((work / "cameras.json").read_text()).get("auto_drop", []))
    meta, imgs, c2w, K, pts = load(work, dev, drop)
    H, W = imgs.shape[1:3]
    n_img = len(imgs)
    test = list(range(0, n_img, args.hold))[1:] if args.hold else []
    train = [i for i in range(n_img) if i not in test]
    viewmats = torch.linalg.inv(c2w)
    extent = float((c2w[:, :3, 3] - c2w[:, :3, 3].mean(0)).norm(dim=1).max()) * 1.1

    params = init_params(pts, args.sh, dev, extent, args.random_points)
    lrs = {"means": 1.6e-4 * extent, "scales": 5e-3, "quats": 1e-3, "opacities": 5e-2,
           "sh0": 2.5e-3, "shN": 2.5e-3 / 20}
    opts = {k: torch.optim.Adam([params[k]], lr=lr, eps=1e-15) for k, lr in lrs.items()}
    sched = torch.optim.lr_scheduler.ExponentialLR(opts["means"], gamma=0.01 ** (1.0 / args.steps))
    strategy = DefaultStrategy(refine_start_iter=500, refine_stop_iter=int(args.steps * 0.6),
                               reset_every=3000, refine_every=100, verbose=False)
    strategy.check_sanity(params, opts)
    state = strategy.initialize_state(scene_scale=extent)
    print(f"{n_img} コマ（学習 {len(train)}・確認 {len(test)}）、{W}x{H}、初期 {len(params['means'])} 点、"
          f"範囲 {extent:.2f}")

    def render(i, sh_deg, bg):
        colors = torch.cat([params["sh0"], params["shN"]], 1)
        out, alpha, info = rasterization(
            params["means"], F.normalize(params["quats"], dim=1), torch.exp(params["scales"]),
            torch.sigmoid(params["opacities"]), colors, viewmats[i:i + 1], K[None], W, H,
            sh_degree=sh_deg, backgrounds=bg[None], packed=False)
        return out[0], alpha[0], info

    t0 = time.time()
    for step in range(args.steps):
        i = train[np.random.randint(len(train))]
        sh_deg = min(step // 1000, args.sh)
        bg = torch.rand(3, device=dev)
        gt = imgs[i].float() / 255
        target = gt[..., :3] * gt[..., 3:] + bg * (1 - gt[..., 3:])
        img, alpha, info = render(i, sh_deg, bg)
        strategy.step_pre_backward(params, opts, state, step, info)
        l1 = (img - target).abs().mean()
        loss = (1 - args.ssim) * l1 + args.ssim * (1 - ssim(img.permute(2, 0, 1)[None], target.permute(2, 0, 1)[None]))
        loss = loss + 0.05 * (alpha[..., 0] - gt[..., 3]).abs().mean()  # 輪郭の外に色を置かない
        loss.backward()
        for o in opts.values():
            o.step()
            o.zero_grad(set_to_none=True)
        sched.step()
        strategy.step_post_backward(params, opts, state, step, info, packed=False)
        if step % 1000 == 0 or step == args.steps - 1:
            print(f"{step:6d}  loss {loss.item():.4f}  点 {len(params['means'])}  {time.time() - t0:.0f}s", flush=True)

    if test:
        with torch.no_grad():
            ps = []
            for i in test:
                img, _, _ = render(i, args.sh, torch.ones(3, device=dev))
                gt = imgs[i].float() / 255
                target = gt[..., :3] * gt[..., 3:] + (1 - gt[..., 3:])
                mse = ((img - target) ** 2).mean().item()
                ps.append(10 * math.log10(1 / max(mse, 1e-10)))
                if i == test[0]:
                    Image.fromarray((torch.cat([img, target], 1).clamp(0, 1).cpu().numpy() * 255).astype(np.uint8)) \
                        .save(Path(args.out).with_suffix(".png") if args.out else work / "check.png")
        print(f"確認用のコマの PSNR {np.mean(ps):.2f} dB（白背景、左 = 学習結果・右 = 動画。{work / 'check.png'}）")

    out = Path(args.out) if args.out else work / "gs.ply"
    write_ply(out, params)
    print(f"{out}  {len(params['means'])} 点  {time.time() - t0:.0f}s")


if __name__ == "__main__":
    main()
