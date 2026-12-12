#!/usr/bin/env python3
"""ShotDirector の収録（Recordings/<名前>_<日時>/）を X に載せる動画（mp4）にする。

  python tools/shots/edit.py unity/Recordings/ep0_call_20261103_150000
  python tools/shots/edit.py <収録> --title "1枚の絵から" --bgm bgm.mp3 --out ep0.mp4

やること:
  - frames/*.jpg を timeline.json の fps でつなぐ（H.264・yuv420p・faststart。X の推奨に合わせる）
  - voice/*.wav をせりふの時刻に置いて重ねる（BGM があれば小さく敷く）
  - sfx/*.wav（DimensionWindow の "Window:sfx:…" で鳴らした効果音）も、鳴った時刻と音量で重ねる
  - せりふを下に字幕、テロップ（caption）を上に、VOICEVOX のクレジットを右下に焼き込む
  - 140 秒（X の無料アカウントの上限）を超えたら知らせる

要るもの: ffmpeg（libass 入り。Windows は gyan.dev の full 版など）。Python の追加パッケージは要らない。
"""
import argparse
import json
import re
import shutil
import subprocess
import sys
from pathlib import Path

X_MAX_SECONDS = 140


def ass_time(t: float) -> str:
    t = max(0.0, t)
    h = int(t // 3600)
    m = int(t % 3600 // 60)
    s = t % 60
    return f"{h}:{m:02d}:{s:05.2f}"


def ass_text(s: str) -> str:
    return s.replace("\\", "＼").replace("{", "｛").replace("}", "｝").replace("\n", "\\N")


def credit_from_voice(voice: str) -> str:
    # 「ずんだもん（ノーマル）」→「VOICEVOX:ずんだもん」
    if not voice or voice.startswith("話者 "):
        return ""
    return "VOICEVOX:" + re.split(r"[（(]", voice)[0].strip()


def write_ass(path: Path, tl: dict, duration: float, font: str, title: str, credit: str, subs: bool) -> None:
    w, h = tl["width"], tl["height"]
    say = round(h * 0.034)
    telop = round(h * 0.036)
    small = round(h * 0.018)
    big = round(h * 0.05)
    margin = round(w * 0.06)
    lines = [
        "[Script Info]",
        "ScriptType: v4.00+",
        f"PlayResX: {w}",
        f"PlayResY: {h}",
        "WrapStyle: 0",
        "ScaledBorderAndShadow: yes",
        "",
        "[V4+ Styles]",
        "Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, "
        "Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding",
        # 色は &HAABBGGRR
        f"Style: Say,{font},{say},&H00FFFFFF,&H00FFFFFF,&H00301810,&H80000000,1,0,0,0,100,100,0,0,1,{max(2, say // 10)},0,2,{margin},{margin},{round(h * 0.12)},1",
        f"Style: Telop,{font},{telop},&H0000E8FF,&H00FFFFFF,&H00000000,&H80000000,1,0,0,0,100,100,0,0,1,{max(2, telop // 9)},0,8,{margin},{margin},{round(h * 0.07)},1",
        f"Style: Title,{font},{big},&H00FFFFFF,&H00FFFFFF,&H00000000,&H80000000,1,0,0,0,100,100,0,0,1,{max(3, big // 10)},0,5,{margin},{margin},0,1",
        f"Style: Credit,{font},{small},&H00E0E0E0,&H00FFFFFF,&H00000000,&H80000000,0,0,0,0,100,100,0,0,1,{max(1, small // 10)},0,3,{margin // 2},{margin // 2},{round(h * 0.015)},1",
        "",
        "[Events]",
        "Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text",
    ]
    if title:
        lines.append(f"Dialogue: 2,{ass_time(0)},{ass_time(min(2.5, duration))},Title,,0,0,0,,{{\\fad(150,400)}}{ass_text(title)}")
    if subs:
        for it in tl.get("items", []):
            if it.get("kind") == "sfx":
                continue
            style = "Telop" if it.get("kind") == "caption" else "Say"
            end = min(float(it["end"]) + (0.3 if style == "Say" else 0.0), duration)
            lines.append(
                f"Dialogue: 1,{ass_time(float(it['t']))},{ass_time(end)},{style},,0,0,0,,{{\\fad(120,180)}}{ass_text(it['text'])}")
    if credit:
        lines.append(f"Dialogue: 0,{ass_time(0)},{ass_time(duration)},Credit,,0,0,0,,{ass_text(credit)}")
    path.write_text("\n".join(lines) + "\n", encoding="utf-8")


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("recording", type=Path, help="Recordings/<名前>_<日時> のフォルダ")
    ap.add_argument("--out", type=Path, help="出力の mp4（既定: 収録フォルダ/<名前>.mp4）")
    ap.add_argument("--title", default="", help="冒頭 2.5 秒に出す大きな文字")
    ap.add_argument("--credit", default=None, help="右下のクレジット（既定: 収録の声から「VOICEVOX:名前」。空文字で消す）")
    ap.add_argument("--font", default="Noto Sans JP" if sys.platform != "win32" else "Yu Gothic UI", help="字幕のフォント")
    ap.add_argument("--no-subs", action="store_true", help="字幕・テロップを付けない")
    ap.add_argument("--bgm", type=Path, help="BGM（mp3 / wav など）")
    ap.add_argument("--bgm-volume", type=float, default=0.12)
    ap.add_argument("--flip", action="store_true", help="上下が逆さまに書き出された時に直す")
    ap.add_argument("--crf", type=int, default=18, help="画質（小さいほどきれいで重い）")
    args = ap.parse_args()

    rec = args.recording.resolve()
    tl_path = rec / "timeline.json"
    if not tl_path.exists():
        print(f"timeline.json がありません: {rec}", file=sys.stderr)
        return 1
    if shutil.which("ffmpeg") is None:
        print("ffmpeg が見つかりません（PATH に入れてください）", file=sys.stderr)
        return 1
    tl = json.loads(tl_path.read_text(encoding="utf-8"))
    fps = int(tl["fps"])
    frames = sorted((rec / "frames").glob("*.jpg"))
    if not frames:
        print("frames/ にコマがありません", file=sys.stderr)
        return 1
    duration = len(frames) / fps
    out = (args.out or rec / f"{tl.get('name') or rec.name}.mp4").resolve()
    credit = credit_from_voice(tl.get("voice", "")) if args.credit is None else args.credit
    sounds = [it for it in tl.get("items", []) if it.get("wav") and (rec / it["wav"]).exists()]
    voiced = [it for it in sounds if it.get("kind") != "sfx"]
    if voiced and not credit:
        print("注意: 声を使っているので、投稿文か動画に「VOICEVOX:キャラクター名」のクレジットを入れてください")

    write_ass(rec / "subs.ass", tl, duration, args.font, args.title, credit, not args.no_subs)

    cmd = ["ffmpeg", "-y", "-hide_banner", "-loglevel", "warning", "-stats",
           "-framerate", str(fps), "-i", "frames/%05d.jpg"]
    for it in sounds:
        cmd += ["-i", it["wav"]]
    if args.bgm:
        cmd += ["-stream_loop", "-1", "-i", str(args.bgm.resolve())]

    vf = ("vflip," if args.flip else "") + "subtitles=subs.ass"
    graph = [f"[0:v]{vf},format=yuv420p[v]"]
    mix = []
    for i, it in enumerate(sounds, start=1):
        ms = max(0, round(float(it["t"]) * 1000))
        vol = f",volume={float(it['vol'])}" if "vol" in it else ""
        graph.append(f"[{i}:a]aresample=48000,aformat=channel_layouts=stereo{vol},adelay={ms}|{ms}[a{i}]")
        mix.append(f"[a{i}]")
    if args.bgm:
        b = len(sounds) + 1
        graph.append(f"[{b}:a]aresample=48000,aformat=channel_layouts=stereo,volume={args.bgm_volume}[bgm]")
        mix.append("[bgm]")
    if mix:
        graph.append(f"{''.join(mix)}amix=inputs={len(mix)}:normalize=0:duration=longest,"
                     f"apad,atrim=0:{duration:.3f}[a]")
    else:
        graph.append(f"anullsrc=r=48000:cl=stereo,atrim=0:{duration:.3f}[a]")

    cmd += ["-filter_complex", ";".join(graph), "-map", "[v]", "-map", "[a]",
            "-c:v", "libx264", "-preset", "slow", "-crf", str(args.crf), "-profile:v", "high",
            "-r", str(fps), "-c:a", "aac", "-b:a", "192k", "-ar", "48000",
            "-movflags", "+faststart", "-t", f"{duration:.3f}", str(out)]
    print(f"{len(frames)} コマ（{duration:.1f} 秒）・声 {len(voiced)} 本・効果音 {len(sounds) - len(voiced)} 本 → {out}")
    r = subprocess.run(cmd, cwd=rec)
    if r.returncode != 0:
        return r.returncode
    if duration > X_MAX_SECONDS:
        print(f"注意: {duration:.0f} 秒あります。X の無料アカウントは {X_MAX_SECONDS} 秒までです")
    print("できました:", out)
    return 0


if __name__ == "__main__":
    sys.exit(main())
