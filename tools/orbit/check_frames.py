"""学習した GS をすべてのコマのカメラで描き、コマごとの PSNR（白背景）を出す。向きを取り違えたコマを見つける。

    python tools/orbit/check_frames.py work/chara                 # work/chara/gs.ply
    python tools/orbit/check_frames.py work/chara --below 18      # 18 dB 未満のコマを --drop の形で出す

COLMAP は模様の少ない所（黒い甲冑の背中など）で、背中のコマを横向きとして登録することがある。
登録数・再投影誤差では分からないが、そのコマだけ PSNR が 10〜17 dB と低くなる。
外したコマを train_gs.py --drop に渡して学習し直す（2026-11-16 侍: 確認用のコマの PSNR 17.1 → 22.2 dB）。
nightsim-gsplat 環境で動かす。
"""
import argparse
import json
import math
from pathlib import Path

import numpy as np
import torch
from gsplat import rasterization
from PIL import Image


def read_ply(path):
    raw = open(path, "rb").read()
    end = raw.index(b"end_header\n") + len(b"end_header\n")
    cols = [l.split()[2].decode() for l in raw[:end].splitlines() if l.startswith(b"property")]
    a = np.frombuffer(raw, "<f4", offset=end).reshape(-1, len(cols))
    c = {n: a[:, i] for i, n in enumerate(cols)}
    rest = sorted((n for n in cols if n.startswith("f_rest")), key=lambda s: int(s[7:]))
    n, k = len(a), len(rest) // 3
    sh = np.concatenate([np.stack([c[f"f_dc_{i}"] for i in range(3)], 1)[:, None],
                         np.stack([c[r] for r in rest], 1).reshape(n, 3, k).transpose(0, 2, 1)], 1)
    return dict(xyz=np.stack([c["x"], c["y"], c["z"]], 1), sh=sh, op=c["opacity"],
                scale=np.stack([c[f"scale_{i}"] for i in range(3)], 1), quat=np.stack([c[f"rot_{i}"] for i in range(4)], 1))


def ranges(nums):
    out, start = [], None
    for i, n in enumerate(nums):
        start = n if start is None else start
        if i + 1 == len(nums) or nums[i + 1] != n + 1:
            out.append(f"{start}-{n}" if n != start else f"{n}")
            start = None
    return ",".join(out)


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("work")
    ap.add_argument("--ply", default=None, help="既定は <work>/gs.ply")
    ap.add_argument("--below", type=float, default=18.0, help="これより低いコマを外す候補にする（dB）")
    args = ap.parse_args()
    work = Path(args.work)
    dev = torch.device("cuda")
    m = json.loads((work / "cameras.json").read_text())
    g = read_ply(Path(args.ply) if args.ply else work / "gs.ply")
    t = {k: torch.from_numpy(np.array(v)).to(dev) for k, v in g.items()}
    deg = int(math.sqrt(t["sh"].shape[1])) - 1
    W, H = m["width"], m["height"]
    K = torch.tensor([[m["fx"], 0, m["cx"]], [0, m["fy"], m["cy"]], [0, 0, 1]], dtype=torch.float32, device=dev)
    drop = set(m.get("auto_drop", []))
    low = []
    for fr in m["frames"]:
        n = int(Path(fr["file"]).stem)
        c2w = torch.tensor(fr["c2w"], dtype=torch.float32, device=dev)
        with torch.no_grad():
            img, _, _ = rasterization(t["xyz"], t["quat"], torch.exp(t["scale"]), torch.sigmoid(t["op"]), t["sh"],
                                      torch.linalg.inv(c2w)[None], K[None], W, H, sh_degree=deg,
                                      backgrounds=torch.ones(1, 3, device=dev), packed=False)
        gt = torch.from_numpy(np.array(Image.open(work / fr["file"]).convert("RGBA"))).to(dev).float() / 255
        tg = gt[..., :3] * gt[..., 3:] + (1 - gt[..., 3:])
        p = 10 * math.log10(1 / max(((img[0] - tg) ** 2).mean().item(), 1e-10))
        yaw = math.degrees(math.atan2(fr["c2w"][0][3], fr["c2w"][2][3]))
        flag = "外した" if n in drop else ("補った" if fr.get("interpolated") else "")
        print(f"{n:4d}  {p:5.1f} dB  方位 {yaw:7.1f}  {flag}")
        if p < args.below and n not in drop:
            low.append(n)
    print(f"{args.below} dB 未満のコマ: {ranges(low) or 'なし'}")
    if low:
        print(f"学習し直す例: python tools/orbit/train_gs.py {work} --drop {ranges(low)}")


if __name__ == "__main__":
    main()
