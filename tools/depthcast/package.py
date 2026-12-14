"""配布パッケージ SRDDepth-<版>-win-x64.zip を作る（展開して SRDDepth.exe を起動するだけ）。

  venvs\\depthdist\\Scripts\\python.exe tools\\depthcast\\package.py 0.1.0

前提: depth/Builds/SRDDepth（Unity の書き出し）と depth/Models/da2s_fp16.onnx（export_onnx.py）があること。
venv depthdist: onnxruntime-directml opencv-python-headless numpy windows-capture pywin32 websocket-client pyinstaller
（PyTorch は入れない。配布版の深度は ONNX Runtime + DirectML）

中身:
  SRDDepth.exe ほか Unity の書き出し        表示（ELF-MN1）
  depthcast\\depthcast.exe, _internal\\      取り込み・深度（SRDDepth.exe が起動する）
  depthcast\\models\\da2s_fp16.onnx          Depth Anything V2 Small（Apache-2.0）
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
unity = os.path.join(ROOT, "depth", "Builds", "SRDDepth")
model = os.path.join(ROOT, "depth", "Models", "da2s_fp16.onnx")
for p in (unity, model):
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
                       "--paths", HERE, "--hidden-import", "browser", "--hidden-import", "clips",
                       "--exclude-module", "torch", "--exclude-module", "transformers", "--exclude-module", "tkinter",
                       "--exclude-module", "matplotlib", os.path.join(HERE, "depthcast.py")])
# OpenCV の動画入出力（ffmpeg、約 30MB）は使わない
for f in glob.glob(os.path.join(stage, "depthcast", "_internal", "cv2", "opencv_videoio_ffmpeg*.dll")):
    os.remove(f)
os.makedirs(os.path.join(stage, "depthcast", "models"))
shutil.copy2(model, os.path.join(stage, "depthcast", "models", "da2s_fp16.onnx"))

# 3. 説明とライセンス
shutil.copy2(os.path.join(ROOT, "LICENSE"), os.path.join(stage, "LICENSE"))
for n in ("README.txt", "README.en.txt"):
    shutil.copy2(os.path.join(HERE, "dist", n), os.path.join(stage, n))

site = os.path.join(os.path.dirname(sys.executable), "..", "Lib", "site-packages")


def dist_licenses(pkg_glob):
    texts = []
    for d in glob.glob(os.path.join(site, pkg_glob)):
        for f in sorted(glob.glob(os.path.join(d, "**", "*LICEN[CS]E*"), recursive=True) + glob.glob(os.path.join(d, "**", "NOTICE*"), recursive=True)):
            if os.path.isfile(f):
                texts.append(open(f, encoding="utf-8", errors="replace").read())
    return "\n\n".join(texts)


plugin = os.path.join(ROOT, "unity", "Assets", "SRDisplayUnityPlugin")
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
