"""周回動画のフォルダをまとめて GS（.ply）にする Web UI。

    python tools/orbit/webui.py [--port 8095]      # → http://localhost:8095

フォルダを指定して「開始」を押すと、まだ ply が無い動画を 1 本ずつ batch.process に回す
（背景抜き → カメラ位置 → 重なった周回を外す → 学習 → <ply の置き場>/<名前>.ply と確認画像）。
処理は 1 本ずつ順番に（GPU を取り合わないように）。止める: Ctrl+C。

依存は標準ライブラリだけ（prepare.py・train_gs.py の依存は batch.py を参照）。
"""
import argparse
import json
import threading
import time
import traceback
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import parse_qs, urlparse

import batch

STATE = {"jobs": [], "settings": {}}
LOCK = threading.Lock()
WAKE = threading.Event()


def job_dict(video, settings):
    return {"id": f"{int(time.time() * 1000)}-{video.stem}", "name": video.stem, "video": str(video),
            "settings": settings, "state": "待ち", "stage": "", "frac": 0.0, "log": [], "result": None,
            "error": None, "started": None, "finished": None}


def worker():
    while True:
        WAKE.wait()
        WAKE.clear()
        while True:
            with LOCK:
                job = next((j for j in STATE["jobs"] if j["state"] == "待ち"), None)
                if job is None:
                    break
                job["state"] = "実行中"
                job["started"] = time.time()
            s = job["settings"]

            def log(line, job=job):
                with LOCK:
                    job["log"] = (job["log"] + [line])[-200:]

            def progress(stage, frac, job=job):
                with LOCK:
                    job["stage"], job["frac"] = stage, frac

            try:
                res = batch.process(Path(job["video"]), s["work"], s["splats"],
                                    {"width": s["width"], "steps": s["steps"], "train_python": s["train_python"]},
                                    log, progress)
                with LOCK:
                    job["state"], job["result"] = "完了", res
            except Exception as e:
                with LOCK:
                    job["state"], job["error"] = "失敗", str(e) or traceback.format_exc(limit=1)
            finally:
                with LOCK:
                    job["finished"] = time.time()


def scan(form):
    folder = batch.wsl_path(form["videos"])
    if not folder.is_dir():
        raise ValueError(f"フォルダがありません: {folder}")
    splats = batch.wsl_path(form.get("splats") or folder / "splats")
    work = batch.wsl_path(form.get("work") or folder / "_work")
    items = []
    for v in batch.find_videos(folder):
        ply = splats / f"{v.stem}.ply"
        items.append({"name": v.stem, "video": str(v), "done": ply.exists(),
                      "png": str(ply.with_suffix(".png")) if ply.with_suffix(".png").exists() else None})
    return folder, splats, work, items


class Handler(BaseHTTPRequestHandler):
    def log_message(self, *a):
        pass

    def send(self, code, body, ctype="application/json; charset=utf-8"):
        b = body if isinstance(body, bytes) else json.dumps(body, ensure_ascii=False).encode()
        self.send_response(code)
        self.send_header("Content-Type", ctype)
        self.send_header("Content-Length", str(len(b)))
        self.send_header("Cache-Control", "no-store")
        self.end_headers()
        self.wfile.write(b)

    def do_GET(self):
        u = urlparse(self.path)
        if u.path == "/":
            return self.send(200, PAGE.encode(), "text/html; charset=utf-8")
        if u.path == "/api/jobs":
            with LOCK:
                jobs = [{k: v for k, v in j.items() if k != "log"} | {"log": j["log"][-12:]} for j in STATE["jobs"]]
                return self.send(200, {"jobs": jobs, "settings": STATE["settings"]})
        if u.path == "/img":
            p = Path(parse_qs(u.query).get("path", [""])[0])
            # 置き場と作業フォルダの png だけ返す
            roots = [Path(STATE["settings"].get(k, "/nonexistent")) for k in ("splats", "work")]
            if p.suffix.lower() == ".png" and p.exists() and any(r in p.parents for r in roots):
                return self.send(200, p.read_bytes(), "image/png")
            return self.send(404, {"error": "not found"})
        self.send(404, {"error": "not found"})

    def do_POST(self):
        # この Web UI 自身のページからだけ受ける（ブラウザで開いた別のサイトから POST させない）
        origin = self.headers.get("Origin")
        host = (self.headers.get("Host") or "").rsplit(":", 1)[0]
        if host not in ("localhost", "127.0.0.1", "[::1]") and self.server.server_address[0] in ("127.0.0.1", "localhost"):
            return self.send(403, {"error": "forbidden"})  # DNS の付け替えで別の名前から来たもの
        if origin and urlparse(origin).netloc != self.headers.get("Host"):
            return self.send(403, {"error": "forbidden"})
        if not (self.headers.get("Content-Type") or "").startswith("application/json"):
            return self.send(415, {"error": "application/json だけ受ける"})
        n = int(self.headers.get("Content-Length") or 0)
        u = urlparse(self.path)
        try:
            form = json.loads(self.rfile.read(n) or b"{}")
            if u.path == "/api/scan":
                folder, splats, work, items = scan(form)
                with LOCK:
                    STATE["settings"].update(videos=str(folder), splats=str(splats), work=str(work))
                return self.send(200, {"folder": str(folder), "splats": str(splats), "work": str(work), "items": items})
            if u.path == "/api/start":
                folder, splats, work, items = scan(form)
                settings = {"splats": str(splats), "work": str(work), "width": int(form.get("width") or 544),
                            "steps": int(form.get("steps") or 10000),
                            "train_python": batch.DEFAULT_TRAIN_PYTHON}  # 動かすプログラムは画面から受け取らない
                names = set(form.get("names") or [])
                added = 0
                with LOCK:
                    STATE["settings"].update(videos=str(folder), **settings)
                    busy = {j["video"] for j in STATE["jobs"] if j["state"] in ("待ち", "実行中")}
                    for it in items:
                        if names and it["name"] not in names:
                            continue
                        if it["video"] in busy or (it["done"] and not form.get("force")):
                            continue
                        STATE["jobs"].append(job_dict(Path(it["video"]), settings))
                        added += 1
                WAKE.set()
                return self.send(200, {"added": added})
            if u.path == "/api/clear":
                with LOCK:
                    STATE["jobs"] = [j for j in STATE["jobs"] if j["state"] in ("待ち", "実行中")]
                return self.send(200, {"ok": True})
            if u.path == "/api/cancel":
                with LOCK:
                    for j in STATE["jobs"]:
                        if j["state"] == "待ち":
                            j["state"] = "取り消し"
                return self.send(200, {"ok": True})
        except Exception as e:
            return self.send(400, {"error": str(e)})
        self.send(404, {"error": "not found"})


PAGE = r"""<!doctype html>
<html lang="ja"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<title>Orbit → GS</title>
<style>
:root{--bg:#f6f7f9;--fg:#1d2330;--mut:#667085;--card:#fff;--line:#e3e6ec;--acc:#2f6fed;--ok:#1a8f5a;--ng:#c93b3b}
@media (prefers-color-scheme:dark){:root{--bg:#14171c;--fg:#e6e8ec;--mut:#98a1b2;--card:#1d2128;--line:#2c323c;--acc:#6b9bff;--ok:#4cc38a;--ng:#ff6b6b}}
*{box-sizing:border-box}body{margin:0;background:var(--bg);color:var(--fg);font:14px/1.5 system-ui,"Segoe UI","Hiragino Sans","Yu Gothic UI",sans-serif}
main{max-width:1100px;margin:0 auto;padding:20px 16px}h1{font-size:20px;margin:0 0 4px}.sub{color:var(--mut);margin:0 0 16px}
.card{background:var(--card);border:1px solid var(--line);border-radius:10px;padding:16px;margin-bottom:16px}
label{display:block;font-size:12px;color:var(--mut);margin:8px 0 2px}input[type=text],input[type=number]{width:100%;padding:7px 9px;border:1px solid var(--line);border-radius:6px;background:var(--bg);color:var(--fg);font:inherit}
.row{display:grid;grid-template-columns:1fr 1fr;gap:12px}.row3{display:grid;grid-template-columns:120px 120px 1fr;gap:12px}
button{padding:7px 14px;border-radius:6px;border:1px solid var(--line);background:var(--card);color:var(--fg);font:inherit;cursor:pointer}
button.pri{background:var(--acc);border-color:var(--acc);color:#fff}.btns{display:flex;gap:8px;margin-top:12px;flex-wrap:wrap;align-items:center}
table{width:100%;border-collapse:collapse}td,th{padding:8px 6px;white-space:normal;border-bottom:1px solid var(--line);text-align:left;vertical-align:top}th{font-size:12px;color:var(--mut);font-weight:500}
.bar{height:6px;background:var(--line);border-radius:3px;overflow:hidden;width:160px}.bar>i{display:block;height:100%;background:var(--acc)}
.ok{color:var(--ok)}.ng{color:var(--ng)}.mut{color:var(--mut)}pre{margin:6px 0 0;font-size:11px;color:var(--mut);white-space:pre-wrap;max-height:120px;overflow:auto}
img.th{height:120px;border-radius:4px;border:1px solid var(--line);cursor:zoom-in}img.big{max-width:100%;max-height:80vh}
dialog{border:none;border-radius:10px;padding:8px;background:var(--card)}
@media (max-width:640px){.row,.row3{grid-template-columns:1fr}}
</style></head><body><main>
<h1>周回動画 → GS</h1><p class="sub">フォルダの周回動画（mp4 など）を、背景抜き → カメラ位置 → 学習 して、キャラクターごとの .ply にします。1 本 3〜5 分。</p>
<div class="card">
<div class="row"><div><label>動画のフォルダ（D:\... でも可）</label><input id="videos" type="text" placeholder="D:\...\srd-viewer\data\orbit"></div>
<div><label>.ply の置き場（空なら 動画のフォルダ\splats）</label><input id="splats" type="text" placeholder="D:\...\srd-viewer\data\splats"></div></div>
<div class="row3"><div><label>学習の幅 px</label><input id="width" type="number" value="544"></div>
<div><label>ステップ</label><input id="steps" type="number" value="10000"></div>
<div><label>作業フォルダ（空なら 動画のフォルダ\_work）</label><input id="work" type="text"></div></div>
<div class="btns"><button onclick="scan()">一覧を見る</button><button class="pri" onclick="start(false)">まだの動画を全部 GS にする</button>
<button onclick="start(true)">全部やり直す</button><span id="msg" class="mut"></span></div>
<div id="list"></div></div>
<div class="card"><div class="btns" style="margin-top:0"><b style="flex:1">処理</b><button onclick="post('/api/cancel')">待ちを取り消す</button><button onclick="post('/api/clear')">終わったものを消す</button></div>
<table><thead><tr><th>名前</th><th style="min-width:180px">状態</th><th>結果</th><th>確認画像（左 = GS、右 = 動画）</th></tr></thead><tbody id="jobs"></tbody></table></div>
<dialog id="dlg" onclick="this.close()"><img id="dlgimg" class="big"></dialog>
</main><script>
const $=id=>document.getElementById(id);
const KEYS=["videos","splats","work","width","steps"];
for(const k of KEYS){try{const v=localStorage.getItem("orbit."+k);if(v)$(k).value=v}catch(e){}}
function form(){const f={};for(const k of KEYS){f[k]=$(k).value;try{localStorage.setItem("orbit."+k,f[k])}catch(e){}}return f}
async function post(url,body){const r=await fetch(url,{method:"POST",headers:{"Content-Type":"application/json"},body:JSON.stringify(body||{})});const j=await r.json();if(!r.ok)throw new Error(j.error);refresh();return j}
const img=p=>p?`<img class="th" src="/img?path=${encodeURIComponent(p)}&t=${Date.now()}" onclick="event.stopPropagation();$('dlgimg').src=this.src;$('dlg').showModal()">`:"";
async function scan(){try{const j=await post("/api/scan",form());$("msg").textContent=`${j.items.length} 本（ply あり ${j.items.filter(i=>i.done).length}）`;
$("list").innerHTML=j.items.length?`<table><tr><th>動画</th><th>ply</th></tr>${j.items.map(i=>`<tr><td>${i.name}</td><td>${i.done?'<span class=ok>あり</span>':'<span class=mut>まだ</span>'}</td></tr>`).join("")}</table>`:"";}catch(e){$("msg").textContent=e.message}}
async function start(force){try{const f=form();f.force=force;const j=await post("/api/start",f);$("msg").textContent=j.added?`${j.added} 本を追加しました`:"追加するものはありません（ply があるものは飛ばします）"}catch(e){$("msg").textContent=e.message}}
function fmt(s){s=Math.round(s);return s>=60?`${Math.floor(s/60)}分${s%60}秒`:`${s}秒`}
async function refresh(){const j=await (await fetch("/api/jobs")).json();
$("jobs").innerHTML=j.jobs.slice().reverse().map(x=>{const t=x.started?fmt((x.finished||Date.now()/1000)-x.started):"";
let st=x.state;if(x.state==="実行中")st=`${x.stage} <div class="bar"><i style="width:${Math.round(x.frac*100)}%"></i></div>`;
if(x.state==="完了")st=`<span class=ok>完了</span>`;if(x.state==="失敗")st=`<span class=ng>失敗</span>`;
const r=x.result?`${x.result.psnr?x.result.psnr+" dB<br>":""}${x.result.points?x.result.points.toLocaleString()+" 点<br>":""}<span class=mut>${(x.result.report||"").split("\n")[0]}<br>${x.result.ply}</span>`:(x.error?`<pre class=ng>${x.error}</pre>`:"");
const png=x.result?x.result.ply.replace(/\.ply$/,".png"):null;
return `<tr><td><b>${x.name}</b><br><span class=mut>${t}</span></td><td>${st}${x.state==="実行中"?`<pre>${x.log.slice(-4).join("\n")}</pre>`:""}</td><td>${r}</td><td>${img(png)}</td></tr>`}).join("")||`<tr><td colspan=4 class=mut>まだありません</td></tr>`}
refresh();setInterval(refresh,2000);
</script></body></html>
"""


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--port", type=int, default=8095)
    ap.add_argument("--host", default="127.0.0.1")
    args = ap.parse_args()
    threading.Thread(target=worker, daemon=True).start()
    srv = ThreadingHTTPServer((args.host, args.port), Handler)
    print(f"http://localhost:{args.port}")
    try:
        srv.serve_forever()
    except KeyboardInterrupt:
        pass


if __name__ == "__main__":
    main()
