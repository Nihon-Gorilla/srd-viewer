SRDDepth - Browser videos in 3D on the ELF-MN1
==============================================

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

Options
  -depth-url <URL>   first page to open (default https://www.tiktok.com/)
  -depth-gpu <n>     GPU index for depth estimation

Logs: %USERPROFILE%\AppData\LocalLow\NihonGorilla\SRD Depth\ (Player.log, depthcast.log)

Respect the rights of the videos you record or share.

License: Apache License 2.0 (LICENSE). Third-party software: THIRD_PARTY_LICENSES.txt.
Source: https://github.com/Nihon-Gorilla/srd-viewer
