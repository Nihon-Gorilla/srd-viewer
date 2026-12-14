"""フォルダの動画を縦に 1 本ずつ流すページ（clips.html）を作り、専用 Chrome で開く。
↓↑（SRDDepth の窓ではホイール・PageDown/Up・N/B）で次/前、Space で再生/一時停止。各動画はループする。

  python clips.py                       # ドキュメント\\SRDViewer\\Clips
  python clips.py D:\\videos --open
"""
import argparse
import json
import os
import sys
import urllib.parse

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

PAGE = """<!doctype html><html><head><meta charset="utf-8"><title>SRD Clips</title>
<style>html,body{margin:0;height:100%;background:#888;overflow:hidden}
video{position:absolute;inset:0;margin:auto;max-width:100%;max-height:100%;height:100%}</style></head>
<body><video id="v" autoplay muted loop playsinline></video>
<script>
const files = __FILES__;
let i = 0;
const v = document.getElementById('v');
function show(k) { i = (k + files.length) % files.length; v.src = files[i]; document.title = 'SRD Clips ' + (i + 1) + '/' + files.length; v.play(); }
addEventListener('keydown', e => {
  if (e.key === 'ArrowDown' || e.key === 'PageDown') show(i + 1);
  else if (e.key === 'ArrowUp' || e.key === 'PageUp') show(i - 1);
  else if (e.key === ' ') { v.paused ? v.play() : v.pause(); e.preventDefault(); }
});
show(0);
</script></body></html>
"""


EMPTY = """<!doctype html><html><head><meta charset="utf-8"><title>SRD Clips 0</title>
<style>html,body{margin:0;height:100%;background:#333;color:#eee;font:32px 'Yu Gothic UI',sans-serif;display:flex;align-items:center;justify-content:center;text-align:center}</style></head>
<body><div>動画（mp4・webm・mov）を<br>このフォルダに入れてください<br><br><small>__DIR__</small></div></body></html>
"""

DEFAULT_DIR = os.path.join(os.path.expanduser("~"), "Documents", "SRDViewer", "Clips")


def write_page(folder=DEFAULT_DIR):
    """clips.html を書いて (file:// の URL, 本数) を返す。動画が無ければ、入れる場所を出すページ。"""
    os.makedirs(folder, exist_ok=True)
    files = sorted(f for f in os.listdir(folder) if f.lower().endswith((".mp4", ".webm", ".mov", ".m4v")))
    out = os.path.join(folder, "clips.html")
    with open(out, "w", encoding="utf-8") as f:
        if files:
            f.write(PAGE.replace("__FILES__", json.dumps([urllib.parse.quote(x) for x in files])))
        else:
            f.write(EMPTY.replace("__DIR__", folder))
    return "file:///" + out.replace("\\", "/"), len(files)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("folder", nargs="?", default=DEFAULT_DIR)
    ap.add_argument("--open", action="store_true", help="専用 Chrome の前のタブで開く")
    a = ap.parse_args()
    url, n = write_page(a.folder)
    print(url, f"（{n} 本）")
    if a.open:
        import browser
        pages = [p for p in browser._json("/json/list") if p.get("type") == "page"]
        if not pages:
            sys.exit("専用 Chrome が起動していません（start.ps1）")
        browser._Target(pages[0]["webSocketDebuggerUrl"]).call("Page.navigate", {"url": url})


if __name__ == "__main__":
    main()
