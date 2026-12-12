#!/usr/bin/env bash
# 相棒サーバーを起動する（Ollama が動いていなければ一緒に起動）。止めるのは Ctrl+C。
set -uo pipefail
cd "$(dirname "$0")/../.."
PY="$HOME/miniforge3/envs/srd-voice/bin/python"
[ -x "$PY" ] || { echo "先に bash tools/avatar/setup_voice.sh を実行してください"; exit 1; }
OLLAMA_BIN="$(command -v ollama || echo "$HOME/.local/ollama/bin/ollama")"
if ! curl -fs http://localhost:11434/api/version >/dev/null; then
  echo "Ollama を起動します（ログ /tmp/ollama.log）"
  "$OLLAMA_BIN" serve >/tmp/ollama.log 2>&1 &
  for _ in $(seq 30); do curl -fs http://localhost:11434/api/version >/dev/null && break; sleep 1; done
fi
# pip で入れた cuBLAS・cuDNN を faster-whisper（CTranslate2）に見せる
NV="$("$PY" -s -c 'import nvidia, os; print(":".join(os.path.join(p, d, "lib") for p in nvidia.__path__ for d in ("cublas", "cudnn")))' 2>/dev/null)"
export LD_LIBRARY_PATH="${NV}${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}"
PYTHONNOUSERSITE=1 exec "$PY" -s tools/avatar/companion.py --preload "$@"
