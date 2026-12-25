SRDDepth - Browser videos in 3D on the ELF-MN1
==============================================
Version: {VERSION}

Captures the video playing in Chrome (TikTok, Instagram, YouTube, ...), estimates depth
with Depth Anything V2 Small, and shows it in 3D on the Sony Spatial Reality Display ELF-MN1.

Requirements
- Windows 10 / 11 (64-bit)
- Sony Spatial Reality Display ELF-MN1 and "SR Display Settings" (from Sony)
- Google Chrome
- A DirectX 12 GPU (NVIDIA, AMD or Intel), roughly GeForce GTX 1660 / RTX 2060 class or better.

Usage
1. Quit other SR Display apps (only one can run at a time).
2. Run SRDDepth.exe. A dedicated Chrome window opens and the ELF-MN1 starts showing.
3. Play a video in that Chrome. The largest playing video on screen is shown in 3D.
   Sign in to Instagram / TikTok once in this dedicated Chrome (it uses its own profile).

Controls (in the SRDDepth window)
  Move the mouse to show the control bar at the bottom (hides after 3 seconds):
  TikTok / Shorts / Local videos (Documents\SRDViewer\Clips), prev / play-pause / next / sound,
  depth weaker / stronger / reset. The last site is remembered.
  1 / 2 / 3                         TikTok / Shorts / local videos
  Wheel / PageDown, PageUp / N, B   next / previous video
  Space                             play / pause
  M                                 sound on / off (kept across videos)
  Up / Down                         depth strength
  Left / Right                      move everything back / forward
  R                                 reset depth settings
  Alt+F4                            quit

Hand control (ELF-MN1 camera, off by default)
  Start with "SRDDepth (手の操作).cmd" (or add -depth-hand to SRDDepth.exe) to control it with your hand.
  The first time, a short tutorial appears (T shows or skips it at any time).
  The tutorial is also read aloud (V turns the voice on/off; separate from the video sound, M).
  Hold your hand 20-50 cm from the screen. Every gesture starts with a quick fist, then the shape within 1 s:
    fist -> index finger up: previous video     fist -> index finger down: next video
    fist -> peace sign moved left/right (palm toward you): switch site
    fist -> thumbs up: sound on/off
    fist -> open hand held 3 s: settings (push/pull = position, L-shape + wrist turn = depth, fist 2 s = save)
  H shows/hides the hand status. Mouse and keys keep working when the camera is unavailable.
  Hand inference runs on this PC only; neither camera images nor usage data are sent anywhere
  (the hand models are Google's MediaPipe Hands converted to ONNX; the MediaPipe runtime is not included).

Options
  -depth-url <URL>   first page to open (default https://www.tiktok.com/)
  -depth-gpu <n>     GPU index for depth estimation
  -depth-hand        enable hand control

Logs: %USERPROFILE%\AppData\LocalLow\NihonGorilla\SRD Depth\ (Player.log, depthcast.log)

Respect the rights of the videos you record or share.

License: Apache License 2.0 (LICENSE). Third-party software: THIRD_PARTY_LICENSES.txt.
Tutorial voice: an original voice made with Irodori-TTS (see THIRD_PARTY_LICENSES.txt)
Source: https://github.com/Nihon-Gorilla/srd-viewer

Changes
  0.2.0 (2026-12-25)
  - Hand control (off by default; start with "SRDDepth (手の操作).cmd"). The ELF-MN1 camera watches your hand for
    next / previous video, switching sites, sound on/off, and adjusting position and 3D strength.
    Every gesture starts with a brief fist, so ordinary hand movement does nothing.
  - A 9-step hand tutorial on first use: recognized shapes turn green, finished parts get a check mark,
    and the instructions are read aloud (V toggles the voice). Losing the hand resumes where you were.
  - In settings mode, losing the hand for up to 0.8 s keeps the values.
  - Hand inference runs only on this PC; no camera images or usage data are sent.
  0.1.2 (2026-12-16)
  - Less depth flicker; depth edges follow the video edges.
  0.1.1 (2026-12-15)
  - Fixed a black screen on start in some cases.
  0.1.0 (2026-12-15)
  - First release.
