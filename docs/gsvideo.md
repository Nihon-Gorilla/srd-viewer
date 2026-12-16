# GS を Unity なしで動かして動画にする（tools/gsvideo、2026-11-16）

1 枚の絵から作った GS を、まばたき・視線・首・呼吸で「生きているように」動かし、Python（gsplat）で直接描いて mp4 にする。
Unity も人の操作も要らず、台本の JSON 1 つから無人で完走する。リアルな AI 生成人物（侍、腕は動かさない）で作った。

```
元の絵 src.png ─ edit.py（P-H3-Image の参照編集: 目を閉じる・左を見る）─ composite.py（目の周りだけ元の絵に貼る、右は --mirror）
   │                                                                        │
   └──────────── orbit.py（H3 + 360 Orbit、全部同じシード）──────────────────┘
        → prepare.py に 4 本まとめて渡す（正面側のコマだけ）→ train_gs.py（元の絵のコマだけ）→ check_frames.py
        → train_expr.py（同じ粒で目の表情を学習）→ render_video.py <台本.json>
```

作業フォルダ（`src.png`・`face.json`・台本を置く所）で実行する。`orbit.py` / `edit.py` は ComfyUI の venv、
ほかは WSL の gsplat の入った環境（composite.py は cv2 4 系のある stdgen 環境）。

## 手順と確かめること

1. `orbit.py <名前> <x0,y0,x1,y1> 544 960 MiniMax_H3_360Orbit_022_no_music 43 [絵]` で周回（ComfyUI は COMFY_URL、既定 8189。ComfyUI のフォルダは環境変数 COMFY_ROOT）。
   - 768×960 は 1 ステップ 12 分を超えて実用にならない。顔を細かくしたい時は解像度ではなく切り出しを頭〜胸に狭める
     （侍: 顔の幅 120 px → 約 260 px、正面側のコマの画質 21〜26 → 26〜28 dB）。
   - 周回の生成と GS の学習を同時に流さない（両方 10 倍以上遅くなる）。周回は 1 本ごとに ComfyUI を起動し直して閉じる。
2. `edit.py closed "<指示>"` → `composite.py edit_closed_raw.png eyes_closed.png`。目線は大げさになりやすいので
   「the eyelids keep the same narrow shape… not widened」のように形を保つ指示を入れ、左右の片方だけ作って `--mirror` で反対を作る。
   composite.py の `EYES` / `FACE` は絵ごとに書き換える。
3. 差分の周回も同じシードで作る。ただしカメラの動きは 1 コマほどずれるのでカメラは流用できない。
   4 本をまとめて prepare.py に渡す（docs/orbit.md「表情の差分の周回をまとめる」）。
4. `check_frames.py` でコマごとの画質を見て、向きを取り違えたコマ（10〜17 dB）を外す。
5. `face.json`（学習画像の画素で目・首・頭の切れ目・胸）を書き、`exp/mark_face.py` 相当で 1 コマ目に重ねて確かめる。
   `FACE_JSON=face.json python train_expr.py 15000 closed:joint:1 lookl:joint:2 lookr:joint:3`（2〜3 分）。
   出力の `expr/check.png` で、閉じた目・左右の目線が出ているかを見る（半分の段は点々が出る）。
6. `python render_video.py shot.json`。描いたコマは `frames/<名前>/` に残り、止めても続きから描く。

## 台本（例）

```json
{
 "base": "head_joint", "expr": "head_expr/expr.npz", "face": "head_face.json",
 "out": "out/samurai_alive_v2.mp4", "fps": 30, "seconds": 14, "width": 1080, "height": 1350,
 "zoom": 0.85, "target_below": -0.12,
 "bg": "dark", "drop_white": 0.8, "drop_gray_above": 555, "drop_green": 0.08,
 "cam": [[0, -14, 2, 1.0], [7, 0, 0, 0.94], [14, 12, 1, 0.9]],
 "look": [[3.0, "l", 1.3], [6.6, "r", 1.1], [10.8, "l", 0.7]],
 "blink": [1.6, 5.2, 8.6, 8.95, 12.6], "nod": [[9.6, 3.5, 1.4]],
 "follow": 5.0, "breath": [4.4, 1.0],
 "motion_blur": [8, 1.0], "blink_timing": [0.09, 0.05, 0.18]
}
```

- `cam`: [秒, 方位, 仰角, 距離の倍率] をなめらかにつなぐ。`target_below` は首の支点から見る所までの下がり（高さ 1 に対して、負なら上）。
- `look`: [秒, "l"/"r", 保つ秒]。目は 0.12 秒で動き、首は 0.25 秒遅れて `follow` 度だけ付いてくる。
- 首は face.json の頭の範囲の重みで、粒の向き（共分散）ごと回す。息は胸を前へ 1.2% ふくらませ上半身を 1.8 mm 上げる。体ごとごくわずかに揺れる。
- `drop_white` / `drop_gray_above` / `drop_green`: 白背景から入り込んだ粒（兜の前立ての内側、切り出した肩の縁）を消す。暗い背景で浮くため。
- `motion_blur`: [時点の数, シャッター（コマ）]。まばたき・目線が動いている間だけ 1 コマの間を何時点か描いて平均する。
  表情の途中（閉じ量 0.3〜0.7）は粒が重なって目元に明るい点々が出てちらつくため（侍: 目元の隣のコマとの差の最大 7.8 → 5.9）。
