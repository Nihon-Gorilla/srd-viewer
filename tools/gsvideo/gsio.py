"""ply の読み書きと、正面のコマの情報（侍用の共通部品）。nightsim-gsplat 環境で使う。"""
import json
from pathlib import Path

import numpy as np

HERE = Path.cwd()  # 作業フォルダ（台本・face.json・work のある所）で実行する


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
    return dict(xyz=np.stack([c["x"], c["y"], c["z"]], 1), sh=sh, op=c["opacity"].copy(),
                scale=np.stack([c[f"scale_{i}"] for i in range(3)], 1),
                quat=np.stack([c[f"rot_{i}"] for i in range(4)], 1))


def write_ply(path, g):
    n = len(g["xyz"])
    k = g["sh"].shape[1] - 1
    rest = g["sh"][:, 1:].transpose(0, 2, 1).reshape(n, -1)
    cols = ["x", "y", "z", "nx", "ny", "nz"] + [f"f_dc_{i}" for i in range(3)] + [f"f_rest_{i}" for i in range(3 * k)] + \
           ["opacity"] + [f"scale_{i}" for i in range(3)] + [f"rot_{i}" for i in range(4)]
    data = np.concatenate([g["xyz"], np.zeros((n, 3)), g["sh"][:, 0], rest, g["op"][:, None], g["scale"], g["quat"]], 1)
    head = "ply\nformat binary_little_endian 1.0\nelement vertex %d\n" % n + \
           "".join(f"property float {c}\n" for c in cols) + "end_header\n"
    with open(path, "wb") as f:
        f.write(head.encode())
        f.write(data.astype("<f4").tobytes())


def meta(work):
    return json.loads((Path(work) / "cameras.json").read_text(encoding="utf-8"))


def project(xyz, m, frame=0):
    """正面（先頭）のコマへの投影。戻り値 u, v（学習画像の画素）, z。"""
    c = np.array(m["frames"][frame]["c2w"])
    v = np.linalg.inv(c)
    P = xyz @ v[:3, :3].T + v[:3, 3]
    return P[:, 0] / P[:, 2] * m["fx"] + m["cx"], P[:, 1] / P[:, 2] * m["fy"] + m["cy"], P[:, 2]
