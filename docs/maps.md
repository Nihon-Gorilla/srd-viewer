# Google マップの場所を ELF-MN1 に立体で出す（SRDMaps.exe）

Google の Photorealistic 3D Tiles（実写の 3D 地図）を Cesium for Unity で読み込み、ELF-MN1 の箱の中にジオラマとして置く。
Google マップで場所を開いて URL をコピーすると、表示もその場所へ移る。

Riko.exe とは別の Unity プロジェクト（`maps/`）。SRD アプリは同時に 1 つしか動かないので、見る時は Riko.exe と入れ替える
（止めたら 10 秒待ってから起動する）。

## 地図は 2 種類（G キーで切り替え）

| | Google Photorealistic 3D Tiles | PLATEAU ＋ 地理院タイル |
|---|---|---|
| キー | 要る（Google Cloud、請求先の登録が必要） | 要らない |
| 範囲 | 世界 | 日本のうち PLATEAU のある市区町村（建物のある所は約 300）。それ以外は地面の写真と起伏だけ |
| 見た目 | 実写の 3D（木や地面も立体） | 建物の模型（LOD2 は壁・屋根に写真）＋ 空中写真を貼った起伏のある地面 |
| 地名検索 | Google Geocoding API | OpenStreetMap（Nominatim）→ だめなら地理院の住所検索 |

`maps.json` の `"source"`（または `-maps-source`）: `auto`（キーがあれば Google、無ければ PLATEAU）/ `google` / `plateau`。

PLATEAU 側の作り:
- 建物: PLATEAU のデータカタログ（`api.plateauview.mlit.go.jp/datacatalog/plateau-datasets`）から建物の 3D Tiles を選ぶ
  （LOD2 テクスチャ付き > LOD2 > LOD1、新しい年）。場所と箱の四隅の市区町村を地理院の逆ジオコーダーで調べて読む。
  カタログは `ドキュメント\SRDViewer\plateau_bldg.json` に 30 日置く。写真の無い建物は灰色にして面の向きで陰を付ける
- 地面: 地理院タイルの標高（`dem_png`、z14 まで）で網を作り、シームレス空中写真をつないだ絵を貼る。
  標高は海抜なので地理院のジオイド高を足して楕円体高（PLATEAU・Cesium の高さ）にそろえる
- 帰属表示（画面の下）: 「3D都市モデル: Project PLATEAU（国土交通省）CC BY 4.0 · 地面: 地理院タイル（シームレス空中写真）· 標高: 国土地理院」。
  OpenStreetMap で見つけた時はメッセージに「検索: OpenStreetMap」と出す

## Google の API キー（各自で用意する。リポジトリ・ビルドには入れない）

1. [Google Cloud コンソール](https://console.cloud.google.com/) でプロジェクトを作り、請求先アカウントを設定する
2. **Map Tiles API** を有効にする。地名・住所で探すなら **Geocoding API** も
3. 認証情報 → API キーを作成（使える API を上の 2 つに制限しておく）
4. キーを次のどれかで渡す
   - `ドキュメント\SRDViewer\maps.json` の `"apiKey"`
   - 環境変数 `GOOGLE_MAPS_API_KEY`、または起動引数 `-maps-key <キー>`（ファイルには書かない）
   - SRDMaps.exe の起動中にキー（`AIza…`）をコピーする → maps.json に保存して読み込む

料金: 3D タイルは「ルートの読み込み」（アプリの起動ごと、最長 3 時間）だけが数えられ、月 1,000 回まで無料
（[Map Tiles API Usage and Billing](https://developers.google.com/maps/documentation/tile/usage-and-billing)）。
地名検索（Geocoding API）は別に数えられる。

## 作る

```powershell
powershell -ExecutionPolicy Bypass -File tools\maps-setup.ps1   # SRD Plugin のコピーと Calibration のジャンクション（最初の 1 回）
& "$env:USERPROFILE\Unity\Editors\6000.0.64f1\Editor\Unity.exe" -batchmode -projectPath maps -executeMethod SRDMaps.EditorTools.MapsSceneBuild.Build -logFile maps\Logs\build.log
```

- Cesium for Unity 1.27.0 は `maps/Packages/manifest.json` の scoped registry（https://unity.pkg.cesium.com）から入る。
- 出力は `maps/Builds/SRDMaps/SRDMaps.exe`。シーンは Boot → Maps（ELF-MN1）/ MapsPreview（SRD なし）。

## 見る

```powershell
maps\Builds\SRDMaps\SRDMaps.exe -force-device-index 1 -srd-autoconnect
```

| 操作 | 変わるもの |
|---|---|
| Google マップの URL をコピー | その場所へ（地図・航空写真・3D・ストリートビュー・共有の短縮リンク。ストリートビューは向きも） |
| Enter（または /） | 地名・住所・「緯度, 経度」を打って探す（Esc でやめる） |
| ← → ↑ ↓ / 右ドラッグ | 移動（Shift で速く） |
| Q / E / 左ドラッグ（横） | 回す |
| W / S / 左ドラッグ（縦） | 地面の傾き（0° = 水平、65° = 画面と平行） |
| ホイール / Z・X / PageUp・PageDown | 寄る・引く |
| 1 / 2 | 高さの倍率（手動。R で自動に戻す） |
| 3 / 4 | 地面を画面の手前 / 奥へ（2 mm） |
| 5 / 6 | コントラストを下げる / 上げる（下げると二重が目立ちにくい） |
| B | 箱の外を消す / 出す |
| N | 北を奥に |
| R | 傾き・奥行き・コントラストを初期値に、高さは自動に |
| H / F2 | 操作の説明を出す / 隠す |
| F1・K | SrdTuner（調整パネル・手前の斜め切り取り） |

設定と最後の場所は `ドキュメント\SRDViewer\maps.json` に残る。

### 置き方

- 地面は画面の中心から `depth`（既定 2cm）奥を通り、水平から `tilt`（既定 45°）手前へ起こした面。画面は 25° 奥へ倒れている。
- 箱（地面に沿って幅 10cm・前後 13.5cm・高さ 15cm）の外のタイルはシェーダー（`SRDMaps/ClippedTile`）で捨てる。
  幅は画面（6.8cm）より広い。画面より奥は窓の縁で隠れるので、斜めから見ても端の外の空が見えない。
  地図は地球全体なので、残すと画面のずっと奥まで地面が続き、二重に見える。
- 場所を変えると、箱の中の 82 点（9x9 と中心）の高さを測る。低い方から 2 割の高さを地面にし、`autoHeight` の間は
  地面から一番高い所までが `popLimit`（2cm）に収まるよう高さの倍率を下げる（高い建物・山で飛び出しすぎない）。
- HUD に「手前 ○cm・奥 ○cm」（測った点の画面からの奥行き）を出す。既定の置き方で手前は 2cm 未満。
- Cesium は目のカメラの斜めの投影を知らず、対称な視野でタイルを捨てる（画面の下の方が読まれなかった）。
  見る人の頭（WatcherCamera）から画面全体が入る視野の、描かないカメラ（CesiumCullCamera）でタイルを選ばせる。
- 背景は明るい空色（SrdBackdrop）。12/12 の検証で、暗い背景ほど二重が目立った。

### 帰属表示（Google の規約）

Cesium が集めたタイルの著作権表示（`asset.copyright`）とロゴを、画面の下の帯に 3D の文字で出す
（2D の重ね描きはレンズを通すと二重になるため、Cesium の UI Toolkit の表示は隠して同じ内容を描いている）。
規約: [Map Tiles API Policies](https://developers.google.com/maps/documentation/tile/policies)。
タイルのキャッシュは Cesium が HTTP のヘッダーに従って行う。先読み・保存・オフライン利用はしない。

## 外からの操作（localhost:8097）

| URL | |
|---|---|
| `/api/maps/goto?q=<URL・緯度,経度・地名>&width=<m>&heading=<度>` | その場所へ |
| `/api/maps/view?tilt=&depth=&exaggeration=&auto=1&contrast=&width=&heading=&clip=0/1&sse=&help=0/1` | 見え方を変える |
| `/api/maps/state` | 今の場所・見え方・読み込みの進み（JSON） |

ポートは maps.json の `port`（0 で閉じる）。

## 確かめ方（SRD なし）

```powershell
maps\Builds\SRDMaps\SRDMaps.exe -maps-preview -screen-fullscreen 0 -screen-width 540 -screen-height 1080 -maps-goto "35.6586,139.7454" -maps-shot out\maps.png -maps-quit
```

- `-maps-preview`: SRD に接続しない。見る人の位置（画面の中心から上 24cm・手前 31cm）の普通のカメラで同じ置き方を描く。
  Riko.exe が動いていても使える。
- `-maps-eye -0.032` / `0.032`: カメラを左右の目の位置へずらす（視差の確認）。
- `-maps-view "tilt=45&depth=0.015"`: 起動時に見え方を変える。
- `-maps-shot <png>`: 読み込みが落ち着いたら 1080x2160 で撮る。
- ELF-MN1 の目ごとの画像: `-force-device-index 1 -srd-autoconnect -srd-dumpeyes -srd-dumpdelay 25`
  → `%USERPROFILE%\AppData\LocalLow\NihonGorilla\SRD Maps\eyes_*.png`（地図の読み込みを待つため 25 秒後）。
