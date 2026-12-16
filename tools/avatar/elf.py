"""ほかの AI（Claude・muse など）から ELF-MN1 の Riko.exe に通知・確認・質問を送る（標準ライブラリだけ）。

AI ごとのミニキャラがリコの足元まで歩いてきて読み上げ、確認・質問なら人の返事（声か設定画面のボタン）を待って返す。

    python elf.py --from muse "ビルドが終わったよ"                       # お知らせ（言うだけ）
    python elf.py --from muse --confirm "main に push していい？"         # はい/いいえ。はい=終了コード 0、いいえ=1、返事なし=2
    python elf.py --from muse --ask "どれにする？" --options 赤,青,緑     # 選ぶ。選んだものを表示
    python elf.py --from muse --ask "お昼なに食べたい？"                  # 自由な返事（聞き取った文）

別の PC からは ELF-MN1 をつないだ PC に ssh して実行する（Riko.exe の口はその PC の localhost だけで待っている）:
    ssh <SRD の PC> python <srd-viewer>/tools/avatar/elf.py --from muse --confirm "…"

Python から:  from elf import notify;  r = notify("muse", "push していい？", kind="confirm", wait=90)  →  r["status"], r["choice"], r["index"]
送り先は AVATAR_URL（既定 http://localhost:8096）。
"""
import argparse
import json
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from avatar_client import request  # noqa: E402


def available(timeout=0.4):
    """Riko.exe（AI の通知の口つき）が動いているか。"""
    r = request("/api/agent", timeout=timeout)
    return isinstance(r, dict) and "agents" in r


def notify(sender, text, kind="info", options=None, wait=90.0, timeout=None):
    """通知を送る。confirm / ask は返事が来るか wait 秒たつまで待つ。→ 通知の状態（dict）か、届かなければ None。
    status: answered（choice・index・heard）/ timeout / cancelled。info は言い終えるまで待たずに返す。"""
    body = {"from": sender, "kind": kind, "text": text, "timeout": float(timeout or wait or 90)}
    if options:
        body["options"] = list(options)
    r = request("/api/agent/notify", body, timeout=2)
    if not r or "id" not in r or kind == "info":
        return r
    end = time.time() + float(wait or 90) + 15   # 歩いてきて読み上げる分を足す
    while time.time() < end:
        left = max(1, min(25, end - time.time()))
        s = request(f"/api/agent/notes/{r['id']}?wait={left:.0f}", timeout=left + 5)
        if s and s.get("status") in ("answered", "timeout", "cancelled"):
            return s
        if s is None:
            time.sleep(1)
    cancel(r["id"])
    return {**r, "status": "timeout"}


def cancel(note_id):
    """返事がほかの所で済んだ時。ミニキャラは帰る。"""
    return request("/api/agent/cancel", {"id": note_id}, timeout=2)


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("text")
    ap.add_argument("--from", dest="sender", default="ai", help="送る AI の名前（claude / muse / …。Riko.exe の agents.json で姿と声が決まる）")
    g = ap.add_mutually_exclusive_group()
    g.add_argument("--confirm", action="store_true", help="はい/いいえで聞く")
    g.add_argument("--ask", action="store_true", help="選んでもらう（--options）か、自由に答えてもらう")
    ap.add_argument("--options", help="選択肢（カンマ区切り）")
    ap.add_argument("--wait", type=float, default=90, help="返事を待つ秒数")
    ap.add_argument("--json", action="store_true", help="結果を JSON で出す")
    a = ap.parse_args()
    kind = "confirm" if a.confirm else "ask" if a.ask else "info"
    opts = [o.strip() for o in a.options.split(",") if o.strip()] if a.options else None
    r = notify(a.sender, a.text, kind, opts, a.wait)
    if r is None:
        print("Riko.exe に届きません（動いていない？）", file=sys.stderr)
        sys.exit(3)
    if a.json or kind == "info":
        print(json.dumps(r, ensure_ascii=False))
    else:
        print(r.get("choice") or r.get("status"))
    if kind == "confirm":
        sys.exit(0 if r.get("status") == "answered" and r.get("index") == 0 else 1 if r.get("status") == "answered" and r.get("index") == 1 else 2)
    sys.exit(0 if r.get("status") in ("answered", "queued", "speaking") else 2)


if __name__ == "__main__":
    main()
