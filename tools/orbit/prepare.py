"""周回動画（MiniMax H3 の 360 Orbit LoRA など）→ コマ・マスク・カメラ位置（COLMAP 形式）。

    python tools/orbit/prepare.py orbit.mp4 work/chara
    python tools/orbit/prepare.py orbit.mp4 work/chara --width 544 --drop 50-56
    python tools/orbit/prepare.py orbit.mp4 orbit_high.mp4 orbit_low.mp4 work/chara   # 高さ違いの周回をまとめる

出力（work/chara/）:
    images/0001.png ...   背景を抜いた RGBA（学習用、--width に縮小）
    sparse/0/             COLMAP のモデル（cameras / images / points3D の .bin）
    cameras.json          学習用のカメラ（Y-up に揃えた座標、OpenCV の向き。train_gs.py が読む）
    points.npy            初期点（x, y, z, r, g, b）
    cuts.json             見つけた切れ目（つなぎ目でカメラが飛ぶ所）と使ったコマ
    report.txt            COLMAP の登録数・誤差

動画を複数渡すと（カメラの高さを変えた周回など）、全部のコマで 1 つの COLMAP を組む。
コマの番号は 1 本目が 0001〜、2 本目が 1001〜、3 本目が 2001〜（--drop もこの番号）。
正面と Y 軸の向きは 1 本目の周回で決めるので、1 本目は水平に回る元の周回にする。
同じ人物・同じ服・同じ解像度の動画であること（焦点距離は全部で 1 つとして解く）。

生成した動画はつなぎ目で角度が飛ぶことがある（例: 後ろまで回った直後に横へ戻る）。
コマ間の差が中央値の --cut-ratio 倍を超える所を切れ目として記録する。切れ目の前後で
カメラが連続している前提は置かず、COLMAP は全組み合わせで対応を取る（124 コマで数分）。

座標は、カメラが回る円の軸を +Y、対象の足元を y=0、中心を x=z=0、高さを 1 に揃える
（COLMAP の向き・大きさは毎回ばらばらなので、ビューアに入れる時に困らないように）。

背景は既定で BiRefNet（rembg の birefnet-general-lite、初回に 224 MB を落とす）で抜く。
CPU だと 1 コマ 8 秒・メモリ 12 GB ほど使う。--matte-model birefnet-general は少し良いが CPU で 1 コマ 9 GB 以上。
--matte color は縁の色からの距離で抜く簡易版（白い靴下・床の影で失敗しやすい）。

依存: numpy, scipy, pillow, pycolmap（CPU 版でよい）, rembg（pip install "rembg[cpu]"、GPU なら "rembg[gpu]"）。
ffmpeg が PATH にあること。
"""
import argparse
import json
import shutil
import subprocess
import tempfile
from pathlib import Path

import numpy as np
from PIL import Image
from scipy import ndimage


def extract_frames(video, out_dir):
    out_dir.mkdir(parents=True, exist_ok=True)
    subprocess.run(["ffmpeg", "-v", "error", "-y", "-i", str(video), str(out_dir / "%04d.png")], check=True)
    return sorted(out_dir.glob("*.png"))


def find_cuts(frames, ratio):
    prev, diffs = None, []
    for f in frames:
        a = np.asarray(Image.open(f).convert("L").resize((136, 240)), np.float32)
        if prev is not None:
            diffs.append(float(np.abs(a - prev).mean()))
        prev = a
    d = np.array(diffs)
    med = float(np.median(d))
    # cuts[i] = k なら k コマ目と k+1 コマ目の間（1 始まり）
    return [i + 1 for i, x in enumerate(d) if x > ratio * med], med


def fmt_ranges(nums):
    out, start = [], None
    for i, n in enumerate(nums):
        if start is None:
            start = n
        if i + 1 == len(nums) or nums[i + 1] != n + 1:
            out.append(f"{start}-{n}" if n != start else f"{n}")
            start = None
    return ",".join(out)


def parse_drop(spec):
    out = set()
    for part in (spec or "").split(","):
        if not part:
            continue
        a, _, b = part.partition("-")
        out.update(range(int(a), int(b or a) + 1))
    return out


def matte(img, tol):
    """無地の背景を抜く。縁 8px の色の中央値を背景色とし、そこからの距離で前景を決める。"""
    a = np.asarray(img.convert("RGB"), np.float32) / 255.0
    border = np.concatenate([a[:8].reshape(-1, 3), a[-8:].reshape(-1, 3), a[:, :8].reshape(-1, 3), a[:, -8:].reshape(-1, 3)])
    bg = np.median(border, axis=0)
    dist = np.linalg.norm(a - bg, axis=2)
    fg = dist > tol
    fg = ndimage.binary_opening(fg, iterations=1)
    lab, n = ndimage.label(fg)
    if n > 1:  # 一番大きい塊と、それに近い塊（髪の毛先など）だけ残す
        sizes = ndimage.sum(fg, lab, range(1, n + 1))
        keep = sizes >= max(sizes.max() * 0.002, 50)
        fg = keep[lab - 1] & (lab > 0)
    fg = ndimage.binary_fill_holes(fg)
    # 境目は距離でなだらかに（影を少し残す）
    alpha = np.clip((dist - tol * 0.5) / (tol * 0.5), 0, 1)
    alpha = np.where(ndimage.binary_dilation(fg, iterations=2), np.maximum(alpha, fg.astype(np.float32)), 0)
    return np.dstack([a, alpha]), bg


_SESSION = None


def matte_birefnet(img, model):
    global _SESSION
    from rembg import new_session, remove

    if _SESSION is None:
        try:  # pip の nvidia-* の CUDA・cuDNN を先に読む（onnxruntime-gpu 1.21 以降）
            import onnxruntime

            if hasattr(onnxruntime, "preload_dlls"):
                onnxruntime.preload_dlls()
        except Exception:
            pass
        _SESSION = new_session(model)
        try:
            print(f"  背景抜き: {_SESSION.inner_session.get_providers()[0]}", flush=True)
        except Exception:
            pass
    a = np.asarray(remove(img.convert("RGB"), session=_SESSION, post_process_mask=True), np.float32) / 255.0
    rgb = np.asarray(img.convert("RGB"), np.float32) / 255.0
    return np.dstack([rgb, a[..., 3]])


def clahe(rgb):
    """明るさだけ局所的にコントラストを上げる（白い髪・白い服の陰影から特徴を取りやすくする）。COLMAP 用。"""
    import cv2

    lab = cv2.cvtColor(rgb, cv2.COLOR_RGB2LAB)
    lab[..., 0] = cv2.createCLAHE(clipLimit=3.0, tileGridSize=(8, 8)).apply(lab[..., 0])
    return cv2.cvtColor(lab, cv2.COLOR_LAB2RGB)


def run_colmap(img_dir, work, model):
    import pycolmap

    db = work / "database.db"
    db.unlink(missing_ok=True)
    ro = pycolmap.ImageReaderOptions()
    ro.camera_model = model
    pycolmap.extract_features(db, img_dir, camera_mode=pycolmap.CameraMode.SINGLE, reader_options=ro)
    pycolmap.match_exhaustive(db)
    sparse = work / "sparse_all"
    shutil.rmtree(sparse, ignore_errors=True)
    sparse.mkdir()
    recs = pycolmap.incremental_mapping(db, img_dir, sparse)
    if not recs:
        raise SystemExit("COLMAP がカメラを組めなかった")
    best = max(recs.values(), key=lambda r: r.num_reg_images())
    out = work / "sparse" / "0"
    shutil.rmtree(work / "sparse", ignore_errors=True)
    out.mkdir(parents=True)
    best.write(out)
    shutil.rmtree(sparse, ignore_errors=True)
    return best


def circle_center(pts, mu, e1, e2):
    """平面（mu, e1, e2）上に投影した点に円を当てはめた中心（3D）。弧が短い・当てはめが変な時は mu のまま。"""
    u = (pts - mu) @ e1
    v = (pts - mu) @ e2
    ang = np.unwrap(np.sort(np.arctan2(v - v.mean(), u - u.mean())))
    A = np.c_[2 * u, 2 * v, np.ones(len(u))]
    try:
        (a, b, c), *_ = np.linalg.lstsq(A, u * u + v * v, rcond=None)
    except np.linalg.LinAlgError:
        return mu
    r = np.sqrt(max(c + a * a + b * b, 0))
    spread = np.ptp(np.hypot(u - a, v - b)) / max(r, 1e-9)
    if r <= 0 or spread > 0.5 or np.hypot(a, b) > 2 * r:
        return mu
    return mu + a * e1 + b * e2


def normalize(rec):
    """カメラの円の軸を +Y、足元を y=0、中心を原点、対象の高さを 1 にする相似変換（4x4）。

    円の軸と中心は 1 本目の動画（番号 0001〜0999）のカメラだけで決める。高さ違いの周回が
    混ざると、カメラ全体の分布の平たい向きが軸と合わなくなるため。
    """
    imgs = list(rec.images.values())
    c2w = []
    for im in imgs:
        w2c = np.eye(4)
        w2c[:3] = im.cam_from_world().matrix()
        c2w.append(np.linalg.inv(w2c))
    c2w = np.array(c2w)
    centers = c2w[:, :3, 3]
    ring = np.array([int(Path(im.name).stem) < 1000 for im in imgs])
    if ring.sum() < 8:
        ring = np.ones(len(imgs), bool)
    mu = centers[ring].mean(0)
    _, _, vt = np.linalg.svd(centers[ring] - mu)
    up = vt[2]
    # 背中側のコマが登録できず円が欠けていると、平均は前に寄る。円を当てはめて中心を求める
    mu = circle_center(centers[ring], mu, vt[0], vt[1])
    # 画像の上（OpenCV の -y）とそろう向きを +Y に
    if np.dot(up, -c2w[ring, :3, 1].mean(0)) < 0:
        up = -up
    # 最初のコマ（周回動画の元の絵 = 正面）のカメラを +Z に置く。Unity では Z を反転するので、
    # 正面が見ている人（-Z の側）を向く
    first = min(range(len(imgs)), key=lambda i: imgs[i].name)
    z = centers[first] - mu
    z = z - up * np.dot(z, up)
    if np.linalg.norm(z) < 1e-9:
        z = np.cross([1.0, 0, 0], up) if abs(up[0]) < 0.9 else np.cross([0, 1.0, 0], up)
    z /= np.linalg.norm(z)
    x = np.cross(up, z)
    R = np.stack([x, up, z])  # world → 新しい座標の回転
    pts = np.array([p.xyz for p in rec.points3D.values()])
    cols = np.array([p.color for p in rec.points3D.values()], np.float64) / 255.0
    q = (pts - mu) @ R.T
    # 外れた点を除いて対象の範囲を決める（円の中心付近に対象がある前提）
    r = np.linalg.norm(q[:, [0, 2]], axis=1)
    cam_r = np.median(np.linalg.norm(((centers[ring] - mu) @ R.T)[:, [0, 2]], axis=1))
    inside = r < cam_r * 0.6
    if inside.sum() < 20:  # 点が少ない・円が小さい時は全部使う
        inside = np.ones(len(q), bool)
    lo, hi = np.percentile(q[inside, 1], [1, 99])
    cx, cz = np.median(q[inside, 0]), np.median(q[inside, 2])
    s = 1.0 / max(hi - lo, 1e-6)
    T = np.eye(4)
    T[:3, :3] = R * s
    T[:3, 3] = (-R @ mu - np.array([cx, lo, cz])) * s
    return T, imgs, c2w, pts, cols, inside


def interpolate_ring(frames, all_nums, cuts, max_gap):
    """1 本目（水平の周回）で登録できなかったコマのカメラを、前後の登録できたコマから補う。

    生成した周回動画はほぼ一定の速さで回るので、抜けたコマの角度は番号で割り振る。
    前後のコマの間に切れ目がある所と、max_gap コマより長い抜けは補わない。
    向き・高さ・距離は近い方のコマを Y 軸まわりに回して作る。
    """
    reg = {int(Path(fr["file"]).stem): np.array(fr["c2w"]) for fr in frames}
    ring = sorted(n for n in reg if n < 1000)
    if len(ring) < 8:
        return []
    yaw = {n: np.degrees(np.arctan2(reg[n][0, 3], reg[n][2, 3])) for n in ring}
    d = [((yaw[b] - yaw[a] + 180) % 360 - 180) / (b - a) for a, b in zip(ring, ring[1:]) if b - a == 1]
    if not d:
        return []
    sign = 1.0 if np.median(d) >= 0 else -1.0
    added = []
    for a, b in zip(ring, ring[1:]):
        miss = [n for n in all_nums if a < n < b]
        if not miss or b - a - 1 > max_gap or any(a <= k < b for k in cuts):
            continue
        span = (sign * (yaw[b] - yaw[a])) % 360 * sign  # 回る向きに進んだ角度
        for n in miss:
            t = (n - a) / (b - a)
            src, base = (a, 0.0) if t <= 0.5 else (b, span)
            ang = np.radians(span * t - base)
            c, s_ = np.cos(ang), np.sin(ang)
            Ry = np.array([[c, 0, s_, 0], [0, 1, 0, 0], [-s_, 0, c, 0], [0, 0, 0, 1]])
            m = Ry @ reg[src]
            frames.append({"file": f"images/{n:04d}.png", "c2w": np.round(m, 6).tolist(), "interpolated": True})
            added.append(n)
    frames.sort(key=lambda fr: fr["file"])
    return added


def write_cameras(rec, out, T, size=None):
    """size = 学習に使う画像の (幅, 高さ)。COLMAP を別の大きさで回した時は焦点距離などを換算する。"""
    _, imgs, c2w, pts, cols, inside = normalize(rec)
    s = np.linalg.norm(T[:3, 0])
    cam = next(iter(rec.cameras.values()))
    p = cam.params
    frames = []
    for im, m in sorted(zip(imgs, c2w), key=lambda t: t[0].name):
        n = T @ m
        n[:3, :3] /= s  # 回転だけに戻す
        frames.append({"file": f"images/{im.name}", "c2w": np.round(n, 6).tolist()})
    model = cam.model.name
    k = size[0] / cam.width if size else 1.0
    f = float(p[0]) * k
    cxy = (float(p[1]) * k, float(p[2]) * k)
    k1 = float(p[3]) if model in ("SIMPLE_RADIAL", "RADIAL") else 0.0
    w, h = size if size else (cam.width, cam.height)
    meta = {"width": w, "height": h, "fx": f, "fy": f, "cx": cxy[0], "cy": cxy[1], "k1": k1,
            "camera_model": model, "convention": "OpenCV (x 右, y 下, z 前)、world は Y-up・足元 y=0・高さ 1",
            "frames": frames}
    (out / "cameras.json").write_text(json.dumps(meta, indent=1))
    q = (np.c_[pts, np.ones(len(pts))] @ T.T)[:, :3]
    np.save(out / "points.npy", np.c_[q, cols].astype(np.float32))
    return len(frames), int(inside.sum())


def overlap_frames(meta, cuts, margin_deg=3.0, recent=15):
    """切れ目のあとで、それより前の区間がもう撮った向きに戻ったコマの番号を返す。

    生成した周回動画はつなぎ目で角度が戻り、同じ角度を別の絵でもう一度撮ることがある。
    両方を学習に使うと食い違いが残像になるので、先に撮った方だけ残す。
    向きは対象の中心（0, 0.5, 0）から見たカメラの方向（左右・上下とも見る）。区間は動画ごとの
    切れ目と動画の境目で分け、前の区間（前の動画も含む）で撮った道筋から margin_deg 以内のコマを外す。
    縦に振る動画・高さ違いの周回も、水平の周回と同じ向きを通る所だけ外れる。
    """
    nums = np.array([int(Path(fr["file"]).stem) for fr in meta["frames"]])
    order = np.argsort(nums)
    nums = nums[order]
    pos = np.array([np.array(meta["frames"][i]["c2w"])[:3, 3] for i in order]) - [0, 0.5, 0]
    dirs = pos / np.linalg.norm(pos, axis=1, keepdims=True)
    # 区間の番号: 動画が変わる所と切れ目（その番号のコマの直後）で増やす
    seg = np.zeros(len(nums), int)
    cut_set = set(cuts)
    for i in range(1, len(nums)):
        prev = nums[i - 1]
        new_seg = nums[i] // 1000 != prev // 1000 or any(prev <= k < nums[i] for k in cut_set)
        seg[i] = seg[i - 1] + (1 if new_seg else 0)
    cos_m = np.cos(np.radians(margin_deg))
    covered = np.zeros((0, 3))  # 前の区間までに撮った道筋
    drop = []
    for sgi in range(seg.max() + 1):
        idx = list(np.where(seg == sgi)[0])
        path = []  # この区間の道筋: (コマの並びの位置, 向きの列)
        last = None
        for j, i in enumerate(idx):
            # 同じ区間の中では、少し前（recent コマ以内）までの道筋とは比べない（隣のコマは当然近い）
            old = [v for (jj, v) in path if jj < j - recent]
            ref = np.concatenate([covered, *old]) if old else covered
            if len(ref) and (ref @ dirs[i]).max() > cos_m:
                drop.append(int(nums[i]))
                last = None
                continue
            seg_pts = [dirs[i][None]]
            if last is not None:  # 残した 2 コマの間を細かく埋める
                ang = np.degrees(np.arccos(np.clip(dirs[last] @ dirs[i], -1, 1)))
                t = np.linspace(0, 1, max(2, int(ang / 0.5) + 2))[:, None]
                v = (1 - t) * dirs[last] + t * dirs[i]
                seg_pts.append(v / np.linalg.norm(v, axis=1, keepdims=True))
            path.append((j, np.concatenate(seg_pts)))
            last = i
        if path:
            covered = np.concatenate([covered, *[v for _, v in path]])
    return sorted(drop)


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("video", nargs="+", help="周回動画（複数可。1 本目が正面・水平の周回）")
    ap.add_argument("out")
    ap.add_argument("--width", type=int, default=544, help="学習用の幅（px）。縦横比は保つ")
    ap.add_argument("--drop", default="", help="使わないコマ（1 始まり、例 50-56,90）")
    ap.add_argument("--cut-ratio", type=float, default=1.8)
    ap.add_argument("--matte", choices=["birefnet", "color"], default="birefnet")
    ap.add_argument("--matte-model", default="birefnet-general-lite")
    ap.add_argument("--bg-tol", type=float, default=0.08)
    ap.add_argument("--camera-model", default="SIMPLE_PINHOLE", help="生成した動画にレンズの歪みは無いので既定はピンホール")
    ap.add_argument("--colmap-width", type=int, default=1088,
                    help="COLMAP に渡す画像の幅（元の幅が上限）。大きいほど白い髪など模様の少ない所でも特徴が取れる")
    ap.add_argument("--max-interp-gap", type=int, default=40,
                    help="1 本目の周回で登録できなかったコマを前後から補う最大の連続コマ数（0 で補わない）")
    ap.add_argument("--no-colmap", action="store_true")
    ap.add_argument("--keep-overlap", action="store_true",
                    help="切れ目のあとで同じ角度に戻ったコマも残す（既定は外す。外したコマは cameras.json の auto_drop）")
    ap.add_argument("--cameras-from", default=None,
                    help="別の幅で作った work の cameras.json・points.npy を流用する（COLMAP を回さず、焦点距離などを幅に合わせて換算）")
    args = ap.parse_args()

    out = Path(args.out)
    out.mkdir(parents=True, exist_ok=True)
    if len(args.video) > 10:
        raise SystemExit("動画は 10 本まで")
    drop = parse_drop(args.drop)
    img_dir = out / "images"
    rgb_dir = out / "images_rgb"  # COLMAP 用（背景つき。背景は特徴が無いので邪魔にならない）
    for d in (img_dir, rgb_dir):
        shutil.rmtree(d, ignore_errors=True)
        d.mkdir()
    cuts, used, n_frames, meds, size = [], [], 0, [], None
    for v, video in enumerate(args.video):
        with tempfile.TemporaryDirectory() as td:
            frames = extract_frames(video, Path(td))
            if len(frames) > 999:
                raise SystemExit(f"{video}: コマが 999 を超える（間引いてから渡す）")
            c, med = find_cuts(frames, args.cut_ratio)
            cuts += [v * 1000 + k for k in c]
            meds.append(med)
            n_frames += len(frames)
            for i, f in enumerate(frames, 1):
                num = v * 1000 + i
                if num in drop:
                    continue
                im0 = Image.open(f).convert("RGB")
                im = im0
                h = round(im.height * args.width / im.width)
                if size is None:
                    size = (args.width, h)
                elif size != (args.width, h):
                    raise SystemExit(f"{video}: 縦横比が 1 本目と違う（{args.width}x{h} と {size[0]}x{size[1]}）")
                im = im.resize(size, Image.LANCZOS)
                rgba = matte_birefnet(im, args.matte_model) if args.matte == "birefnet" else matte(im, args.bg_tol)[0]
                print(f"  背景抜き 動画{v + 1} {i}/{len(frames)}", flush=True)
                name = f"{num:04d}.png"
                Image.fromarray((rgba * 255).round().astype(np.uint8), "RGBA").save(img_dir / name)
                cw = min(args.colmap_width or im0.width, im0.width)
                ci = im0.resize((cw, round(im0.height * cw / im0.width)), Image.LANCZOS) if cw != im0.width else im0
                Image.fromarray(clahe(np.asarray(ci))).save(rgb_dir / name)
                used.append(num)
            print(f"動画{v + 1} {Path(video).name}: {len(frames)} コマ、切れ目 {c}（この番号のコマの直後）", flush=True)
    info = {"video": [str(x) for x in args.video], "frames": n_frames, "cuts_after": cuts, "median_diff": meds,
            "dropped": sorted(drop), "used": used, "width": args.width}
    (out / "cuts.json").write_text(json.dumps(info, indent=1))
    print(f"{len(args.video)} 本 {n_frames} コマ、使う {len(used)} コマ")

    if args.cameras_from:
        src = Path(args.cameras_from)
        meta = json.loads((src / "cameras.json").read_text())
        k = args.width / meta["width"]
        for key in ("fx", "fy", "cx", "cy"):
            meta[key] *= k
        meta["width"], meta["height"] = size
        meta["frames"] = [fr for fr in meta["frames"] if (out / fr["file"]).exists()]
        (out / "cameras.json").write_text(json.dumps(meta, indent=1))
        shutil.copy(src / "points.npy", out / "points.npy")
        shutil.rmtree(rgb_dir, ignore_errors=True)
        print(f"カメラを {src} から流用（×{k:.3f}）、{len(meta['frames'])} コマ")
        return
    if args.no_colmap:
        return
    rec = run_colmap(rgb_dir, out, args.camera_model)
    if rec.num_reg_images() < max(8, 0.5 * len(used)):
        raise SystemExit(f"COLMAP がカメラを組めたのが {rec.num_reg_images()} / {len(used)} コマだけ。"
                         "コマが少ない・動きが速い・背景に模様がある動画は苦手")
    lines = [f"登録 {rec.num_reg_images()} / {len(used)} コマ、点 {rec.num_points3D()}、"
             f"再投影誤差 {rec.compute_mean_reprojection_error():.3f} px"]
    reg = {img.name for img in rec.images.values()}
    if len(args.video) > 1:
        for v, video in enumerate(args.video):
            nv = sum(1 for n in used if n // 1000 == v)
            rv = sum(1 for n in reg if int(Path(n).stem) // 1000 == v)
            lines.append(f"  動画{v + 1} {Path(video).name}: 登録 {rv} / {nv}")
    miss = [n for n in sorted(p.name for p in rgb_dir.glob("*.png")) if n not in reg]
    if miss:
        lines.append("登録できなかったコマ: " + " ".join(miss))
    for cam in rec.cameras.values():
        lines.append(f"カメラ: {cam.model.name} {cam.width}x{cam.height} params={np.round(cam.params, 3).tolist()}")
    T, *_ = normalize(rec)
    nf, npts = write_cameras(rec, out, T, size)
    meta = json.loads((out / "cameras.json").read_text())
    if args.max_interp_gap > 0:
        added = interpolate_ring(meta["frames"], used, cuts, args.max_interp_gap)
        if added:
            lines.append(f"1 本目で登録できず、前後から補ったコマ: {fmt_ranges(added)}（{len(added)} コマ）")
    meta["auto_drop"] = [] if args.keep_overlap else overlap_frames(meta, cuts)
    (out / "cameras.json").write_text(json.dumps(meta, indent=1))
    if meta["auto_drop"]:
        lines.append(f"重なった周回として外すコマ: {fmt_ranges(meta['auto_drop'])}（{len(meta['auto_drop'])} コマ）")
    lines.append(f"cameras.json {nf} コマ、points.npy {rec.num_points3D()} 点（対象の範囲 {npts}）")
    (out / "report.txt").write_text("\n".join(lines) + "\n")
    print("\n".join(lines))


if __name__ == "__main__":
    main()
