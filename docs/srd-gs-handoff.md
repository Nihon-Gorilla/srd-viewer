# 3DGS のキャラを ELF-MN1（SRD）に出す: 作り方・読み込ませ方・動きの付け方・表示方法

2026-12-12 時点の引き継ぎ。X3（GMKtec EVO-X3）に ELF-MN1 をつなぎ、Live3D の sample01 を胸像で表示できた所まで。
「確定」は実機か書き出した画像で確かめたこと、「未確認」はまだ確かめていないことを表す。

## 全体の流れ

```
キャラの画像 ─(ComfyUI: H3 + 360 Orbit LoRA)→ 周回動画
  ─(srd-viewer/tools/orbit/prepare.py)→ コマ・背景抜き・カメラ位置（cameras.json）
  ─(train_gs.py, gsplat)→ <名前>.ply
  ─(live3d-gs/tools/live3d_rig.py)→ <名前>.l3d.json + <名前>.l3d.bin.gz（骨と重み）
  ─(X3: BustSceneBuild)→ Unity の GS asset・シーン・Bust.exe → ELF-MN1
```

## 1. 作り方（GS とリグ）

GS とリグはメイン PC で作る（X3 にはこの環境が無い）。詳しい手順は次の 2 つ。

- GS: [orbit.md](orbit.md)（周回動画 → prepare.py → train_gs.py。Web UI `tools/orbit/run_webui.sh` でまとめて回せる）
- リグ: live3d-gs の README（`python tools/live3d_rig.py gs.ply work/<名前> out/<名前> --preview`）

SRD 向けに気をつけること:

- **座標**: prepare.py の出力は、+Y が上、足元が y=0、高さが 1、キャラは -Z を向く。リグも同じ座標で作られる（`.l3d.json` の `space`）。
  ビューアは高さ 1 を前提に箱へ収めるので、この揃え方は崩さない。
- **名前を揃える**: GS asset の名前（= .ply のファイル名）と `<名前>.l3d.json` を同じにする。ビューアは名前でリグを探す。
- sample01 は .ply が 2 つある（data\splats 版 196,816 点、data\live3d 版 199,479 点）。どちらも座標の範囲は同じで、X3 では data\live3d 版を使った。
- 胸像では顔が画面いっぱいに出るので、顔の GS の質がそのまま見える。上下の周回を足す（orbit.md「高さ違いの周回を足す」）と、首を上下に回した時に崩れにくい。SRD は見る人が斜め上から見るので、上の周回は特に効くはず（**未確認**）。
- `<名前>.body.json`（`waist`・`headYaw`・`alignLean` など）は任意。sample01 には無い（既定値で動く）。
  SRD 用に `depthShift`（m、+ で手前）を足した。顔が画面の面に来るよう、キャラごとに `eyedisp.py` で視差の中央値が 0 付近になる値を選ぶ（samurai は 0.011）。
- **侍（samurai、2026-12-12）**: メイン PC の `head_joint/gs.ply` と `head_joint/images/`・`cameras.json` から X3 でリグを作った（`%USERPROFILE%\Downloads\samurai\rig\`）。
  - 実写調の顔なので、アニメ顔の検出が外れる。`head_face.json` の目の位置と、コマ画像で見た口・あごの位置から `face.json` を作り、`--face` で渡した。
  - 兜は頭の一部として、首と一緒に動く。髪の房は 0 本。
  - **首の支点を手で直した**: live3d_rig.py は首の骨の支点を「首（あごの下）の顔の表面」に置く。侍ではこれがあごの前（高さ 0.518、z 0.054）になり、左右に振るとあごが止まって兜が振れた。
    `samurai.l3d.json` の head の pivot を首の付け根の中心 `[-0.001, 0.48, -0.05]`（顔の表面から 10cm 奥）に書き換えた（元は `samurai.l3d.orig.json`）。
  - 支点を奥へ動かすと、腰→首の向きで体を回す `alignLean` が体を大きく回してしまうので、`samurai.body.json` は `{"depthShift":0.011,"alignLean":0}`。
  - 確かめ方: `-l3d-head 0,30` などで頭の角度を固定し、`-l3d-shot` で同じ位置から撮って、元と新を並べる。
  - リグは顔のレイヤーの粒を足した `rig\samurai.ply` を書き出すので、Unity にはこちらを取り込む。
  - `head_expr/expr.npz`（表情の差）は `--expr` の形式（export_expr.py の json）になっていないので、まだ使っていない（**未確認**）。
  - リグを作る Python の環境は `<作業フォルダ>\venvs\live3d`（live3d-gs の requirements）。

## 2. 読み込ませ方（X3 の Unity プロジェクト）

置き場所（X3）:

| もの | 場所 |
|---|---|
| Unity プロジェクト | `<作業フォルダ>\srd-viewer\unity`（Unity 6000.0.64f1） |
| live3d-gs の clone | `<作業フォルダ>\live3d-gs`（読むだけ。変更・push しない） |
| sample01 の入力 | `%USERPROFILE%\Downloads\sample01\bust_input\`（sample01.ply とリグ 2 つ） |

`unity/Packages/manifest.json` は live3d-gs の 2 パッケージを `file:<作業フォルダ>/live3d-gs/...` で読む（メイン PC の `<作業フォルダ>\live3d-gs` と同じ場所）。

1 コマンドで、取り込み・シーン作成・書き出しまでできる（`Assets/SRDViewer/Splat/Editor/BustSceneBuild.cs`）:

```powershell
& "$env:USERPROFILE\Unity\Editors\6000.0.64f1\Editor\Unity.exe" -batchmode -projectPath <作業フォルダ>\srd-viewer\unity -executeMethod SRDViewer.Editor.BustSceneBuild.Build -bust-ply %USERPROFILE%\Downloads\sample01\bust_input\sample01.ply -logFile %USERPROFILE%\Unity\bust-build.log
```

この処理の中身:

1. Graphics API を Direct3D12 にし、URP の Renderer に GaussianSplatURPFeature を足す。GS は DX11 では動かない。
2. .ply から `Assets/GaussianAssets/<名前>.asset` を作る（品質 Medium）。作り済みならそれを使う。
3. .ply と同じフォルダ（`-bust-rig <dir>` でも指定できる）の `<名前>.l3d.json` / `.l3d.bin.gz` / `.body.json` を `StreamingAssets/Live3D/` にコピーする。
4. `Assets/Scenes/Bust.unity` を作る。PortraitSRDisplayManager の下に DisplayVolume ＞ ModelRoot を置き、SplatModels に asset を入れ、背景用の SrdBackdrop を付ける。置き方は 4 章。
5. `unity/Builds/Bust/Bust.exe` に書き出す。

複数のキャラを入れるときは、`-bust-ply` に .ply を `;` で区切って渡す。再生中に N / P で切り替えられ、`-model <名前>` で最初に出す 1 体を選べる（何も付けないと前回の 1 体）。
今の Bust.exe には sample01 と samurai が入っている（`-bust-ply "...\sample01\bust_input\sample01.ply;...\samurai\rig\samurai.ply"`）。
GS asset・sample01 のリグ・Builds はリポジトリに入れていない。

## 3. 動きの付け方（Live3D）

- GS を表示すると、`Live3DAvatar`（`Assets/SRDViewer/Live3D/Live3DAvatar.cs`）が同じ名前のリグを見つけて `Live3DRig` を付ける。首・まばたき・口・髪の揺れが付く。
- 既定で胸像（`bustUp`）になり、腰から上を箱の高さの 7 割に収める。
- **首の追従（確定）**:
  - 見る人の目の位置を追う。目標は SRD Plugin の `WatcherAnchor` で、顔の追跡に合わせて動く。
  - Main Camera は SRD の表示に使われず、既定の位置 (0,1,-10) に置いたままなので、目標にしてはいけない。
  - 追う割合は 1、上下・左右の上限は 35°。
- **座標の裏返りと符号（確定、ここが一番の落とし穴）**:
  - GS の Transform は奥行き方向が裏返っている（行列式 < 0）。
  - Live3DRig は自分の Transform の中で目標の向きを測るので、目標をそのまま渡すと首が上下も左右も逆に回る。
  - `Live3DAvatar.UpdateLookProxy` で、目標を箱の向き（正面 -z、上 +y）で測り直し、上下と左右を反転して、代わりの目標（`Live3DLookTarget`）として渡している。
  - 向きや符号を変えたら、必ず全軸をまとめて確かめる。手順は 5 章の `-l3d-target` / `-l3d-shot`。
  - SRD の目のカメラの書き出しは見る人の頭の位置で動くので、向きを比べるのには使えない。
- 状態ごとの体の動き・仕草（待機・考える・手を振る など）は `AvatarController` があるときに付く。今の胸像のシーンには入れていないので、首の追従・まばたき・髪の揺れだけ（[live3d.md](live3d.md)）。体の動きを足すなら AvatarSetup を加えて確かめる（**未確認**）。

## 4. 表示方法（ELF-MN1）

### 起動

```powershell
<作業フォルダ>\srd-viewer\unity\Builds\Bust\Bust.exe -force-device-index 1 -srd-autoconnect
```

- `-force-device-index 1` を付けると Radeon で描く。SRD は DX12 でも動く（**確定**）。
- RDP でつないでいる間は、SRD に何も出ない。実機の見え方を確かめるときは X3 の前に座る。
- Spatial Reality Display Settings で頭の追跡などを設定する。Hub のサインインと Plugin の同意はユーザーが行う。

### 置き方の方針（今日の二重像の検証で決めた、確定）

ELF-MN1 では左右の像が少し漏れる（クロストーク）。二重に見えるかどうかは、明暗の差と手前への飛び出し量で決まる。描画の計算・合成・プラグインは公式アプリ Animates と同じで、実装のずれではない。

| 場面 | 二重に見え始める所 |
|---|---|
| 黒地に明るい棒 | ±2cm（左右のずれ 30px） |
| 明るい背景（0.75）に暗い棒 | 手前 -3cm だけ二重。奥は +5cm（70px）まで一重 |
| Animates の窓枠（暗い枠・明るい空） | 60〜90px のずれでも、正面からは一重。強い角度で二重 |

なので:

- 見せたい物（顔）は画面の面の近くに置く。
- 手前への飛び出しは 2cm 未満にする（1cm 以内が安全）。奥は明るい背景なら 5cm まで大丈夫。
- 黒い背景は使わない。背景は明るめ・低コントラストにする（今は SrdBackdrop の灰 0.62,0.6,0.58。`-srd-bg r,g,b` で変えられる）。

胸像の置き方（BustSceneBuild がやる）:

- 箱（DisplayVolume）を画面の中心に置き、画面と同じく 25° 奥へ倒す。人物が画面の面に沿って立ち、斜め上から見る目には正面に近く見える。
- 箱をさらに 0.9cm 奥へ下げる。左右の目の画像で、視差は中央値 1px、手前 -17px、奥の髪 31px。
- 画面の大きさは 0.068 × 0.136 m。画面の四隅は、下辺が y=0,z=0、上辺が y=0.1233,z=0.0575（PortraitSRDisplayManager の座標、m 単位、拡大なし）。
- 自動回転は切ってある（Space で回せる）。

### ほかの注意（ソニーの MN1 Unity Tips と今日の作業から）

- **Spatial Clipping**: 投影の奥行きを変えるので、奥行きを使うシェーダーが崩れることがある（ソニーの Tips）。サンプルで切り替えても見え方は変わらなかった。
- **影**: シーンを拡大すると影の距離が足りなくなり、影が消える。影の距離 20 で消え、60 に戻した。二重の影は明暗の差が大きいことで目立った。
- **SSAO**: PC_Renderer で切ってある。
- 画面に貼り付ける UI（Screen Space）は使わない。カメラの重ね（Camera Stacking）は使えない。VSync は切る（ソニーの Tips）。
- MN1 では、クロストークの調整（Xtalk）・画面の傾き（SystemTilt）は効かない。前者は値を受け付けるが 0 のまま、後者はエラー -4。ランタイムに保存される設定（Crosstalk Correction のモード、Pose Smoother）は、アプリを閉じても残る。

## 5. 確かめる道具（X3、`srd-viewer/tools/srd-check` と起動引数）

| 引数 / スクリプト | 用途 |
|---|---|
| `-srd-dumpeyes` | 8 秒後に左右の目の画像・合成画像（png / exr）と、合成シェーダーの値・頭の位置を `%USERPROFILE%\AppData\LocalLow\NihonGorilla\SRD Viewer` に書き出す |
| `tools/srd-check/eyedisp.py <dir>` | 左右の目の画像の視差の分布（px、+ が奥）。置き方の確認に使う |
| `-srd-test` / `-srd-bright` / `-srd-wmap` | 奥行きの棒（-3〜+5cm）の場面／明るい背景版／左右の振り分けの地図（SRDSamples のビルドで使う） |
| `separate.py`・`regions.py` | SRD の出力を左右の像に分けて視差を測る（Animates との比較に使った） |
| `-l3d-target x,y,z` | 首が見る目標を固定する（ワールド座標、m） |
| `-l3d-shot x,y,z` | 7 秒後、その位置の固定カメラから顔を撮る（`l3d_shot.png`）。目標と同じ位置から撮ると、正しければ顔はカメラを向く |
| `-l3d-head p,y` | 首の角度を直接固定する |
| ログ `[Live3DLook]` | 2 秒ごとに目標と首の角度を出す |

X3 では、SRD の画面を取り込むことも自分でできる。デスクトップの x=-3840+1380、幅 1080、高さ 2160（DPI 対応で CopyFromScreen）。

## 未確認・次にやること

- 体の動き（AvatarController の状態・仕草）を胸像のシーンで付けたときの見え方
- 上下の周回を足した GS で、首を上下に回したときの崩れ方
- 表情の差（`--expr`）付きのリグを SRD で見たときの見え方
- 体全体（`bustUp` 切り）を ELF-MN1 の小さな画面でどう見せるか
- Unity 6.0（X3）と 6.3（Animates）の違いが見え方に効くか（今のところ差は見つかっていない）
