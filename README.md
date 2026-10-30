# SRD Viewer（ELF-MN1 用の表示アプリ）

Night sim のメッシュや生成した 3D モデルを、ソニーの空間再現ディスプレイ ELF-MN1（6 型・縦置き）で卓上ジオラマとして眺めるための Unity アプリ。

## 中身

| 場所 | 役割 |
|---|---|
| `tools/decimate_mesh.py` | Night sim の `mesh.ply` → 切り出し・間引き・Z-up→Y-up・原点合わせ → 頂点色つき `.glb` と元座標に戻す `.json` |
| `unity/Assets/SRDViewer/Scripts/ModelLibrary.cs` | `StreamingAssets/Models`（または起動引数 `-models <dir>`）の glb/gltf を glTFast で読む。N / P で切り替え |
| `unity/Assets/SRDViewer/Scripts/DisplayVolume.cs` | モデルを収める箱（m 単位）。読み込んだモデルを箱に収まる大きさにし、底を揃える |
| `unity/Assets/SRDViewer/Scripts/TurntableController.cs` | モデル側を回す・拡大（SRD ではカメラは目の位置で決まるので動かさない） |
| `unity/Assets/SRDViewer/Scripts/ViewerHud.cs` | 操作説明とモデル名（H で消す） |
| `unity/Assets/SRDViewer/Editor/CreateViewerScene.cs` | メニュー「SRDViewer / ビューアをシーンに置く」でシーンを組む |

## ELF-MN1 の SDK の状況（2026-10-30 時点）

- 開発者サイト（2026-10-28 開設）: https://xyn.sony.net/ja/developer/spatial-reality-display-mini
- Windows 向けの Unity Plugin と Spatial Reality Display Settings は **まだ「Coming soon」**（https://xyn.sony.net/ja/developer/setup/spatial-reality-display-mini/download-info2 ）。製品は 2026-12-11 発売。
- 手順書の要点: **URP の新規プロジェクト**に `srdisplay-unity-plugin.unitypackage` を入れる。Prefab は縦置き用の `PortraitSRDisplayManager`。Windows は全 Quality Level で VSync を Don't Sync。
- **実機なしでも動かせる**: Project Settings > Spatial Reality Display の「Run Without Spatial Reality Display」をオン。Game タブで右ドラッグ・ホイールで視点を動かせる。Active Input Handling は「Input Manager (Old)」か「Both」。
- 推奨 PC: Windows 11、RTX 2070 Super 以上、USB-C（DP Alt Mode、4K60P）か DisplayPort + USB 2.0。

Plugin が出るまでは、SRD 抜きで普通のカメラを置いて動作を確認し、出たら Prefab の下に `DisplayVolume` を移す。

## セットアップ

1. **Unity Hub で Unity 6.3 LTS（6000.3）を入れ（SRD の Plugin が対応をうたうのは 2022.3 / 6 / 6.3 まで）、「Universal 3D」テンプレートで新規プロジェクト**を、このリポジトリの外（どこでもよい）に作る。
2. できたプロジェクトの `Packages/` と `ProjectSettings/` を、このリポジトリの `unity/` にコピーする。以後は Unity Hub の「Add」で **`unity/` を開く**（`Assets/SRDViewer` がそのまま入っている）。別の場所のプロジェクトを使うときは、`unity/Assets/` の中身をそのプロジェクトの `Assets/` に重ねてコピーする。
3. エディタに戻ると `Assets/SRDViewer/Setup` が**自動で**glTFast（`com.unity.cloud.gltfast`）を入れ、Active Input Handling を **Both** にする（再起動を聞かれたら「再起動」）。やり直しはメニュー **SRDViewer > プロジェクトを設定**。ビューア本体は glTFast が入るまでコンパイルされない（asmdef の defineConstraints）ので、入る前にエラーは出ない。
4. 新しいシーンで、メニュー **SRDViewer > ビューアをシーンに置く**。
   - Plugin が無い間: 再生すると Main Camera を箱の正面（少し上から見下ろす位置、near clip 0.01）に自動で寄せる（DisplayVolume の Preview Camera）。
   - Plugin が来たら: Plugin を入れ、`PortraitSRDisplayManager` をシーンに置いてからメニューを実行し直すと、その下に入る。Run Without をオンにすれば実機なしで確認できる。
5. `Assets/StreamingAssets/Models/` に `.glb` を置いて再生する。

## Night sim のメッシュを入れる

WSL の nightsim の環境（`nightsim-base`、open3d 0.20.0 がある）で:

```bash
python tools/decimate_mesh.py runs/<run>/mesh_core/mesh.ply out/scene.glb --target-tris 500000
# 一部だけ（中心 x,y と半径 m）
python tools/decimate_mesh.py runs/<run>/mesh_core/mesh.ply out/crop.glb --center 120,4 --radius 40
```

`out/*.glb` を Windows 側の `unity/Assets/StreamingAssets/Models/` へコピーする（glb はリポジトリに入れない設定）（`\\wsl$\...` から）。
`.json` には元の三角形数・切り出し・元の world 座標へ戻す原点が入る（ステップ 3 の俯瞰で走行の座標に戻すのに使う）。

## 操作

| 操作 | 内容 |
|---|---|
| 左ドラッグ | 回す（上下は ±60°） |
| Shift + ホイール | 拡大縮小（ホイールだけは RunWithout の視点移動に使われるため） |
| Space | 自動回転のオン・オフ |
| R | 元に戻す |
| N / P | 次・前のモデル |
| H | 説明の表示 |

## 確認済み・未確認

- 確認済み: `decimate_mesh.py` は合成メッシュ（49,152 三角形、world 座標が原点から離れたもの）で、切り出し → 2,000 三角形 → glb に `POSITION / NORMAL / COLOR_0` が入ることを確かめた。
- 未確認: Unity のスクリプトはこの環境に Unity が無いのでコンパイルしていない。最初に開いたときのエラーは知らせてほしい。
- 未確認: `DisplayVolume` の既定の大きさ（7.5 × 15 × 7.5 cm）は 6 型縦置きの画面からの仮の値。Plugin・実機で見える範囲に合わせる。

## 次のステップ

1. ✱ 土台のビューア（これ）
2. ComfyUI で 3D モデルを作る手順（無料・ローカル、RTX 4090）
3. 配光を頂点色に焼いた glTF の書き出しとプロファイル比較（Night sim 側）
4. 俯瞰モード（chain.json で走行をつなぎ、tracks.json の他車・歩行者を再生）
