"""アバター（Unity の AvatarServer）へ指示を送る共通部分。標準ライブラリだけで動く。

    from avatar_client import send
    send("think", say="考え中…")

送り先は環境変数 AVATAR_URL（既定 http://localhost:8096）。WSL の NAT モードで localhost が
Windows に届かない時は、Windows の curl.exe で Windows 側の localhost に送る（Unity の設定・ファイアウォールは要らない）。
それも駄目なら Windows 側の IP（既定のゲートウェイ、Unity の Listen All が要る）を試す。届いた先を覚えておく。
アバターが動いていなくても例外は出さない（False を返すだけ）。
"""
import json
import os
import shutil
import subprocess
import tempfile
import time
import urllib.request
from pathlib import Path

STATES = ["idle", "listen", "think", "work", "read", "write", "nod", "happy", "surprised", "call", "done", "sleep"]
PORT = int(os.environ.get("AVATAR_PORT", "8096"))
CURL_EXE = "curl.exe:"  # 送り先の頭に付けると Windows の curl.exe で送る
CACHE = Path(tempfile.gettempdir()) / "srd-avatar-url"
DOWN = Path(tempfile.gettempdir()) / "srd-avatar-down"  # 届かなかった時刻（mtime）
DOWN_SECONDS = 10


def _gateway():
    """WSL の中なら Windows 側の IP（既定のゲートウェイ）。"""
    try:
        if "microsoft" not in Path("/proc/version").read_text().lower():
            return None
        out = subprocess.run(["ip", "route", "show", "default"], capture_output=True, text=True, timeout=0.5).stdout
        parts = out.split()
        return parts[parts.index("via") + 1] if "via" in parts else None
    except Exception:
        return None


def candidates():
    if os.environ.get("AVATAR_URL"):
        return [os.environ["AVATAR_URL"].rstrip("/")]
    urls = []
    try:
        cached = CACHE.read_text().strip()
        if cached:
            urls.append(cached)
    except OSError:
        pass
    gw = _gateway()
    win = CURL_EXE + f"http://localhost:{PORT}" if gw and shutil.which("curl.exe") else None
    for u in (f"http://localhost:{PORT}", win, f"http://{gw}:{PORT}" if gw else None):
        if u and u not in urls:
            urls.append(u)
    return urls


def send(state=None, say=None, duration=0.0, timeout=0.3, speak=False):
    """POST /state。届けば True。speak=True で読み上げる（Unity に AvatarVoice と VOICEVOX が要る）。"""
    body = {}
    if state:
        body["state"] = state
    if say:
        body["say"] = say
    if duration:
        body["duration"] = float(duration)
    if speak and say:
        body["speak"] = True
    data = json.dumps(body, ensure_ascii=False).encode("utf-8")
    try:  # 直前に全部届かなかったなら、しばらく試さない（アバターを動かしていない間のフックを速くする）
        if time.time() - DOWN.stat().st_mtime < DOWN_SECONDS:
            return False
    except OSError:
        pass
    for url in candidates():
        try:
            if url.startswith(CURL_EXE):
                _curl_exe(url[len(CURL_EXE):] + "/state", data, timeout)
            else:
                req = urllib.request.Request(url + "/state", data=data, headers={"Content-Type": "application/json"})
                with urllib.request.urlopen(req, timeout=timeout) as r:
                    r.read()
            if not os.environ.get("AVATAR_URL"):
                try:
                    CACHE.write_text(url)
                except OSError:
                    pass
            try:
                DOWN.unlink()
            except OSError:
                pass
            return True
        except Exception:
            continue
    try:
        DOWN.touch()
    except OSError:
        pass
    return False


def _curl_exe(url, data=None, timeout=0.3):
    """WSL から Windows の curl.exe で送る（Windows 側の localhost に届く）。本文は標準入力で渡す。"""
    cmd = ["curl.exe", "-s", "-f", "--max-time", str(max(1.0, timeout * 3)), url]
    if data is not None:
        cmd[1:1] = ["-X", "POST", "-H", "Content-Type: application/json", "--data-binary", "@-"]
    r = subprocess.run(cmd, input=data, capture_output=True, timeout=timeout * 3 + 2)
    if r.returncode != 0:
        raise OSError(f"curl.exe {r.returncode}")
    return r.stdout


def request(path, body=None, timeout=0.5):
    """GET（body が None）か POST（JSON）で path を叩き、返った JSON を返す。届かなければ None。"""
    data = None if body is None else json.dumps(body, ensure_ascii=False).encode("utf-8")
    for url in candidates():
        try:
            if url.startswith(CURL_EXE):
                return json.loads(_curl_exe(url[len(CURL_EXE):] + path, data, timeout).decode("utf-8"))
            req = urllib.request.Request(url + path, data=data, headers={"Content-Type": "application/json"} if data else {})
            with urllib.request.urlopen(req, timeout=timeout) as r:
                return json.loads(r.read().decode("utf-8"))
        except Exception:
            continue
    return None


def status(timeout=0.5):
    for url in candidates():
        try:
            if url.startswith(CURL_EXE):
                return json.loads(_curl_exe(url[len(CURL_EXE):] + "/state", None, timeout).decode("utf-8"))
            with urllib.request.urlopen(url + "/state", timeout=timeout) as r:
                return json.loads(r.read().decode("utf-8"))
        except Exception:
            continue
    return None


if __name__ == "__main__":  # python avatar_client.py happy やった（--speak で読み上げ）
    import sys
    a = [x for x in sys.argv[1:] if x != "--speak"]
    speak = "--speak" in sys.argv
    if not a:
        print(status())
    else:
        print(send(a[0] if a[0] in STATES else None, " ".join(a[1:] if a[0] in STATES else a) or None, speak=speak))
