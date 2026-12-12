# 台本で収録する（ShotDirector）

X に載せる動画の素材を、台本（JSON）どおりにアバターを動かして自動で書き出す。撮り直しは F9 を押し直すだけ。

## 使い方

1. メニュー「SRDViewer / アバターにする」を実行し直す（ShotDirector が足される）。
2. 台本を `unity/Assets/StreamingAssets/Shots/<名前>.json` に置く（見本: `ep0_call.json`・`look_around.json`）。
3. 再生して F8 で台本を選び（吹き出しに名前が出る）、F9 で収録。途中で止めるならもう一度 F9。
   - ビルドからは `SRDAvatar.exe -shot ep0_call -shot-quit`（読み込み後に収録して閉じる）。
4. 書き出し先は `unity/Recordings/<名前>_<日時>/`（`frames/*.jpg`・`voice/*.wav`・`timeline.json`）。
5. 動画にする（ffmpeg が要る）:

   ```
   python tools/shots/edit.py unity/Recordings/ep0_call_20261103_150000 --title "箱の中の相棒"
   ```

   縦 1080×1920・H.264・AAC の mp4 ができる。せりふは下に字幕、`caption` は上にテロップ、右下に「VOICEVOX:名前」。
   `--bgm 曲.mp3`・`--no-subs`・`--flip`（上下が逆さまの時）・`--font "BIZ UDPGothic"` など。

## 台本

```json
{
  "name": "ep0_call", "fps": 30, "width": 1080, "height": 1920,
  "length": 24,              // 秒（省くと最後の出来事 + 2 秒）
  "model": "",               // 表示するモデル（ファイル名か名前。空なら今のまま）
  "bubble": false,           // 箱の中の吹き出しも映すか
  "speaker": -1,             // VOICEVOX の話者（-1 = 今の声）
  "background": [0.02, 0.02, 0.03],
  "events": [
    { "t": 0.0, "state": "sleep", "cam": [-18, 8, 0] },
    { "t": 4.8, "state": "idle", "say": "あ、おかえり", "speak": true },
    { "t": 11.0, "cam": [14, 6, 4, 0.85] },
    { "t": 12.0, "caption": "Claude Code が作業中…", "captionFor": 3 }
  ]
}
```

（JSON にコメントは書けないので、実際の台本では `//` を消す）

| キー | 意味 |
| --- | --- |
| `t` | 始まる時刻 [秒] |
| `state` / `say` / `duration` | AvatarController の状態（idle・listen・think・work・read・write・nod・happy・surprised・call・done・sleep）とせりふ |
| `speak` | `say` を VOICEVOX で声に出す（字幕にもなる） |
| `caption` / `captionFor` | 上のテロップと出す長さ |
| `cam` | `[yaw, pitch, 秒, 寄り, 高さ]`。箱の中心のまわりでカメラを回す（頭を動かした時の見え方のつもり）。0, 0 が真正面の水平、pitch は見下ろす角度。寄りは 1 = そのまま。高さは見る点を上下にずらす（カメラまでの距離に対する割合、+ で上。全身のモデルの上半身に寄る時など。見本 `live3d_sample01_bust.json`） |
| `send` | ほかの部品への合図（`BroadcastMessage`。`"名前:引数"`） |
| `model` | モデルを変える |
| `image` | 箱の中に 1 枚の絵を立てる（Shots フォルダの画像。箱の高さいっぱい、下を床に揃える） |
| `imageScale` / `imageShift` | 絵の大きさの倍率と上下のずれ（絵の高さに対する割合、+ で上）。立体の顔と揃える（ep1_picture は録画のコマで測って 1.11 / -0.056） |
| `imageOut` | 絵を消す長さ [秒]（少し膨らみながら薄くなる。`GsFx:materialize` と同時に使うと絵から立体が出てくる） |
| `spin` | `[度, 秒]` キャラを回す（360 で一回転） |

見本 `ep1_picture.json`: 1 枚の絵を箱に立てる → 横から見るとペラペラ → 絵が消えて粒から立体のキャラが出てくる → 驚いてくるっと一回転 → 「まあいっか、よろしくね」。
絵は `Shots/picture.png` に置く（キャラの元の 1 枚絵。バストアップ表示ならバストアップの絵の方が立体と重なる）。

## しくみ

- `Time.captureFramerate` でコマ送りにするので、重い GS でもコマ落ちしない。
- 声は鳴らさず（`AvatarVoice.Offline`）、ゲーム内の時間の位置の波形で口を動かす。WAV は別に保存して edit.py が時刻どおりに重ねるので、口と声がずれない。
- 声ができるのを待つ間・モデルの読み込み中は時間を止め、そのコマは書かない（動画に待ちは入らない）。
- 収録中はプレビューの Main Camera を収録用の絵（台本の width・height）に向けるので、Game ビューは止まって見える。
- SRD の Prefab の下ではプラグインが視点を決める。実機の立体の見え方はスマホで撮る（公開プランの「見せ方」）。

## GS ならではの見せ方（`send": "GsFx:…"`）

GS を表示している時は `GsShotFx`（DisplayVolume に自動で付く）が台本の合図を受ける。見本は `ep0_gs.json`（粒の雲 → 膨らんでキャラになる → 楕円の中身を見せる → 大きく回り込む → ふんわり溶けて消える）。

| 合図 | 見え方 |
| --- | --- |
| `GsFx:materialize:3` | 点のような小さい粒が 3 秒で膨らんでキャラになる |
| `GsFx:scan:3` | 下から上へ 3 秒で組み上がる（全身表示向き。バストアップでは下の見えない所から始まる） |
| `GsFx:points:2` | 2 秒だけ粒の中心を点で見せる（0 なら `splats` まで） |
| `GsFx:boxes:2` | 2 秒だけ粒を箱で見せる（粒を縮めて 1 つずつ離して見せ、戻る時に膨らむ）。points は Live3D の口の中のパーツが透けて見えるので本編向きではない |
| `GsFx:splats` | ふつうの表示に戻す |
| `GsFx:scale:3:1.5` | 粒の大きさを 1.5 秒で 3 倍へ（小さくすると点描、大きくするとふんわり） |
| `GsFx:opacity:0:2` | 2 秒で消える |
| `GsFx:reset` | 全部元に戻す |

Inspector の GsShotFx の右クリックメニュー（試す: …）でも試せる。
