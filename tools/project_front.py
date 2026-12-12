"""画像 → 3D で作ったモデルに、元画像を正面から投影してテクスチャを作り直す。

TRELLIS.2 / Pixal3D の色はボクセルから焼くので、顔の目のような細い線が潰れる。
元画像と同じ向きから見える面は元画像の色をそのまま使い、見えない面（横・後ろ・隠れた所）は
元のモデルの色（頂点色かテクスチャ）を使う。境目は面の向きでなじませる。

    python project_front.py model.glb input.png out.glb
    python project_front.py model.glb input.png out.glb --texture 4096 --fov 49.13 --debug out_debug

やること:
1. 元画像の背景（白・単色）を抜いてシルエットを作る
2. モデルの頂点を投影したシルエットが元画像と重なるように、カメラの向き・距離・位置を合わせる
   （正面・背面はシルエットが同じなので、色の近さで決める）
3. UV を作り直し（xatlas）、テクスチャの各画素について、見える所は元画像、見えない所は元の色
4. 新しいテクスチャ付きの glb を書く（頂点色は使わない）

依存: numpy, scipy, pillow, open3d, xatlas
"""
import argparse
import io
import json
import struct
import time
from pathlib import Path

import numpy as np
import open3d as o3d
import xatlas
from PIL import Image
from scipy import ndimage, optimize

FIT_RES = 256

# ---------------------------------------------------------------- glb の読み書き

COMP = {5120: np.int8, 5121: np.uint8, 5122: np.int16, 5123: np.uint16, 5125: np.uint32, 5126: np.float32}
NCOMP = {"SCALAR": 1, "VEC2": 2, "VEC3": 3, "VEC4": 4}


def read_glb(path):
    b = Path(path).read_bytes()
    jlen = struct.unpack("<I", b[12:16])[0]
    gltf = json.loads(b[20:20 + jlen])
    off = 20 + jlen
    blen = struct.unpack("<I", b[off:off + 4])[0]
    return gltf, b[off + 8:off + 8 + blen]


def accessor(gltf, buf, idx):
    a = gltf["accessors"][idx]
    bv = gltf["bufferViews"][a["bufferView"]]
    dt = np.dtype(COMP[a["componentType"]])
    n = NCOMP[a["type"]]
    start = bv.get("byteOffset", 0) + a.get("byteOffset", 0)
    stride = bv.get("byteStride", 0)
    if stride and stride != dt.itemsize * n:
        raw = np.frombuffer(buf, np.uint8, count=stride * a["count"], offset=start).reshape(a["count"], stride)
        arr = raw[:, :dt.itemsize * n].copy().view(dt).reshape(a["count"], n)
    else:
        arr = np.frombuffer(buf, dt, count=a["count"] * n, offset=start).reshape(a["count"], n)
    if a.get("normalized"):
        arr = arr.astype(np.float32) / np.iinfo(dt).max
    return arr.astype(np.float32) if dt != np.uint32 else arr


def node_matrix(node):
    if "matrix" in node:
        return np.array(node["matrix"], np.float64).reshape(4, 4).T
    m = np.eye(4)
    if "scale" in node:
        m = np.diag(list(node["scale"]) + [1.0]) @ m
    if "rotation" in node:
        x, y, z, w = node["rotation"]
        r = np.array([[1 - 2 * (y * y + z * z), 2 * (x * y - z * w), 2 * (x * z + y * w)],
                      [2 * (x * y + z * w), 1 - 2 * (x * x + z * z), 2 * (y * z - x * w)],
                      [2 * (x * z - y * w), 2 * (y * z + x * w), 1 - 2 * (x * x + y * y)]])
        rm = np.eye(4)
        rm[:3, :3] = r
        m = rm @ m
    if "translation" in node:
        t = np.eye(4)
        t[:3, 3] = node["translation"]
        m = t @ m
    return m


def load_model(path):
    """全ての primitive を world 座標で 1 つにまとめる。色は頂点色 > テクスチャ > baseColorFactor。"""
    gltf, buf = read_glb(path)
    images = {}
    pos_all, col_all, tri_all = [], [], []

    def image_of(tex_idx):
        img_idx = gltf["textures"][tex_idx]["source"]
        if img_idx not in images:
            im = gltf["images"][img_idx]
            bv = gltf["bufferViews"][im["bufferView"]]
            data = buf[bv.get("byteOffset", 0):bv.get("byteOffset", 0) + bv["byteLength"]]
            images[img_idx] = np.asarray(Image.open(io.BytesIO(data)).convert("RGB"), np.float32) / 255
        return images[img_idx]

    def walk(ni, parent):
        node = gltf["nodes"][ni]
        m = parent @ node_matrix(node)
        if "mesh" in node:
            for prim in gltf["meshes"][node["mesh"]]["primitives"]:
                at = prim["attributes"]
                p = accessor(gltf, buf, at["POSITION"]).astype(np.float64)
                p = p @ m[:3, :3].T + m[:3, 3]
                idx = (accessor(gltf, buf, prim["indices"]).reshape(-1, 3) if "indices" in prim
                       else np.arange(len(p)).reshape(-1, 3))
                mat = gltf.get("materials", [{}])[prim.get("material", 0)] if gltf.get("materials") else {}
                pbr = mat.get("pbrMetallicRoughness", {})
                factor = np.array(pbr.get("baseColorFactor", [1, 1, 1, 1])[:3], np.float32)
                if "COLOR_0" in at:
                    c = accessor(gltf, buf, at["COLOR_0"])[:, :3]
                elif "baseColorTexture" in pbr and "TEXCOORD_0" in at:
                    tex = image_of(pbr["baseColorTexture"]["index"])
                    uv = accessor(gltf, buf, at["TEXCOORD_0"])
                    h, w = tex.shape[:2]
                    px = np.clip((uv[:, 0] % 1) * (w - 1), 0, w - 1).astype(int)
                    py = np.clip((uv[:, 1] % 1) * (h - 1), 0, h - 1).astype(int)
                    c = tex[py, px]
                else:
                    c = np.ones((len(p), 3), np.float32)
                tri_all.append(idx.astype(np.int64) + sum(len(x) for x in pos_all))
                pos_all.append(p)
                col_all.append(c * factor)
        for ci in node.get("children", []):
            walk(ci, m)

    for ni in gltf["scenes"][gltf.get("scene", 0)]["nodes"]:
        walk(ni, np.eye(4))
    return np.concatenate(pos_all), np.concatenate(col_all), np.concatenate(tri_all)


def write_glb(path, pos, nrm, uv, tri, texture_bytes, mime):
    chunks, views, accs = [], [], []

    def add(data, target=None):
        off = sum(len(c) for c in chunks)
        chunks.append(data + b"\0" * (-len(data) % 4))
        v = {"buffer": 0, "byteOffset": off, "byteLength": len(data)}
        if target:
            v["target"] = target
        views.append(v)
        return len(views) - 1

    def add_acc(arr, ctype, typ, target, minmax=False):
        a = {"bufferView": add(arr.tobytes(), target), "componentType": ctype, "count": len(arr), "type": typ}
        if minmax:
            a["min"], a["max"] = arr.min(0).tolist(), arr.max(0).tolist()
        accs.append(a)
        return len(accs) - 1

    ip = add_acc(pos.astype(np.float32), 5126, "VEC3", 34962, True)
    inn = add_acc(nrm.astype(np.float32), 5126, "VEC3", 34962)
    iuv = add_acc(uv.astype(np.float32), 5126, "VEC2", 34962)
    ii = add_acc(tri.astype(np.uint32).reshape(-1), 5125, "SCALAR", 34963)
    img_view = add(texture_bytes)
    gltf = {
        "asset": {"version": "2.0", "generator": "srd-viewer project_front.py"},
        "scene": 0, "scenes": [{"nodes": [0]}], "nodes": [{"mesh": 0}],
        "meshes": [{"primitives": [{"attributes": {"POSITION": ip, "NORMAL": inn, "TEXCOORD_0": iuv},
                                    "indices": ii, "material": 0}]}],
        "materials": [{"pbrMetallicRoughness": {"baseColorTexture": {"index": 0},
                                                "metallicFactor": 0.0, "roughnessFactor": 1.0},
                       "doubleSided": True}],
        "textures": [{"source": 0, "sampler": 0}],
        "samplers": [{"magFilter": 9729, "minFilter": 9987}],
        "images": [{"bufferView": img_view, "mimeType": mime}],
        "accessors": accs, "bufferViews": views,
        "buffers": [{"byteLength": sum(len(c) for c in chunks)}],
    }
    js = json.dumps(gltf).encode()
    js += b" " * (-len(js) % 4)
    bin_ = b"".join(chunks)
    out = struct.pack("<III", 0x46546C67, 2, 12 + 8 + len(js) + 8 + len(bin_))
    out += struct.pack("<II", len(js), 0x4E4F534A) + js + struct.pack("<II", len(bin_), 0x004E4942) + bin_
    Path(path).write_bytes(out)


# ---------------------------------------------------------------- 元画像

def load_input(path, bg_tol):
    """元画像を読み、背景（四隅の色に近い所）を抜いたマスクと一緒に、正方形に切り出す（ComfyUI の ImageCropToMask と同じ考え）。"""
    src = Image.open(path)
    rgba = np.asarray(src.convert("RGBA"), np.float32) / 255
    img = rgba[..., :3]
    h, w = img.shape[:2]
    if src.mode in ("RGBA", "LA") and (rgba[..., 3] < 0.5).any():
        # 透過 PNG（BiRefNet などで抜いたもの）はアルファをそのまま使う。白い服・白い髪でも抜ける
        mask = rgba[..., 3] > 0.5
        bg = np.median(img[~mask], 0) if (~mask).any() else np.ones(3, np.float32)
    else:
        corners = np.stack([img[0, 0], img[0, -1], img[-1, 0], img[-1, -1]])
        bg = np.median(corners, 0)
        mask = np.linalg.norm(img - bg, axis=2) > bg_tol
    mask = ndimage.binary_opening(mask, iterations=2)
    lab, n = ndimage.label(mask)
    if n > 1:
        sizes = ndimage.sum(mask, lab, range(1, n + 1))
        mask = lab == (1 + int(np.argmax(sizes)))
    mask = ndimage.binary_fill_holes(mask)
    ys, xs = np.nonzero(mask)
    cy, cx = (ys.min() + ys.max()) / 2, (xs.min() + xs.max()) / 2
    side = int(np.ceil(max(np.ptp(ys), np.ptp(xs)) * 1.1))
    y0, x0 = int(round(cy - side / 2)), int(round(cx - side / 2))
    crop = np.ones((side, side, 3), np.float32) * bg
    cmask = np.zeros((side, side), bool)
    sy0, sx0 = max(y0, 0), max(x0, 0)
    sy1, sx1 = min(y0 + side, h), min(x0 + side, w)
    crop[sy0 - y0:sy1 - y0, sx0 - x0:sx1 - x0] = img[sy0:sy1, sx0:sx1]
    cmask[sy0 - y0:sy1 - y0, sx0 - x0:sx1 - x0] = mask[sy0:sy1, sx0:sx1]
    return crop, cmask


# ---------------------------------------------------------------- カメラ合わせ

class Camera:
    def __init__(self, center, yaw, pitch, dist, tx, ty, fov_deg, size):
        cp = np.cos(pitch)
        back = np.array([np.sin(yaw) * cp, np.sin(pitch), np.cos(yaw) * cp])
        self.f = -back
        self.r = np.cross(self.f, [0, 1, 0])
        self.r /= np.linalg.norm(self.r)
        self.u = np.cross(self.r, self.f)
        target = center + self.r * tx + self.u * ty
        self.c = target + back * dist
        self.size = size
        self.fpx = (size / 2) / np.tan(np.radians(fov_deg) / 2)

    def project(self, p):
        d = p - self.c
        z = d @ self.f
        x = self.size / 2 + self.fpx * (d @ self.r) / z
        y = self.size / 2 - self.fpx * (d @ self.u) / z
        return x, y, z

    def rays(self):
        s = self.size
        j, i = np.meshgrid(np.arange(s) + 0.5, np.arange(s) + 0.5)
        dx = (j - s / 2) / self.fpx
        dy = -(i - s / 2) / self.fpx
        d = self.f + dx[..., None] * self.r + dy[..., None] * self.u
        d /= np.linalg.norm(d, axis=-1, keepdims=True)
        o = np.broadcast_to(self.c, d.shape)
        return np.concatenate([o, d], -1).astype(np.float32), d


def splat(cam, pts, cols=None):
    x, y, z = cam.project(pts)
    ok = (z > 0) & (x >= 0) & (x < cam.size) & (y >= 0) & (y < cam.size)
    xi, yi = x[ok].astype(int), y[ok].astype(int)
    sil = np.zeros((cam.size, cam.size), bool)
    sil[yi, xi] = True
    sil = ndimage.binary_closing(sil, iterations=2)
    if cols is None:
        return sil
    # 手前の点の色（z の小さい順に上書きされるよう逆順で書く）
    order = np.argsort(-z[ok])
    img = np.zeros((cam.size, cam.size, 3), np.float32)
    img[yi[order], xi[order]] = cols[ok][order]
    return sil, img


def fit_camera(pos, cols, mask, crop, fov):
    center = (pos.min(0) + pos.max(0)) / 2
    radius = np.linalg.norm(pos.max(0) - pos.min(0)) / 2
    small_mask = np.asarray(Image.fromarray(mask.astype(np.uint8) * 255).resize((FIT_RES, FIT_RES))) > 127
    small_img = np.asarray(Image.fromarray((crop * 255).astype(np.uint8)).resize((FIT_RES, FIT_RES)), np.float32) / 255
    sub = pos[:: max(1, len(pos) // 200_000)]
    subc = cols[:: max(1, len(pos) // 200_000)]
    d0 = radius / np.tan(np.radians(fov) / 2) / 1.1

    def iou(params):
        yaw, pitch, logd, tx, ty = params
        sil = splat(Camera(center, yaw, pitch, d0 * np.exp(logd), tx, ty, fov, FIT_RES), sub)
        return (sil & small_mask).sum() / max((sil | small_mask).sum(), 1)

    # 向きの粗い探索 → 上位から細かく
    grid = sorted(((iou([y, 0, 0, 0, 0]), y) for y in np.radians(np.arange(0, 360, 10))), reverse=True)
    best = []
    for _, y in grid[:4]:
        r = optimize.minimize(lambda p: -iou(p), [y, 0, 0, 0, 0], method="Nelder-Mead",
                              options={"xatol": 1e-3, "fatol": 1e-4, "maxiter": 400,
                                       "initial_simplex": np.array([[y, 0, 0, 0, 0]]) + np.vstack(
                                           [np.zeros(5), np.diag([0.15, 0.1, 0.1, radius * 0.1, radius * 0.1])])})
        best.append((-r.fun, r.x))
    best.sort(key=lambda t: -t[0])

    # 正面・背面はシルエットがほぼ同じ → 見えている色が元画像に近い方
    def color_err(params):
        cam = Camera(center, params[0], params[1], d0 * np.exp(params[2]), params[3], params[4], fov, FIT_RES)
        sil, img = splat(cam, sub, subc)
        m = sil & small_mask
        return np.abs(img[m] - small_img[m]).mean()

    cands = []
    for score, p in best[:2]:
        flip = p.copy()
        flip[0] += np.pi
        flip[3] = -flip[3]
        r = optimize.minimize(lambda q: -iou(q), flip, method="Nelder-Mead", options={"maxiter": 200})
        cands += [(score, p), (-r.fun, r.x)]
    cands = [(s, p, color_err(p)) for s, p in cands if s > best[0][0] - 0.05]
    s, p, err = min(cands, key=lambda t: t[2])
    yaw, pitch, logd, tx, ty = p
    return Camera(center, yaw, pitch, d0 * np.exp(logd), tx, ty, fov, mask.shape[0]), s, err


# ---------------------------------------------------------------- テクスチャを焼く

def rasterize_uv(uv, tri, size):
    """UV 空間で三角形を塗る。戻り値: 各テクセルの (三角形番号, 重心座標)。番号 -1 は空き。"""
    tid = np.full((size, size), -1, np.int64)
    bary = np.zeros((size, size, 3), np.float32)
    t = uv[tri] * size  # (F, 3, 2)、v は上下反転しない（glTF の UV は左上原点）
    lo = np.floor(t.min(1)).astype(int)
    hi = np.ceil(t.max(1)).astype(int)
    ext = (hi - lo).max(1)
    for k in [1, 2, 4, 8, 16, 32, 64, 128, 256, 512, size]:
        sel = np.nonzero((ext <= k) & (ext > (k // 2 if k > 1 else -1)))[0]
        if len(sel) == 0:
            continue
        for chunk in np.array_split(sel, max(1, len(sel) * (k + 1) ** 2 // 4_000_000)):
            g = np.arange(k + 1)
            gx, gy = np.meshgrid(g, g)
            px = lo[chunk, 0, None] + gx.reshape(1, -1) + 0.5
            py = lo[chunk, 1, None] + gy.reshape(1, -1) + 0.5
            a, b, c = t[chunk, 0], t[chunk, 1], t[chunk, 2]
            v0, v1 = b - a, c - a
            den = v0[:, 0] * v1[:, 1] - v1[:, 0] * v0[:, 1]
            den = np.where(np.abs(den) < 1e-12, 1e-12, den)[:, None]
            wx, wy = px - a[:, 0, None], py - a[:, 1, None]
            l1 = (wx * v1[:, 1, None] - v1[:, 0, None] * wy) / den
            l2 = (v0[:, 0, None] * wy - wx * v0[:, 1, None]) / den
            l0 = 1 - l1 - l2
            eps = -1e-4
            inside = (l0 >= eps) & (l1 >= eps) & (l2 >= eps)
            ix, iy = px.astype(int), py.astype(int)
            inside &= (ix >= 0) & (ix < size) & (iy >= 0) & (iy < size)
            r, cidx = np.nonzero(inside)
            tid[iy[r, cidx], ix[r, cidx]] = chunk[r]
            bary[iy[r, cidx], ix[r, cidx]] = np.stack([l0[r, cidx], l1[r, cidx], l2[r, cidx]], -1)
    return tid, bary


def bilinear(img, x, y):
    h, w = img.shape[:2]
    x = np.clip(x - 0.5, 0, w - 1.001)
    y = np.clip(y - 0.5, 0, h - 1.001)
    x0, y0 = x.astype(int), y.astype(int)
    fx, fy = (x - x0)[:, None], (y - y0)[:, None]
    return (img[y0, x0] * (1 - fx) * (1 - fy) + img[y0, x0 + 1] * fx * (1 - fy)
            + img[y0 + 1, x0] * (1 - fx) * fy + img[y0 + 1, x0 + 1] * fx * fy)


def dilate_texture(tex, filled, iters):
    """空きテクセルに隣の色を広げる（UV の継ぎ目のにじみ対策）。"""
    tex, filled = tex.copy(), filled.copy()
    for _ in range(iters):
        acc = np.zeros_like(tex)
        cnt = np.zeros(filled.shape, np.float32)
        for dy, dx in [(-1, 0), (1, 0), (0, -1), (0, 1)]:
            sf = np.roll(filled, (dy, dx), (0, 1))
            acc += np.roll(tex, (dy, dx), (0, 1)) * sf[..., None]
            cnt += sf
        grow = (~filled) & (cnt > 0)
        tex[grow] = acc[grow] / cnt[grow, None]
        filled |= grow
    return tex


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("model", type=Path, help="ComfyUI が書いた .glb（頂点色かテクスチャ）")
    ap.add_argument("image", type=Path, help="3D にした元画像（透過 PNG ならアルファを背景抜きに使う）")
    ap.add_argument("out", type=Path, help="書き出す .glb")
    ap.add_argument("--texture", type=int, default=4096, help="テクスチャの解像度（既定 4096）")
    ap.add_argument("--fov", type=float, default=49.13, help="元画像の水平画角 [度]（Pixal3DConditioning の camera_angle_x）")
    ap.add_argument("--bg-tol", type=float, default=0.08, help="背景とみなす色の差（0〜1.7）")
    ap.add_argument("--blend", type=float, nargs=2, default=[0.15, 0.45], metavar=("LO", "HI"),
                    help="面の向き cos がこの範囲で元画像 → 元の色に切り替える")
    ap.add_argument("--depth-tol", type=float, default=0.01, help="見えているかの判定の奥行きの許し [モデルの単位]")
    ap.add_argument("--faces", type=int, default=0,
                    help="この三角形数まで間引く（既定 0 = 間引かない）。速く・小さくなるが、口元などの細かい形が崩れて投影がずれることがある")
    ap.add_argument("--png", action="store_true", help="テクスチャを PNG で持つ（既定は JPEG。glb が 1/3 くらいになる）")
    ap.add_argument("--debug", type=Path, default=None, help="確認用の画像を書くフォルダ")
    args = ap.parse_args()
    t0 = time.time()

    pos, cols, tri = load_model(args.model)
    print(f"モデル: 頂点 {len(pos):,} / 三角形 {len(tri):,}")
    if args.faces and len(tri) > args.faces:
        m = o3d.geometry.TriangleMesh(o3d.utility.Vector3dVector(pos), o3d.utility.Vector3iVector(tri.astype(np.int32)))
        m.vertex_colors = o3d.utility.Vector3dVector(np.clip(cols, 0, 1).astype(np.float64))
        m = m.simplify_quadric_decimation(target_number_of_triangles=args.faces)
        m.remove_unreferenced_vertices()
        pos, cols = np.asarray(m.vertices), np.asarray(m.vertex_colors, np.float32)
        tri = np.asarray(m.triangles).astype(np.int64)
        print(f"間引き: 三角形 {len(tri):,}")
    crop, mask = load_input(args.image, args.bg_tol)
    print(f"元画像: 切り出し {crop.shape[1]}×{crop.shape[0]}")

    cam, iou, cerr = fit_camera(pos, cols, mask, crop, args.fov)
    print(f"カメラ合わせ: シルエットの IoU {iou:.3f}、色の差 {cerr:.3f}（{time.time() - t0:.0f} 秒）")
    if iou < 0.8:
        print("注意: シルエットの重なりが低い。--fov や --bg-tol を見直す")

    # 見えている面の奥行き（元画像の解像度で）
    scene = o3d.t.geometry.RaycastingScene()
    scene.add_triangles(o3d.core.Tensor(pos.astype(np.float32)), o3d.core.Tensor(tri.astype(np.uint32)))
    rays, _ = cam.rays()
    hit = scene.cast_rays(o3d.core.Tensor(rays))
    depth = hit["t_hit"].numpy()  # 光線に沿った距離

    # UV を作り直す
    print("UV 展開（xatlas）…")
    vmap, tri2, uv = xatlas.parametrize(pos.astype(np.float32), tri.astype(np.uint32))
    pos2, cols2 = pos[vmap], cols[vmap]
    tri2 = tri2.astype(np.int64)
    fn = np.cross(pos2[tri2[:, 1]] - pos2[tri2[:, 0]], pos2[tri2[:, 2]] - pos2[tri2[:, 0]])
    vn = np.zeros_like(pos2)
    for k in range(3):
        np.add.at(vn, tri2[:, k], fn)
    vn /= np.linalg.norm(vn, axis=1, keepdims=True) + 1e-12
    print(f"UV: 頂点 {len(pos2):,}（{time.time() - t0:.0f} 秒）")

    size = args.texture
    tid, bary = rasterize_uv(uv, tri2, size)
    filled = tid >= 0
    ti, bw = tid[filled], bary[filled]
    p3 = (pos2[tri2[ti]] * bw[..., None]).sum(1)
    n3 = (vn[tri2[ti]] * bw[..., None]).sum(1)
    n3 /= np.linalg.norm(n3, axis=1, keepdims=True) + 1e-12
    base = (cols2[tri2[ti]] * bw[..., None]).sum(1)

    # 元画像からの色
    x, y, z = cam.project(p3)
    s = cam.size
    inimg = (x >= 0) & (x < s) & (y >= 0) & (y < s) & (z > 0)
    xi, yi = np.clip(x.astype(int), 0, s - 1), np.clip(y.astype(int), 0, s - 1)
    dist = np.linalg.norm(p3 - cam.c, axis=1)
    visible = inimg & (dist <= depth[yi, xi] + args.depth_tol) & mask[yi, xi]
    view = (cam.c - p3) / dist[:, None]
    facing = (n3 * view).sum(1)
    lo, hi = args.blend
    w = np.clip((np.abs(facing) - lo) / (hi - lo), 0, 1) * visible
    # シルエットの縁は背景色が混じるので弱める
    edge = ndimage.distance_transform_edt(mask)
    w *= np.clip(edge[yi, xi] / 3.0, 0, 1)
    proj = bilinear(crop, x, y)
    color = base * (1 - w[:, None]) + proj * w[:, None]

    tex = np.zeros((size, size, 3), np.float32)
    tex[filled] = color
    tex = dilate_texture(tex, filled, 8)
    enc = io.BytesIO()
    tex_img = Image.fromarray((np.clip(tex, 0, 1) * 255).astype(np.uint8))
    if args.png:
        tex_img.save(enc, "PNG")
    else:
        tex_img.save(enc, "JPEG", quality=93, subsampling=0)
    args.out.parent.mkdir(parents=True, exist_ok=True)
    write_glb(args.out, pos2, vn, uv, tri2, enc.getvalue(), "image/png" if args.png else "image/jpeg")
    print(f"書き出し: {args.out}（元画像の色を使った割合 {np.mean(w > 0.5):.1%}、{time.time() - t0:.0f} 秒）")

    if args.debug:
        args.debug.mkdir(parents=True, exist_ok=True)
        _, img = splat(cam, pos, cols)
        sil = np.isfinite(depth)
        over = crop * 0.5 + img * 0.5
        over[sil & ~mask] = [1, 0, 0]
        over[mask & ~sil] = [0, 0, 1]
        Image.fromarray((np.clip(over, 0, 1) * 255).astype(np.uint8)).save(args.debug / "fit_overlay.png")
        wt = np.zeros((size, size), np.float32)
        wt[filled] = w
        Image.fromarray((wt * 255).astype(np.uint8)).resize((1024, 1024)).save(args.debug / "projected_weight.png")
        Image.fromarray((np.clip(tex, 0, 1) * 255).astype(np.uint8)).resize((1024, 1024)).save(args.debug / "texture.png")
        print(f"確認用: {args.debug}（fit_overlay の赤 = モデルだけ、青 = 元画像だけ）")


if __name__ == "__main__":
    main()
