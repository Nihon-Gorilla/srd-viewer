"""画像 → 3D で作ったモデルに、周回動画のコマ（全周）と元画像を投影してテクスチャを作り直す。

project_front.py の全周版。正面は元画像（高解像度）、横・後ろ・上下は周回動画のコマの色を使い、
どのコマにも写っていない所だけ元のモデルの色を残す。

    python project_views.py model.glb work/chara out.glb --image input.png --debug out_debug

work/chara は tools/orbit/prepare.py の出力（cameras.json と images/ の RGBA のコマ）。

やること:
1. モデルを周回のカメラの座標（Y-up・足元 y=0・高さ 1）に置く。大きさ・向き・位置（7 つ）を、
   何枚かのコマのシルエットと重なるように合わせる（正面・背面の取り違えは色の近さで決める）
2. UV を作り直し（xatlas）、テクスチャの各画素について、見えているコマのうち一番まっすぐ見ているものを
   重く（向きの 4 乗）して色を混ぜる。補間したカメラ（interpolated）のコマは使わない
3. --image があれば、正面は元画像（project_front.py と同じ合わせ方）で上書きする
4. 新しいテクスチャ付きの glb を書く

依存: project_front.py と同じ（numpy, scipy, pillow, open3d, xatlas）
"""
import argparse
import io
import json
import time
from pathlib import Path

import numpy as np
import open3d as o3d
import xatlas
from PIL import Image
from scipy import ndimage, optimize

from project_front import (bilinear, dilate_texture, fit_camera, load_input, load_model, rasterize_uv,
                           write_glb)

print = __import__("functools").partial(print, flush=True)  # 途中経過をすぐ出す
FIT_SCALE = 0.25  # シルエット合わせの画像の縮小率


class ViewCam:
    """cameras.json の 1 コマ（OpenCV: x 右、y 下、z 前）。"""

    def __init__(self, cams, frame, image):
        self.fx, self.fy, self.cx, self.cy = cams["fx"], cams["fy"], cams["cx"], cams["cy"]
        self.w, self.h = cams["width"], cams["height"]
        c2w = np.array(frame["c2w"], np.float64)
        self.R = c2w[:3, :3]  # 列 = カメラの x, y, z 軸（world）
        self.c = c2w[:3, 3]
        self.rgb = image[..., :3]
        self.alpha = image[..., 3] if image.shape[2] == 4 else np.ones(image.shape[:2], np.float32)
        self.mask = self.alpha > 0.5

    def project(self, p, scale=1.0):
        q = (p - self.c) @ self.R
        z = q[:, 2]
        zs = np.where(np.abs(z) < 1e-9, 1e-9, z)
        return (self.fx * q[:, 0] / zs + self.cx) * scale, (self.fy * q[:, 1] / zs + self.cy) * scale, z

    def rays(self):
        j, i = np.meshgrid(np.arange(self.w) + 0.5, np.arange(self.h) + 0.5)
        d = np.stack([(j - self.cx) / self.fx, (i - self.cy) / self.fy, np.ones_like(j)], -1) @ self.R.T
        d /= np.linalg.norm(d, axis=-1, keepdims=True)
        o = np.broadcast_to(self.c, d.shape)
        return np.concatenate([o, d], -1).astype(np.float32)


def load_views(work, step, use_interp=False):
    cams = json.loads((work / "cameras.json").read_text(encoding="utf-8"))
    frames = [f for f in cams["frames"] if use_interp or not f.get("interpolated")]
    views = []
    for f in frames[::step]:
        img = np.asarray(Image.open(work / f["file"]).convert("RGBA"), np.float32) / 255
        if img.shape[1] != cams["width"]:
            raise RuntimeError(f"{f['file']} の幅 {img.shape[1]} がカメラの幅 {cams['width']} と違います")
        views.append(ViewCam(cams, f, img))
    return views


def rot(yaw, pitch, roll):
    cy, sy, cp, sp, cr, sr = np.cos(yaw), np.sin(yaw), np.cos(pitch), np.sin(pitch), np.cos(roll), np.sin(roll)
    ry = np.array([[cy, 0, sy], [0, 1, 0], [-sy, 0, cy]])
    rx = np.array([[1, 0, 0], [0, cp, -sp], [0, sp, cp]])
    rz = np.array([[cr, -sr, 0], [sr, cr, 0], [0, 0, 1]])
    return ry @ rx @ rz


def to_world(pos, params, base):
    """params = (yaw, pitch, roll, log 倍率, tx, ty, tz)。base = (中心, 倍率)。足元・中心を合わせた所からのずれ。"""
    yaw, pitch, roll, ls, tx, ty, tz = params
    center, s0 = base
    return ((pos - center) @ rot(yaw, pitch, roll).T) * (s0 * np.exp(ls)) + np.array([tx, ty, tz])


def fit_to_views(pos, cols, views, n_fit=8):
    """モデルを周回のカメラの座標に合わせる。シルエットの IoU（何枚かの平均）を最大にする。"""
    sub = pos[:: max(1, len(pos) // 150_000)]
    subc = cols[:: max(1, len(pos) // 150_000)]
    lo, hi = sub.min(0), sub.max(0)
    center = np.array([(lo[0] + hi[0]) / 2, lo[1], (lo[2] + hi[2]) / 2])  # 足元の中心
    s0 = 1.0 / max(hi[1] - lo[1], 1e-9)  # 高さ 1 に
    base = (center, s0)
    pick = [views[i] for i in np.linspace(0, len(views) - 1, n_fit).astype(int)]
    small = []
    for v in pick:
        h, w = int(v.h * FIT_SCALE), int(v.w * FIT_SCALE)
        m = np.asarray(Image.fromarray(v.mask.astype(np.uint8) * 255).resize((w, h))) > 127
        im = np.asarray(Image.fromarray((v.rgb * 255).astype(np.uint8)).resize((w, h)), np.float32) / 255
        small.append((m, im))

    def sil_of(v, p, m_shape, cols_=None):
        x, y, z = v.project(p, FIT_SCALE)
        h, w = m_shape
        ok = (z > 0) & (x >= 0) & (x < w) & (y >= 0) & (y < h)
        xi, yi = x[ok].astype(int), y[ok].astype(int)
        sil = np.zeros((h, w), bool)
        sil[yi, xi] = True
        sil = ndimage.binary_closing(sil, iterations=1)
        if cols_ is None:
            return sil
        img = np.zeros((h, w, 3), np.float32)
        order = np.argsort(-z[ok])
        img[yi[order], xi[order]] = cols_[ok][order]
        return sil, img

    def iou(params):
        p = to_world(sub, params, base)
        acc = 0.0
        for v, (m, _) in zip(pick, small):
            s = sil_of(v, p, m.shape)
            acc += (s & m).sum() / max((s | m).sum(), 1)
        return acc / len(pick)

    def color_err(params):
        p = to_world(sub, params, base)
        e = []
        for v, (m, im) in zip(pick, small):
            s, img = sil_of(v, p, m.shape, subc)
            k = s & m
            if k.any():
                e.append(np.abs(img[k] - im[k]).mean())
        return float(np.mean(e)) if e else 1.0

    grid = sorted(((iou([y, 0, 0, 0, 0, 0, 0]), y) for y in np.radians(np.arange(0, 360, 15))), reverse=True)
    cands = []
    for _, y in grid[:4]:
        x0 = np.array([y, 0, 0, 0, 0, 0, 0], float)
        simplex = x0 + np.vstack([np.zeros(7), np.diag([0.12, 0.06, 0.06, 0.05, 0.02, 0.02, 0.02])])
        r = optimize.minimize(lambda q: -iou(q), x0, method="Nelder-Mead",
                              options={"maxiter": 700, "xatol": 1e-4, "fatol": 1e-5, "initial_simplex": simplex})
        cands.append((-r.fun, r.x))
    best = max(s for s, _ in cands)
    cands = [(s, p, color_err(p)) for s, p in cands if s > best - 0.03]
    s, p, err = min(cands, key=lambda t: t[2])
    return p, base, s, err


def fit_view_2d(v, depth):
    """1 コマごとの残りのずれ（モデルの形と動画の違い）を、画面の中の平行移動・拡大・回転で合わせる。

    モデルのシルエット（depth の当たった所）をずらしてコマのシルエットと重ねる。戻り値は
    モデルの投影位置 (x, y) → コマの位置 への変換の (tx, ty, 拡大の log, 回転)。"""
    k = 0.5
    h, w = int(v.h * k), int(v.w * k)
    sil = np.asarray(Image.fromarray(np.isfinite(depth).astype(np.uint8) * 255).resize((w, h))) > 127
    m = np.asarray(Image.fromarray(v.mask.astype(np.uint8) * 255).resize((w, h))) > 127
    ys, xs = np.nonzero(sil)
    if len(xs) < 50:
        return np.zeros(4)
    cx, cy = v.cx * k, v.cy * k

    def warp(q):
        tx, ty, ls, r = q
        c, sn = np.cos(r) * np.exp(ls), np.sin(r) * np.exp(ls)
        X = c * (xs - cx) - sn * (ys - cy) + cx + tx * k
        Y = sn * (xs - cx) + c * (ys - cy) + cy + ty * k
        return X, Y

    def cost(q):
        X, Y = warp(q)
        ok = (X >= 0) & (X < w) & (Y >= 0) & (Y < h)
        out = np.zeros((h, w), bool)
        out[Y[ok].astype(int), X[ok].astype(int)] = True
        out = ndimage.binary_closing(out, iterations=1)
        return -(out & m).sum() / max((out | m).sum(), 1)

    x0 = np.zeros(4)
    simplex = x0 + np.vstack([np.zeros(4), np.diag([4.0, 4.0, 0.02, 0.02])])
    r = optimize.minimize(cost, x0, method="Nelder-Mead", options={"maxiter": 300, "initial_simplex": simplex})
    q = r.x if -r.fun > -cost(x0) + 0.005 else x0  # はっきり良くなる時だけ
    q[:2] = np.clip(q[:2], -30, 30)  # 大きすぎる補正はしない（コマの画素で）
    return q


def apply_2d(v, q, x, y):
    tx, ty, ls, r = q
    c, sn = np.cos(r) * np.exp(ls), np.sin(r) * np.exp(ls)
    return (c * (x - v.cx) - sn * (y - v.cy) + v.cx + tx, sn * (x - v.cx) + c * (y - v.cy) + v.cy + ty)


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("model", type=Path, help="ComfyUI が書いた .glb（頂点色かテクスチャ）")
    ap.add_argument("work", type=Path, help="prepare.py の出力（cameras.json と images/）")
    ap.add_argument("out", type=Path, help="書き出す .glb")
    ap.add_argument("--image", type=Path, default=None, help="3D にした元画像。正面はこれの色を使う（高解像度）")
    ap.add_argument("--fov", type=float, default=49.13, help="元画像の水平画角 [度]")
    ap.add_argument("--bg-tol", type=float, default=0.08)
    ap.add_argument("--step", type=int, default=3, help="何コマおきに使うか（既定 3）")
    ap.add_argument("--texture", type=int, default=4096)
    ap.add_argument("--blend", type=float, nargs=2, default=[0.15, 0.45], metavar=("LO", "HI"),
                    help="面の向き cos がこの範囲で、コマの色の重みが 0 → 1")
    ap.add_argument("--power", type=float, default=4.0, help="一番まっすぐ見ているコマを重くする強さ")
    ap.add_argument("--depth-tol", type=float, default=0.006, help="見えているかの判定の奥行きの許し（高さ 1 に対して）")
    ap.add_argument("--faces", type=int, default=0, help="この三角形数まで間引く（既定 0 = 間引かない）")
    ap.add_argument("--no-view-fix", action="store_true", help="コマごとの残りのずれ（画面の中のずれ）を直さない")
    ap.add_argument("--keep-world", action="store_true",
                    help="周回のカメラの座標（高さ 1、足元 y=0）のまま書き出す。既定はモデルの元の座標に戻す")
    ap.add_argument("--png", action="store_true")
    ap.add_argument("--debug", type=Path, default=None)
    a = ap.parse_args()
    t0 = time.time()

    pos, cols, tri = load_model(a.model)
    print(f"モデル: 頂点 {len(pos):,} / 三角形 {len(tri):,}")
    if a.faces and len(tri) > a.faces:
        m = o3d.geometry.TriangleMesh(o3d.utility.Vector3dVector(pos), o3d.utility.Vector3iVector(tri.astype(np.int32)))
        m.vertex_colors = o3d.utility.Vector3dVector(np.clip(cols, 0, 1).astype(np.float64))
        m = m.simplify_quadric_decimation(target_number_of_triangles=a.faces)
        m.remove_unreferenced_vertices()
        pos, cols = np.asarray(m.vertices), np.asarray(m.vertex_colors, np.float32)
        tri = np.asarray(m.triangles).astype(np.int64)
        print(f"間引き: 三角形 {len(tri):,}")

    views = load_views(a.work, a.step)
    print(f"コマ: {len(views)} 枚（{a.step} コマおき、補間したカメラは除く）")
    params, base, iou, cerr = fit_to_views(pos, cols, views)
    print(f"位置合わせ: シルエットの IoU {iou:.3f}、色の差 {cerr:.3f}、向き {np.degrees(params[:3]).round(1)}°、"
          f"倍率 {np.exp(params[3]):.3f}（{time.time() - t0:.0f} 秒）")
    if iou < 0.75:
        print("注意: シルエットの重なりが低い（モデルの形とコマが合っていない）")
    wpos = to_world(pos, params, base)

    print("UV 展開（xatlas）…")
    vmap, tri2, uv = xatlas.parametrize(pos.astype(np.float32), tri.astype(np.uint32))
    pos2, wpos2, cols2 = pos[vmap], wpos[vmap], cols[vmap]
    tri2 = tri2.astype(np.int64)
    fn = np.cross(wpos2[tri2[:, 1]] - wpos2[tri2[:, 0]], wpos2[tri2[:, 2]] - wpos2[tri2[:, 0]])
    vn = np.zeros_like(wpos2)
    for k in range(3):
        np.add.at(vn, tri2[:, k], fn)
    vn /= np.linalg.norm(vn, axis=1, keepdims=True) + 1e-12
    print(f"UV: 頂点 {len(pos2):,}（{time.time() - t0:.0f} 秒）")

    size = a.texture
    tid, bary = rasterize_uv(uv, tri2, size)
    filled = tid >= 0
    ti, bw = tid[filled], bary[filled]
    p3 = (wpos2[tri2[ti]] * bw[..., None]).sum(1)
    n3 = (vn[tri2[ti]] * bw[..., None]).sum(1)
    n3 /= np.linalg.norm(n3, axis=1, keepdims=True) + 1e-12
    base_col = (cols2[tri2[ti]] * bw[..., None]).sum(1)

    # 周回のコマの色
    scene = o3d.t.geometry.RaycastingScene()
    scene.add_triangles(o3d.core.Tensor(wpos.astype(np.float32)), o3d.core.Tensor(tri.astype(np.uint32)))
    lo, hi = a.blend
    acc = np.zeros((len(p3), 3), np.float32)
    wsum = np.zeros(len(p3), np.float32)
    wmax = np.zeros(len(p3), np.float32)
    shift = []
    for k, v in enumerate(views):
        depth = scene.cast_rays(o3d.core.Tensor(v.rays()))["t_hit"].numpy()
        x, y, z = v.project(p3)
        inimg = (z > 0) & (x >= 0) & (x < v.w) & (y >= 0) & (y < v.h)
        xi, yi = np.clip(x.astype(int), 0, v.w - 1), np.clip(y.astype(int), 0, v.h - 1)
        dist = np.linalg.norm(p3 - v.c, axis=1)
        q = np.zeros(4) if a.no_view_fix else fit_view_2d(v, depth)
        shift.append(q)
        x, y = apply_2d(v, q, x, y)  # 色はコマのずれを直した位置から取る（見えるかの判定は直す前の位置で）
        mx, my = np.clip(x.astype(int), 0, v.w - 1), np.clip(y.astype(int), 0, v.h - 1)
        inimg &= (x >= 0) & (x < v.w) & (y >= 0) & (y < v.h)
        vis = inimg & (dist <= depth[yi, xi] + a.depth_tol) & v.mask[my, mx]
        facing = np.abs((n3 * (v.c - p3)).sum(1)) / dist  # 面の裏表がそろっていないモデルもある（見えるかは奥行きで判定済み）
        w = np.clip((facing - lo) / (hi - lo), 0, 1) * vis
        edge = ndimage.distance_transform_edt(v.mask)  # シルエットの縁は背景が混じるので弱める
        w *= np.clip(edge[my, mx] / 2.0, 0, 1)
        sel = w > 0
        if not sel.any():
            continue
        c = bilinear(v.rgb, x[sel], y[sel])
        wp = w[sel] ** a.power
        acc[sel] += c * wp[:, None]
        wsum[sel] += wp
        wmax[sel] = np.maximum(wmax[sel], w[sel])
        if (k + 1) % 10 == 0:
            print(f"  コマ {k + 1}/{len(views)}（{time.time() - t0:.0f} 秒）")
    if shift and not a.no_view_fix:
        sh = np.array(shift)
        print(f"コマごとのずれの補正: 平行移動 {np.median(np.hypot(sh[:, 0], sh[:, 1])):.1f} px（中央値）、"
              f"拡大 {np.median(np.abs(np.exp(sh[:, 2]) - 1)) * 100:.1f}%、回転 {np.degrees(np.median(np.abs(sh[:, 3]))):.2f}°")
    have = wsum > 0
    views_col = np.where(have[:, None], acc / np.maximum(wsum, 1e-12)[:, None], base_col)
    color = base_col * (1 - wmax[:, None]) + views_col * wmax[:, None]
    print(f"コマの色を使った割合 {np.mean(wmax > 0.5):.1%}")

    # 正面は元画像（高解像度）
    if a.image:
        crop, mask = load_input(a.image, a.bg_tol)
        cam, fiou, ferr = fit_camera(pos, cols, mask, crop, a.fov)
        print(f"元画像の合わせ: IoU {fiou:.3f}、色の差 {ferr:.3f}")
        fs = o3d.t.geometry.RaycastingScene()
        fs.add_triangles(o3d.core.Tensor(pos.astype(np.float32)), o3d.core.Tensor(tri.astype(np.uint32)))
        rays, _ = cam.rays()
        depth = fs.cast_rays(o3d.core.Tensor(rays))["t_hit"].numpy()
        q3 = (pos2[tri2[ti]] * bw[..., None]).sum(1)  # モデルの座標
        fn0 = np.cross(pos2[tri2[:, 1]] - pos2[tri2[:, 0]], pos2[tri2[:, 2]] - pos2[tri2[:, 0]])
        vn0 = np.zeros_like(pos2)
        for k in range(3):
            np.add.at(vn0, tri2[:, k], fn0)
        vn0 /= np.linalg.norm(vn0, axis=1, keepdims=True) + 1e-12
        m3 = (vn0[tri2[ti]] * bw[..., None]).sum(1)
        m3 /= np.linalg.norm(m3, axis=1, keepdims=True) + 1e-12
        x, y, z = cam.project(q3)
        s = cam.size
        inimg = (x >= 0) & (x < s) & (y >= 0) & (y < s) & (z > 0)
        xi, yi = np.clip(x.astype(int), 0, s - 1), np.clip(y.astype(int), 0, s - 1)
        dist = np.linalg.norm(q3 - cam.c, axis=1)
        vis = inimg & (dist <= depth[yi, xi] + a.depth_tol / s0_of(base, params)) & mask[yi, xi]
        facing = np.abs((m3 * (cam.c - q3)).sum(1)) / dist
        wf = np.clip((facing - 0.35) / (0.7 - 0.35), 0, 1) * vis  # まっすぐ見ている所だけ（横はコマに任せる）
        wf *= np.clip(ndimage.distance_transform_edt(mask)[yi, xi] / 3.0, 0, 1)
        color = color * (1 - wf[:, None]) + bilinear(crop, x, y) * wf[:, None]
        print(f"元画像の色を使った割合 {np.mean(wf > 0.5):.1%}")

    tex = np.zeros((size, size, 3), np.float32)
    tex[filled] = color
    tex = dilate_texture(tex, filled, 8)
    enc = io.BytesIO()
    tex_img = Image.fromarray((np.clip(tex, 0, 1) * 255).astype(np.uint8))
    if a.png:
        tex_img.save(enc, "PNG")
    else:
        tex_img.save(enc, "JPEG", quality=93, subsampling=0)
    out_pos = wpos2 if a.keep_world else pos2
    out_n = vn if a.keep_world else (vn @ rot(*params[:3]))  # world → モデルの向きに戻す
    a.out.parent.mkdir(parents=True, exist_ok=True)
    write_glb(a.out, out_pos, out_n, uv, tri2, enc.getvalue(), "image/png" if a.png else "image/jpeg")
    print(f"書き出し: {a.out}（{time.time() - t0:.0f} 秒）")

    if a.debug:
        a.debug.mkdir(parents=True, exist_ok=True)
        tiles = []
        for v in [views[i] for i in np.linspace(0, len(views) - 1, 6).astype(int)]:
            depth = scene.cast_rays(o3d.core.Tensor(v.rays()))["t_hit"].numpy()
            sil = np.isfinite(depth)
            over = v.rgb * 0.7 + 0.3
            over[sil & ~v.mask] = [1, 0, 0]
            over[v.mask & ~sil] = [0, 0, 1]
            tiles.append(over)
        Image.fromarray((np.hstack(tiles) * 255).astype(np.uint8)).save(a.debug / "views_fit.png")
        wt = np.zeros((size, size), np.float32)
        wt[filled] = wmax
        Image.fromarray((wt * 255).astype(np.uint8)).resize((1024, 1024)).save(a.debug / "views_weight.png")
        Image.fromarray((np.clip(tex, 0, 1) * 255).astype(np.uint8)).resize((1024, 1024)).save(a.debug / "texture.png")
        print(f"確認用: {a.debug}（views_fit の赤 = モデルだけ、青 = コマだけ）")


def s0_of(base, params):
    """モデルの単位 → 周回の座標（高さ 1）の倍率。"""
    return base[1] * np.exp(params[3])


if __name__ == "__main__":
    main()
