# 周回動画 → 3D（Gaussian Splatting）

キャラクターの画像から、MiniMax H3 の 360 Orbit LoRA で周りを一周する動画を作り、
それを 3D Gaussian Splatting（GS）にしてビューアで眺める手順。

```
画像 ─(ComfyUI: H3 + 360 Orbit LoRA)→ 動画 ─(prepare.py)→ コマ・背景抜き・カメラ位置
     ─(train_gs.py、gsplat)→ gs.ply ─(UnityGaussianSplatting)→ ビューア
```

## まとめて回す（Web UI）

周回動画を 1 つのフォルダに入れ、Web UI でフォルダを指定すると、まだ .ply が無い動画を 1 本ずつ GS にする。

```bash
bash tools/orbit/setup_env.sh      # 初回だけ。WSL に srd-orbit 環境（rembg・pycolmap・ffmpeg）を作る
bash tools/orbit/run_webui.sh      # → http://localhost:8095
```

Windows からは `tools\orbit\OrbitGS.cmd`（デスクトップのショートカット「Orbit GS」）をダブルクリックすると、
WSL で Web UI を起動してブラウザを開く（動いていればブラウザを開くだけ）。止めるにはタスクバーの「Orbit GS」のウィンドウを閉じる。

- 1 本ごとに 背景抜き → カメラ位置 → 重なった周回を自動で外す → 学習（nightsim-gsplat 環境）→ `<置き場>/<名前>.ply` と確認画像 `<名前>.png`。
- できている .ply は飛ばす（「全部やり直す」でやり直す）。1 本が失敗しても次に進む。
- コマンドだけで回すなら `python tools/orbit/batch.py <動画のフォルダ> --splats <置き場>`。
- Unity ではメニュー **SRDViewer > GS のフォルダをまとめて取り込む** で置き場を選ぶと、まだ取り込んでいない .ply をまとめて足す。

## 1. 動画を作る（ComfyUI）

- テンプレート「MiniMax H3 Image to Video」（first/last frame）に `LoraLoaderModelOnly` で
  `minimax_h3_flf2v_lora_v1.safetensors` を挟む。最初と最後のコマに同じ画像を入れる。
- 推奨: 768×768 前後、73 コマ、28 ステップ、CFG なし、プロンプトはモデルカードの文をそのまま。
- ライセンスは MiniMax H3 のコミュニティライセンス（商用は別途許可が要る）。

## 2. コマ・背景・カメラ位置（prepare.py、CPU で数分）

```bash
bash tools/orbit/setup_env.sh   # srd-orbit 環境（背景抜きは GPU、1 コマ 0.4 秒）
python tools/orbit/prepare.py orbit.mp4 work/chara
```

- コマを切り出し、BiRefNet（rembg）で背景を抜き、COLMAP（全組み合わせの照合）でカメラ位置を求める。
- 座標はカメラが回る円の軸を +Y、足元を y=0、中心を原点、対象の高さを 1 に揃える。
- `work/chara/report.txt` に登録できたコマ数と再投影誤差が出る。全コマ登録・誤差 1 px 前後なら良い。
- 生成した動画はつなぎ目で角度が飛ぶことがある（`cuts.json` の `cuts_after`）。COLMAP は全組み合わせで
  照合するので飛んでも一周つながる。切れ目のあとで既に撮った角度に戻ったコマは、自動で学習から外す
  （`cameras.json` の `auto_drop`。残すなら `--keep-overlap`）。ほかに外したい区間は `--drop 50-56`。

### 高さ違いの周回を足す（2026-10-31）

水平の周回だけだと、上下（頭頂・顎の下）の情報が無く、Live3D でうつむく・見上げると崩れやすい。
カメラを上・下にした周回動画を足すと 1 つの GS にまとめて学習できる。

```bash
python tools/orbit/prepare.py chara.mp4 chara+high.mp4 chara+low.mp4 work/chara
```

- 1 本目は元の水平の周回にする（正面と +Y の向きは 1 本目で決める）。
- コマの番号は 1 本目 0001〜、2 本目 1001〜、3 本目 2001〜（`--drop` もこの番号）。
- 同じ人物・服・解像度であること。焦点距離は全部で 1 つとして解く。`report.txt` に動画ごとの登録数が出る。
  足した動画の登録数が少ない時は、生成した絵が 1 本目と食い違っている（別の絵として扱えない）。
- batch.py・Web UI は、同じフォルダの `<名前>+<何か>.mp4` を `<名前>.mp4` の追加の周回として自動で使う。
  動画ごとに使わないコマは、同じ名前の `.drop.txt`（例 `chara+rise.drop.txt` に `105-124`）で指定する。
- 縦に振る動画（正面で上→下→正面に戻る）も足せる。重なった周回を外す判定は左右・上下の両方の向きで見て、
  前の動画・前の区間で撮った向きから 3 度以内のコマだけ外す（縦振りが水平の周回と交わる正面のコマなど）。
- 確認（2026-10-31、sample01）: LoRA なし・最後のコマ無しの片道（rise）で真上近くまで上がれた。下から（dip）は前に寄りがち。

### 白い髪など模様の少ないキャラ（2026-10-31）

- COLMAP には元の解像度（既定で幅 1088 まで、`--colmap-width`）の画像を、明るさのコントラストを上げて（CLAHE）渡す。
  学習用の画像は `--width` のまま（焦点距離などは換算する）。
- それでも 1 本目の周回で登録できなかったコマ（白い髪の背中など）は、前後の登録できたコマから角度を番号で割り振って補う
  （`cameras.json` の `interpolated`、40 コマまで。`--max-interp-gap 0` で補わない）。
- 円の中心は、カメラの位置の平均ではなく円の当てはめで求める（背中のコマが無くても中心がずれない）。

## 3. GS を学習する（train_gs.py、RTX 4090 で数分）

WSL の nightsim の `nightsim-gsplat` 環境（torch + gsplat が入っている）で:

```bash
python tools/orbit/train_gs.py work/chara            # → work/chara/gs.ply、確認画像 check.png
python tools/orbit/train_gs.py work/chara --steps 15000
```

- 8 コマに 1 コマを学習に使わず、白背景での PSNR と `check.png`（左 = 学習結果、右 = 動画）で確かめる。
- 毎ステップ背景の色を変えて重ねるので、背景に溶けた浮きゴミが残りにくい。

## 4. Unity で表示する

1. メニュー **SRDViewer > GS を使えるようにする**。UnityGaussianSplatting（aras-p、MIT）を git の URL で入れ、
   Windows の Graphics API を Direct3D12 にする（このパッケージは DX11 では動かない。エディタの再起動が要る）。
2. 再起動・コンパイルの後、**もう一度同じメニュー**を実行すると、URP の Renderer に `GaussianSplatURPFeature` が足される。
3. ビューアのシーンを開き、メニュー **SRDViewer > GS（.ply）を取り込む** で `gs.ply` を選ぶ。
   `Assets/GaussianAssets/` に asset ができ、シーンの `SplatModels` に足される。シーンを保存する。
4. 再生すると、N / P の一覧で glb の後ろに並ぶ。ply は右手系なので Z を反転して置く（`SplatModels.mirrorZ`）。

取り込みが失敗する時は、Tools > Gaussian Splats > Create GaussianSplatAsset で作り（Import Cameras は外す）、
できた asset を選んで **SRDViewer > 選んだ GS をビューアに足す**。

注意（未確認）: 空間再現ディスプレイの Plugin が Direct3D12 で動くかはまだ確かめていない。DX11 しか使えない場合は、
GS は Plugin なしの確認用になる。

## 確認済み・未確認（2026-10-31）

- 確認済み: `022_orbit_00001_.mp4`（1088×1920、124 コマ、24 fps）で `prepare.py` を通し、
  124 / 124 コマ登録、再投影誤差 1.0 px（背景抜きは CPU で約 17 分）。54 コマ目の直後でカメラが約 230° から 60° に戻る切れ目があった。
  点群をカメラに投影して、各コマのキャラクターに重なることを確かめた。
- 確認済み: 同じデータで `train_gs.py`（gsplat 1.6.0・torch 2.9.1+cu128・RTX 4090、既定の 10,000 ステップ）が 47 秒で通った。
  92,903 点、`gs.ply` 23 MB、確認用 15 コマの PSNR 25.44 dB。形・顔・服の柄は出るが、髪の先・指先・細い髪の束はぼやける。
- 確認済み: PC（RTX 4090、WSL）で batch.py を 022 の動画に通して 205 秒（背景抜き 46 秒・COLMAP 52 秒・学習 59 秒、初回はモデルの取得 +48 秒）。
  重なった周回 55〜90 を自動で外し、PSNR 27.1 dB、見た目は手で外した chara022 と同程度。Web UI も起動を確認。
- 確認済み: UnityGaussianSplatting（1.1.2、2026-10-25 の main）で Unity 6.6・URP・DX12 のエディタに chara022（544 幅・周回を外した版）を表示できた（実機・SRD の Plugin はまだ）。

## メッシュとの比較（2026-10-31）

`tools/orbit/mesh_gs.py work/chara` で gs.ply を頂点色つきの mesh.glb にできる（GS の深度を TSDF で統合、nightsim-gsplat 環境）。
確認用 15 コマ（544x960・白背景）で比べると、メッシュは GS より約 3 dB 悪い。

| | PSNR | サイズ |
|---|---|---|
| GS 544 | 25.4 dB | 23 MB |
| GS 1088 | 25.3 dB | 40 MB |
| メッシュ 544 | 22.2 dB | 22 MB（82 万面） |
| メッシュ 1088 | 21.9 dB | 97 MB（366 万面） |

メッシュは表面がデコボコで、髪が塊になり、細かい柄が頂点色で崩れる。表示は GS を使う。

## 重なった周回を外す（2026-10-31）

1088 幅で背景を抜き直し（work022_1088m）、30,000 ステップで全コマ（gs_all）と 55〜88 を外した版（gs_drop）を比べた。
評価は 544x960・白背景、3 つとも学習に使っていないコマ。

| | 拡大マスク版 | gs_all | gs_drop |
|---|---|---|---|
| PSNR（1 周目の 6 コマ: 9,17,25,33,41,49） | 25.93 | 25.51 | **26.53** |
| PSNR（外した周回の 4 コマ: 57〜81） | 24.69 | 24.71 | 22.10 |

- gs_drop は残したコマの視点で約 1 dB 良く、細い毛束が戻る。外した周回は 1 周目と絵が合っていない。
- 後ろ髪の灰色の残像は 3 つとも残る。出るのは約 150〜215° の視点で、55〜88 が主な原因ではなさそう（未検証）。
- マスクを抜き直しても数値はほぼ変わらない。
- 学習は 1 本 6 分ほど。表示には gs_drop を使う。

## 向きを取り違えたコマを見つける（2026-11-16）

黒い甲冑の背中など模様の少ない所で、COLMAP が背中のコマを横向きとして登録することがある。
登録数（124 / 124）や再投影誤差（1 px 前後）では分からず、学習した GS の確認画質だけが低い（侍: 14.9 dB）。

```bash
python tools/orbit/check_frames.py work/chara --below 18   # コマごとの PSNR と、外す候補の --drop
python tools/orbit/train_gs.py work/chara --drop 16-22,43-56
```

- 正しく登録できたコマは 21〜26 dB、取り違えたコマは 10〜17 dB と分かれる。侍では外すと確認用のコマの PSNR が 17.1 → 22.2 dB。
- 同じ番号が何コマも同じ方位（例 43〜51 が全部 -75 度）になっているのも取り違えの印。
- 登録の閾値（inlier の最小数など）を緩める案は、登録数は 74 → 121 に増えたが取り違えも増えたので採らなかった。
- 正面の見た目だけを使う動画なら、正面 ±60 度のコマだけで学習するのが確実（侍: 23.3 dB）。

## 表情の差分の周回をまとめる（2026-11-16）

目を閉じた・横を見たなど、元の絵の一部だけ変えた差分から周回を作る時は、同じシードでもカメラの動きが 1 コマほどずれる。
差分を別々に COLMAP にかけると正面が登録できないこともある（侍の閉じた目: 74 / 124、正面が全部抜けた）。
元の周回と差分を 1 回の prepare.py に渡すと、全部が同じ座標に入るので位置合わせが要らない。

```bash
python tools/orbit/prepare.py base.mp4 closed.mp4 lookl.mp4 lookr.mp4 work/joint --keep-overlap \
    --drop 16-107,124,1016-1107,1124,2016-2107,2124,3016-3107,3124   # 各動画の正面側だけ残す
python tools/orbit/train_gs.py work/joint --drop 1001-3999            # GS は元の絵のコマだけで
```

侍では 4 本 × 31 コマが全部登録でき（誤差 0.92 px）、同じ番号のコマの方位の差は 1 度以内だった。

## 動かす時の注意（2026-11-16）

- 周回の生成と GS の学習を同時に流すと、両方とも 10 倍以上遅くなる（学習 6 分 → 100 分。ComfyUI が RAM 30 GB・VRAM 23.6 GB に加えて共有メモリまで使う）。GPU の仕事は 1 本ずつにし、周回は 1 本ごとに ComfyUI を起動し直す。
- H3 の周回を 768×960 にすると 1 ステップが 12 分を超えた（544×960 は 1 本 10〜15 分）。顔の細部が欲しい時は解像度を上げず、頭と胸だけを切り出して 544×960 で周回する。
- gsplat の absgrad（grow_grad2d 0.0008）は、確認用の画質が既定と同じ 23.34 dB で粒が 2 割少ないだけだったので、既定は変えていない。
