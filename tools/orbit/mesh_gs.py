"""train_gs.py の gs.ply を、頂点色つきのメッシュ（.glb）にする。

    python tools/orbit/mesh_gs.py work/chara                       # → work/chara/mesh.glb
    python tools/orbit/mesh_gs.py work/chara --voxel 0.001

学習に使ったコマの視点から GS の色と深度を描き、TSDF で 1 つに統合する。
背景を抜いたマスクの外と、深度が急に変わる所（手前と奥の間に出る嘘の深度）は統合しない。
確認用のコマ（train_gs.py の --hold と同じ）は使わないので、比較に回せる。

座標は cameras.json のまま（Y-up、足元 y=0、高さ 1）。glTF も Y-up の右手系なのでそのまま書く。

依存: torch（CUDA）, gsplat, open3d, opencv, trimesh, numpy, pillow。
"""
import argparse
import json
import time
from pathlib import Path

import cv2
import numpy as np
import open3d as o3d
import open3d.core as o3c
import torch
import trimesh
from PIL import Image


def load_ply(path, device):
    with open(path, "rb") as fh:
        n, cols = 0, []
        while True:
            line = fh.readline().decode().strip()
            if line.startswith("element vertex"):
                n = int(line.split()[-1])
            elif line.startswith("property"):
                cols.append(line.split()[-1])
            elif line == "end_header":
                break
        data = np.fromfile(fh, "<f4", n * len(cols)).reshape(n, len(cols))
    col = lambda prefix: data[:, [i for i, c in enumerate(cols) if c.startswith(prefix)]]
    t = lambda a: torch.from_numpy(a.copy()).float().to(device)
    rest = col("f_rest_")
    sh = np.concatenate([col("f_dc_")[:, None], rest.reshape(n, 3, -1).transpose(0, 2, 1)], 1)
    return {"means": t(data[:, :3]), "colors": t(sh), "opacities": torch.sigmoid(t(col("opacity")[:, 0])),
            "scales": torch.exp(t(col("scale_"))), "quats": t(col("rot_"))}


def render_gs(gs, viewmat, K, W, H, bg=(1.0, 1.0, 1.0)):
    """[H, W, 3] の色、[H, W] の深度、[H, W] の alpha。"""
    from gsplat import rasterization

    sh_deg = int(gs["colors"].shape[1] ** 0.5) - 1
    bg = torch.tensor(bg, device=viewmat.device)
    with torch.no_grad():
        out, alpha, _ = rasterization(gs["means"], gs["quats"], gs["scales"], gs["opacities"], gs["colors"],
                                      viewmat[None], K[None], W, H, sh_degree=sh_deg, backgrounds=bg[None],
                                      render_mode="RGB+ED", packed=False)
    return out[0, ..., :3], out[0, ..., 3], alpha[0, ..., 0]


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("work")
    ap.add_argument("--ply", default=None, help="既定は <work>/gs.ply")
    ap.add_argument("--out", default=None, help="既定は <work>/mesh.glb")
    ap.add_argument("--voxel", type=float, default=0.002, help="TSDF のボクセル（高さ 1 の座標で）")
    ap.add_argument("--trunc", type=float, default=5.0, help="TSDF の打ち切り距離（ボクセルの何倍か）")
    ap.add_argument("--hold", type=int, default=8, help="train_gs.py の --hold と同じ値にする")
    ap.add_argument("--edge", type=float, default=0.02, help="近傍でこれ以上深度が変わる所は統合しない")
    ap.add_argument("--min-weight", type=float, default=3.0, help="これ未満のコマにしか写らない所は面にしない")
    ap.add_argument("--min-part", type=float, default=0.005, help="一番大きい塊に対してこれ未満の塊は捨てる")
    args = ap.parse_args()

    t0 = time.time()
    dev = torch.device("cuda")
    work = Path(args.work)
    meta = json.loads((work / "cameras.json").read_text())
    W, H = meta["width"], meta["height"]
    gs = load_ply(Path(args.ply) if args.ply else work / "gs.ply", dev)
    K = torch.tensor([[meta["fx"], 0, meta["cx"]], [0, meta["fy"], meta["cy"]], [0, 0, 1]],
                     dtype=torch.float32, device=dev)
    n_img = len(meta["frames"])
    test = set(range(0, n_img, args.hold)[1:]) if args.hold else set()

    # ScalableTSDFVolume（旧 API）は open3d 0.20 だと何も統合しなかったので、新しい API を使う
    F32 = o3c.Dtype.Float32
    vbg = o3d.t.geometry.VoxelBlockGrid(("tsdf", "weight", "color"), (F32, F32, F32), ((1), (1), (3)),
                                        args.voxel, 16, 60000, o3c.Device("CPU:0"))
    # Open3D の主点は画素の中心が整数、COLMAP は 0.5 ずれる
    intr = o3c.Tensor([[meta["fx"], 0, meta["cx"] - 0.5], [0, meta["fy"], meta["cy"] - 0.5], [0, 0, 1]], o3c.Dtype.Float64)
    erode = np.ones((max(W // 272, 1) * 2 + 1,) * 2, np.uint8)
    for i, fr in enumerate(meta["frames"]):
        if i in test:
            continue
        w2c = np.linalg.inv(np.array(fr["c2w"], np.float64))
        rgb, depth, alpha = render_gs(gs, torch.tensor(w2c, dtype=torch.float32, device=dev), K, W, H)
        rgb = (rgb.clamp(0, 1).cpu().numpy() * 255).astype(np.uint8)
        depth = depth.cpu().numpy().astype(np.float32)
        gt = np.asarray(Image.open(work / fr["file"]).convert("RGBA").getchannel("A"))
        mask = cv2.erode(((alpha.cpu().numpy() > 0.5) & (gt > 127)).astype(np.uint8), erode) > 0
        k3 = np.ones((3, 3), np.uint8)
        mask &= (cv2.dilate(depth, k3) - cv2.erode(depth, k3)) < args.edge
        d = o3d.t.geometry.Image(o3c.Tensor(np.where(mask, depth, 0).astype(np.float32)))
        c = o3d.t.geometry.Image(o3c.Tensor(rgb.astype(np.float32) / 255))
        ext = o3c.Tensor(w2c, o3c.Dtype.Float64)
        blocks = vbg.compute_unique_block_coordinates(d, intr, ext, 1.0, 100.0, args.trunc)
        vbg.integrate(blocks, d, c, intr, intr, ext, 1.0, 100.0, args.trunc)
    print(f"統合 {n_img - len(test)} コマ、{time.time() - t0:.0f}s", flush=True)

    mesh = vbg.extract_triangle_mesh(weight_threshold=args.min_weight).to_legacy()
    ids, sizes, _ = mesh.cluster_connected_triangles()
    ids, sizes = np.asarray(ids), np.asarray(sizes)
    mesh.remove_triangles_by_mask(sizes[ids] < sizes.max() * args.min_part)
    mesh.remove_unreferenced_vertices()
    mesh.compute_vertex_normals()

    v = np.asarray(mesh.vertices)
    f = np.asarray(mesh.triangles)
    c = (np.asarray(mesh.vertex_colors) * 255).round().astype(np.uint8)
    out = Path(args.out) if args.out else work / "mesh.glb"
    tm = trimesh.Trimesh(v, f, vertex_normals=np.asarray(mesh.vertex_normals), vertex_colors=c, process=False)
    tm.export(out)
    print(f"{out}  頂点 {len(v)}  面 {len(f)}  塊 {int((sizes >= sizes.max() * args.min_part).sum())}"
          f"（捨てた塊 {int((sizes < sizes.max() * args.min_part).sum())}）  {out.stat().st_size / 1e6:.1f} MB  "
          f"範囲 {np.round(v.min(0), 3).tolist()} .. {np.round(v.max(0), 3).tolist()}  {time.time() - t0:.0f}s")


if __name__ == "__main__":
    main()
