#!/usr/bin/env bash
# 相棒サーバー（companion.py）の準備（WSL で 1 回だけ）。sudo は要らない。
#   - conda 環境 srd-voice（faster-whisper、GPU 用の cuBLAS・cuDNN）
#   - Ollama（無ければ ~/.local/ollama に置く）と LLM（既定 qwen3:4b、約 2.5 GB）
# 読み上げの VOICEVOX は Windows 側に入れる（docs/avatar.md）。
set -euo pipefail
MODEL="${COMPANION_MODEL:-qwen3:4b}"
CONDA="${CONDA_EXE:-$HOME/miniforge3/bin/conda}"

if [ ! -d "$HOME/miniforge3/envs/srd-voice" ]; then
  "$CONDA" create -y -n srd-voice python=3.11
fi
PY="$HOME/miniforge3/envs/srd-voice/bin/python"
PYTHONNOUSERSITE=1 "$PY" -m pip install -q --upgrade "faster-whisper>=1.1" numpy "nvidia-cublas-cu12" "nvidia-cudnn-cu12==9.*"

if ! command -v ollama >/dev/null && [ ! -x "$HOME/.local/ollama/bin/ollama" ]; then
  echo "Ollama を ~/.local/ollama に入れます"
  mkdir -p "$HOME/.local/ollama"
  base=https://github.com/ollama/ollama/releases/latest/download
  if [ ! -s /tmp/ollama.tar.zst ] && curl -fsSL "$base/ollama-linux-amd64.tgz" -o /tmp/ollama.tgz 2>/dev/null; then
    tar -xzf /tmp/ollama.tgz -C "$HOME/.local/ollama"
  else
    # 今の配布は .tar.zst。unzstd が無ければ conda で srd-voice に入れて使う（sudo なし）
    [ -s /tmp/ollama.tar.zst ] || curl -fsSL "$base/ollama-linux-amd64.tar.zst" -o /tmp/ollama.tar.zst
    UNZSTD="$(command -v unzstd || true)"
    if [ -z "$UNZSTD" ]; then
      "$CONDA" install -y -n srd-voice -c conda-forge zstd
      UNZSTD="$HOME/miniforge3/envs/srd-voice/bin/unzstd"
    fi
    tar --use-compress-program="$UNZSTD" -xf /tmp/ollama.tar.zst -C "$HOME/.local/ollama"
  fi
  rm -f /tmp/ollama.tgz /tmp/ollama.tar.zst
fi
OLLAMA_BIN="$(command -v ollama || echo "$HOME/.local/ollama/bin/ollama")"

started=0
if ! curl -fs http://localhost:11434/api/version >/dev/null; then
  "$OLLAMA_BIN" serve >/tmp/ollama.log 2>&1 &
  started=$!
  for _ in $(seq 30); do curl -fs http://localhost:11434/api/version >/dev/null && break; sleep 1; done
fi
"$OLLAMA_BIN" pull "$MODEL"
[ "$started" != 0 ] && kill "$started" || true

# faster-whisper のモデルを先に取っておく（初回の話しかけで待たないように）
PYTHONNOUSERSITE=1 "$PY" -s - <<PYEOF
from faster_whisper import WhisperModel
WhisperModel("${COMPANION_WHISPER:-small}", device="cpu", compute_type="int8")
print("faster-whisper のモデルを取得しました")
PYEOF
echo "準備できました。bash tools/avatar/run_companion.sh で起動します"
