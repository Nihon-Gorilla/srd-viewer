# ComfyUI で 3D モデルを作る（無料・ローカル、RTX 4090）

ビューアに入れる自車・他車・灯具・キャラクターなどの 3D モデルを、お金をかけずに手元の PC だけで作る手順。

## どれを使うか

| 候補 | ComfyUI での扱い | テクスチャ | ライセンス | 使い方 |
|---|---|---|---|---|
| **TRELLIS.2**（Microsoft） | **ネイティブ**（2026-08-31〜、カスタムノード不要） | あり（ベースカラー・ラフネス・メタリック、ノーマル・AO も焼く） | **MIT**（コード・重み） | **第一候補** |
| Hunyuan3D 2.1（Tencent） | ネイティブは**形だけ**（テクスチャ無し） | 無し（色はカスタムノードか Blender で） | Tencent の独自ライセンス（使う前に Hugging Face の条件を確認） | 形の比較用・予備 |
| Hunyuan 3D・Tripo・Rodin・Meshy の「Partner node」 | 有料 API | あり | — | **使わない**（お金がかかる） |

TRELLIS.2 はネイティブ化のときに非商用ライセンスの nvdiffrast / nvdiffrec への依存が外れたので、Night sim の用途でも気にせず使える。

## 1. ComfyUI を入れる

1. Windows 用の **ComfyUI Desktop** を入れる（https://www.comfy.org/download ）。既に入っていれば最新版に更新する（TRELLIS.2 のネイティブ対応は 2026-08-31 以降の版）。
2. 起動して、モデルの保存先に SSD を選ぶ（重みが数 GB〜十数 GB ある）。

## 2. 画像 → 3D（TRELLIS.2）

1. **Templates（ワークフローのひな形）** から `3d_pixal3d_trellis2_image_to_model` を開く。
2. 足りない重みはワークフローの注記どおりに入れる（Hugging Face の `Comfy-Org/TRELLIS.2`、背景除去の `Comfy-Org/BiRefNet`、画角推定の `Comfy-Org/MoGe`、`Comfy-Org/Pixal3D`）。
3. **Load Image** に元の画像を入れて実行する。出力の glb は Save 3D ノードの保存先（`ComfyUI/output/` の下）にできる。

元の画像のコツ:
- 512〜1024 px、**背景は無地か透過**、対象が 1 つで画面の真ん中に全部入っている、照明が均一。
- 散らかった背景、大きな隠れ、強いパース（広角の寄り）は崩れやすい。
- 崩れたらシードを変える、画像を撮り直す・切り抜き直す。

設定の目安（4090・24 GB）: 解像度は高め（1536 まで）でよい。Low VRAM はオフ。

## 3. 文字 → 画像 → 3D（元の画像が無いとき）

1. ComfyUI のテンプレートで、ローカルの画像生成モデル（FLUX.1 / SDXL / Qwen-Image など）で**参照画像**を作る。
   プロンプトに「白背景、単体、全身（全体）が入る、正面から少し斜め上、均一な照明、product shot」を入れると 3D にしやすい。
2. その画像を 2. の Load Image に入れる。

API の画像生成（有料）は使わない。重みのライセンスはモデルごとに確認する。

## 4. 整えてビューアに入れる

1. Blender（無料）で glb を読み、**向き（前が −Z / +Z のどちらか）・接地・大きさ（m）** を確認する。ビューアは箱に収まる大きさに自動で拡大縮小するので、大きさは比べたいモデル同士で揃っていればよい。
2. 三角形が多すぎるとき（目安 50 万超）は ComfyUI のメッシュ後処理ノードか Blender の Decimate で減らす。テクスチャは残る。
3. glTF 2.0（.glb、テクスチャ埋め込み）で書き出し、Unity プロジェクトの `Assets/StreamingAssets/Models/` に置く。ビューアで N / P で切り替えて確認する。

`tools/sync_models.ps1` を使うと、ComfyUI の出力フォルダの新しい glb をまとめてコピーできる。

## Night sim で使うときの注意

- 生成したモデルは**見た目用**。照らし直しの反射率（Night sim の color_core）としての正しさは保証されない。ステップ 2（配光を焼いた glTF）で他車として置く場合は、色を反射率として扱わない設定にするか、反射率の既定値で上書きする。
- 自車・他車の大きさは実寸（全長・全幅・全高）に合わせておくと、ステップ 3 の俯瞰で tracks.json の箱と重ねられる。

## 参考

- TRELLIS.2 のネイティブ化（2026-08-31）: https://blog.comfy.org/p/trellis2-and-pixal3d-are-now-native
- Hunyuan3D の ComfyUI ネイティブ手順（形のみ、テクスチャ未対応）: https://docs.comfy.org/tutorials/3d/hunyuan3D-2
- TRELLIS.2 の ComfyUI の流れと元画像のコツ: https://trellis2.app/blog/trellis-2-comfyui-workflow
- ComfyUI の画像 → 3D ワークフロー一覧（Partner node は有料 API）: https://comfy.org/workflows/use-cases/image-to-3d/

## 未確認

- この手順はまだ実際の ComfyUI で通していない（こちらの環境に GPU と Windows が無いため）。テンプレート名・重みの置き場所は公式の記事どおり。最初に通したときに違いがあれば直す。
