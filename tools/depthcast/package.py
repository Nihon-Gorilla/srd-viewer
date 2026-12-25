"""配布パッケージ SRDDepth-<版>-win-x64.zip を作る（展開して SRDDepth.exe を起動するだけ）。

  venvs\\depthdist\\Scripts\\python.exe tools\\depthcast\\package.py 0.1.0 [Unity の書き出しのフォルダ]

前提: depth/Builds/SRDDepth（Unity の書き出し）と depth/Models/da2s_fp16.onnx（export_onnx.py）があること。
venv depthdist: onnxruntime-directml opencv-python-headless numpy windows-capture pywin32 websocket-client pyinstaller
  手の操作は MediaPipe を入れない（MediaPipe Tasks は使っている間、利用状況の統計を Google に送るため）。
  hand_landmarker.task の 2 つのモデルを hand_tfl2onnx.py で ONNX にして（depth/Models/hand_palm.onnx, hand_lm.onnx）、
  handonnx.py が ONNX Runtime で動かす
（PyTorch は入れない。配布版の深度は ONNX Runtime + DirectML）

中身:
  SRDDepth.exe ほか Unity の書き出し        表示（ELF-MN1）
  depthcast\\depthcast.exe, _internal\\      取り込み・深度（SRDDepth.exe が起動する）
  depthcast\\models\\da2s_fp16.onnx          Depth Anything V2 Small（Apache-2.0）
  depthcast\\models\\hand_palm.onnx, hand_lm.onnx  MediaPipe Hands のモデルを ONNX にしたもの（Apache-2.0）。手の操作は既定で切ってある（-depth-hand）
  depthcast\\models\\voice\\*.wav             手の操作の練習の声（make_tutorial_voice.py で Irodori-TTS から作る）と合図の音
  SRDDepth (手の操作).cmd                    手の操作を入れて起動する
  README.txt / README.en.txt / LICENSE / THIRD_PARTY_LICENSES.txt
"""
import glob
import os
import shutil
import subprocess
import sys
import zipfile

ROOT = os.path.abspath(os.path.join(os.path.dirname(__file__), "..", ".."))
HERE = os.path.dirname(os.path.abspath(__file__))
ver = sys.argv[1] if len(sys.argv) > 1 else "0.1.0"
name = f"SRDDepth-{ver}-win-x64"
out_root = os.path.join(ROOT, "depth", "Builds", "pkg")
stage = os.path.join(out_root, name)
unity = os.path.abspath(sys.argv[2]) if len(sys.argv) > 2 else os.path.join(ROOT, "depth", "Builds", "SRDDepth")
model = os.path.join(ROOT, "depth", "Models", "da2s_fp16.onnx")
hand_models = [os.path.join(ROOT, "depth", "Models", n) for n in ("hand_palm.onnx", "hand_lm.onnx")]
for p in [unity, model] + hand_models:
    if not os.path.exists(p):
        sys.exit("見つからない: " + p)

if os.path.exists(stage):
    shutil.rmtree(stage)
os.makedirs(stage)

# 1. Unity の書き出し（デバッグ情報は入れない）
for n in os.listdir(unity):
    if "DoNotShip" in n:
        continue
    s = os.path.join(unity, n)
    (shutil.copytree if os.path.isdir(s) else shutil.copy2)(s, os.path.join(stage, n))

# 2. depthcast.exe（PyInstaller、フォルダ形式）
work = os.path.join(out_root, "_pyi")
subprocess.check_call([sys.executable, "-m", "PyInstaller", "--noconfirm", "--onedir", "--console", "--name", "depthcast",
                       "--distpath", stage, "--workpath", os.path.join(work, "build"), "--specpath", work,
                       "--paths", HERE, "--hidden-import", "browser", "--hidden-import", "clips", "--hidden-import", "handnav",
                       "--hidden-import", "handonnx", "--hidden-import", "tutvoice",
                       "--exclude-module", "torch", "--exclude-module", "transformers", "--exclude-module", "tkinter",
                       "--exclude-module", "matplotlib", "--exclude-module", "sounddevice", "--exclude-module", "mediapipe",
                       os.path.join(HERE, "depthcast.py")])
# OpenCV の動画入出力（ffmpeg、約 30MB）は使わない
for f in glob.glob(os.path.join(stage, "depthcast", "_internal", "cv2", "opencv_videoio_ffmpeg*.dll")):
    os.remove(f)
os.makedirs(os.path.join(stage, "depthcast", "models"))
shutil.copy2(model, os.path.join(stage, "depthcast", "models", "da2s_fp16.onnx"))
for p in hand_models:
    shutil.copy2(p, os.path.join(stage, "depthcast", "models", os.path.basename(p)))
# 練習の声（無くても動く。無ければ声なし）。クレジットは voice\CREDIT.txt から THIRD_PARTY_LICENSES に入れる
voice = os.path.join(ROOT, "depth", "Models", "voice")
voice_credit = ""
if os.path.exists(os.path.join(voice, "step1.wav")):
    shutil.copytree(voice, os.path.join(stage, "depthcast", "models", "voice"))
    voice_credit = open(os.path.join(voice, "CREDIT.txt"), encoding="utf-8").read()
else:
    print("注意: depth/Models/voice が無いので、練習の声なしで作ります")
# 手の操作を入れて起動する（ショートカットにオプションを足さなくてよいように）
with open(os.path.join(stage, "SRDDepth (手の操作).cmd"), "w", encoding="ascii", newline="\r\n") as f:
    f.write('@echo off\nstart "" "%~dp0SRDDepth.exe" -depth-hand\n')

# 2b. ビルドした PC のパス（ユーザー名を含む）を消す。DLL の中のデバッグ情報（PDB の場所）に残っているので、
#     同じ長さの "_" に置き換える（実行には使われない）
import re
_pdb = re.compile(rb"[A-Za-z]:\\Users\\[^\x00\r\n\"<>|]*?\\(?=[^\\\x00]+\.pdb)", re.I)
for dp, _, fs in os.walk(stage):
    for fn in fs:
        if fn.lower().endswith((".dll", ".exe", ".pyd")):
            fp = os.path.join(dp, fn)
            b = open(fp, "rb").read()
            nb = _pdb.sub(lambda m: b"_" * len(m.group()), b)
            if nb != b:
                open(fp, "wb").write(nb)
                print("パスを消した:", os.path.relpath(fp, stage))

# 3. 説明とライセンス
shutil.copy2(os.path.join(ROOT, "LICENSE"), os.path.join(stage, "LICENSE"))
for n in ("README.txt", "README.en.txt"):   # 版の表記 {VERSION} を入れる
    data = open(os.path.join(HERE, "dist", n), "rb").read().replace(b"{VERSION}", ver.encode())
    open(os.path.join(stage, n), "wb").write(data)

site = os.path.join(os.path.dirname(sys.executable), "..", "Lib", "site-packages")


def dist_licenses(pkg_glob):
    texts = []
    for d in glob.glob(os.path.join(site, pkg_glob)):
        for f in sorted(glob.glob(os.path.join(d, "**", "*LICEN[CS]E*"), recursive=True) + glob.glob(os.path.join(d, "**", "NOTICE*"), recursive=True)):
            if os.path.isfile(f):
                texts.append(open(f, encoding="utf-8", errors="replace").read())
    return "\n\n".join(texts)


plugin = next(p for p in (os.path.join(ROOT, "unity", "Assets", "SRDisplayUnityPlugin"), os.path.join(ROOT, "depth", "Assets", "SRDisplayUnityPlugin"))
              if os.path.exists(os.path.join(p, "LICENSE.txt")))
parts = [
    ("Spatial Reality Display Unity Plugin (Sony Corporation) - BSD 3-Clause",
     open(os.path.join(plugin, "LICENSE.txt"), encoding="utf-8").read() + "\n\n" + open(os.path.join(plugin, "NOTICE.txt"), encoding="utf-8").read()),
    ("Depth Anything V2 Small (depth-anything/Depth-Anything-V2-Small-hf) - Apache License 2.0\n"
     "https://huggingface.co/depth-anything/Depth-Anything-V2-Small-hf  (converted to ONNX fp16, weights unchanged)",
     "Licensed under the Apache License, Version 2.0. See LICENSE in this package for the full text."),
    ("ONNX Runtime (Microsoft) - MIT, with its third-party notices",
     "\n\n".join(open(os.path.join(site, "onnxruntime", n), encoding="utf-8", errors="replace").read() for n in ("LICENSE", "ThirdPartyNotices.txt"))),
    ("DirectML (DirectML.dll, Microsoft) - redistributed as part of the onnxruntime-directml package",
     "DirectML is distributed under the Microsoft DirectML license terms (https://www.nuget.org/packages/Microsoft.AI.DirectML/)."),
    ("MediaPipe Hands models (palm detection and hand landmarks, from hand_landmarker.task, Google) - Apache License 2.0\n"
     "https://github.com/google-ai-edge/mediapipe\n"
     "Model card: https://storage.googleapis.com/mediapipe-assets/Model%20Card%20Hand%20Tracking%20(Lite_Full)%20with%20Fairness%20Oct%202021.pdf",
     "Licensed under the Apache License, Version 2.0 (stated in the model card). See LICENSE in this package for the full text.\n"
     "Modified: the two TensorFlow Lite models in hand_landmarker.task were converted to ONNX (hand_palm.onnx, hand_lm.onnx)\n"
     "by tools/depthcast/hand_tfl2onnx.py in the SRDDepth source. Weights are unchanged (float16). The MediaPipe runtime is not included.\n"
     "Intended use per the model card: gesture recognition and hand control."),
] + ([("Tutorial voice (depthcast/models/voice/step*.wav, end.wav, lost.wav) - made with Irodori-TTS (MIT)",
       voice_credit + "\nIrodori-TTS: https://github.com/Aratako/Irodori-TTS (code MIT), https://huggingface.co/dena-ai/Irodori-TTS-v5-Small-PDD-4step (weights MIT)"
       "\nQwen3-TTS: https://huggingface.co/Qwen/Qwen3-TTS-12Hz-1.7B-VoiceDesign (Apache-2.0; used only to design the reference voice, not included)")]
     if voice_credit else []) + [
    ("OpenCV - Apache License 2.0", dist_licenses("opencv_python_headless-*.dist-info")),
    ("NumPy - BSD 3-Clause and bundled libraries", dist_licenses("numpy-*.dist-info")),
    ("windows-capture - MIT", dist_licenses("windows_capture-*.dist-info")),
    ("pywin32 - PSF", dist_licenses("pywin32-*.dist-info")),
    ("websocket-client - Apache License 2.0", dist_licenses("websocket_client-*.dist-info")),
    ("Python - PSF License", open(os.path.join(sys.base_prefix, "LICENSE.txt"), encoding="utf-8", errors="replace").read()
     if os.path.exists(os.path.join(sys.base_prefix, "LICENSE.txt")) else "https://docs.python.org/3/license.html"),
]
with open(os.path.join(stage, "THIRD_PARTY_LICENSES.txt"), "w", encoding="utf-8") as f:
    f.write("SRDDepth includes the following third-party software.\n")
    for title, text in parts:
        f.write("\n" + "=" * 78 + "\n" + title + "\n" + "=" * 78 + "\n\n" + (text.strip() or "(license file not found)") + "\n")

# 4. zip
zpath = os.path.join(out_root, name + ".zip")
if os.path.exists(zpath):
    os.remove(zpath)
with zipfile.ZipFile(zpath, "w", zipfile.ZIP_DEFLATED, compresslevel=6) as z:
    for dp, _, fs in os.walk(stage):
        for fn in fs:
            full = os.path.join(dp, fn)
            z.write(full, os.path.join(name, os.path.relpath(full, stage)))
size = lambda p: sum(os.path.getsize(os.path.join(dp, f)) for dp, _, fs in os.walk(p) for f in fs)
print(f"{zpath}  zip {os.path.getsize(zpath) / 1e6:.0f}MB, 展開後 {size(stage) / 1e6:.0f}MB")
