# SRD Viewer（ELF-MN1 用の表示アプリ）

<img src="docs/images/demo.gif" alt="ELF-MN1 に立つ VRM のキャラ。正面から横に回り込むと奥行きが見え、話しかけると返事をする" width="360">

> **English summary.** A Unity app that puts a full-body VRM character on Sony's Spatial Reality Display ELF-MN1 (6", portrait) and lets you talk to it.
> Conversation (LLM, characters, voices) is handled by the companion app [riko](https://github.com/Nihon-Gorilla/riko); Riko.exe shows the character, plays the voice with lip-sync and expressions, and can listen through the ELF-MN1's built-in microphone.
> Requires Windows 11, Unity 6000.0 (Unity 6) with URP, and Sony's SRD Unity Plugin 3.0.0 (not redistributed here). The rest of this README is in Japanese.

VRM のキャラや 3D モデル（glb）を、ソニーの空間再現ディスプレイ ELF-MN1（6 型・縦置き）で卓上ジオラマとして眺めるための Unity アプリ。

## SRD で VRM のキャラと話す（Riko.exe）

ELF-MN1 に VRM のキャラを全身で立たせて、話しかけると声と表情で返す。会話の中身（LLM・キャラ・声）は、公開版の [riko](https://github.com/Nihon-Gorilla/riko) に任せる。Riko.exe は riko のブラウザの画面での会話に合わせて、話している相手の VRM を着せ、返事を VOICEVOX の声で鳴らして口と表情を動かす。

### 要るもの

- Windows 11、ELF-MN1（Spatial Reality Display Settings を入れて、つないで認識されていること）
- Unity 6000.0.64f1（URP）。SRD Unity Plugin 3.0.0 が対応するのは Unity 6.0 と 6.3 で、**2022.3 は対応していない**
- ソニーの SRD Unity Plugin 3.0.0（[開発者サイト](https://xyn.sony.net/ja/developer/spatial-reality-display-mini) から。このリポジトリには入れていない）
- [riko](https://github.com/Nihon-Gorilla/riko)（キャラと会話。README の手順で入れて起動する）。LLM は riko の設定で決める。初めて起動すると「はじめの設定」が出て、OpenRouter の API キーを貼るだけで使える（既定は DeepSeek。OpenAI 互換なら自分の PC の LLM も指せる）。Riko.exe は LLM に触らない
- 声を出すなら [VOICEVOX](https://voicevox.hiroshiba.jp/)

### 手順

1. このリポジトリを取ってきて、`unity/` を Unity 6000.0.64f1 で開く。UniVRM と glTFast は `Packages/manifest.json` から自動で入る
2. SRD Unity Plugin の `.unitypackage` を入れる（Assets/SRDisplayUnityPlugin ができる）
3. Riko.exe を書き出す（Unity を閉じた状態で、PowerShell から）

   ```powershell
   & "<Unity 6000.0.64f1 の Unity.exe>" -batchmode -quit -projectPath unity -executeMethod SRDViewer.EditorTools.RikoSceneBuild.Build -logFile build.log
   ```

   `unity/Builds/Riko/Riko.exe` ができる。VRM はビルドに入らない

4. riko を起動する（`python -m riko`。http://127.0.0.1:8796/ が開く）。riko の画面の「🔊 声」は切っておく（Riko.exe が鳴らすので、二重になる）
5. Riko.exe を起動する

   ```powershell
   unity\Builds\Riko\Riko.exe -srd-autoconnect
   ```

   riko が見つかると、キャラの VRM を riko から受け取って SRD に立たせる。riko の画面でキャラに話しかけると、その子に着せ替わり、返事を声と表情で返す

### ELF-MN1 のマイクで話す

riko に聞き取りの部品を入れておくと、ELF-MN1 のマイクにそのまま話しかけられる（Riko.exe が聞いて、riko で文字にし、今出ているキャラに話しかける）。

```powershell
.venv\Scripts\pip install -e ".[stt]"   # riko のフォルダで。faster-whisper が入る
```

はじめて聞き取るときに、モデル（約 0.5 GB）を取ってくる。マイクは名前に「SR Display」を含むものを選ぶ（`-mic 名前の一部` で変えられる。`-mic-off` で使わない）。

入れない場合は、riko の画面の 🎙 で話す。ELF-MN1 のマイクを使うなら、ブラウザで選んでおく（Chrome は `chrome://settings/content/microphone`、Edge は `edge://settings/content/microphone` で「Microphone (SR Display MN)」）。

### VRM

- riko に登録したキャラの VRM を、Riko.exe が riko から受け取る（`%USERPROFILE%\AppData\LocalLow\NihonGorilla\SRD Viewer\vrm-cache` に置く）
- ほかに眺めたい VRM は `ドキュメント\SRDViewer\Models` に置く（N / P で切り替え）。サンプルの 3 人（VRoid の AvatarSample_A〜C）は [Releases](https://github.com/Nihon-Gorilla/srd-viewer/releases/tag/samples-v1) にあり、`tools\get-samples.ps1` で落とせる

### 設定画面

Riko.exe を起動している間、ブラウザで http://localhost:8096/srd を開くと設定画面が出る（`-panel` を付けて起動すると自動で開く）。

- キャラを呼ぶ（riko に登録した VRM のあるキャラ）
- 文字で話しかける・会話のログ
- マイクのオン・オフ
- SRD の表示（立ち位置・背の高さ・背景・窓・小物）と保存

キャラを作る・声や性格を変えるのは riko の画面で。

### Riko.exe の操作

| キー | すること |
|---|---|
| 1 / 2 | 足の位置を手前 / 奥へ（Shift で細かく） |
| 3 / 4 | 背を低く / 高く |
| 5 / 6 | 体を前へ / 後ろへ倒す |
| 9 / 0 | 背景を暗く / 明るく |
| B | 背景の種類（単色・部屋・ぼけた光） |
| W / O | 窓 / 小物 |
| L | 首で見る人を追う / 追わない |
| S（Enter） | 置き方を保存（次の起動でも使う） |

起動引数: `-riko-public http://127.0.0.1:8796`（riko の場所）、`-panel`（設定画面を開く）、`-char riko`（最初に出すキャラの id）、`-models フォルダ`（VRM を探す場所）

キャラの記憶は riko が持つ。作者の手元の本体（非公開）につないでも、同じ Riko.exe・設定画面で動く（`docs/riko-srd.md`）。

## 中身

| 場所 | 役割 |
|---|---|
| `tools/decimate_mesh.py` | 大きな `mesh.ply`（Z-up）→ 切り出し・間引き・Z-up→Y-up・原点合わせ → 頂点色つき `.glb` と元座標に戻す `.json` |
| `tools/avatar/`・`unity/Assets/SRDViewer/Avatar/` | 表示したモデルを Claude Code の作業に合わせて動かすアバター（フック・MCP・HTTP の口）。手順は `docs/avatar.md` |
| `tools/avatar/elf.py`・`Vrm/RikoLink.Agents.cs`・`Vrm/AgentMini.cs` | ほかの AI（Claude・muse など）の通知・確認を、AI ごとのミニキャラが Riko.exe で話し、声で返事を受けて返す窓口。手順は `docs/agents.md` |
| `tools/orbit/` | 周回動画（H3 の 360 Orbit LoRA）→ 背景抜き・COLMAP → Gaussian Splatting の `.ply` を**作るまで**。このリポジトリの Unity では GS を表示しない（表示は VRM と glb）。手順は `docs/orbit.md` |
| `tools/shots/`・`Avatar/ShotDirector.cs` | 台本（JSON）どおりにアバターを動かして連番に書き出し、字幕・声付きの縦動画にする（X 用の素材）。手順は `docs/shots.md` |
| `unity/Assets/SRDViewer/Scripts/ModelLibrary.cs` | `StreamingAssets/Models`（または起動引数 `-models <dir>`）の glb/gltf を glTFast で読む。N / P で切り替え |
| `unity/Assets/SRDViewer/Scripts/DisplayVolume.cs` | モデルを収める箱（m 単位）。読み込んだモデルを箱に収まる大きさにし、底を揃える |
| `unity/Assets/SRDViewer/Scripts/TurntableController.cs` | モデル側を回す・拡大（SRD ではカメラは目の位置で決まるので動かさない） |
| `unity/Assets/SRDViewer/Scripts/ViewerHud.cs` | 操作説明とモデル名（H で消す） |
| `unity/Assets/SRDViewer/Editor/CreateViewerScene.cs` | メニュー「SRDViewer / ビューアをシーンに置く」でシーンを組む |

`docs/` のうち、いまの表示（VRM と glb）に使うのは `riko-srd.md`（Riko.exe）・`avatar.md`・`shots.md`。
`orbit.md`・`gsvideo.md`・`comfyui-3d.md` は表示する素材を**作る**側の手順。
`live3d.md`・`srd-gs-handoff.md`・`window.md` は GS を SRD に表示していたころの記録で、GS の表示はこのリポジトリから外した（別リポジトリ [live3d-gs](https://github.com/Nihon-Gorilla/live3d-gs) と組み合わせる前提）。

## ELF-MN1 の SDK

- 開発者サイト: https://xyn.sony.net/ja/developer/spatial-reality-display-mini 。Windows 向けの SRD Unity Plugin（3.0.0）と Spatial Reality Display Settings は 2026-11-11 に公開された。製品は 2026-12-11 発売。
- 対応する Unity は 6.0 と 6.3（Plugin の README）。2022.3 は対応していない。このリポジトリは 6000.0.64f1 で作って動かしている。
- 縦置き用の Prefab は `PortraitSRDisplayManager`。Windows は全 Quality Level で VSync を Don't Sync。
- 実機なしでも動かせる: Project Settings > Spatial Reality Display の「Run Without Spatial Reality Display」をオン。Game タブで右ドラッグ・ホイールで視点を動かせる。
- 推奨 PC: Windows 11、RTX 2070 Super 以上、USB-C（DP Alt Mode、4K60P）か DisplayPort + USB 2.0。

## glb のビューアとして使う

Riko.exe と同じ `unity/` プロジェクトを開いて使う（上の「手順」の 1・2 を済ませておく）。

1. エディタを開くと `Assets/SRDViewer/Setup` が Active Input Handling を **Both** にする（再起動を聞かれたら「再起動」）。やり直しはメニュー **SRDViewer > プロジェクトを設定**。
2. 新しいシーンに `PortraitSRDisplayManager` を置き、メニュー **SRDViewer > ビューアをシーンに置く**。その下に `DisplayVolume` が入る。
3. `Assets/StreamingAssets/Models/` に `.glb` を置いて再生する（N / P で切り替え）。

## 大きなメッシュを入れる

open3d の入った Python で:

```bash
python tools/decimate_mesh.py mesh.ply out/scene.glb --target-tris 500000
# 一部だけ（中心 x,y と半径 m）
python tools/decimate_mesh.py mesh.ply out/crop.glb --center 120,4 --radius 40
```

`out/*.glb` を `unity/Assets/StreamingAssets/Models/` へコピーする（glb はリポジトリに入れない設定）。
`.json` には元の三角形数・切り出し・元の座標へ戻す原点が入る。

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

- 確認済み（2026-12-12、X3 + ELF-MN1 の実機）: Riko.exe のビルドと起動、VRM の表示（MToon と、MToon の無い VRM の色・切り抜き）、声と口・表情、ELF-MN1 のマイクでの聞き取り、設定画面。この README 冒頭の GIF は実機を撮ったもの。
- 確認済み: `decimate_mesh.py` は合成メッシュ（49,152 三角形、world 座標が原点から離れたもの）で、切り出し → 2,000 三角形 → glb に `POSITION / NORMAL / COLOR_0` が入ることを確かめた。
- `DisplayVolume` の大きさ: Riko.exe では箱の高さ 12 cm を基準に、キャラの背の高さ（設定画面か 3 / 4 キー）で拡大縮小する。glb ビューアの既定（7.5 × 15 × 7.5 cm）は実機に合わせて詰めていない。
- 未確認: glb ビューア（N / P で glb を切り替える使い方）は、ELF-MN1 の実機ではまだ試していない。
