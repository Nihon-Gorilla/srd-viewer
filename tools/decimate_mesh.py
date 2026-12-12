"""nightsim の mesh.ply を空間再現ディスプレイで見るための軽い glb にする。

やること: 範囲の切り出し（任意）→ 二次誤差で間引き → Z-up（nightsim の world）を Y-up（glTF）へ →
中心を原点・路面を y=0 へ寄せる → 頂点色つきの glb と、元の座標に戻すための json を書く。

    python decimate_mesh.py runs/<run>/mesh_core/mesh.ply out/scene.glb --target-tris 500000
    python decimate_mesh.py mesh.ply out/crop.glb --center 120,4 --radius 40

依存は open3d だけ（nightsim-base 環境にある）。
"""
import argparse
import json
from pathlib import Path

import numpy as np
import open3d as o3d

# nightsim の world（Z-up 右手系）→ glTF（Y-up 右手系）: x' = x, y' = z, z' = -y
Z_UP_TO_Y_UP = np.array([[1, 0, 0], [0, 0, 1], [0, -1, 0]], dtype=np.float64)


def crop_xy(mesh, center, radius):
    """水平面（world の xy）で円形に切り出す。"""
    v = np.asarray(mesh.vertices)
    keep = np.linalg.norm(v[:, :2] - np.asarray(center), axis=1) <= radius
    tri = np.asarray(mesh.triangles)
    mesh.remove_triangles_by_mask(~keep[tri].all(axis=1))
    mesh.remove_unreferenced_vertices()
    return mesh


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("src", type=Path, help="mesh.ply（三角形、world 座標、頂点色可）")
    ap.add_argument("dst", type=Path, help="書き出す .glb")
    ap.add_argument("--target-tris", type=int, default=500_000, help="間引き後の三角形数（既定 50 万）")
    ap.add_argument("--center", type=str, default=None, help="切り出しの中心 x,y [m]（world）。省略で bbox の中心")
    ap.add_argument("--radius", type=float, default=None, help="切り出しの半径 [m]。省略で切り出さない")
    ap.add_argument("--ground-percentile", type=float, default=2.0,
                    help="路面の高さとみなす z の百分位（外れ値の下側を無視する）")
    args = ap.parse_args()

    mesh = o3d.io.read_triangle_mesh(str(args.src))
    if not mesh.has_triangles():
        raise SystemExit(f"三角形がありません: {args.src}")
    n0 = len(mesh.triangles)
    v = np.asarray(mesh.vertices)
    center = (np.array([float(s) for s in args.center.split(",")]) if args.center
              else (v[:, :2].min(0) + v[:, :2].max(0)) / 2)

    if args.radius is not None:
        mesh = crop_xy(mesh, center, args.radius)
        if not mesh.has_triangles():
            raise SystemExit("切り出した範囲に三角形がありません（--center / --radius を確認）")
    n1 = len(mesh.triangles)

    if n1 > args.target_tris:
        mesh = mesh.simplify_quadric_decimation(target_number_of_triangles=args.target_tris)
    mesh.remove_degenerate_triangles()
    mesh.remove_unreferenced_vertices()

    v = np.asarray(mesh.vertices)
    ground_z = float(np.percentile(v[:, 2], args.ground_percentile))
    origin = np.array([center[0], center[1], ground_z])
    mesh.vertices = o3d.utility.Vector3dVector((v - origin) @ Z_UP_TO_Y_UP.T)
    mesh.compute_vertex_normals()

    args.dst.parent.mkdir(parents=True, exist_ok=True)
    if not o3d.io.write_triangle_mesh(str(args.dst), mesh, write_vertex_colors=mesh.has_vertex_colors()):
        raise SystemExit(f"書き出しに失敗: {args.dst}")

    vy = np.asarray(mesh.vertices)
    meta = {
        "source": str(args.src),
        "triangles": {"source": n0, "cropped": n1, "output": len(mesh.triangles)},
        "vertex_colors": mesh.has_vertex_colors(),
        # glb の点 p から world に戻す: world = R^T p + origin_world（R = z_up_to_y_up）
        "origin_world": origin.tolist(),
        "z_up_to_y_up": Z_UP_TO_Y_UP.tolist(),
        "crop": {"center": list(map(float, center)), "radius": args.radius},
        "bounds_glb": {"min": vy.min(0).tolist(), "max": vy.max(0).tolist()},
    }
    args.dst.with_suffix(".json").write_text(json.dumps(meta, indent=2, ensure_ascii=False))
    print(f"{n0:,} → {n1:,}（切り出し）→ {len(mesh.triangles):,} 三角形: {args.dst}")


if __name__ == "__main__":
    main()
