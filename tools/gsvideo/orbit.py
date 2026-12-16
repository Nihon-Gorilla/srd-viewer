"""侍の絵から ComfyUI（H3 + 360 Orbit LoRA）で周回動画を作る。

    python orbit.py <名前> <x0,y0,x1,y1> <幅> <高さ> [ワークフロー名] [シード]

- 元画像 src.png（元の絵、作業フォルダに置く） を切り抜いて input に置き、ワークフローの解像度を書き換えて流す。
- すでに <名前>.mp4 があれば何もしない（止めても続きから）。
- ComfyUI は 8188（ユーザーが起動しているもの）か COMFY_URL を使う。
"""
import json
import os
import shutil
import sys
import time
import urllib.request
from pathlib import Path

from PIL import Image

# ComfyUI の入っているフォルダ（input / output / user が並ぶ所）。環境変数 COMFY_ROOT で渡す
ROOT = Path(os.environ.get("COMFY_ROOT", "ComfyUI"))
HERE = Path.cwd()
SRC = Path(__import__("os").environ.get("GSV_SRC", "src.png"))
URL = os.environ.get("COMFY_URL", "http://127.0.0.1:8188")


def get(path):
    return json.load(urllib.request.urlopen(URL + path))


def to_api(wf, info):
    links = {l[0]: l for l in wf["links"]}
    api = {}
    for n in wf["nodes"]:
        spec = info[n["type"]]["input"]
        names = list(spec.get("required", {}).items()) + list(spec.get("optional", {}).items())
        values = list(n.get("widgets_values") or [])
        inputs = {}
        linked = {i["name"]: links[i["link"]] for i in n.get("inputs", []) if i.get("link") is not None}
        for key, l in linked.items():
            inputs[key] = [str(l[1]), l[2]]
        ui = [i["name"] for i in n.get("inputs", []) if i.get("widget")]
        if ui:
            for key in ui:
                if values:
                    v = values.pop(0)
                    if key not in linked:
                        inputs[key] = v
                    if values and values[0] in ("fixed", "randomize", "increment", "decrement"):
                        values.pop(0)
            api[str(n["id"])] = {"class_type": n["type"], "inputs": inputs}
            continue
        for key, s in names:
            if key in linked:
                continue
            t = s[0]
            if isinstance(t, list) or t in ("INT", "FLOAT", "STRING", "BOOLEAN", "COMBO"):
                if values:
                    inputs[key] = values.pop(0)
                    if values and values[0] in ("fixed", "randomize", "increment", "decrement"):
                        values.pop(0)
        api[str(n["id"])] = {"class_type": n["type"], "inputs": inputs}
    return api


def main():
    name, box, W, H = sys.argv[1], [int(v) for v in sys.argv[2].split(",")], int(sys.argv[3]), int(sys.argv[4])
    wfname = sys.argv[5] if len(sys.argv) > 5 else "MiniMax_H3_360Orbit_022_no_music"
    seed = int(sys.argv[6]) if len(sys.argv) > 6 else 43
    src = Path(sys.argv[7]) if len(sys.argv) > 7 else HERE / SRC
    dst = HERE / f"{name}.mp4"
    if dst.exists():
        print("あり", dst)
        return
    im = Image.open(src).convert("RGB").crop(box)
    im = im.resize((W * 2, H * 2), Image.LANCZOS)
    im.save(HERE / f"{name}_input.png")
    shutil.copy(HERE / f"{name}_input.png", ROOT / "input" / f"{HERE.name}_{name}.png")

    wf = json.loads((ROOT / "user/default/workflows" / f"{wfname}.json").read_text(encoding="utf-8"))
    api = to_api(wf, get("/object_info"))
    api["901"]["inputs"]["image"] = f"{HERE.name}_{name}.png"
    api["902"]["inputs"]["width"], api["902"]["inputs"]["height"] = W, H
    api["131"]["inputs"]["width"], api["131"]["inputs"]["height"] = W, H
    api["129"]["inputs"]["noise_seed"] = seed
    api["92"]["inputs"]["filename_prefix"] = f"{HERE.name}/{name}"
    req = urllib.request.Request(URL + "/prompt", json.dumps({"prompt": api}).encode(), {"Content-Type": "application/json"})
    pid = json.load(urllib.request.urlopen(req))["prompt_id"]
    print("送信", pid, flush=True)
    t0 = time.time()
    while True:
        time.sleep(5)
        h = get("/history/" + pid)
        if pid in h:
            s = h[pid]["status"]
            print(s.get("status_str"), f"{time.time() - t0:.0f}s", flush=True)
            for m in s.get("messages", []):
                if m[0] == "execution_error":
                    print(json.dumps(m[1], ensure_ascii=False)[:800])
                    sys.exit(1)
            break
        if time.time() - t0 > 2400:
            print("TIMEOUT")
            sys.exit(1)
    out = sorted((ROOT / "output" / HERE.name).glob(f"{name}*.mp4"), key=lambda p: p.stat().st_mtime)
    shutil.copy(out[-1], dst)
    print("動画", dst)


if __name__ == "__main__":
    main()
