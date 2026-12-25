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

手の操作（ELF-MN1 のカメラ、既定はオフ）
  「SRDDepth (手の操作).cmd」で起動すると、ELF-MN1 のカメラで手を見て操作できます
  （SRDDepth.exe に -depth-hand を付けても同じです）。初めての時は練習の画面が出ます（T キーでいつでも出せる・飛ばせる）。
  練習では説明を声でも読みます（V キーで声のあり・なし。動画の音 M とは別です）。
  画面から 20〜50cm、中ほどに手を出します。どの操作も、先にグーを一瞬作ってから 1 秒以内に形を作ります。
    グー → 人差し指を上   前の動画          グー → 人差し指を下   次の動画
    グー → ピースを左右へ  サイトの切り替え（手のひらは自分に向ける）
    グー → 親指を立てる    音のオン・オフ
    グー → パーを 3 秒止める  設定モード（パーの押し引き = 位置、L 字で手首を回す = 3D の強さ、グー 2 秒で保存）
  H キーで、手の認識の状態を画面の上に出す・消す。
  カメラが使えない時（ほかのアプリが使っている等）も、マウスとキーの操作はそのまま使えます。
  手の推論はこの PC の中だけで行い、カメラの画像も利用状況も、どこにも送りません
  （手のモデルは Google の MediaPipe Hands を ONNX に直したもの。MediaPipe の本体は入っていません）。

起動オプション（ショートカットのリンク先に足す）
  -depth-url <URL>   最初に開くページ（既定 https://www.tiktok.com/）
  -depth-gpu <番号>  深度の計算に使う GPU（0 から。GPU が 2 つある PC で遅い時に）
  -depth-hand        手の操作を入れる

うまく動かない時
- 表示が出ない: SR Display Settings で ELF-MN1 が認識されているか確認してください。
- 立体にならない: 専用の Chrome で動画が再生されているか確認してください。
- ログ: %USERPROFILE%\AppData\LocalLow\NihonGorilla\SRD Depth\ の Player.log と depthcast.log

ほかの人の動画を撮影して SNS などに載せる時は、その動画の権利に気をつけてください。

ライセンス: Apache License 2.0（LICENSE）。同梱のソフトウェアは THIRD_PARTY_LICENSES.txt。
練習の声: Irodori-TTS で作った架空の声（THIRD_PARTY_LICENSES.txt 参照）
ソース: https://github.com/Nihon-Gorilla/srd-viewer
