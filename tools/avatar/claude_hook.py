"""Claude Code のフック → アバター。Claude の作業に合わせてアバターが動く（トークンは使わない）。

~/.claude/settings.json の hooks に登録する（install_hooks.py が書き足す）。標準入力のフックの JSON を読み、
イベントと道具の種類を動きに読み替えて AvatarServer に送る。アバターが動いていなくても、何が起きても
終了コード 0・出力なしで抜ける（Claude Code の邪魔をしない）。

| イベント | 動き | せりふ |
|---|---|---|
| SessionStart | happy | |
| UserPromptSubmit | think | |
| PreToolUse: Bash | work | コマンドの説明 |
| PreToolUse: Read / Grep / Glob / WebFetch / WebSearch | read | ファイル名・検索語 |
| PreToolUse: Edit / Write / NotebookEdit | write | ファイル名 |
| PreToolUse: Task / Agent | think | |
| Notification | call | 許可・入力を待っている |
| SubagentStop | nod | |
| PreCompact | think | 整理中… |
| Stop | done | 最後の返事の 1 行目 |
| SessionEnd | sleep | |

読み上げる（speak）のは Notification と Stop だけ。Stop は相棒サーバー（companion.py、ローカル LLM）が動いていれば
返事の全文を渡して一言にまとめて読ませ、動いていなければ 1 行目をそのまま読む。

■ Riko.exe（ELF-MN1 のリコ。/api/agent がある）が動いている時は、リコの体は動かさず、Claude のミニキャラ（たこ）が
用事のある時だけ歩いてきて話す（elf.py）:
| PermissionRequest | 「〇〇していい？」と聞き、声の「はい」で許可・「いいえ」で断る。返事が無ければ（AVATAR_APPROVE_WAIT 秒、既定 45）いつもの確認画面 |
| Notification: idle_prompt | 「返事を待ってるよ」 |
| Stop | 指示から AVATAR_DONE_MIN_S 秒（既定 30）以上かかった時だけ「終わったよ」と最後の返事の 1 行目 |
AVATAR_APPROVE=0 で声の許可を使わない。AVATAR_AGENT=0 で古い動き（体を動かす）に戻す。

環境変数: AVATAR_URL（送り先）、AVATAR_SAY=0（せりふを出さない）、AVATAR_SAY_TOOLS=0（道具のせりふだけ出さない）、
AVATAR_VOICE=0（読み上げない）、AVATAR_LLM=0（相棒サーバーに渡さない）、COMPANION_URL（既定 http://localhost:8097）。
"""
import json
import os
import re
import sys
import tempfile
import time
import urllib.request
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from avatar_client import send  # noqa: E402

READ_TOOLS = {"Read", "Grep", "Glob", "WebFetch", "WebSearch", "LS", "NotebookRead"}
WRITE_TOOLS = {"Edit", "Write", "MultiEdit", "NotebookEdit"}
THINK_TOOLS = {"Task", "Agent", "TodoWrite", "TaskCreate", "TaskUpdate", "ExitPlanMode"}


def short(s, n=40):
    s = re.sub(r"\s+", " ", str(s or "")).strip()
    return s if len(s) <= n else s[: n - 1] + "…"


def tool_action(name, inp):
    inp = inp or {}
    if name == "Bash":
        return "work", inp.get("description") or short(inp.get("command"), 30)
    if name in READ_TOOLS:
        what = inp.get("file_path") or inp.get("notebook_path") or inp.get("path")
        if what:
            what = Path(str(what)).name
        what = what or inp.get("pattern") or inp.get("query") or inp.get("url")
        return "read", short(what, 30)
    if name in WRITE_TOOLS:
        return "write", Path(str(inp.get("file_path") or inp.get("notebook_path") or "")).name
    if name in THINK_TOOLS:
        return "think", None
    if name.startswith("mcp__srd-avatar") or name.startswith("mcp__srd_avatar"):
        return None, None  # アバター自身を動かす道具は、その指示に任せる
    return "work", None


def last_reply(transcript, full=False):
    """会話の記録（JSONL）の最後の Claude の返事の 1 行目（full=True なら全文）。"""
    try:
        p = Path(transcript)
        with p.open("rb") as f:
            f.seek(max(0, p.stat().st_size - 400_000))
            lines = f.read().decode("utf-8", "replace").splitlines()
        for line in reversed(lines):
            try:
                d = json.loads(line)
            except ValueError:
                continue
            if d.get("type") != "assistant":
                continue
            content = (d.get("message") or {}).get("content")
            texts = [c.get("text", "") for c in content if isinstance(c, dict) and c.get("type") == "text"] \
                if isinstance(content, list) else [content] if isinstance(content, str) else []
            text = "\n".join(t for t in texts if t).strip()
            if text and full:
                return text
            if text:
                lines_ = [l.strip() for l in text.splitlines() if l.strip() and not l.strip().startswith("```")]
                # 見出し（# …）より本文の 1 行目を優先する
                first = next((l for l in lines_ if not l.startswith("#")), lines_[0] if lines_ else "")
                return short(re.sub(r"[#*`>|_]", "", first), 42)
    except Exception:
        pass
    return None


def notice(msg):
    m = (msg or "").lower()
    if "permission" in m:
        return "許可をお願いします"
    if "waiting" in m or "idle" in m:
        return "返事を待っています"
    return short(msg, 40)


def summarize(text):
    """相棒サーバー（companion.py）に Claude の返事を渡す。動いていれば True（待たない）。"""
    if os.environ.get("AVATAR_LLM", "1") == "0":
        return False
    url = os.environ.get("COMPANION_URL", "http://localhost:8097").rstrip("/") + "/summarize"
    try:
        data = json.dumps({"text": text[:4000]}, ensure_ascii=False).encode("utf-8")
        req = urllib.request.Request(url, data=data, headers={"Content-Type": "application/json"})
        with urllib.request.urlopen(req, timeout=0.5) as r:
            return r.status < 300
    except Exception:
        return False


def decide(ev):
    """→ (動き, せりふ, 読み上げるか)"""
    r = _decide(ev)
    return r if len(r) == 3 else (r[0], r[1], False)


def _decide(ev):
    name = ev.get("hook_event_name", "")
    if name == "SessionStart":
        return "happy", None
    if name == "UserPromptSubmit":
        return "think", None
    if name == "PreToolUse":
        state, say = tool_action(ev.get("tool_name", ""), ev.get("tool_input"))
        return state, (say if os.environ.get("AVATAR_SAY_TOOLS", "1") != "0" else None)
    if name == "PostToolUseFailure":
        return "surprised", None
    if name == "Notification":
        return "call", notice(ev.get("message")), True
    if name == "SubagentStop":
        return "nod", None
    if name == "PreCompact":
        return "think", "整理中…"
    if name == "Stop":
        full = last_reply(ev.get("transcript_path"), full=True)
        if full and summarize(full):
            # 相棒サーバー（ローカル LLM）が一言にまとめて読み上げる。ここでは 1 行目を吹き出しに出すだけ
            return "done", last_reply(ev.get("transcript_path")), False
        return "done", last_reply(ev.get("transcript_path")), True
    if name == "SessionEnd":
        return "sleep", None
    return None, None


# ───────── Riko.exe（AI の通知の口）向け ─────────

TMP = Path(tempfile.gettempdir())


def agent_mode():
    """Riko.exe の /api/agent が答えるか（30 秒覚えておく）。"""
    if os.environ.get("AVATAR_AGENT", "1") == "0":
        return False
    f = TMP / "srd-avatar-agent"
    try:
        if time.time() - f.stat().st_mtime < 30:
            return f.read_text() == "1"
    except OSError:
        pass
    from elf import available
    ok = available()
    try:
        f.write_text("1" if ok else "0")
    except OSError:
        pass
    return ok


def where(ev):
    """どの作業か（フォルダ名）。いくつもの Claude を同時に使う時の見分け。"""
    return Path(ev.get("cwd") or ".").name


def what(ev):
    """許可を求めている道具を一言で。"""
    name, inp = ev.get("tool_name", ""), ev.get("tool_input") or {}
    if name == "Bash" or name == "PowerShell":
        return inp.get("description") or short(inp.get("command"), 30)
    if name in WRITE_TOOLS:
        return Path(str(inp.get("file_path") or inp.get("notebook_path") or "")).name + " の書き換え"
    if name == "WebFetch":
        return re.sub(r"^https?://([^/]+).*", r"\1", str(inp.get("url") or "")) + " を読むこと"
    if name.startswith("mcp__"):
        return name.split("__")[-1]
    return name


def agent_event(ev):
    from elf import notify
    name = ev.get("hook_event_name", "")
    sid = re.sub(r"[^\w-]", "", str(ev.get("session_id") or "x"))[:40]
    started = TMP / f"srd-avatar-turn-{sid}"
    if name == "UserPromptSubmit":
        try:
            started.write_text(str(time.time()))
        except OSError:
            pass
    elif name == "PermissionRequest" and os.environ.get("AVATAR_APPROVE", "1") != "0":
        wait = float(os.environ.get("AVATAR_APPROVE_WAIT", "45"))
        r = notify("claude", f"{where(ev)}で、{what(ev)}、やっていい？", kind="confirm", wait=wait)
        if r and r.get("status") == "answered" and r.get("index") in (0, 1):
            d = {"behavior": "allow"} if r["index"] == 0 else \
                {"behavior": "deny", "message": "ユーザーが ELF-MN1 で声で断りました（「" + (r.get("heard") or "いいえ") + "」）"}
            print(json.dumps({"hookSpecificOutput": {"hookEventName": "PermissionRequest", "decision": d}}))   # ASCII で（標準出力の文字コードに左右されない）
    elif name == "Notification":
        if ev.get("notification_type") == "idle_prompt":
            notify("claude", f"{where(ev)}で、返事を待ってるよ。")
    elif name == "Stop":
        try:
            took = time.time() - float(started.read_text())
        except (OSError, ValueError):
            took = 0
        if took >= float(os.environ.get("AVATAR_DONE_MIN_S", "30")):
            text = ev.get("last_assistant_message") or last_reply(ev.get("transcript_path"), full=True) or ""
            lines = [l.strip() for l in text.splitlines() if l.strip() and not l.strip().startswith(("```", "#", "|"))]
            first = short(re.sub(r"[#*`>|_\[\]]|\(http[^)]*\)", "", lines[0]), 50) if lines else ""
            notify("claude", f"{where(ev)}、終わったよ。{first}")


def main():
    try:
        ev = json.loads(sys.stdin.buffer.read().decode("utf-8", "replace") or "{}")   # Windows の既定（cp932）で読むと日本語が化ける
        if agent_mode():
            agent_event(ev)
            sys.exit(0)
        state, say, speak = decide(ev)

        if os.environ.get("AVATAR_SAY", "1") == "0":
            say = None
        if os.environ.get("AVATAR_VOICE", "1") == "0":
            speak = False
        if state or say:
            send(state, say, speak=speak)
    except Exception:
        pass
    sys.exit(0)


if __name__ == "__main__":
    main()
