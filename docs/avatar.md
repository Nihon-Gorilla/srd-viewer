# Claude と連動するアバター

ビューアに表示したモデル（周回動画から作った GS など）を、Claude Code の作業に合わせて動かす。

```
Claude Code ─(フック: claude_hook.py、トークン 0)─┐
            ─(MCP: mcp_server.py、ここぞの時だけ)─┼→ HTTP localhost:8096 → Unity の AvatarServer → AvatarController
curl・ブラウザ・ほかのプログラム ───────────────┘                                    （動き・せりふの吹き出し）
```

- ふだんの動きは **フック** が付ける。Claude Code がイベント（指示を受けた・道具を使う・終わった）ごとに
  `claude_hook.py` を実行するだけなので、Claude のトークンは使わない。せりふも道具の説明・ファイル名・最後の返事の 1 行目から作る。
- Claude が自分で動かしたい時は **MCP の道具 `avatar`** を呼ぶ。道具は 1 つ・説明は 1 行にしてあり、会話に載る分は約 100 トークン。
- 声（VOICEVOX）と話しかけ・一言まとめ（ローカル LLM）は下の「声とローカル LLM」。合わせて VRAM 8 GB 以内。

## 動きの語彙

| 状態 | 動き | 長さ | フックで出る時 |
|---|---|---|---|
| `idle` | ゆっくり揺れ、見ている人の方を向く | 続く | 終わった後 |
| `listen` | 少し前のめりでこちらを向く | 続く | （音声入力を入れたら） |
| `think` | 首をかしげてきょろきょろ | 続く | 指示を受けた・サブエージェント・整理中 |
| `work` | うつむいて小刻みに動く | 続く（15 秒途切れると think） | Bash |
| `read` | うつむいて左右に目を走らせる | 同上 | Read・Grep・Glob・Web |
| `write` | うつむいて揺れる | 同上 | Edit・Write |
| `nod` | 2 回うなずく | 1.3 秒 | サブエージェントが終わった |
| `happy` | 跳ねる | 1.8 秒 | 起動した |
| `surprised` | のけぞって跳ねる | 1.2 秒 | （MCP・HTTP から） |
| `call` | 揺れてこちらを向き、ときどき跳ねる | 続く | 許可・返事を待っている |
| `done` | 跳ねて一回転 → idle | 2.2 秒 | 返事が終わった |
| `sleep` | 前に傾いてゆっくり上下 | 続く | idle が 3 分続いた・終了した |

骨の無いモデル（GS・普通の glb）は体ごと傾け・跳ねさせ・向きを変える。Animator のあるモデル（VRM など）は、
状態と同じ名前の Trigger / Bool パラメーター、または Int の `State`（上の表の順に 0〜11）も動かす。

## Unity

1. ビューアのシーン（「SRDViewer > ビューアをシーンに置く」済み）を開き、再生を止めた状態でメニュー **SRDViewer > アバターにする**。
   `DisplayVolume` に `AvatarController`・`AvatarServer`、子に `AvatarBubble`（せりふ）が付く。**シーンを保存する。**
2. 再生する。コンソールに `アバターの操作口: http://localhost:8096/state` が出る。
3. Game ビューで **1〜0 キー**で動きを試せる（1 = listen … 0 = done）。**A** で動きのオン・オフ。
   アバターの間は回転台の自動回転を止める（左ドラッグで回すのはそのまま。こちらを向く動きは回しても見ている人を追う）。

`AvatarController` の主な設定:

- `frontYaw` — モデルの正面を見ている人に向ける補正（度）。2026-10-31 以降の `prepare.py` は最初のコマ（元の絵）を正面に揃えるので 0。
  それより前に作った GS（chara022 など）は値を合わせる（下の「確認」）。
- `lookAtViewer` / `lookLimit` — 見ている人（カメラ = 空間再現ディスプレイでは目の位置）の方を向く・その上限。
- `intensity` — 動きの大きさ。`workTimeout`・`sleepAfter` — 自動で think・sleep に移るまでの秒数。

WSL の NAT モード（`localhost` が Windows に届かない）でも、送る側（フック・MCP・`avatar_client.py`）が Windows の `curl.exe` で
Windows 側の `localhost` に送るので、設定は要らない。`curl.exe` が使えない時だけ `AvatarServer.listenAll` をオンにする
（Windows のファイアウォールで許可を聞かれる。送る側は Windows 側の IP = WSL の既定のゲートウェイも自動で試す）。
アバターに届かなかった後の 10 秒は送らない（Unity を止めている間のフックを速くする）。

## HTTP の口

```bash
curl -X POST localhost:8096/state -d '{"state":"happy","say":"できた！"}'
curl "localhost:8096/state?state=think&say=考え中"     # GET でも動かせる
curl localhost:8096/state                               # 今の状態
curl localhost:8096/states                              # 使える状態
python3 tools/avatar/avatar_client.py happy やった       # Python から
```

`duration`（秒）を付けると、その時間だけその状態にして元に戻る。`say` だけなら動きは変えずにせりふだけ出す。

## Claude Code に登録する

Claude Code を動かす環境（WSL など）で:

```bash
python3 tools/avatar/install_hooks.py          # ~/.claude/settings.json にフックを書き足す（元は .bak に残す）
python3 tools/avatar/install_hooks.py --mcp    # MCP サーバー srd-avatar も登録する
python3 tools/avatar/install_hooks.py --uninstall --mcp   # 外す
```

Claude Code を起動し直すと効く。ほかのフックには触らず、何度実行しても同じ。フックは 1 回 0.1 秒ほどで、アバターが
動いていなくても Claude Code の邪魔をしない（失敗しても何も出さずに終わる）。

環境変数: `AVATAR_URL`（送り先を固定）、`AVATAR_SAY=0`（せりふを出さない）、`AVATAR_SAY_TOOLS=0`（道具のせりふだけ出さない）。

## 声とローカル LLM

```
話しかける（Unity で V を押している間）─WAV→ companion.py（WSL :8097）: faster-whisper → Ollama（qwen3:4b）─┐
Claude Code の Stop フック ─返事の全文→ companion.py: 一言にまとめる ───────────────────────────────┤
                                                                                       └→ AvatarServer（speak）→ VOICEVOX で読み上げ
```

Claude のトークンは使わない。VRAM は qwen3:4b が約 3.5 GB、faster-whisper small が約 1 GB（GPU が使えなければ CPU）、
VOICEVOX は CPU 版で 0、Unity の GS 表示と合わせて 8 GB 以内。

| 部品 | 場所 | 入れ方 |
|---|---|---|
| VOICEVOX（読み上げ） | Windows | https://voicevox.hiroshiba.jp/ から CPU 版を入れて起動しておく（:50021）。声を使った動画などには「VOICEVOX:ずんだもん」などのクレジットが要る |
| Ollama + qwen3:4b（返事・まとめ） | WSL | `bash tools/avatar/setup_voice.sh`（sudo なし。Ollama が無ければ `~/.local/ollama` に置く） |
| faster-whisper（聞き取り） | WSL | 同上（conda 環境 `srd-voice`） |

使い方:

1. VOICEVOX を起動する。Unity でメニュー **SRDViewer > アバターにする** をもう一度実行し（声とマイクの部品が足される）、保存して再生する。
   `curl -X POST localhost:8096/state -d '{"say":"こんにちは","speak":true}'`（PowerShell なら `curl.exe`）で声が出れば読み上げは OK。
2. WSL で `bash tools/avatar/run_companion.sh`（相棒サーバー。Ctrl+C で止める）。
3. Unity のウィンドウで **Enter** を押すと入力欄が出るので、打って Enter で話しかける（日本語入力も使える、Esc でやめる）。
   マイクがあれば **V を押している間**声で話しかけ、離すと聞き取って返事をする（聞き取った文が吹き出しに出て、考えて、話す）。
   文字で試すなら `curl -X POST localhost:8097/chat -d '{"text":"今なにしてる？"}'`。相棒はアバターの今の状態と、Claude の最近の報告を知っている。
4. Claude Code の返事が終わると、一回転した後に相棒が一言にまとめて読み上げる（相棒サーバーが止まっていれば 1 行目を読む）。

- 読み上げるのは `speak: true` の指示だけ（Stop・Notification・MCP・相棒）。道具を使う時のファイル名などは吹き出しだけ。
- 声は **K で次の声、Shift+K で前の声**（VOICEVOX に入っている全キャラクター・スタイルを順に。切り替えると新しい声で名乗る）。選んだ声は次の起動でも同じ（PlayerPrefs `voice.speaker`）。
  初めの声は `AvatarVoice.speaker`（3 = ずんだもん、2 = 四国めたん、8 = 春日部つむぎ など。VOICEVOX の `/speakers`）、速さ・高さも同じ所。
- せりふ: 常駐アプリ（シーンに DesktopMascot がある時）は窓の下・チャット欄の上に半透明の窓で出す（体の前に重なってよい。`AvatarBubble.screenWindow`）。無い時は 3D の文字で箱の上に出し、モデルは箱の上 20 % を空けて下に収める（`reserveTop` → `DisplayVolume.topSpace`）。常駐アプリでは箱いっぱいまでカメラを寄せる（`DesktopMascot.framing`、小さいほど大きく写る）。
- **Claude に頼む**: 「Claude、〜して」「クロードに頼んで〜」のように始めると、相棒が Claude Code（`claude -p`、このリポジトリで）に頼み、
  終わったら結果を一言にまとめて話す。頼んだ時だけ Claude のトークンを使う。アバター用の会話は 1 本で続く（前の頼みごとを覚えている）。
  ファイルの書き換えなど許可の要る道具は既定では使えない。使わせるなら `COMPANION_CLAUDE_ARGS="--permission-mode acceptEdits" bash tools/avatar/run_companion.sh`。
- キャラクターの性格は `tools/avatar/persona.txt`（無ければ既定の「机の上の相棒」）。LLM は `COMPANION_MODEL`、聞き取りは `COMPANION_WHISPER` で変えられる。
- フックの環境変数: `AVATAR_VOICE=0`（読み上げない）、`AVATAR_LLM=0`（相棒に渡さない）。

## 常駐アプリ（エディタなしで画面の端に置く）

1. ビューアのシーン（「アバターにする」済み）を開き、メニュー **SRDViewer > 常駐アプリをビルド**。
   `DesktopMascot` を足してシーンを保存し、`Builds/SRDAvatar/SRDAvatar.exe` を作る（初回は数分）。
2. `tools\avatar\SRDAvatar.cmd` をダブルクリック（デスクトップにショートカットを置くと楽）。相棒サーバー（WSL）と、
   入っていれば VOICEVOX のエンジンを裏で起動してから、枠なし・最前面の小さな窓で画面の右下に出る。

| 操作 | 内容 |
|---|---|
| 左ドラッグ | 窓を動かす |
| ダブルクリック | 右下に戻す |
| Ctrl + ホイール・＋ − | 大きさ（右下を固定） |
| F | 最前面のオン・オフ |
| B | 背景色を切り替える（暗い・灰・白・緑・紫・黒） |
| T | 背景を透かす（試し。GS に要る Direct3D12 では透けなかった、2026-10-31） |
| Enter | 文字で話しかける |
| Y / Shift + , . | モデルが後ろを向いている時に 180° / 15° 回す（モデルごとに覚える） |
| Ctrl + Q | 終わる |

位置・大きさ・最前面・透かしは次の起動でも同じ。指示ファイルの置き場は、ビルドしてもプロジェクトの `data/avatar/inbox`。

## ファイルで動かす（クラウドの Claude から）

HTTP が届かない所からは、プロジェクトの `data/avatar/inbox/` に `*.json`（中身は POST /state と同じ）を置くと、
`AvatarInbox` が名前の順に読んで動かし、消す（読み上げ中は次を待つ）。claude.ai のプロジェクトのスレッドの Claude は、
返事のたびに PC のフォルダへこのファイルを書いて、返事の要点を読み上げさせる（1 回 数百トークン）。

```json
{"state": "nod", "say": "直しました", "speak": true}
```

## VRM の体

骨のある体（VRM 0.x / 1.0、VRoid Studio などで作れる）を入れると、骨と表情で動く（`Vrm/VrmRig.cs`、アニメーションのファイルは使わない）。

1. メニュー **SRDViewer > VRM を使えるようにする**（UniVRM v0.131.4 を入れる）。コンパイルの後に**もう一度同じメニュー**（シーンに `VrmModels` を足す）。保存する。
2. `Assets/StreamingAssets/Models/` に `.vrm` を置いて再生し、N / P で選ぶ（最初から VRM にするなら `ModelLibrary.startModel` にファイル名）。

| 状態 | 骨・表情 |
|---|---|
| idle | 腕を下ろして首を少し揺らし、見ている人の方へ首を向ける・まばたき |
| think | 首をかしげて手をあごへ、目をそらす |
| work / write | うつむいてタイピング・書く手つき |
| read | うつむいて本を持つ手、左右に目を走らせる |
| nod | 首でうなずく |
| happy / done | 両手を上げて笑顔 |
| surprised | 手を広げて驚いた顔 |
| call | 右手を振る |
| sleep | うつむいて目を閉じる |
| 話している間 | 声の大きさで口を開ける（あ） |

体ごと傾ける動きは弱め（`VrmRig.bodyMotion`）、跳ねる・回るはそのまま。モデルによって腕が体にめり込む時は、`VrmRig.cs` の角度を直す。

## 次の段階（予定）

- 話しかけた内容を Claude にも渡す（「Claude に頼んで」と言ったら Claude Code に送る）。
