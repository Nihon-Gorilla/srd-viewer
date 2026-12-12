"""フォルダの周回動画をまとめて GS（.ply）にする。webui.py からも使う。

    python tools/orbit/batch.py <動画のフォルダ> [--work <作業フォルダ>] [--splats <ply の置き場>]
    python tools/orbit/batch.py <srd-viewer>/data/orbit --splats <srd-viewer>/data/splats

1 本ごとに prepare.py（背景抜き・カメラ・重なった周回を外す）→ train_gs.py（gsplat）を回し、
<splats>/<動画の名前>.ply と確認画像 <splats>/<動画の名前>.png を置く。できている ply は飛ばす（--force でやり直す）。

prepare.py はこの python（srd-orbit 環境）、train_gs.py は --train-python（gsplat の入った環境）で動かす。
同じフォルダの <名前>+<何か>.mp4（例 chara+high.mp4・chara+low.mp4）は <名前>.mp4 の追加の周回
（カメラの高さ違いなど）として一緒に使い、1 つの ply にする。
動画ごとに使わないコマがあれば、動画と同じ名前の .drop.txt（例 chara+rise.drop.txt に「105-124」）を置く。
Windows のパス（D:\\...）を渡しても WSL のパス（/mnt/d/...）に読み替える。
"""
import argparse
import json
import os
import re
import shutil
import subprocess
import sys
import time
from pathlib import Path

HERE = Path(__file__).resolve().parent
VIDEO_EXT = {".mp4", ".mov", ".webm", ".mkv", ".avi"}
def _default_train_python():
    """学習に使う Python。ORBIT_TRAIN_PYTHON か、miniforge の名前に gsplat を含む環境。無ければ今の Python。"""
    if os.environ.get("ORBIT_TRAIN_PYTHON"):
        return os.environ["ORBIT_TRAIN_PYTHON"]
    import glob
    found = sorted(glob.glob(os.path.expanduser("~/miniforge3/envs/*gsplat*/bin/python")))
    return found[0] if found else sys.executable


DEFAULT_TRAIN_PYTHON = _default_train_python()


def wsl_path(p):
    """D:\\a\\b → /mnt/d/a/b（WSL の中で動いている時だけ）。それ以外はそのまま。"""
    p = str(p).strip().strip('"')
    m = re.match(r"^([A-Za-z]):[\\/](.*)$", p)
    if m and Path("/mnt").exists():
        return Path(f"/mnt/{m.group(1).lower()}/" + m.group(2).replace("\\", "/"))
    return Path(p)


def find_videos(folder):
    """主の動画（名前に + が無いもの）。"""
    return sorted(p for p in Path(folder).iterdir() if p.suffix.lower() in VIDEO_EXT and "+" not in p.stem)


def extra_videos(video):
    """<名前>+*.mp4 など、主の動画に足す周回。"""
    v = Path(video)
    return sorted(p for p in v.parent.iterdir() if p.suffix.lower() in VIDEO_EXT and p.stem.startswith(v.stem + "+"))


def drop_spec(videos):
    """<動画>.drop.txt（1 始まりのコマ番号、例 105-124,3）を prepare.py の --drop（v 本目は v*1000 足す）に。"""
    parts = []
    for v, video in enumerate(videos):
        f = Path(video).with_suffix(".drop.txt")
        if not f.exists():
            continue
        for part in re.split(r"[,\s]+", f.read_text().strip()):
            if not part:
                continue
            a, _, b = part.partition("-")
            parts.append(f"{int(a) + v * 1000}-{int(b or a) + v * 1000}")
    return ",".join(parts)


def run(cmd, log, on_line=None):
    """コマンドを動かし、1 行ずつ log と on_line に渡す。失敗したら例外。"""
    env = dict(os.environ, PYTHONNOUSERSITE="1", PYTHONUNBUFFERED="1")
    proc = subprocess.Popen(cmd, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, env=env,
                            encoding="utf-8", errors="replace", bufsize=1)
    tail = []
    for line in proc.stdout:
        line = line.rstrip()
        # COLMAP（glog）と rembg のダウンロード表示は捨てる
        if not line or re.match(r"^[IWE]\d{8} ", line) or "%|" in line:
            continue
        tail = (tail + [line])[-30:]
        log(line)
        if on_line:
            on_line(line)
    if proc.wait() != 0:
        raise RuntimeError("\n".join(tail[-8:]) or f"終了コード {proc.returncode}")


def process(video, work_root, splat_dir, opts, log=print, progress=lambda stage, frac: None):
    """動画 1 本 → <splat_dir>/<名前>.ply。戻り値は結果の dict。"""
    name = Path(video).stem
    work = Path(work_root) / name
    out_ply = Path(splat_dir) / f"{name}.ply"
    t0 = time.time()

    progress("背景抜き", 0.0)

    def on_prep(line):
        m = re.search(r"背景抜き(?: 動画\d+)? (\d+)/(\d+)", line)
        if m:
            progress("背景抜き", int(m.group(1)) / int(m.group(2)))
        elif "コマ、切れ目" in line:
            progress("カメラ位置（COLMAP）", 0.0)

    extras = extra_videos(video)
    if extras:
        log(f"追加の周回: {', '.join(p.name for p in extras)}")
    cmd = [sys.executable, "-s", str(HERE / "prepare.py"), str(video), *map(str, extras), str(work),
           "--width", str(opts["width"])]
    if opts.get("matte_model"):
        cmd += ["--matte-model", opts["matte_model"]]
    drop = drop_spec([video, *extras])
    if drop:
        log(f"使わないコマ: {drop}")
        cmd += ["--drop", drop]
    run(cmd, log, on_prep)
    report = (work / "report.txt").read_text() if (work / "report.txt").exists() else ""

    progress("学習", 0.0)
    steps = int(opts["steps"])
    stats = {}

    def on_train(line):
        m = re.match(r"\s*(\d+)\s+loss", line)
        if m:
            progress("学習", int(m.group(1)) / steps)
        m = re.search(r"PSNR ([\d.]+) dB", line)
        if m:
            stats["psnr"] = float(m.group(1))
        m = re.search(r"gs\.ply\s+(\d+) 点", line)
        if m:
            stats["points"] = int(m.group(1))

    tmp_ply = work / "gs.ply"
    run([opts["train_python"], "-s", str(HERE / "train_gs.py"), str(work), "--steps", str(steps), "--out", str(tmp_ply)],
        log, on_train)

    Path(splat_dir).mkdir(parents=True, exist_ok=True)
    shutil.copy(tmp_ply, out_ply)
    check = tmp_ply.with_suffix(".png")
    if not check.exists():
        check = work / "check.png"
    if check.exists():
        shutil.copy(check, out_ply.with_suffix(".png"))
    progress("完了", 1.0)
    return {"name": name, "ply": str(out_ply), "seconds": round(time.time() - t0), "report": report, **stats}


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("videos", help="周回動画のフォルダ")
    ap.add_argument("--work", default=None, help="作業フォルダ（既定 <動画のフォルダ>/_work）")
    ap.add_argument("--splats", default=None, help="ply の置き場（既定 <動画のフォルダ>/splats）")
    ap.add_argument("--width", type=int, default=544)
    ap.add_argument("--steps", type=int, default=10000)
    ap.add_argument("--train-python", default=DEFAULT_TRAIN_PYTHON)
    ap.add_argument("--force", action="store_true", help="ply があってもやり直す")
    args = ap.parse_args()

    folder = wsl_path(args.videos)
    work = wsl_path(args.work) if args.work else folder / "_work"
    splats = wsl_path(args.splats) if args.splats else folder / "splats"
    opts = {"width": args.width, "steps": args.steps, "train_python": args.train_python}
    videos = find_videos(folder)
    print(f"{len(videos)} 本: {', '.join(v.name for v in videos)}")
    results = []
    for v in videos:
        if (splats / f"{v.stem}.ply").exists() and not args.force:
            print(f"--- {v.name}: ply があるので飛ばす")
            continue
        print(f"--- {v.name}")
        try:
            results.append(process(v, work, splats, opts))
        except Exception as e:  # 1 本が失敗しても次へ
            print(f"!!! {v.name} 失敗: {e}")
            results.append({"name": v.stem, "error": str(e)})
    print(json.dumps(results, ensure_ascii=False, indent=1))


if __name__ == "__main__":
    main()
