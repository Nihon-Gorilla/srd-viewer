# リコを ELF-MN1 に全身で出す（Riko.exe）

Animates のように、画面の下辺から手前へ伸びる床にリコ（VRM）を立たせる。画面は 25° 奥へ倒れているので、まっすぐ立った体は上ほど画面より手前に出る（飛び出す）。
飛び出しの量と二重に見えない範囲は、実機で見ながらキーで合わせる。

## 作る

```powershell
cd srd-viewer\unity
& "$env:USERPROFILE\Unity\Editors\6000.0.64f1\Editor\Unity.exe" -batchmode -projectPath $pwd -executeMethod SRDViewer.EditorTools.RikoSceneBuild.Build -riko-vrm <作業フォルダ>\local-companion\assets\local\vrm\riko.vrm -logFile riko-build.log
```

- UniVRM v0.131.4（com.vrmc.gltf / com.vrmc.vrm）は Packages/manifest.json に入っている。
- .vrm はリポジトリに入れず、書き出した `Builds/Riko/Riko_Data/StreamingAssets/Models/` にコピーする。
- シーンは `Assets/Scenes/Riko.unity`。DisplayVolume に VrmModels・RikoStage・アバター一式（AvatarSetup と同じ。http://localhost:8096/state で状態を変えられる）。

## 見る

```powershell
.\Builds\Riko\Riko.exe -force-device-index 1 -srd-autoconnect
```

| キー | 変わるもの |
|---|---|
| 1 / 2 | 足の位置を手前 / 奥へ（5 mm、Shift で 1 mm）。体全体の飛び出し量 |
| 3 / 4 | 背を低く / 高く（5 mm） |
| 5 / 6 | 体を前へ / 後ろへ倒す（5°、Shift で 1°）。後ろへ倒すと頭の飛び出しが減る |
| 7 / 8 | 足の高さを下 / 上へ（5 mm） |
| 9 / 0 | 背景を暗く / 明るく |
| L | 首で見る人を追う / 止める |
| F2 | 値の表示（変えた時は 4 秒出る） |
| Enter | 保存（`%USERPROFILE%\AppData\LocalLow\NihonGorilla\SRD Viewer\riko_stage.json`、次の起動で読む） |
| Backspace | 既定に戻す |

表示と Player.log には、頭・胸・足が画面よりどれだけ手前に出るか（cm）が出る。
既定は 12/12 に作者が実機で選んだ置き方（足 z 1.7cm、背 11.5cm、後ろへ 5°、背景 0.2）で、頭が約 2.4cm 手前。
12/12 の検証では、黒い背景で ±2cm、明るい背景で -3cm あたりから二重に見えた。

## 確かめ方（人が見なくてよいもの）

- 置き方を変えて書き出す: `-stage "z=0.01,h=0.11,lean=10,y=0,bg=0.6"`（保存はしない）
- 視差: `-srd-dumpeyes` の後に `python tools/srd-check/eyedisp.py "%USERPROFILE%\AppData\LocalLow\NihonGorilla\SRD Viewer"`
- 首の向き: `-vrm-target x,y,z -vrm-shot x,y,z`（同じ点）で 7 秒後に `vrm_shot.png`。正面の顔が写れば合っている。
  12/12 に中央・左右・上下・見る人の位置の 6 か所で確認した。
  VrmRig は前後を反転して角度を測っていたため、正面の人に対して首が上限の 45° に張り付いていた（直した）。

## 前に出した手が消える（空間クリッピング）

SRD プラグインの「空間クリッピング」（IsSpatialClippingActive）は、画面の下辺を通る縦の面より手前を、目のカメラの手前の切り取り面で消す（MobileSRDEyeViewRenderer の CalcObliquedNearClipProjectionMatrix）。
足を下辺より奥に置いても、前へ出した手はこの面を越えると消える（カメラがメッシュに近づきすぎた時と同じ見え方）。
Riko.exe ではこれを切ってある（RikoSceneBuild）。K で入れ直せる。検証用に `-srd-clip` で入れた状態で起動できる。
足を 1.2cm 手前に置いて書き出すと、入れた状態では下辺より手前の体がすべて消え、奥の後ろ髪だけが残る。切った状態では全身が出る（12/12 に確認）。

## 背景（RikoBackdrop）

足元の床（y=0）を奥へ伸ばし、奥に垂直な壁を立てた部屋。床の板の継ぎ目が奥へ集まり、消失点のある遠近になる（12/12 に作者の希望で、画面と平行な浅い壁から作り直した）。
画面は 25° 倒れているので、壁の下の角ほど画面から遠く、上へ行くほど画面に近い。明暗差が大きいほど二重に見えるので、模様の明暗差は小さく（既定 0.12）している。

| キー | 変わるもの |
|---|---|
| B | 種類: 単色 → 部屋（淡い壁紙と板張りの床）→ ぼけた光（暗めのグラデーションにぼかした丸い光） |
| [ / ] | 奥の壁を手前 / 奥へ（5 mm、Shift で 1 mm）。既定は画面の下辺から 5cm 奥 |
| - / = | 模様の濃さ（明暗差）を下げる / 上げる |
| 9 / 0 | 明るさ（単色の時は背景色） |

S / Enter で、置き方と一緒に保存する。
12/12 の測定（`-stage "kind=1,contrast=0.5,hide=1"` でキャラを隠し、模様を濃くして eyedisp.py、壁 5cm 奥）:
画面の上の方の壁 -3px、中ほど +8〜+19px、床と壁の角のあたり +43px（約 2.9cm 奥）、足元の床 +18px。
角のあたりは、二重が見え始める量（2cm ≒ 30px）を越えるので、気になる時は [ で壁を手前に寄せる。

### 窓・外の風景・差し込む光・小物（12/12 追加）

- 窓: 奥の壁のリコの頭の左うしろに、窓枠（縦横の桟と窓台）付きの窓を開けた。外の風景は窓の 1.2cm 奥に置いた静止画（空・太陽のにじみ・霞んだ遠い山・近い山・手前の木々）。
  奥行きは絵の中の遠近と霞で出し、実際の奥行きは浅くして二重を抑える。
- 差し込む光: 窓から右下手前へ差す光を、床の模様に描く（窓の形と桟の影、縁はぼかす）。リコの足元の右に落ちる。
- 小物: 後ろ（右奥、壁の手前）に鉢植え、前（左手前、足より手前）に積んだ本。前の本は低く、画面の下辺の近くに置いて飛び出しを抑える。足元の影は床に描く。
- キー: W で窓（と光）、O で小物を出す / 消す。S / Enter で保存。
- 左右の目の画像での位置のずれ（1080px 幅換算）: 窓枠・外の風景 ほぼ 0〜+4px、本 約 +8px、鉢植え 約 +20px（約 1.3cm 奥）。

### 光と影（12/12 修正: リコが浮いて見える、光と影が合わない）

- 光の向きは `RikoBackdrop.SunDir`（右下、少し手前）の 1 つだけ。床の光は窓をこの向きに床へ写した形、窓の下の壁の光の筋も同じ向きで右下へ降りて床の光につながる。
- シーンの Directional Light をこの向きにして影を出す（床は URP/Lit で影を受ける。部屋が 10cm ほどなので影の距離は 0.5m に縮める）。リコと小物の影は右手前へ落ちる。
- 画面の下辺（z=0）より手前の床は見えないので、光は横向き寄りにしている（手前へ強く差すと影が画面の外へ逃げる）。
- 足元には接地の薄い影を床に描く（足の位置 feetZ に合わせて描き直す）。

## 髪の揺れが跳ねる（12/12 修正）

SRD の表示ではフレームの間隔が 3ms と 30ms で交互にばらつく。UniVRM の揺れの計算（verlet）は前のフレームの動きを次へ持ち越すので、
30ms 分の動きを 3ms のフレームへ持ち越して行き過ぎ、頭が止まっていても後ろ髪の先が跳ねていた。
`VrmSpringStep` が UniVRM の毎フレームの更新を止め（FastSpringBoneService を Manual に）、1/60 秒ずつ進める。

`-hair-log` で 3〜8 秒の髪の骨の先の動き（頭から見た位置の 1 フレームの移動）を `hair_log.txt` に書く。`-spring-raw` で元の更新に戻せる。

| | 平均 | 最大 |
|---|---|---|
| 元（首は見る人を追う） | 0.053 mm | 3.06 mm |
| 一定間隔（首は見る人を追う） | 0.019 mm | 0.26 mm |
| 元（首は止める look=0） | 0.046 mm | 1.95 mm |
| 一定間隔（首は止める look=0） | 0.013 mm | 0.25 mm |

## 声と会話（リコの本体につなぐ、12/12）

`RikoLink`（RikoStage が足す）が、リコの本体（local-companion、`http://127.0.0.1:8795`）にブラウザの /vrm 画面と同じ口でつなぐ。
記憶・人格・LLM・読み上げは本体のもの。本体は `local-companion\start-riko.ps1 -NoBrowser` で起動しておく。

- `/ws/vrm`: 本体から声（PCM 24kHz）・字幕・感情・動作が来る。声はここで鳴らし（120ms ためてから）、声の大きさで口を開ける。
  感情の表情（happy / angry / sad / relaxed / surprised）は `VrmRig.moodExpr` に入れる。動作名は近い骨の動き（手を振る・うなずく・喜ぶ・考える・驚く）に置き換える。
- 音を鳴らす画面（owner）は 1 つだけなので、つないだら owner を取る（ブラウザの /vrm を開いていても声はこちらで鳴る）。
- マイク: SR Display のマイク（`-mic 名前の一部` で変える）。発話の区切りはブラウザと同じやり方でここで取り、1 発話ずつ `/ws/stt` に送る。
  リコが話している間は聞かない（スピーカーの声を拾わないため）。
- 字幕: リコの返事と、聞き取った自分の言葉を、画面の下の方に画面の面の上（二重にならない）で出す。
- 古い仕組み（tools/avatar の相棒 :8097）の声・マイク（V）・入力欄（Enter）は、つないでいる間は止める。
- `-riko-url` で本体の場所、`-no-riko` でつながない。

12/12 の確認: 文字で話しかけ（`POST /api/chat`）→ 頭（riko-head）→ VOICEVOX → Riko.exe まで通った。
再起動後の確認: 声（VOICEVOX で作った問いかけ）を Riko.exe の画面として /ws/stt に送ると、聞き取り 577ms → 記憶を引いた返事 → Riko.exe が受け取った声を全部鳴らした（4.3 秒）。実際のマイクからの通しは作者に試してもらう。

**マイク（12/12）**: SRD の内蔵マイク「Microphone (SR Display MN)」で、表示中も聞き取れた。音が小さいので、Riko.exe で 4 倍に持ち上げ（`-mic-gain` で変える）、さらに一言ごとに大きさをそろえてから聞き取りに送る。一度、表示中に 3 回続けて録音がぴったり 0 になったことがあり、原因はわかっていない（表示アプリのせいと考えたが、その後は表示中でも音が入った）。

## VRM の置き場所（12/12）

VRM はリポジトリにもビルドにも入れない。Riko.exe は次の順で探す。

- 起動引数 `-models フォルダ`（あれば、そこだけ）
- `ドキュメント\SRDViewer\Models`（自分で足すフォルダ）
- 本体（local-companion）でメインのキャラが変わった時に、本体の `/vrm-assets/` から受け取る（`RikoCast`。`%USERPROFILE%\AppData\LocalLow\NihonGorilla\SRD Viewer\vrm-cache` に置く）

サンプルの 3 人（VRoid の AvatarSample_A・B・C、再配布可）は Releases の `samples-v1` に `vrm-samples.zip` として置いてある。`tools\get-samples.ps1` で `ドキュメント\SRDViewer\Models` に落とせる。リコなどほかのキャラの VRM は、本体の `assets/local/vrm`（git に入らない）にだけ置く。

## PC の設定ウィンドウ（12/12）

本体の `http://127.0.0.1:8795/srd`（local-companion の `src/srd_panel.py` と `stage/srd.html`）。キャラを 1 人呼ぶ、文字で話す、マイクのオン/オフ、会話の履歴、SRD の表示（立ち位置・背景・窓・小物・明るさ・首）。Riko.exe とは `/ws/vrm` の `{t:"srd"}`（ウィンドウ → Riko.exe）と `/api/srd/state`・`/api/srd/heard`（Riko.exe → 本体 → `{t:"srd_state"}`・`{t:"srd_heard"}`）でやり取りする。

## ほかの AI の通知・確認（12/13）

Claude や muse からの通知・確認を、AI ごとのミニキャラ（Claude は橙のたこ、muse は紫のしずく）がリコの足元まで歩いてきて話し、声の返事を返す。`docs/agents.md`。
