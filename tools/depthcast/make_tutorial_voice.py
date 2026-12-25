"""手の操作の練習の声（WAV）と合図の音を作る。配布物には、ここで作った WAV を入れる（実行中に合成しない）。

  python make_tutorial_voice.py <出力フォルダ> --server http://<声サーバ>:50032 [--voice bright] [--tempo 1.2] [--seed 1]

声は Irodori-TTS（Aratako、重み MIT）で読む。声サーバは local-companion の tools/irodori_server.py と同じ API
（POST /tts。mode "design" は Qwen3-TTS-12Hz-1.7B-VoiceDesign（Apache-2.0）へ回り、mode "clone" は Irodori が読む）。
  1. 文章の指定だけで架空の声を作る（参照音声・実在の人やキャラの声は使わない）→ <出力>/_anchor.wav
  2. その声を参照にして、どの文も Irodori で同じ声で読む（seed 固定）
  3. 話す速さ（ffmpeg の atempo、声の高さは変えない）と音量（声の部分 -18 dB、ピーク 0.89 まで）をそろえる
合図の音（ok1 / ok2）はここで計算して作る（素材は使っていない）。
文は handnav.Tutorial.STEPS の画面の説明とそろえる（読みにくい所は読み方で書く）。どれも 5 秒以内（超えたら止まる）。
"""
import argparse
import base64
import json
import math
import os
import shutil
import struct
import subprocess
import sys
import urllib.request
import wave

import numpy as np

LINES = {
    "step1": "画面から20から50センチ、中ほどに手を出してください。",
    "step2": "前の動画。グーのあと、人差し指を上に向けて止めます。",
    "step3": "次の動画。グーのあと、人差し指を下に向けて止めます。",
    "step4": "サイトの切り替え。グーのあと、ピースを左か右へ動かします。",
    "step5": "音のありなし。グーのあと、親指を立てて止めます。",
    "step6": "設定モード。グーのあと、パーを3秒、動かさずに止めます。",
    "step7": "位置の調整。パーのまま、画面へ押して、手前へ引きます。",
    "step8": "スリーディーの強さ。エル字で、手首を右へ、左へ回します。",
    "step9": "保存。グーを2秒止めます。",
    "end": "これで練習はおしまいです。",
    "lost": "手が見えません。手を戻してください。",
}
VOICES = {   # 文章の指定（架空の声）
    "bright": "明るく親しみやすい若い女性の声。はきはきと、やさしく案内する口調。",
    "calmf": "落ち着いた大人の女性の声。ゆっくり、やわらかく、丁寧に案内する口調。",
    "calmm": "落ち着いた低めの大人の男性の声。穏やかで聞き取りやすく、丁寧に案内する口調。",
}
ANCHOR = "こんにちは。これから手の操作の練習を始めます。画面の案内に合わせて、ゆっくり進めましょう。"
MAX_S = 5.0
RATE = 24000


def tts(server, text, voice):
    r = urllib.request.Request(server.rstrip("/") + "/tts", json.dumps({"text": text, "language": "Japanese", "voice": voice}).encode("utf-8"),
                               {"Content-Type": "application/json"})
    return urllib.request.urlopen(r, timeout=300).read()


def finish(data, path, tempo):
    """速さと音量をそろえて 24 kHz・モノラル・16 bit で書く。秒数を返す"""
    raw = subprocess.run(["ffmpeg", "-loglevel", "error", "-i", "-", "-af", f"atempo={tempo}", "-ar", str(RATE), "-ac", "1", "-f", "s16le", "-"],
                         input=data, capture_output=True, check=True).stdout
    w = np.frombuffer(raw, np.int16).astype(np.float32) / 32768
    v = w[np.abs(w) > 0.01]
    g = min(10 ** (-18 / 20) / max(1e-6, float(np.sqrt((v ** 2).mean()))), 0.89 / max(1e-6, float(np.abs(w).max())))
    w = np.clip(w * g, -1, 1)
    with wave.open(path, "wb") as f:
        f.setnchannels(1); f.setsampwidth(2); f.setframerate(RATE)
        f.writeframes((w * 32767).astype(np.int16).tobytes())
    return len(w) / RATE


def chime(path, notes, vol=0.35):
    """短いチャイム（サイン波の和音を減衰させる）。notes: [(周波数 Hz, 始まり 秒, 長さ 秒)]"""
    total = max(s + d for _, s, d in notes) + 0.02
    n = int(total * RATE)
    buf = [0.0] * n
    for f, s, d in notes:
        i0 = int(s * RATE)
        for i in range(int(d * RATE)):
            tt = i / RATE
            env = min(1.0, tt / 0.005) * math.exp(-tt * 9.0)
            v = env * (math.sin(2 * math.pi * f * tt) + 0.3 * math.sin(4 * math.pi * f * tt))
            if i0 + i < n:
                buf[i0 + i] += v
    peak = max(1e-6, max(abs(x) for x in buf))
    with wave.open(path, "wb") as w:
        w.setnchannels(1); w.setsampwidth(2); w.setframerate(RATE)
        w.writeframes(b"".join(struct.pack("<h", int(32767 * vol * x / peak)) for x in buf))


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("out")
    ap.add_argument("--server", required=True, help="声サーバ（irodori_server.py）の URL")
    ap.add_argument("--voice", default="bright", choices=list(VOICES))
    ap.add_argument("--anchor", help="参照にする声（前に作った _anchor.wav）。無ければ文章の指定から作る")
    ap.add_argument("--tempo", type=float, default=1.2)
    ap.add_argument("--seed", type=int, default=1)
    a = ap.parse_args()
    if not shutil.which("ffmpeg"):
        sys.exit("ffmpeg が要る")
    os.makedirs(a.out, exist_ok=True)
    anchor = os.path.join(a.out, "_anchor.wav")
    if a.anchor:
        shutil.copyfile(a.anchor, anchor)
    elif not os.path.exists(anchor):
        open(anchor, "wb").write(tts(a.server, ANCHOR, {"mode": "design", "instruct": VOICES[a.voice]}))
    ref = base64.b64encode(open(anchor, "rb").read()).decode()
    ok = True
    for k, text in LINES.items():
        sec = finish(tts(a.server, text, {"mode": "clone", "ref_b64": ref, "seed": a.seed}), os.path.join(a.out, k + ".wav"), a.tempo)
        flag = "" if sec <= MAX_S else "  ← 5 秒を超えた"
        ok &= sec <= MAX_S
        print(f"{k:6s} {sec:4.1f}s {text}{flag}")
    chime(os.path.join(a.out, "ok1.wav"), [(880, 0, 0.35)])                          # ① 形 OK: 1 音
    chime(os.path.join(a.out, "ok2.wav"), [(880, 0, 0.3), (1318.5, 0.11, 0.45)])     # ② 操作 OK: 2 音（上がる）
    open(os.path.join(a.out, "CREDIT.txt"), "w", encoding="utf-8").write(
        "練習の声: Irodori-TTS（Aratako、MIT）で作った架空の声。声の元は Qwen3-TTS VoiceDesign（Alibaba Cloud、Apache-2.0）で文章の指定から作りました。\n"
        "Tutorial voice: synthesized with Irodori-TTS (Aratako, MIT) in an original voice designed from a text description\n"
        "with Qwen3-TTS-12Hz-1.7B-VoiceDesign (Alibaba Cloud, Apache-2.0). No real person's voice was used.\n"
        "合図の音（ok1.wav / ok2.wav）は SRDDepth のために作ったものです。\n")
    sys.exit(0 if ok else 1)


if __name__ == "__main__":
    main()
