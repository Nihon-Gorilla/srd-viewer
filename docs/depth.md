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

## 手で操作する（ELF-MN1 のカメラ、試作・既定 OFF）

ELF-MN1 は SRD のアプリが動いている間だけ USB カメラ「SR Display MN」として見え、IR と深度を交互に出している。
`tools/depthcast/handnav.py` が IR だけを読み（OpenCV の Media Foundation で生のまま、480x656 の 16bit）、MediaPipe Hand Landmarker で手の 21 点を取って
SRDDepth.exe へ UDP 127.0.0.1:9335 で送る（`DepthSurface.HandCommands`）。音・サイト・位置・3D の設定は SRDDepth が持ち、next / prev はそこから 9334 で depthcast に戻る。

起動: `start.ps1 -Hand`（または `depthcast.py --hand`、`%LOCALAPPDATA%\SRDDepth\hand.json` に `{"enabled": true}`。ほかの項目は handnav.DEFAULTS を上書き）。

誤認を減らすため「形を作って止める（モードに入る）→ その形のまま動かす（操作）」の 2 段。手を出しただけ・動かしただけでは何も起きない。
向きは見ている人から見た向きで、右手・左手どちらも同じ。手の操作を使っている間は、SRDDepth の画面の上に「認識の状態の板」が出る
（今の形・止めるゲージ・モード・設定の値・直近の操作・操作一覧。handnav が `status {json}` を 10 回/秒送り、1 秒届かなければ消える）。

**どの操作も「グーを 0.2 秒 → 1 秒以内に目的の形」の順の時だけ効く**（グー 1 回で操作 1 回。続けて送る時はもう一度グーを挟む）。
グーを経ずに出た形・グーから 1 秒より後に出た形は何もしない。

| 形（止める時間） | 動き | 操作 |
|---|---|---|
| 指さし ☝ / 👇（0.25 秒 + 0.15 秒） | 人差し指を上に向けて止める / 下に向けて止める | ☝ = 前の動画、👇 = 次の動画 |
| ピース ✌（0.2 秒） | 左へ / 右へ（幅の 0.85 倍、斜めでも可） | 次 / 前のサイト |
| 親指 👍（0.6 秒） | そのまま（親指の先を人差し指の付け根より上に） | 音のあり・なし |
| パー ✋（3 秒、位置・遠近・傾きをほぼ動かさず） | — | 設定モードに入る（位置・3D の強さは設定モードの中でだけ変わる） |
| 設定中: パー ✋（0.3 秒） | 押す / 引く | 奥へ / 手前へ（入った時の手が基準） |
| 設定中: L 字（0.3 秒） | 手首をその人から見て右へ回す / 左へ回す | 3D を強く / 弱く（90° で 2 倍） |
| 設定中: グー ✊（2 秒） | — | 保存して出る（握り始める前の値。保存はこれだけ） |
| 設定中: 手を下ろす・10 秒そのまま | — | やめる（入る前の値に戻す） |

2026-12-25 の変更: 上下送りを「指をサッと振る」から「指の向きで止める」に変えた（振る動きは上下の取り違えが多かった）。
実機で設定モードに意図せず入った（L 字 1 秒、13:19〜13:25 に 9 回）ので、入り方をグー→パー 3 秒に、決定をグー 2 秒に変え、全部の操作をグー経由にした。
グー経由にした分、形を止める時間は短くした。録画（12/16、12/25）では、グーを経ない区間（各形を止めた区間・ふつうに動かす区間）の操作は 0 になった。
手のひらを上 / 下に向けて指を振る案も録ったが、手のひらが上だと指さしと読めない（親指やパーに見える）コマが多く、使わなかった。
3D の強さは L 字のピンチ（グーに戻す時に誤認した）から L 字の回転に変え、位置と強さは誤操作を避けるため設定モードの中だけにした。
ピースの左右は、止まった所（基準）から離れた向きで決める。基準へ戻す動きは数えない。送ったあとは、元の所へ戻るか、別の所で 1 秒止まるまで次を受け付けない。
手の見つけ方: 全体（前のコマの手を追う）→ 前に手があった所を切り出して拡大 → 4 コマに 1 回、13 の窓に分けて拡大して探す（1 回おきに左右反転）。
ELF のカメラは広角で、腕を伸ばさない手は小さく暗いので、全体だけだとグー・コルナ・左手を見落とした。
画像は手より大きい明るさ（服・壁）を引いてから渡す（トップハット、半分の解像度で 51px）。明るい服の前の手が浮いて見つかるようになった。
2026-12-16 の録画で形の正解率: 右手 グー 98%、パー 100%、指さし 98%、ピース 100%、コルナ 89%、L 字 100%、親指 93%。左手 グー 98%、パー 100%、指さし 80%（撮り直しでは 9%）、ピース 99〜100%、コルナ 0%、L 字 88〜99%、親指 100%。
MediaPipe Gesture Recognizer（標準の形の判定）は同じ録画で指さし 0%・ピース 7% だったので使っていない。
速く動かした時の形のぶれではモードを抜けない（別の形が 0.3 秒続いたら抜ける）。
`hand.json` の `"log_points": true` で 21 点と判定を `%LOCALAPPDATA%\SRDDepth\hand_*.csv` に記録する。
`python handnav.py --collect` は SRDDepth の画面に指示を出しながら形と動きを録る（判定の確認・調整用、IR 画像は PC の中だけ。`--set palm` で手のひらの向き・指の向き・L 字の回転）。
ELF のカメラの絵の先頭 word は下の 8bit で IR（0x04）と深度（0x03）を見分ける（上の桁は 0x58 / 0x50 と変わることがあった）。
カメラは同時に 1 つのアプリしか開けない。手は 30 コマ/秒、1 コマ 6〜9ms（CPU）、深度の fps はほぼ変わらない（X3 で 27.0 → 26.8）。

必要なもの（venv depth）: `mediapipe`（--no-deps で入れて opencv を差し替えない。足りない absl-py・flatbuffers~=25.9・certifi・sounddevice・matplotlib を足す）。
手のモデルはリポジトリに入れない。Google の配布物（Apache-2.0）を `depth\Models\hand_landmarker.task` に置く:

```
curl -L -o depth\Models\hand_landmarker.task https://storage.googleapis.com/mediapipe-models/hand_landmarker/hand_landmarker/float16/1/hand_landmarker.task
```

配布パッケージにはまだ入れていない（入れる時は MediaPipe とモデルの Apache-2.0 を THIRD_PARTY_LICENSES に足す）。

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

## 配布パッケージ

`SRDDepth-<版>-win-x64.zip`（展開して SRDDepth.exe を起動するだけ）。SRDDepth.exe が隣の `depthcast\depthcast.exe` を起動し、終了時に止める。

```powershell
# 1 回だけ: 深度モデルを ONNX（fp16）に（PyTorch の venv で）
..\venvs\depth\Scripts\python.exe tools\depthcast\export_onnx.py
# 配布用の venv: onnxruntime-directml opencv-python-headless numpy windows-capture pywin32 websocket-client pyinstaller
..\venvs\depthdist\Scripts\python.exe tools\depthcast\package.py 0.1.0   # → depth\Builds\pkg\
```

- 配布版の深度は ONNX Runtime + DirectML（NVIDIA・AMD・Intel）。PyTorch は入れない。起動時に GPU ごとに測って一番速いものを使う（`-depth-gpu` で固定）。
- DirectML は入力の大きさが可変だと遅い（130ms）。大きさを固定したセッションを作って使い回す（20ms）。
- X3 実測（2026-12-14）: DA2 Small fp16 単体で RTX 2070 15ms・Radeon 8060S 20ms。パッケージで動画を流すと 18fps（PyTorch CUDA の開発版は 30fps）。
- zip 157MB、展開後 355MB（大半は OpenCV と ONNX Runtime）。
- 同梱のライセンスは package.py が THIRD_PARTY_LICENSES.txt にまとめる（SRD Plugin の BSD-3 と NOTICE、DA2 Small、ONNX Runtime、OpenCV ほか）。

## ライセンス

Depth Anything V2 **Small は Apache-2.0**。手の操作の MediaPipe と hand_landmarker.task も Apache-2.0。Base / Large は CC-BY-NC-4.0 なので、配布・公開するものには使わない。
