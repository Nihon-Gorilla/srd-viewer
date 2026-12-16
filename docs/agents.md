# AI ⇔ 人の窓口（Riko.exe のミニキャラ）

Claude や muse など、ほかの AI からの「お知らせ」「確認（はい/いいえ）」「質問」を ELF-MN1 で受ける。
AI ごとのミニキャラが画面の横から歩いてきて、リコの足元の横で止まって読み上げ、確認・質問なら人の返事を声（SRD のマイク）か
設定画面（http://localhost:8096/srd）のボタンで受け取って、送ってきた AI に返す。リコはそのまま常駐し、ミニキャラが来ている間はそちらを見る。

```
Claude Code ─ フック（claude_hook.py）─┐
Claude / muse ─ MCP の道具 elf ────────┼→ POST /api/agent/notify → Riko.exe → ミニキャラが歩いてきて話す（VOICEVOX）
muse・スクリプト ─ elf.py / HTTP ───────┘                           ↓ 確認・質問
                                         人の声 → SRD のマイク → 本体の聞き取り（文字にするだけ。リコには渡さない）
                                         ← GET /api/agent/notes/ID?wait=60 で返事（choice / index / heard）
```

## ミニキャラ

| AI | 姿 | 声（VOICEVOX） | 出てくる側 |
|---|---|---|---|
| claude | 赤みのある橙のたこ（まるい頭と 6 本の足） | ずんだもん（ノーマル、id 3） | 右 |
| muse | 紫のしずく形のスライム（小さな角 2 本） | 四国めたん（ノーマル、id 2） | 左 |
| ほかの名前 | 名前から色を決めたたこ | 玄野武宏（id 11） | 右 |

- 姿は Unity の基本形（球・カプセル）だけで組んだ自作（`Vrm/AgentMini.cs`）。外部のモデルは使っていない。
- 背は約 2.2cm。床の画面の下辺から約 1cm 奥に立ち、頭のてっぺんも画面の面のすぐ奥（手前に飛び出さない＝二重にならない）。
- 名前・色・形・声・出てくる側は `%USERPROFILE%\AppData\LocalLow\NihonGorilla\SRD Viewer\agents.json`（初回の起動で見本を書き出す）。
  `{"agents":[{"id":"muse","name":"ミューズ","color":"#9A7FD6","shape":"slime","speaker":2,"speed":1.08,"pitch":0.02,"side":"left"}]}`
- 声は VOICEVOX のエンジン（:50021）。動いていなければ Riko.exe が `vv-engine\run.exe` を裏で起動する（winget・既定の場所を探す。`-voicevox URL` で変える）。
  見つからなければ字幕だけ出す。声を使った動画などには「VOICEVOX:ずんだもん」などのクレジットが要る。
- 字幕は AI ごとの色で「Claude: …」と画面の下に出る（リコの字幕と同じ場所）。

## 流れ

1. 通知が来る。リコが話している間・人が話している間は待つ。通知は 1 つずつ順番に。
2. ミニキャラが横から歩いてきて（約 2 秒）、着いたら跳ねて読み上げる。
3. お知らせ（info）は言い終えて少ししたら帰る。確認（confirm）・質問（ask）は返事を待つ（`timeout` 秒、既定 90）。
   - 言っている途中に答えてもよい（割り込みと同じ見分け方で、ミニキャラの声を止めて聞く）。
   - 返事の 1 発話は「文字にするだけ」の印を付けて本体に送るので、リコの会話には入らない。
   - 短い返事（「はい」「うん」は 0.2〜0.4 秒）: 返事待ちの間は発話の最短を 150ms にし（ふだんは 350ms で、これより短い声は送る前に捨てていた）、
     本体は Whisper の VAD を通さず「はい。いいえ。うん。いや。…」を前置きにして聞き取る。12/13 の測定（VOICEVOX 6 声 × 9 語）で、
     前は 36 語中 8 語が空・「リコ」になっていたのが、54 語すべて文字になった（「だめ」→「あめ」などの 3 語は聞き直し、はい↔いいえの取り違えは「ええ」→「ああ。いいえ」の 1 語で断る側）。
   - 確認は「はい・いいよ・OK・お願い・進めて…」→ はい、「いいえ・だめ・やめて・待って…」→ いいえ。両方入っていたり、どちらでもなければ聞き直す（2 回まで）。
   - 質問は選択肢の言葉が入っていればそれ。選択肢が無ければ聞き取った文がそのまま返事。
   - 設定画面の「会話」の上に確認・質問とボタンが出る。ボタンでも答えられる。
4. 答えを伝えて（「わかった、伝えるね！」など）帰る。返事が無ければ「あとで見てね」と言って帰る。

## HTTP の口（Riko.exe、localhost:8096）

```bash
curl -X POST localhost:8096/api/agent/notify -H "Content-Type: application/json" \
     -d '{"from":"muse","kind":"confirm","text":"main に push していい？","timeout":90}'
# → {"id":"n3","status":"queued",...}
curl "localhost:8096/api/agent/notes/n3?wait=60"     # 返事が来るまで最長 60 秒待つ
# → {"id":"n3","status":"answered","choice":"はい","index":0,"heard":"いいよ",...}
curl -X POST localhost:8096/api/agent/answer -H "Content-Type: application/json" -d '{"id":"n3","index":1}'   # ほかから答える
curl -X POST localhost:8096/api/agent/cancel -H "Content-Type: application/json" -d '{"id":"n3"}'            # 取り消す（ミニキャラは帰る）
curl localhost:8096/api/agent                        # AI ごとの設定と、最近の通知
```

| 項目 | 内容 |
|---|---|
| `from` | 送る AI の名前（agents.json の id） |
| `kind` | `info`（言うだけ）/ `confirm`（はい・いいえ。`options` で言葉を変えられる、0 番が「はい」）/ `ask`（`options` から選ぶ。無ければ自由な返事） |
| `text` | 言うこと（160 字まで。短いほど良い） |
| `options` | 選択肢 |
| `timeout` | 返事を待つ秒数（5〜600、既定 90） |
| `status` | `queued` → `speaking` → `listening` → `answered` / `timeout` / `cancelled` |

口は localhost だけで待っている（ほかのサイトのページからの要求も断る）。別の PC の AI は ELF-MN1 をつないだ PC（以下 SRD の PC）に ssh して `elf.py` を実行する。

## コマンド（elf.py）

```powershell
python tools\avatar\elf.py --from muse "ビルドが終わったよ"
python tools\avatar\elf.py --from muse --confirm "main に push していい？"     # はい=終了コード 0、いいえ=1、返事なし=2
python tools\avatar\elf.py --from muse --ask "どれにする？" --options 赤,青,緑
ssh <SRD の PC> python <srd-viewer>/tools/avatar/elf.py --from muse --confirm "…"   # 別の PC から
```

Python からは `from elf import notify; r = notify("muse", "push していい？", kind="confirm")`。

## MCP（Claude・muse から自分で話しかける・姿と声を変える）

`tools/avatar/mcp_server.py`（標準ライブラリだけ）。初期化の `instructions` で使い方が AI に伝わるので、登録するだけで使える。

| 道具 | 内容 |
|---|---|
| `elf` | text・kind（info / confirm / ask）・options・wait_s。確認・質問は返事（`{"answer","index","heard"}`）が返るまで待つ。返事が無ければ `no answer` |
| `elf_character` | 引数なしで今の姿と声。name・color（#RRGGBB）・shape（tako / slime）・speaker（VOICEVOX の id）・speed・pitch・side（left / right）・model（SRD の PC にある .vrm の絶対パス、空で元の形）・height（VRM の背、0.012〜0.035 m）で変える。agents.json に保存され、次に呼ばれた時から使う |
| `elf_voices` | VOICEVOX の声の一覧（`3: ずんだもん（ノーマル）`）。query で名前を絞る |
| `avatar` | リコの体を動かす古い道具。`--elf-only` で出さない |

送り主の名前は `--from 名前`（か環境変数 `ELF_FROM`、既定 claude）。

```powershell
# SRD の PC の Claude Code（claude コマンドがある所で）
claude mcp add -s user srd-avatar -- python <srd-viewer>\tools\avatar\mcp_server.py
# 別の PC の AI（muse など）: ssh で SRD の PC の MCP サーバーを起動する。標準入出力がそのまま MCP になる
ssh <SRD の PC> python <srd-viewer>/tools/avatar/mcp_server.py --from muse --elf-only
```

MCP の設定ファイル（JSON）に書く場合:

```json
{"mcpServers": {"elf": {"command": "ssh", "args": ["<SRD の PC>", "python", "<srd-viewer>/tools/avatar/mcp_server.py", "--from", "muse", "--elf-only"]}}}
```

### 姿と声の替え方（HTTP で直接）

```bash
curl -X POST localhost:8096/api/agent/profile -H "Content-Type: application/json" \
     -d '{"id":"muse","speaker":8,"color":"#7FB0D6","model":"C:/Users/<ユーザー名>/Documents/SRDViewer/Models/AvatarSample_A.vrm","height":0.024}'
curl localhost:8096/api/agent/voices      # 声の一覧
```

- VRM の姿: 読み込んで T ポーズの腕を下ろし、背を height に縮めて床に立たせる。声の大きさで口（あ）、まばたき。読めなければ shape の形。
  公開しない VRM は SRD の PC の中に置いたまま、パスだけ指定する（リポジトリにもビルドにも入らない）。
- 左から来る子（side left）は画面の下辺から 2.4cm 奥に立つ（本に隠れず、二重にもならない所。12/13 の書き出しで、3.2cm 奥の VRM は二重に見えた）。

## Claude Code のフック（承認を声で返す）

`python tools\avatar\install_hooks.py --python python` で `~/.claude/settings.json` にフックを書き足す（元は .bak に残す）。
Riko.exe が動いている間は、リコの体は動かさず、Claude のたこが用事のある時だけ来る:

| イベント | ミニキャラ |
|---|---|
| PermissionRequest（許可の確認） | 「〈フォルダ〉で、〈やること〉、やっていい？」→ 声の「はい」で許可、「いいえ」で断る（Claude には「声で断った」と伝わる）。45 秒（`AVATAR_APPROVE_WAIT`）返事が無ければ、いつもの確認画面が出る |
| Notification（idle_prompt） | 「〈フォルダ〉で、返事を待ってるよ」 |
| Stop | 指示から 30 秒（`AVATAR_DONE_MIN_S`）以上かかった時だけ「〈フォルダ〉、終わったよ。〈返事の 1 行目〉」 |

- 声の許可を使わない: `AVATAR_APPROVE=0`。古い動き（リコの体を Claude の作業に合わせて動かす）に戻す: `AVATAR_AGENT=0`。
- 許可の確認を待っている間（最長 45 秒）は、いつもの確認画面が出ない。急ぐ時は設定画面のボタンで答える。
- Riko.exe が動いていない時は、フックは何もせずすぐ終わる（30 秒ごとに確かめ直す）。

## 確かめ方

- `Riko.exe -agent-test "claude:confirm:テストしていい？"` で、起動 12 秒後に通知を出す。
- Player.log の `[Agents]` 行: 通知を受けた・答え（`n3 → answered「はい」（聞こえた「いいよ」）`）・VOICEVOX の起動。
- 本体のログの `[stt] （agent への返事）「…」` が、リコに渡さずに文字にした返事。
