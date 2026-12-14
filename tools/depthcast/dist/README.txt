SRDDepth - ブラウザの動画を ELF-MN1 で立体に
================================================

Chrome で再生している動画（TikTok・Instagram・YouTube など）を取り込み、
Depth Anything V2 Small で奥行きを推定して、ソニーの空間再現ディスプレイ
ELF-MN1 に立体で表示します。

必要なもの
- Windows 10 / 11（64bit）
- ソニー 空間再現ディスプレイ ELF-MN1 と「SR Display Settings」（ソニーのサイトから）
- Google Chrome
- DirectX 12 が動く GPU（NVIDIA・AMD・Intel）。目安は GeForce GTX 1660 / RTX 2060 以上、
  または同程度の Radeon。CPU だけでは遅くて使えません。

使い方
1. ほかの SR Display のアプリを終了しておく（同時に 1 つしか動きません）。
2. SRDDepth.exe を起動する。専用の Chrome が開き、ELF-MN1 に表示が出ます。
3. 専用の Chrome で動画を再生する。画面に一番大きく映っている、再生中の動画が立体になります。
   Instagram・TikTok は、この専用の Chrome で一度ログインしてください
   （ふだん使っている Chrome とは別のプロファイルです）。

SRDDepth の画面（ELF-MN1）での操作
  マウスを動かすと画面の下に操作バーが出ます（3 秒触らないと消えます）。
    1 段目  TikTok / Shorts / 手元の動画（ドキュメント\SRDViewer\Clips に入れた動画）
    2 段目  前 / 再生・停止 / 次 / 音のオン・オフ
    3 段目  立体を弱く / 強く / 戻す
  最後に選んだサイトは覚えていて、次の起動はそこから始まります。
  キーでも操作できます:
  1 / 2 / 3                             TikTok / Shorts / 手元の動画
  ホイール / PageDown・PageUp / N・B   次・前の動画
  Space                                 再生・一時停止
  M                                     音のオン・オフ（次の動画でも続く）
  ↑ ↓                                   立体の強さ
  ← →                                   全体を奥・手前へ
  R                                     立体の設定を元に戻す
  Alt+F4                                終了

起動オプション（ショートカットのリンク先に足す）
  -depth-url <URL>   最初に開くページ（既定 https://www.tiktok.com/）
  -depth-gpu <番号>  深度の計算に使う GPU（0 から。GPU が 2 つある PC で遅い時に）

うまく動かない時
- 表示が出ない: SR Display Settings で ELF-MN1 が認識されているか確認してください。
- 立体にならない: 専用の Chrome で動画が再生されているか確認してください。
- ログ: %USERPROFILE%\AppData\LocalLow\NihonGorilla\SRD Depth\ の Player.log と depthcast.log

ほかの人の動画を撮影して SNS などに載せる時は、その動画の権利に気をつけてください。

ライセンス: Apache License 2.0（LICENSE）。同梱のソフトウェアは THIRD_PARTY_LICENSES.txt。
ソース: https://github.com/Nihon-Gorilla/srd-viewer
