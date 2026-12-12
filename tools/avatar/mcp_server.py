"""アバターの MCP サーバー（stdio、標準ライブラリだけ）。Claude が自分でアバターを動かし、せりふを言わせる。

    claude mcp add srd-avatar -- python3 <srd-viewer>/tools/avatar/mcp_server.py

道具は 1 つ（avatar）だけにして、説明も短くしてある（毎回の会話に載る分のトークンを減らすため）。
ふだんの動きはフック（claude_hook.py）が付けるので、Claude が呼ぶのは「ここぞ」の時だけでよい。
"""
import json
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from avatar_client import STATES, send, status  # noqa: E402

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


def handle(req):
    method, id_, params = req.get("method"), req.get("id"), req.get("params") or {}
    if method == "initialize":
        reply(id_, {
            "protocolVersion": params.get("protocolVersion", "2025-06-18"),
            "capabilities": {"tools": {}},
            "serverInfo": {"name": "srd-avatar", "version": "0.1.0"},
        })
    elif method == "tools/list":
        reply(id_, {"tools": [TOOL]})
    elif method == "tools/call":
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
