"""手の操作の練習の声と合図の音。

声は make_tutorial_voice.py で前もって作った WAV（models\\voice\\*.wav）を鳴らすだけで、実行中に合成はしない。
Windows の winsound で 1 つずつ鳴らす（新しい声を鳴らすと前の声は止まる）。
- step1〜step9 / end: ステップの始めの説明（画面の説明と同じ文、どれも 5 秒以内）
- ok1: ①の形を認識した時の短い音、ok2: ②の操作ができた時の短い音（このあと次のステップの声）
- lost: 手が見えなくなった時（1 回の見失いで 1 回だけ）
V キー（SRDDepth）で声を切り替える。切った状態は %LOCALAPPDATA%\\SRDDepth\\hand_voice_off で覚える。動画の音のあり・なしとは別。
"""
import os
import queue
import sys
import threading
import time
import wave

OFF_FLAG = "hand_voice_off"


def voice_dir():
    here = os.path.dirname(os.path.abspath(sys.executable if getattr(sys, "frozen", False) else __file__))
    for d in (os.path.join(here, "models", "voice"), os.path.join(here, "..", "..", "depth", "Models", "voice")):
        if os.path.exists(os.path.join(d, "step1.wav")):
            return os.path.abspath(d)
    return None


def off_flag_path():
    return os.path.join(os.environ.get("LOCALAPPDATA", "."), "SRDDepth", OFF_FLAG)


def wav_seconds(path):
    try:
        with wave.open(path, "rb") as w:
            return w.getnframes() / float(w.getframerate())
    except Exception:
        return 0.0


class WinsoundPlayer:
    def play(self, path):
        import winsound
        winsound.PlaySound(path, winsound.SND_FILENAME | winsound.SND_ASYNC | winsound.SND_NODEFAULT)

    def stop(self):
        import winsound
        winsound.PlaySound(None, 0)


class Narrator:
    """cue("step3") などを受けて順に鳴らすスレッド。on_duck(True/False) で、声の間だけ動画の音を下げてもらう。"""
    INTERRUPT = ("step", "end", "ok1", "lost")   # これが来たら、鳴っている声を止めて先に鳴らす（ok2 は止めない: 続けて次の声）

    def __init__(self, folder=None, player=None, on_duck=None, log=print, clock=time.monotonic):
        self.dir = folder or voice_dir()
        self.player = player or WinsoundPlayer()
        self.on_duck = on_duck
        self.log, self.clock = log, clock
        self.enabled = not os.path.exists(off_flag_path()) and os.environ.get("HANDNAV_VOICE", "1") != "0"
        self.q = queue.Queue()
        self.len = {}
        if self.dir:
            for f in os.listdir(self.dir):
                if f.endswith(".wav"):
                    self.len[f[:-4]] = wav_seconds(os.path.join(self.dir, f))
        self.played = []          # (時刻, 名前) 確かめる用
        self._stop = False
        self._ducked = False
        threading.Thread(target=self._loop, daemon=True, name="tutvoice").start()

    @property
    def available(self):
        return bool(self.dir) and "step1" in self.len

    def toggle(self):
        self.enabled = not self.enabled
        try:
            os.makedirs(os.path.dirname(off_flag_path()), exist_ok=True)
            if self.enabled:
                if os.path.exists(off_flag_path()):
                    os.remove(off_flag_path())
            else:
                open(off_flag_path(), "w").write("off")
        except Exception as e:
            self.log(f"[hand] 声の設定を保存できません: {e}")
        if not self.enabled:
            self.q.put(("__stop__", None))
        return self.enabled

    def cue(self, name):
        if self.enabled and self.available and name in self.len:
            self.q.put((name, self.clock()))

    def close(self):
        self._stop = True
        self.q.put(("__stop__", None))

    def _duck(self, on):
        if on != self._ducked and self.on_duck:
            try:
                self.on_duck(on)
            except Exception:
                pass
        self._ducked = on

    def _loop(self):
        pending = []
        end_at = 0.0
        while not self._stop:
            try:
                timeout = 0.02 if end_at else None    # 鳴っている間は細かく見回る（声の終わりで次を鳴らす）
                item = self.q.get(timeout=timeout)
                pending.append(item)
                while True:          # 同時に来たもの（ok2 + 次の step など）はまとめて受ける
                    try:
                        pending.append(self.q.get_nowait())
                    except queue.Empty:
                        break
            except queue.Empty:
                pass
            if any(n == "__stop__" for n, _ in pending):
                pending = []
                self.player.stop()
                end_at = 0.0
                self._duck(False)
                continue
            now = self.clock()
            cur = self.played[-1][1] if self.played else None
            if pending and end_at and now < end_at and cur != "ok2" and any(n.startswith(self.INTERRUPT) for n, _ in pending):
                end_at = 0.0          # 鳴っている声を止めて、新しい方を鳴らす
            if pending and ((not end_at) or now >= end_at):
                # 止められて溜まったものは、最後の step（説明）とその前の ok だけ鳴らす
                names = [n for n, _ in pending]
                last_step = max([i for i, n in enumerate(names) if n.startswith(("step", "end"))], default=-1)
                if last_step >= 0:
                    keep = [n for n in names[:last_step] if n == "ok2"][-1:] + [names[last_step]]
                    pending = [(n, now) for n in keep]
                name, _ = pending.pop(0)
                try:
                    self.player.play(os.path.join(self.dir, name + ".wav"))
                    self.log(f"[hand] 声 {name}")
                except Exception as e:
                    self.log(f"[hand] 声 {name} を鳴らせません: {e}")
                self.played.append((now, name))
                end_at = now + self.len.get(name, 0.5)
                self._duck(name.startswith(("step", "end", "lost")) or any(n.startswith(("step", "end")) for n, _ in pending))
            elif not pending and end_at and now >= end_at:
                end_at = 0.0
                self._duck(False)
