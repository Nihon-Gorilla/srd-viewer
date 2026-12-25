"""手の操作の練習の声（WAV）と合図の音を作る。配布物には、ここで作った WAV を入れる（実行中に合成しない）。

  python make_tutorial_voice.py <出力フォルダ> [--speaker 14] [--speed 1.1] [--engine http://127.0.0.1:50021]

声は VOICEVOX（ローカルで動いているエンジン）で作る。既定の声は 冥鳴ひまり（speaker 14）。
声のキャラクターごとに利用規約があるので、変える時は規約を確かめ、CREDIT.txt と THIRD_PARTY_LICENSES のクレジットも直す。
合図の音（ok1 / ok2）はここで計算して作る（素材は使っていない）。
文は handnav.Tutorial.STEPS の画面の説明とそろえる。どれも 5 秒以内（超えたら止まる）。
"""
import argparse
import json
import math
import os
import struct
import sys
import urllib.parse
import urllib.request
import wave

LINES = {
    "step1": "画面から20から50センチ、中ほどに手を出してください。",
    "step2": "前の動画。グーのあと、人差し指を上に向けて止めます。",
    "step3": "次の動画。グーのあと、人差し指を下に向けて止めます。",
    "step4": "サイトの切り替え。グーのあと、ピースを左か右へ動かします。",
    "step5": "音のありなし。グーのあと、親指を立てて止めます。",
    "step6": "設定モード。グーのあと、パーを3秒、動かさずに止めます。",
    "step7": "位置。パーのまま、画面へ押して、手前へ引きます。",
    "step8": "3Dの強さ。L字で、手首を右へ、左へ回します。",
    "step9": "保存。グーを2秒止めます。",
    "end": "これで練習はおしまいです。",
    "lost": "手が見えません。手を戻してください。",
}
MAX_S = 5.0
RATE = 24000

# クレジット（VOICEVOX の規約: 「VOICEVOX を利用したことがわかるクレジット表記」が必要）
NAMES = {14: "冥鳴ひまり", 30: "No.7（アナウンス）", 29: "No.7", 3: "ずんだもん", 2: "四国めたん"}


def synth(engine, speaker, text, speed):
    q = urllib.request.urlopen(urllib.request.Request(
        f"{engine}/audio_query?" + urllib.parse.urlencode({"text": text, "speaker": speaker}), method="POST"), timeout=60).read()
    aq = json.loads(q)
    aq.update(speedScale=speed, outputSamplingRate=RATE, outputStereo=False, prePhonemeLength=0.05, postPhonemeLength=0.1)
    return urllib.request.urlopen(urllib.request.Request(
        f"{engine}/synthesis?speaker={speaker}", data=json.dumps(aq).encode("utf-8"),
        headers={"Content-Type": "application/json"}, method="POST"), timeout=120).read()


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
    ap.add_argument("--speaker", type=int, default=14)
    ap.add_argument("--speed", type=float, default=1.15)
    ap.add_argument("--engine", default="http://127.0.0.1:50021")
    a = ap.parse_args()
    os.makedirs(a.out, exist_ok=True)
    ok = True
    for k, text in LINES.items():
        data = synth(a.engine, a.speaker, text, a.speed)
        p = os.path.join(a.out, k + ".wav")
        open(p, "wb").write(data)
        with wave.open(p, "rb") as w:
            sec = w.getnframes() / w.getframerate()
        flag = "" if sec <= MAX_S else "  ← 5 秒を超えた"
        ok &= sec <= MAX_S
        print(f"{k:6s} {sec:4.1f}s {text}{flag}")
    chime(os.path.join(a.out, "ok1.wav"), [(880, 0, 0.35)])                          # ① 形 OK: 1 音
    chime(os.path.join(a.out, "ok2.wav"), [(880, 0, 0.3), (1318.5, 0.11, 0.45)])     # ② 操作 OK: 2 音（上がる）
    name = NAMES.get(a.speaker, f"speaker {a.speaker}")
    open(os.path.join(a.out, "CREDIT.txt"), "w", encoding="utf-8").write(
        f"練習の声: VOICEVOX:{name}\n"
        "この声のファイルは SRDDepth の練習のためだけに入れています。ほかの用途に取り出して使わないでください。\n"
        "合図の音（ok1.wav / ok2.wav）は SRDDepth のために作ったものです。\n")
    sys.exit(0 if ok else 1)


if __name__ == "__main__":
    main()
