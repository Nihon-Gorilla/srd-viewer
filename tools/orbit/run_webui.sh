#!/usr/bin/env bash
# 周回動画 → GS の Web UI を起動する（WSL）。http://localhost:8095
#   bash tools/orbit/run_webui.sh [--port 8095]
set -euo pipefail
cd "$(dirname "$0")"
exec env PYTHONNOUSERSITE=1 "$HOME/miniforge3/envs/srd-orbit/bin/python" -s webui.py "$@"
