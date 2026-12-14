# 動画の深度ビューア（SRDDepth）

ブラウザで再生している動画（TikTok・Instagram・YouTube など）を取り込み、Depth Anything V2 Small で深度を出して、
ELF-MN1 に凹凸のある板として立体で出す。

```
専用 Chrome ──(CDP: <video> の位置)──┐
   │ (Windows Graphics Capture)        │
   └──────────────→ depthcast.py ──→ 共有メモリ "SRDDepthCast" ──→ SRDDepth.exe（ELF-MN1）
                    DA2 Small fp16（RTX 2070）
```

## 使い方

```powershell
powershell -ExecutionPolicy Bypass -File tools\depthcast\start.ps1            # TikTok を開く
powershell -ExecutionPolicy Bypass -File tools\depthcast\start.ps1 -Url https://www.instagram.com/reels/
powershell -ExecutionPolicy Bypass -File tools\depthcast\stop.ps1
```

- 動画は **start.ps1 が開く専用の Chrome**（プロファイル `%LOCALAPPDATA%\SRDDepth\chrome`）で見る。
  ふだんの Chrome は既定のプロファイルで DevTools の口を開けないため。Instagram・TikTok のログインはこの Chrome で一度だけ。
- 前に出ているタブの、再生中で一番大きく見えている動画を自動で追う（スクロール・次の動画・窓の移動も追う）。
  専用 Chrome はほかの窓に隠れても再生と取り込みを続ける。
- SRD は同時に 1 アプリしか動かない。Riko.exe・SRDMaps.exe を止めてから起動する（start.ps1 は動いていれば止まる）。
- `-Preview` で SRD に接続しない確認用の窓。

キー（SRDDepth の窓）: ↑↓ 立体の強さ、←→ 全体を前後へ、R 既定に戻す。
ブラウザの操作も SRDDepth の窓からできる: ホイール・PageDown/PageUp・N/B で次/前の動画（ページに ↓↑ キーを送る）、Space で再生/一時停止、M で音を出す（UDP 127.0.0.1:9334 → depthcast → CDP）。設定は `%USERPROFILE%\AppData\LocalLow\NihonGorilla\SRD Depth\depth.json`。

## 手元の動画を流す（撮影・デモ用）

`ドキュメント\SRDViewer\Clips` に mp4 を置いて `python tools\depthcast\clips.py --open`（専用 Chrome が起動していること）。
1 本ずつループし、SRDDepth の窓のホイール・PageDown/Up で次/前。X などに載せるならフリー素材（Pexels は SNS 投稿・加工可、クレジット不要）。
2026-12-14 に深度が映える 4 本（柵の向こうのプードル、猫のアップ、ハイビスカス、ソファの猫）を Pexels から入れた（リポジトリには入れない）。

## 作り

- `tools/depthcast/depthcast.py`: 取り込み・推論・共有メモリ。venv は torch（CUDA）、transformers、windows-capture、
  opencv-python-headless、pywin32、websocket-client。ログは `%LOCALAPPDATA%\SRDDepth\depthcast.log`。
  - 深度は逆深度の 2〜98% を 0〜1 にし、範囲はゆっくり追う（ちらつき対策）。
  - 奥行きの少ない絵（文字だけの画面など）は凹凸を弱める（逆深度の広がりで 0.25〜1 倍）。
  - 手前の物の輪郭を 2px 広げてからぼかす（`--dilate`）。輪郭の引き伸ばしで手前の色が奥へにじむのを減らす。
  - `--window <タイトル>` で専用 Chrome を使わずに任意の窓を取り込む（動画の枠は動きから推測。白地の動画は苦手）。
- `tools/depthcast/browser.py`: 専用 Chrome の起動と CDP。`object-fit` を考えて絵の出ている矩形を出し、
  描画域の子ウィンドウの位置からウィンドウ内の物理ピクセルに直す。
- `depth/`（Unity プロジェクト、`tools/depth-setup.ps1` で SRD Plugin と Calibration を入れる）:
  `DepthCastReader`（kernel32 で共有メモリを開く）、`DepthSurface`（格子を深度で前後に動かす、シェーダー `SRDDepth/DepthSurface`）。
  ビルド: `Unity.exe -batchmode -projectPath depth -executeMethod SRDDepth.EditorTools.DepthSceneBuild.Build`

## 実測（X3、2026-12-14）

| 項目 | 値 |
|---|---|
| DA2 Small fp16 on RTX 2070（364×644） | 15ms（単体）、パイプライン全体で推論 20ms |
| YouTube Shorts（1069×1900 の枠） | 取り込み 30fps → 深度 30〜32fps、SRDDepth の受け取りまで 28ms |
| VRAM | 約 300MB |
| SRDDepth の描画 | Radeon 8060S、60fps 上限 |

## ライセンス

Depth Anything V2 **Small は Apache-2.0**。Base / Large は CC-BY-NC-4.0 なので、配布・公開するものには使わない。
