"""アバターの MCP サーバー（stdio、標準ライブラリだけ）。Claude が自分でアバターを動かし、せりふを言わせる。

    claude mcp add srd-avatar -- python3 <srd-viewer>/tools/avatar/mcp_server.py

道具は avatar（体を動かす）と elf（ELF-MN1 の Riko.exe で、AI ごとのミニキャラに話させ、確認・質問の返事を声で受け取る）。
説明は短くしてある（毎回の会話に載る分のトークンを減らすため）。elf の送り主の名前は環境変数 ELF_FROM（既定 claude）。
muse などほかの AI も、--from muse（か ELF_FROM=muse）でこの MCP サーバーを登録すれば同じように使える。
--elf-only で avatar（リコの体を動かす道具）を出さない（Claude 以外の AI 向け）。
elf_character で自分のミニキャラの名前・色・形・声・出てくる側・VRM の姿を変え、elf_voices で声の一覧を見る。
使い方は initialize の instructions で AI に伝わる。別の PC からは ssh 越しに起動する（docs/agents.md）。
ふだんの動きはフック（claude_hook.py）が付けるので、Claude が呼ぶのは「ここぞ」の時だけでよい。
"""
import json
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import os  # noqa: E402

from avatar_client import STATES, request, send, status  # noqa: E402
from elf import notify  # noqa: E402

ELF_FROM = os.environ.get("ELF_FROM", "claude")
if "--from" in sys.argv[1:-1]:
    ELF_FROM = sys.argv[sys.argv.index("--from") + 1]
ELF_FROM = ELF_FROM.strip().lower()
ELF_ONLY = "--elf-only" in sys.argv or os.environ.get("ELF_ONLY") == "1"
INSTRUCTIONS = f"""You can talk to the user through your own small character on their desk 3D display (Sony ELF-MN1, app "Riko.exe").
Their companion character Riko lives there; your mini character walks in next to her feet only when you call it, speaks (VOICEVOX), and leaves.
You are "{ELF_FROM}". Speak Japanese, short (≤60 chars), because it is read aloud.
- elf: kind=info just tells (e.g. a long task finished). kind=confirm asks yes/no and waits for the spoken answer (index 0 = yes, 1 = no).
  kind=ask waits for one of `options`, or a free answer when no options. Use it sparingly: only when the user should know or decide something.
  If the result is "no answer", the user was away: fall back to your normal channel.
- elf_character: change your own look and voice (name, color #RRGGBB, shape tako|slime, VOICEVOX speaker id, speed, pitch,
  side left|right, or model = absolute path of a .vrm file on the display PC with height in meters). Call with no arguments to see the current one.
- elf_voices: list VOICEVOX voices (speaker ids) to pick from; pass query to filter by name.
Changes are saved on the display PC and used from your next message."""
ELF_TOOL = {
    "name": "elf",
    "description": "Say something to the user through your mini character on their desk 3D display (Japanese, ≤80 chars). "
                   "kind=confirm (yes/no) or ask (options or free answer) waits for their spoken reply and returns it.",
    "inputSchema": {
        "type": "object",
        "properties": {
            "text": {"type": "string"},
            "kind": {"type": "string", "enum": ["info", "confirm", "ask"]},
            "options": {"type": "array", "items": {"type": "string"}},
            "wait_s": {"type": "number", "description": "seconds to wait for the answer (default 90)"},
        },
        "required": ["text"],
    },
}

TOOL = {
    "name": "avatar",
    "description": "Move the desk avatar and/or have it say a short line aloud (≤40 chars, Japanese).",
    "inputSchema": {
        "type": "object",
        "properties": {
            "state": {"type": "string", "enum": STATES},
            "say": {"type": "string"},
            "duration": {"type": "number", "description": "seconds; omit for default"},
        },
    },
}


def reply(id_, result=None, error=None):
    msg = {"jsonrpc": "2.0", "id": id_}
    if error:
        msg["error"] = error
    else:
        msg["result"] = result
    sys.stdout.write(json.dumps(msg, ensure_ascii=False) + "\n")
    sys.stdout.flush()


CHAR_TOOL = {
    "name": "elf_character",
    "description": "Get (no args) or change your mini character on the desk display: name, color, shape, VOICEVOX voice, side, or a .vrm model.",
    "inputSchema": {
        "type": "object",
        "properties": {
            "name": {"type": "string"},
            "color": {"type": "string", "description": "#RRGGBB"},
            "shape": {"type": "string", "enum": ["tako", "slime"]},
            "speaker": {"type": "integer", "description": "VOICEVOX speaker (style) id, see elf_voices"},
            "speed": {"type": "number", "description": "0.5-2, default 1.1"},
            "pitch": {"type": "number", "description": "-0.15..0.15"},
            "side": {"type": "string", "enum": ["left", "right"]},
            "model": {"type": "string", "description": "absolute path of a .vrm on the display PC; empty string = back to shape"},
            "height": {"type": "number", "description": "meters for a .vrm model, 0.012-0.035 (default 0.024)"},
        },
    },
}
VOICES_TOOL = {
    "name": "elf_voices",
    "description": "List VOICEVOX voices (speaker id: name) for elf_character.",
    "inputSchema": {"type": "object", "properties": {"query": {"type": "string"}}},
}


def character(args):
    if args:
        r = request("/api/agent/profile", {"id": ELF_FROM, **args}, timeout=3)
        return (json.dumps(r, ensure_ascii=False), False) if r and "error" not in r else \
            ("could not change (bad value? model must be an existing .vrm path, color #RRGGBB)" if r is None else r["error"], True)
    r = request("/api/agent", timeout=3)
    if not r:
        return "the desk display (Riko.exe) is not running", True
    p = next((a for a in r.get("agents", []) if a.get("id") == ELF_FROM), None)
    return json.dumps(p or {"id": ELF_FROM, "note": "not customized yet (default octopus)"}, ensure_ascii=False), False


def voices(args):
    r = request("/api/agent/voices", timeout=70)
    if not isinstance(r, list):
        return "VOICEVOX is not available", True
    q = str(args.get("query") or "")
    return "\n".join(f"{v['id']}: {v['name']}" for v in r if q in v["name"]) or "no match", False


def handle(req):
    method, id_, params = req.get("method"), req.get("id"), req.get("params") or {}
    if method == "initialize":
        reply(id_, {
            "protocolVersion": params.get("protocolVersion", "2025-06-18"),
            "capabilities": {"tools": {}},
            "serverInfo": {"name": "srd-avatar", "version": "0.2.0"},
            "instructions": INSTRUCTIONS,
        })
    elif method == "tools/list":
        reply(id_, {"tools": ([] if ELF_ONLY else [TOOL]) + [ELF_TOOL, CHAR_TOOL, VOICES_TOOL]})
    elif method == "tools/call":
        if params.get("name") in ("elf_character", "elf_voices"):
            a = {k: v for k, v in (params.get("arguments") or {}).items() if v is not None}
            text, err = character(a) if params["name"] == "elf_character" else voices(a)
            reply(id_, {"content": [{"type": "text", "text": text}], "isError": err})
            return
        if params.get("name") == "elf":
            a = params.get("arguments") or {}
            kind = a.get("kind") if a.get("kind") in ("info", "confirm", "ask") else "info"
            r = notify(ELF_FROM, str(a.get("text") or "")[:160], kind, a.get("options") or None, float(a.get("wait_s") or 90))
            if r is None:
                text, err = "the desk display (Riko.exe) is not running", True
            elif kind == "info":
                text, err = "said", False
            elif r.get("status") == "answered":
                text, err = json.dumps({"answer": r.get("choice"), "index": r.get("index"), "heard": r.get("heard")}, ensure_ascii=False), False
            else:
                text, err = f"no answer ({r.get('status')})", False
            reply(id_, {"content": [{"type": "text", "text": text}], "isError": err})
            return
        if params.get("name") != "avatar":
            reply(id_, error={"code": -32602, "message": f"unknown tool {params.get('name')}"})
            return
        a = params.get("arguments") or {}
        state = a.get("state")
        if state and state not in STATES:
            text, err = f"unknown state {state}", True
        else:
            ok = send(state, (a.get("say") or "")[:80] or None, a.get("duration") or 0, speak=True)
            text, err = ("ok" if ok else "avatar not running"), not ok
        reply(id_, {"content": [{"type": "text", "text": text}], "isError": err})
    elif method == "ping":
        reply(id_, {})
    elif id_ is not None:  # 通知（id なし）には返さない
        reply(id_, error={"code": -32601, "message": f"method not found: {method}"})


def main():
    # Windows の既定（cp932）だと日本語や記号で落ちる。MCP は UTF-8
    sys.stdin.reconfigure(encoding="utf-8")
    sys.stdout.reconfigure(encoding="utf-8")
    for line in sys.stdin:
        line = line.strip()
        if not line:
            continue
        try:
            req = json.loads(line)
        except ValueError:
            continue
        try:
            handle(req)
        except Exception as e:  # 1 件の失敗でサーバーを落とさない
            if isinstance(req, dict) and req.get("id") is not None:
                reply(req["id"], error={"code": -32603, "message": str(e)})


if __name__ == "__main__":
    if sys.argv[1:] == ["--status"]:
        print(status())
    else:
        main()
