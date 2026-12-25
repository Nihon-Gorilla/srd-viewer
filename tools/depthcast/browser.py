"""深度ビューア専用の Chrome を開き、DevTools プロトコル（CDP）で再生中の <video> の位置をもらう。

普段の Chrome は（Chrome 136 以降）既定のプロファイルでリモートデバッグを許さないので、専用のプロファイル
%LOCALAPPDATA%\\SRDDepth\\chrome で起動する。Instagram・TikTok などへのログインはこの Chrome で一度だけ行う。
デバッグの口は 127.0.0.1 のみ。

BrowserTracker.poll() は約 0.3 秒ごとに
  - 前に出ているタブ（document.visibilityState == 'visible'）の中で、再生中で見えている一番大きい動画を探し、
  - object-fit を考えて実際に絵が出ている矩形（CSS px）を出し、
  - その Chrome のウィンドウ（取り込み用 hwnd）と、ウィンドウの中の位置（物理ピクセル）に直す。
"""
import ctypes
import ctypes.wintypes as wt
import json
import os
import subprocess
import threading
import time
import urllib.parse
import urllib.request

import websocket  # websocket-client

PORT = 9333
PROFILE = os.path.join(os.environ.get("LOCALAPPDATA", "."), "SRDDepth", "chrome")
CHROME_PATHS = [
    os.path.expandvars(r"%ProgramFiles%\Google\Chrome\Application\chrome.exe"),
    os.path.expandvars(r"%ProgramFiles(x86)%\Google\Chrome\Application\chrome.exe"),
    os.path.expandvars(r"%LOCALAPPDATA%\Google\Chrome\Application\chrome.exe"),
]

# ログインしていない時に出る窓（TikTok の「ログイン」「何を見たいですか？」など）を閉じる。
# 開いたままだと ↓↑ キーが窓に取られて次の動画へ行けず、SRDDepth の窓からは閉じる手段が無い
DISMISS_JS = r"""
(() => {
  let n = 0;
  const sel = '[class*=CloseButton], [data-e2e*=close], [aria-label=閉じる], [aria-label=Close], [aria-label=close]';
  for (const m of document.querySelectorAll('[class*=ModalContainer], [role=dialog], tp-yt-paper-dialog, ytd-popup-container')) {
    const b = m.querySelector(sel);
    if (b && b.getClientRects().length) { b.click(); n++; }
  }
  return n;
})()
"""

DUCK_JS = "(() => { for (const v of document.querySelectorAll('video')) { if (%s) { if (v.dataset.srdVol === undefined) { v.dataset.srdVol = v.volume; v.volume = v.volume * 0.35; } } else if (v.dataset.srdVol !== undefined) { v.volume = +v.dataset.srdVol; delete v.dataset.srdVol; } } })()"
SOUND_JS = "(() => { let n = 0; for (const v of document.querySelectorAll('video')) if (v.muted !== %s) { v.muted = %s; if (!v.muted && v.volume === 0) v.volume = 1; n++; } return n; })()"

FIND_VIDEO_JS = r"""
(() => {
  const vw = innerWidth, vh = innerHeight;
  let best = null, bestScore = 0;
  for (const v of document.querySelectorAll('video')) {
    const r = v.getBoundingClientRect();
    if (r.width < 80 || r.height < 80 || v.readyState < 2 || !v.videoWidth) continue;
    // object-fit: 実際に絵が出ている所
    const fit = getComputedStyle(v).objectFit || 'contain';
    let x = r.left, y = r.top, w = r.width, h = r.height;
    const ar = v.videoWidth / v.videoHeight;
    if (fit === 'contain' || fit === 'scale-down' || fit === '') {
      if (w / h > ar) { const nw = h * ar; x += (w - nw) / 2; w = nw; }
      else { const nh = w / ar; y += (h - nh) / 2; h = nh; }
    }
    // 画面に見えている所だけ
    const x0 = Math.max(x, 0), y0 = Math.max(y, 0), x1 = Math.min(x + w, vw), y1 = Math.min(y + h, vh);
    // 半分以上隠れている動画（スクロールで流れていった前後の動画）は選ばない
    if (x1 - x0 < 120 || y1 - y0 < 120 || (x1 - x0) * (y1 - y0) < 0.5 * w * h) continue;
    const area = (x1 - x0) * (y1 - y0);
    const score = area * (v.paused ? 0.1 : 1);
    if (score > bestScore) { bestScore = score; best = {x: x0, y: y0, w: x1 - x0, h: y1 - y0, paused: v.paused}; }
  }
  return {vis: document.visibilityState, focus: document.hasFocus(), title: document.title, url: location.href,
          dpr: devicePixelRatio, iw: vw, ih: vh, video: best};
})()
"""

TOGGLE_JS = r"""
(() => {
  let best = null, ba = 0;
  for (const v of document.querySelectorAll('video')) {
    const r = v.getBoundingClientRect();
    const a = Math.max(0, Math.min(r.right, innerWidth) - Math.max(r.left, 0)) * Math.max(0, Math.min(r.bottom, innerHeight) - Math.max(r.top, 0));
    if (a > ba) { ba = a; best = v; }
  }
  if (best) { if (best.paused) best.play(); else best.pause(); }
})()
"""

user32 = ctypes.windll.user32
dwmapi = ctypes.windll.dwmapi


def set_dpi_aware():
    try:
        ctypes.windll.shcore.SetProcessDpiAwareness(2)  # per-monitor: 座標はすべて物理ピクセル
    except Exception:
        pass


def frame_rect(hwnd):
    """WGC が取り込む範囲（DWM の見えている枠）。"""
    r = wt.RECT()
    if dwmapi.DwmGetWindowAttribute(wt.HWND(hwnd), 9, ctypes.byref(r), ctypes.sizeof(r)) != 0:  # DWMWA_EXTENDED_FRAME_BOUNDS
        user32.GetWindowRect(wt.HWND(hwnd), ctypes.byref(r))
    return r.left, r.top, r.right, r.bottom


def render_rect(hwnd):
    """ページが描かれている子ウィンドウ（Chrome_RenderWidgetHostHWND）の画面上の矩形。"""
    import win32gui
    found = []

    def cb(h, _):
        if win32gui.GetClassName(h) == "Chrome_RenderWidgetHostHWND" and win32gui.IsWindowVisible(h):
            found.append(h)
    try:
        win32gui.EnumChildWindows(hwnd, cb, None)
    except Exception:
        return None
    best = None
    for h in found:
        l, t, r, b = win32gui.GetWindowRect(h)
        if best is None or (r - l) * (b - t) > (best[2] - best[0]) * (best[3] - best[1]):
            best = (l, t, r, b)
    return best


def chrome_windows():
    import win32gui
    out = []

    def cb(h, _):
        if win32gui.IsWindowVisible(h) and win32gui.GetClassName(h) == "Chrome_WidgetWin_1" and win32gui.GetWindowText(h):
            out.append((h, win32gui.GetWindowText(h)))
    win32gui.EnumWindows(cb, None)
    return out


def _json(path):
    with urllib.request.urlopen(f"http://127.0.0.1:{PORT}{path}", timeout=1) as r:
        return json.loads(r.read().decode("utf-8"))


def debug_port_open():
    try:
        _json("/json/version")
        return True
    except Exception:
        return False


def _port_owner():
    """9333 で待ち受けているプロセスの PID（見つからなければ None）。"""
    try:
        out = subprocess.run(["netstat", "-ano", "-p", "TCP"], capture_output=True, text=True,
                             creationflags=0x08000000).stdout
    except Exception:
        return None
    for line in out.splitlines():
        f = line.split()
        if len(f) >= 5 and f[1].endswith(f":{PORT}") and f[3].upper() == "LISTENING":
            return int(f[4])
    return None


def _session_of(pid):
    import ctypes
    sid = ctypes.c_ulong()
    return sid.value if ctypes.windll.kernel32.ProcessIdToSessionId(pid, ctypes.byref(sid)) else None


def _drop_hidden_chrome():
    """専用 Chrome が別のセッション（画面の無いところ）に残っていたら止める。
    リモート操作やサービスから起動されたものが残ると、窓が見えず真っ黒になるため。"""
    pid = _port_owner()
    if pid is None:
        return False
    mine, theirs = _session_of(os.getpid()), _session_of(pid)
    if theirs == mine:  # 取れない（None）のは別セッションか権限違い。止めて作り直す
        return False
    print(f"[depthcast] 別のセッション（{theirs if theirs is not None else '不明'}）に残っていた専用 Chrome を止める", flush=True)
    subprocess.run(["taskkill", "/T", "/F", "/PID", str(pid)], capture_output=True, creationflags=0x08000000)
    for _ in range(25):
        if not debug_port_open():
            time.sleep(1.0)  # プロファイルのロックが外れるのを待つ
            return True
        time.sleep(0.2)
    # 権限が違って止められない（管理者や SSH から起動されたもの）。別の口と別のプロファイルで起動し直す
    global PORT, PROFILE
    PORT, PROFILE = PORT + 10, PROFILE + "-alt"
    print(f"[depthcast] 止められないので、別の口 {PORT} とプロファイル {PROFILE} を使う", flush=True)
    return True


def launch_chrome(url):
    _drop_hidden_chrome()
    if debug_port_open():
        return False
    exe = next((p for p in CHROME_PATHS if os.path.exists(p)), None)
    if exe is None:
        raise RuntimeError("chrome.exe が見つからない")
    os.makedirs(PROFILE, exist_ok=True)
    subprocess.Popen([exe, f"--user-data-dir={PROFILE}", f"--remote-debugging-port={PORT}",
                      "--remote-debugging-address=127.0.0.1", "--no-first-run", "--no-default-browser-check",
                      # ほかの窓（SRDDepth の全画面など）に隠れても再生・描画を止めない（取り込みは隠れていてもできる）
                      "--disable-features=CalculateNativeWinOcclusion", "--disable-backgrounding-occluded-windows",
                      "--disable-renderer-backgrounding",
                      # 手元の動画（clips.html）やサイトの動画を、クリック無しで再生できるように
                      "--autoplay-policy=no-user-gesture-required",
                      "--new-window", url], close_fds=True)
    for _ in range(50):
        if debug_port_open():
            return True
        time.sleep(0.2)
    raise RuntimeError("Chrome のデバッグの口が開かない")


class _Target:
    def __init__(self, ws_url):
        self.ws = websocket.create_connection(ws_url, timeout=2, suppress_origin=True)
        self.n = 0
        self.lock = threading.Lock()

    def call(self, method, params):
        with self.lock:
            self.n += 1
            self.ws.send(json.dumps({"id": self.n, "method": method, "params": params}))
            while True:
                m = json.loads(self.ws.recv())
                if m.get("id") == self.n:
                    return m.get("result", {})

    def eval(self, expr):
        return self.call("Runtime.evaluate", {"expression": expr, "returnByValue": True}).get("result", {}).get("value")

    def close(self):
        try:
            self.ws.close()
        except Exception:
            pass


class BrowserTracker:
    """最新の (hwnd, (x, y, w, h) ウィンドウ内の物理ピクセル, 情報) を持つ。見つからない時の rect は None。"""

    def __init__(self, interval=0.3):
        self.interval = interval
        self.hwnd = None
        self.rect = None
        self.info = {}
        self._targets = {}
        self._stop = False
        self.lock = threading.Lock()
        threading.Thread(target=self._loop, daemon=True, name="cdp").start()

    def stop(self):
        self._stop = True

    def command(self, cmd):
        """SRDDepth の窓からの操作をページへ送る。next / prev: ↓↑ キー（次/前の動画）、
        toggle: 再生と一時停止、unmute: 音を出す、open <URL>: 前のタブでページを開く、clips: 手元の動画（clips.py）。"""
        if cmd in ("duck on", "duck off"):
            # 練習の声の間だけ、動画の音量を 35% に下げる（元の音量は動画に覚えさせて戻す）
            self.duck = cmd == "duck on"
            return
        if cmd in ("unmute", "sound on", "sound off"):
            # 音の有り無しは覚えておき、見回りのたび（0.3 秒ごと）にかけ直す（TikTok・Shorts は次の動画を消音で始める）
            self.sound = cmd != "sound off"
            return
        if cmd == "clips" or cmd.startswith("open "):
            if cmd == "clips":
                import clips
                url, _ = clips.write_page()
            else:
                url = cmd[5:].strip()
            pages = self._pages()
            if not pages:
                launch_chrome(url)
                return
            tg = self._targets.get(pages[0]["id"]) or _Target(pages[0]["webSocketDebuggerUrl"])
            self._targets.setdefault(pages[0]["id"], tg)
            # Page.bringToFront は使わない: Chrome の窓が SRDDepth の上に出て、ELF-MN1 がページ（Shorts だと白）で覆われる
            tg.call("Page.navigate", {"url": url})
            return
        with self.lock:
            cur = getattr(self, "_cur", None)
        if not cur:
            return
        tid, v, iw, ih = cur
        tg = self._targets.get(tid)
        if tg is None:
            return
        if cmd in ("next", "prev"):
            # ↓↑ キー（YouTube Shorts・TikTok・Instagram のリールは ↓ で次の動画。CDP のホイールでは Shorts が動かなかった）
            k, vk = ("ArrowDown", 40) if cmd == "next" else ("ArrowUp", 38)
            for t in ("rawKeyDown", "keyUp"):
                tg.call("Input.dispatchKeyEvent", {"type": t, "key": k, "code": k, "windowsVirtualKeyCode": vk, "nativeVirtualKeyCode": vk})
        elif cmd == "toggle":
            tg.eval(TOGGLE_JS)


    def latest(self):
        with self.lock:
            return self.hwnd, self.rect, dict(self.info)

    def _pages(self):
        pages = [t for t in _json("/json/list") if t.get("type") == "page" and t.get("webSocketDebuggerUrl")]
        alive = {t["id"] for t in pages}
        for k in list(self._targets):
            if k not in alive:
                self._targets.pop(k).close()
        return pages

    def _eval(self, t):
        tg = self._targets.get(t["id"])
        if tg is None:
            tg = self._targets[t["id"]] = _Target(t["webSocketDebuggerUrl"])
        try:
            if time.monotonic() >= getattr(self, "_dismiss_at", 0):
                self._dismiss_at = time.monotonic() + 1.0
                if tg.eval(DISMISS_JS):
                    print("[depthcast] ページの窓を閉じた", flush=True)
            if getattr(self, "sound", None) is not None:
                m = "false" if self.sound else "true"
                tg.eval(SOUND_JS % (m, m))
            if getattr(self, "duck", None) is not None:
                tg.eval(DUCK_JS % ("true" if self.duck else "false"))
                if not self.duck:
                    self.duck = None
            return tg.eval(FIND_VIDEO_JS)
        except Exception:
            self._targets.pop(t["id"], None)
            tg.close()
            return None

    def _loop(self):
        while not self._stop:
            try:
                self._poll()
            except Exception as e:
                with self.lock:
                    self.info = {"error": str(e)}
            time.sleep(self.interval)

    def _poll(self):
        visible = []
        for t in self._pages():
            r = self._eval(t)
            if r and r.get("vis") == "visible":
                r["_id"] = t["id"]
                visible.append(r)
        if not visible:
            with self.lock:
                self.rect, self.info = None, {"error": "見えているタブが無い"}
            return
        # 動画のあるタブ、フォーカスのあるタブを優先
        visible.sort(key=lambda r: (r.get("video") is not None, r.get("focus", False)), reverse=True)
        r = visible[0]
        hwnd = None
        wins = chrome_windows()
        # 窓のタイトルはページのタイトル。動画ファイルを直接開いた時など、タイトルが空ならファイル名になる
        name = r.get("title") or urllib.parse.unquote((r.get("url") or "").split("?")[0].rstrip("/").rsplit("/", 1)[-1])
        for h, title in wins:
            if name and title.startswith(name):
                hwnd = h
                break
        if hwnd is None:
            with self.lock:
                self.rect, self.info = None, {"error": "ウィンドウが見つからない", "title": r.get("title")}
            return
        rect = None
        v = r.get("video")
        rr = render_rect(hwnd)
        if v and rr:
            fl, ft, _, _ = frame_rect(hwnd)
            # ページの CSS px → 物理ピクセル。描画域の幅と innerWidth の比で測る（devicePixelRatio とページの拡大を含む）
            sx = (rr[2] - rr[0]) / max(1, r["iw"])
            sy = (rr[3] - rr[1]) / max(1, r["ih"])
            ox, oy = rr[0] - fl, rr[1] - ft
            rect = (int(round(ox + v["x"] * sx)), int(round(oy + v["y"] * sy)),
                    int(round(v["w"] * sx)), int(round(v["h"] * sy)))
        with self.lock:
            self.hwnd, self.rect = hwnd, rect
            self._cur = (r["_id"], v, r.get("iw"), r.get("ih"))
            self.info = {"title": r.get("title"), "paused": (v or {}).get("paused"), "dpr": r.get("dpr")}
