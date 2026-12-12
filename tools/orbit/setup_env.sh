#!/usr/bin/env bash
# srd-viewer の周回動画 → GS 用の conda 環境 srd-orbit を作る（WSL、miniforge）。既存の環境は触らない。
# 学習（train_gs.py）は gsplat の入った nightsim-gsplat 環境で動かすので、ここには入れない。
#   bash tools/orbit/setup_env.sh
set -euo pipefail
CONDA="${CONDA:-$HOME/miniforge3/bin/conda}"
ENV=srd-orbit
if "$CONDA" env list | grep -qE "^$ENV\s"; then
  echo "$ENV はもうあります（入れ直すなら: $CONDA env remove -n $ENV）"
else
  "$CONDA" create -y -n "$ENV" python=3.12 ffmpeg
fi
PY="$HOME/miniforge3/envs/$ENV/bin/python"
PYTHONNOUSERSITE=1 "$PY" -s -m pip install -U pip
# rembg の背景抜きを GPU で（CUDA・cuDNN は pip の nvidia-* で入る。動かなければ CPU に落ちる）
PYTHONNOUSERSITE=1 "$PY" -s -m pip install numpy scipy pillow pycolmap rembg "onnxruntime-gpu[cuda,cudnn]"
PYTHONNOUSERSITE=1 "$PY" -s -c "import onnxruntime as o; print('onnxruntime', o.__version__, o.get_available_providers())"
echo "できました。起動: bash tools/orbit/run_webui.sh"
