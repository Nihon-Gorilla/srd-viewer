"""Claude Code の設定（~/.claude/settings.json）に、アバターのフック（claude_hook.py）を書き足す・外す。

    python3 tools/avatar/install_hooks.py               # 書き足す（前の設定は settings.json.bak に残す）
    python3 tools/avatar/install_hooks.py --mcp         # MCP サーバー（claude mcp add）も登録する
    python3 tools/avatar/install_hooks.py --uninstall   # 外す
    python3 tools/avatar/install_hooks.py --settings .claude/settings.json   # プロジェクトだけに入れる

何度実行しても同じ（前に書いたこのフックは入れ替える）。ほかのフックには触らない。
"""
import argparse
import json
import shutil
import subprocess
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
HOOK = HERE / "claude_hook.py"
EVENTS = ["SessionStart", "UserPromptSubmit", "PreToolUse", "Notification",
          "SubagentStop", "PreCompact", "Stop", "SessionEnd", "PermissionRequest"]
# PermissionRequest は Riko.exe のミニキャラが声で「やっていい？」と聞いて返事を待つので長め（返事が無ければいつもの確認画面）
TIMEOUTS = {"PermissionRequest": 75, "Stop": 5, "Notification": 5}
TOOL_EVENTS = {"PreToolUse"}


def ours(entry):
    return any("claude_hook.py" in str(h.get("command", "")) and "avatar" in str(h.get("command", ""))
               for h in entry.get("hooks", []))


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--settings", default=str(Path.home() / ".claude" / "settings.json"))
    ap.add_argument("--uninstall", action="store_true")
    ap.add_argument("--mcp", action="store_true", help="claude mcp add srd-avatar も実行する")
    ap.add_argument("--python", default="python3")
    args = ap.parse_args()

    path = Path(args.settings).expanduser()
    cfg = json.loads(path.read_text(encoding="utf-8")) if path.exists() and path.read_text().strip() else {}
    if path.exists():
        shutil.copy(path, path.with_name(path.name + ".bak"))
    hooks = cfg.setdefault("hooks", {})
    command = f"{args.python} '{HOOK}'"
    for ev in EVENTS:
        entries = [e for e in hooks.get(ev, []) if not ours(e)]
        if not args.uninstall:
            e = {"hooks": [{"type": "command", "command": command, "timeout": TIMEOUTS.get(ev, 3)}]}
            if ev in TOOL_EVENTS or ev == "PermissionRequest":
                e = {"matcher": "*", **e}
            entries.append(e)
        if entries:
            hooks[ev] = entries
        else:
            hooks.pop(ev, None)
    if not hooks:
        cfg.pop("hooks")
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(cfg, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(f"{'外しました' if args.uninstall else '書き足しました'}: {path}（{len(EVENTS)} 種類のイベント）")

    if args.mcp:
        cmd = ["claude", "mcp", "remove", "srd-avatar", "-s", "user"] if args.uninstall else \
              ["claude", "mcp", "add", "-s", "user", "srd-avatar", "--", args.python, str(HERE / "mcp_server.py")]
        try:
            r = subprocess.run(cmd, capture_output=True, text=True)
            print((r.stdout + r.stderr).strip() or "MCP: 完了")
        except FileNotFoundError:
            print("claude コマンドが見つからないので MCP は登録していません。手で: " + " ".join(cmd), file=sys.stderr)
    print("Claude Code を起動し直すと効きます。")


if __name__ == "__main__":
    main()
