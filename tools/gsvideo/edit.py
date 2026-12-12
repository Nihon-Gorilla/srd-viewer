"""P-H3-Image の参照編集で、侍の絵の目だけ変えた差分を作る。

    python edit.py <名前> "<指示>" [シード]

- ワークフロー AnikinLabs_P-H3-Image_v1.0.json を API 形式にして、編集モードで流す。
  入力の画像は src.png（元の絵、作業フォルダに置く） だけを使う（ワークフローに残っている他の画像は使わない）。
- 出力は edit_<名前>_raw.png。すでにあれば何もしない。
- ComfyUI は COMFY_URL（既定 8189）。
"""
import json
import os
import shutil
import sys
import time
import urllib.request
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from orbit import ROOT, HERE, SRC, to_api  # noqa: E402

URL = os.environ.get("COMFY_URL", "http://127.0.0.1:8189")


def get(path):
    return json.load(urllib.request.urlopen(URL + path))


def main():
    name, text = sys.argv[1], sys.argv[2]
    seed = int(sys.argv[3]) if len(sys.argv) > 3 else 1
    dst = HERE / f"edit_{name}_raw.png"
    if dst.exists():
        print("あり", dst)
        return
    shutil.copy(HERE / SRC, ROOT / "input" / f"{HERE.name}_src.png")
    wf = json.loads((ROOT / "user/default/workflows/AnikinLabs_P-H3-Image_v1.0.json").read_text(encoding="utf-8"))
    wf["nodes"] = [n for n in wf["nodes"] if n["type"] not in ("MarkdownNote", "D2 Send Eagle", "H3JapanesePromptTranslator", "SaveText", "PreviewImage")]
    keep = {n["id"] for n in wf["nodes"]}
    wf["links"] = [l for l in wf["links"] if l[1] in keep and l[3] in keep]
    live = {l[0] for l in wf["links"]}
    for n in wf["nodes"]:
        for i in n.get("inputs", []):
            if i.get("link") is not None and i["link"] not in live:
                i["link"] = None
    api = to_api(wf, get("/object_info"))
    for k in ("40", "41", "87"):
        api[k]["inputs"]["image"] = f"{HERE.name}_src.png"
    api["53"]["inputs"] = {"value": text}
    api["72"]["inputs"]["value"] = True
    api["9"]["inputs"]["noise_seed"] = seed
    api["12"]["inputs"]["filename_prefix"] = f"{HERE.name}/edit_{name}"
    # 編集に使わない枝は外す（参照の 2 枚目も同じ絵なので外しても変わらない）
    for k in ("58", "86", "87", "57", "41"):
        api.pop(k, None)
    for k, n in api.items():
        n["inputs"] = {a: v for a, v in n["inputs"].items() if not (isinstance(v, list) and len(v) == 2 and isinstance(v[0], str) and v[0] not in api)}
    req = urllib.request.Request(URL + "/prompt", json.dumps({"prompt": api}).encode(), {"Content-Type": "application/json"})
    try:
        pid = json.load(urllib.request.urlopen(req))["prompt_id"]
    except urllib.error.HTTPError as e:
        print(e.read().decode()[:2000])
        raise
    t0 = time.time()
    while True:
        time.sleep(3)
        h = get("/history/" + pid)
        if pid in h:
            s = h[pid]["status"]
            print(s.get("status_str"), f"{time.time() - t0:.0f}s", flush=True)
            for m in s.get("messages", []):
                if m[0] == "execution_error":
                    print(json.dumps(m[1], ensure_ascii=False)[:800])
                    sys.exit(1)
            break
    out = sorted((ROOT / "output" / HERE.name).glob(f"edit_{name}*.png"), key=lambda p: p.stat().st_mtime)
    shutil.copy(out[-1], dst)
    print("絵", dst)


if __name__ == "__main__":
    main()
