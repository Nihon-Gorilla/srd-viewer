"""アバターの相棒サーバー（WSL で動かす、既定 http://localhost:8097）。Claude のトークンを使わずに、ローカルで聞き取り・返事をする。

    bash tools/avatar/run_companion.sh          # Ollama も起動して、このサーバーを立てる
    python tools/avatar/companion.py --chat こんにちは   # マイクなしで返事を試す

- POST /listen     16 bit PCM の WAV（Unity の AvatarMic、V キー）→ faster-whisper で聞き取り → LLM の返事 → アバターが動いて話す
- POST /chat       {"text": "..."} → 同じ（文字で話しかける）
  「Claude、〜して」「クロードに頼んで〜」で始めると Claude Code（claude -p、このリポジトリで）に頼み、終わったら一言で報告する。
  アバター用の会話を 1 本続けて使う（~/.cache/srd-avatar/claude_session）。道具の許可は COMPANION_CLAUDE_ARGS
  （例 "--permission-mode acceptEdits"）。頼んだ時だけ Claude のトークンを使う
- POST /summarize  {"text": "Claude の返事"} → LLM で一言にまとめ、アバターが読み上げる（Claude Code の Stop フックから。すぐ返して裏で処理）
- GET  /health

LLM は Ollama（既定 qwen3:4b、VRAM 約 3.5 GB）、聞き取りは faster-whisper（既定 small、GPU なら約 1 GB、無ければ CPU）。
環境変数: OLLAMA_HOST（既定 http://localhost:11434）、COMPANION_MODEL、COMPANION_WHISPER、COMPANION_PORT、
COMPANION_PERSONA（キャラクターの説明。tools/avatar/persona.txt があればそれを使う）。
"""
import argparse
import io
import json
import os
import re
import shutil
import subprocess
import sys
import threading
import time
import urllib.request
import wave
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
from avatar_client import STATES, send, status  # noqa: E402

OLLAMA = os.environ.get("OLLAMA_HOST", "http://localhost:11434").rstrip("/")
if not OLLAMA.startswith("http"):
    OLLAMA = "http://" + OLLAMA
MODEL = os.environ.get("COMPANION_MODEL", "qwen3:4b")
WHISPER = os.environ.get("COMPANION_WHISPER", "small")
PORT = int(os.environ.get("COMPANION_PORT", "8097"))
# 「Claude、〜して」で Claude Code に頼む（頼んだ時だけ Claude のトークンを使う）
CLAUDE_DIR = os.environ.get("COMPANION_CLAUDE_DIR", str(HERE.parent.parent))
CLAUDE_ARGS = os.environ.get("COMPANION_CLAUDE_ARGS", "").split()
CLAUDE_TIMEOUT = int(os.environ.get("COMPANION_CLAUDE_TIMEOUT", "900"))
SESSION_FILE = Path.home() / ".cache" / "srd-avatar" / "claude_session"
ASK_CLAUDE = re.compile(r"^\s*(claude|クロード|くろーど|ｃｌａｕｄｅ)\s*(さん|くん|ちゃん)?\s*"
                        r"(?:[、,，:：]|(?:に|へ)\s*(?:頼んで|お願い(?:して)?)?\s*[、,，:：]?)\s*", re.I)

DEFAULT_PERSONA = ("あなたは持ち主の机の上にいる小さな相棒キャラクター。持ち主は Claude（AI）と一緒にプログラムを書いている。"
                   "明るく、短く、友達のような話し言葉で話す。分からないことは分からないと言う。")
STATE_HELP = ("idle=待機, listen=聞く, think=考える, work=作業, read=読む, write=書く, nod=うなずく, happy=喜ぶ, "
              "surprised=驚く, call=呼ぶ, done=やり終えた, sleep=眠る")

_lock = threading.Lock()
_history = []          # [{"role": ..., "content": ...}]（直近の数往復）
_last_claude = {"text": "", "at": 0.0}
_whisper = None


def persona():
    f = HERE / "persona.txt"
    if f.exists():
        return f.read_text(encoding="utf-8").strip()
    return os.environ.get("COMPANION_PERSONA", DEFAULT_PERSONA)


# ---- LLM（Ollama） ----

def ollama_chat(messages, fmt="json", timeout=60):
    body = {"model": MODEL, "messages": messages, "stream": False, "think": False, "format": fmt,
            "keep_alive": "30m", "options": {"temperature": 0.7, "num_ctx": 2048, "num_predict": 120}}
    req = urllib.request.Request(OLLAMA + "/api/chat", data=json.dumps(body).encode(),
                                 headers={"Content-Type": "application/json"})
    with urllib.request.urlopen(req, timeout=timeout) as r:
        return json.loads(r.read().decode("utf-8"))["message"]["content"]


def parse_reply(text):
    """LLM の出力 → (state, say)。JSON が崩れていても、せりふだけは拾う。"""
    text = re.sub(r"<think>.*?</think>", "", text or "", flags=re.S).strip()
    try:
        d = json.loads(text)
    except ValueError:
        m = re.search(r"\{.*\}", text, re.S)
        try:
            d = json.loads(m.group(0)) if m else {"say": text}
        except ValueError:
            d = {"say": text}
    state = str(d.get("state", "")).strip().lower()
    say = str(d.get("say", "")).strip()
    return (state if state in STATES else None), say[:80]


def context_note():
    """今のアバターの状態と、Claude の最近の作業（相棒に「今なにしてる？」と聞かれた時のため）。"""
    notes = []
    st = status()
    if st:
        notes.append(f"アバターの今の状態: {st.get('state')}（吹き出し: {st.get('say') or 'なし'}）")
    if _last_claude["text"]:
        ago = int((time.time() - _last_claude["at"]) / 60)
        notes.append(f"{ago} 分前の Claude の報告: {_last_claude['text'][:400]}")
    return "\n".join(notes)


def claude_bin():
    for c in (shutil.which("claude"), Path.home() / ".local/bin/claude", Path.home() / ".claude/local/claude"):
        if c and Path(c).exists():
            return str(c)
    return None


_claude_busy = threading.Lock()


def ask_claude(text):
    """Claude Code（claude -p）に頼み、終わったら結果を一言にまとめて話す。アバター用の会話を 1 本続けて使う。"""
    exe = claude_bin()
    if not exe:
        send("surprised", "claude コマンドが見つからない", speak=True)
        return
    if not _claude_busy.acquire(blocking=False):
        send("nod", "前に頼んだのがまだ終わってないよ", speak=True)
        return
    try:
        send("work", "Claude に頼んだよ", speak=True)
        cmd = [exe, "-p", text, "--output-format", "json"] + CLAUDE_ARGS
        try:
            sid = SESSION_FILE.read_text().strip()
            if sid:
                cmd += ["--resume", sid]
        except OSError:
            pass
        # Claude のフックは動きだけ出す（読み上げ・まとめはここでする）
        env = dict(os.environ, AVATAR_VOICE="0", AVATAR_LLM="0")
        t0 = time.time()
        r = subprocess.run(cmd, cwd=CLAUDE_DIR, capture_output=True, text=True, timeout=CLAUDE_TIMEOUT, env=env)
        try:
            out = json.loads(r.stdout.strip().splitlines()[-1])
        except (ValueError, IndexError):
            out = {"result": (r.stdout or r.stderr).strip(), "is_error": r.returncode != 0}
        if out.get("session_id"):
            SESSION_FILE.parent.mkdir(parents=True, exist_ok=True)
            SESSION_FILE.write_text(out["session_id"])
        result = str(out.get("result") or "").strip()
        print(f"Claude（{time.time() - t0:.0f}s、{out.get('total_cost_usd', '?')} USD）: {result[:200]}", flush=True)
        if out.get("is_error") or not result:
            send("surprised", "Claude がうまくいかなかったみたい", speak=True)
        else:
            summarize(result, report=True)
    except subprocess.TimeoutExpired:
        send("surprised", "Claude が時間切れになった", speak=True)
    finally:
        _claude_busy.release()


def route(text):
    """「Claude、〜して」なら Claude に頼む（裏で）。それ以外は相棒が返事をする。"""
    m = ASK_CLAUDE.match(text)
    if m and m.end() < len(text) and m.group(1):
        task = text[m.end():].strip()
        threading.Thread(target=ask_claude, args=(task,), daemon=True).start()
        return "work", "Claude に頼んだよ"
    return chat(text)


def chat(text):
    system = (persona() + "\n\n返事は必ず JSON で {\"state\": 動き, \"say\": せりふ} の形。"
              f"動きは次から選ぶ: {STATE_HELP}。せりふは日本語で 40 文字以内、声に出して自然な文。\n"
              + context_note())
    with _lock:
        msgs = [{"role": "system", "content": system}] + _history[-8:] + [{"role": "user", "content": text}]
    state, say = parse_reply(ollama_chat(msgs))
    with _lock:
        _history.extend([{"role": "user", "content": text},
                         {"role": "assistant", "content": json.dumps({"state": state, "say": say}, ensure_ascii=False)}])
        del _history[:-12]
    send(state or "nod", say, speak=True)
    return state, say


def summarize(text, report=False):
    _last_claude.update(text=text, at=time.time())
    system = (persona() + "\n\n次の文章は、Claude（AI）が作業を終えた時の報告。持ち主に声で伝える一言にまとめる。"
              "日本語で 30 文字以内、話し言葉、数字やファイル名は要るものだけ。"
              "返事は JSON で {\"state\": \"done\" か \"happy\" か \"surprised\"（失敗・問題があった時）, \"say\": 一言}。")
    state, say = parse_reply(ollama_chat([{"role": "system", "content": system},
                                          {"role": "user", "content": text[:3000]}]))
    if say:
        # 一回転（done）はフックが出し済みなので、ここでは喜ぶ・驚くだけ足す
        # report=True（相棒から頼んだ仕事の報告）の時は動きも付ける
        send(state if state in ("happy", "surprised") or report else None, say, speak=True)
    return state, say


# ---- 聞き取り（faster-whisper） ----

def whisper_model():
    global _whisper
    if _whisper is None:
        from faster_whisper import WhisperModel
        try:
            _whisper = WhisperModel(WHISPER, device="cuda", compute_type="int8_float16")
            print(f"faster-whisper {WHISPER}（GPU）", flush=True)
        except Exception as e:  # CUDA のライブラリが無い時など
            print(f"faster-whisper を GPU で使えないので CPU にします: {e}", flush=True)
            _whisper = WhisperModel(WHISPER, device="cpu", compute_type="int8")
    return _whisper


def transcribe(wav_bytes):
    import numpy as np
    with wave.open(io.BytesIO(wav_bytes)) as w:
        rate, ch, width = w.getframerate(), w.getnchannels(), w.getsampwidth()
        raw = w.readframes(w.getnframes())
    if width != 2:
        raise ValueError("16 bit PCM の WAV だけ")
    a = np.frombuffer(raw, "<i2").astype(np.float32) / 32768.0
    if ch > 1:
        a = a.reshape(-1, ch).mean(1)
    if rate != 16000:  # 簡単な線形補間で 16 kHz に
        n = int(len(a) * 16000 / rate)
        a = np.interp(np.linspace(0, len(a) - 1, n), np.arange(len(a)), a).astype(np.float32)
    segs, _ = whisper_model().transcribe(a, language="ja", beam_size=1, vad_filter=True)
    return "".join(s.text for s in segs).strip()


# ---- HTTP ----

class Handler(BaseHTTPRequestHandler):
    def _reply(self, code, obj):
        b = json.dumps(obj, ensure_ascii=False).encode("utf-8")
        self.send_response(code)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(b)))
        self.end_headers()
        self.wfile.write(b)

    def log_message(self, fmt, *args):
        pass

    def _body(self):
        return self.rfile.read(int(self.headers.get("Content-Length") or 0))

    def do_GET(self):
        if self.path.startswith("/health"):
            self._reply(200, {"ok": True, "model": MODEL, "whisper": WHISPER, "ollama": OLLAMA})
        else:
            self._reply(404, {"error": "POST /listen /chat /summarize"})

    def do_POST(self):
        # ブラウザで開いた別のページからの POST（Origin が付く）は受けない。CORS が無くても、
        # text/plain の POST は届いて実行されてしまうので（「Claude、〜して」で claude -p が動く）
        if self.headers.get("Origin"):
            self._reply(403, {"error": "ブラウザのページからは使えない"})
            return
        try:
            if self.path.startswith("/listen"):
                t0 = time.time()
                text = transcribe(self._body())
                print(f"聞き取り（{time.time() - t0:.1f}s）: {text}", flush=True)
                if not text:
                    send("idle", "（聞き取れなかった）")
                    self._reply(200, {"text": ""})
                    return
                send("think", f"「{text[:30]}」")
                state, say = route(text)
                print(f"返事（{time.time() - t0:.1f}s）: {state} {say}", flush=True)
                self._reply(200, {"text": text, "state": state, "say": say})
            elif self.path.startswith("/chat"):
                text = json.loads(self._body() or b"{}").get("text", "")
                state, say = route(text)
                self._reply(200, {"state": state, "say": say})
            elif self.path.startswith("/summarize"):
                text = json.loads(self._body() or b"{}").get("text", "")
                threading.Thread(target=_safe, args=(summarize, text), daemon=True).start()
                self._reply(202, {"ok": True})
            else:
                self._reply(404, {"error": "POST /listen /chat /summarize"})
        except Exception as e:
            print(f"失敗: {e}", flush=True)
            send("surprised", "うまく返事できなかった")
            self._reply(500, {"error": str(e)})


def _safe(fn, *a):
    try:
        state, say = fn(*a)
        print(f"まとめ: {state} {say}", flush=True)
    except Exception as e:
        print(f"まとめに失敗: {e}", flush=True)


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--port", type=int, default=PORT)
    ap.add_argument("--host", default=os.environ.get("COMPANION_HOST", "127.0.0.1"),
                    help="待ち受ける場所。既定はこの PC の中だけ（「Claude、〜して」で claude -p を動かすので、外から届かないようにする）")
    ap.add_argument("--chat", help="サーバーを立てずに 1 回だけ話しかける")
    ap.add_argument("--summarize", help="サーバーを立てずに 1 回だけまとめる")
    ap.add_argument("--preload", action="store_true", help="起動時に faster-whisper を読み込んでおく")
    args = ap.parse_args()
    if args.chat:
        print(chat(args.chat))
        return
    if args.summarize:
        print(summarize(args.summarize))
        return
    if args.preload:
        whisper_model()
    print(f"相棒サーバー http://localhost:{args.port}（LLM {MODEL} @ {OLLAMA}、聞き取り {WHISPER}）", flush=True)
    ThreadingHTTPServer((args.host, args.port), Handler).serve_forever()


if __name__ == "__main__":
    main()
