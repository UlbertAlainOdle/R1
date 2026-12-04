#!/usr/bin/env bash
# Shared 4B/8B NPC Sub-Model Service for DGX Spark (:18083)
# Reuses the host's existing ARM64 CUDA llama-server binary with zero extra Docker overhead.
set -euo pipefail
umask 077

base=$(cd -- "$(dirname -- "$0")/.." && pwd -P)
tools=$(realpath -- "$base/../.saya-tools")
unit=saya-spark-npc-submodel
port="${SAYA_SUBMODEL_PORT:-18083}"
model_dir="$tools/spark-npc-submodel"
mkdir -p -m 700 "$model_dir"

find_llama() {
  for cand in "$tools"/llama.cpp*/build/bin/llama-server; do
    if [[ -x "$cand" ]]; then printf '%s\n' "$cand"; return 0; fi
  done
  return 1
}

find_gguf() {
  if [[ -n "${SAYA_SUBMODEL_GGUF:-}" && -f "${SAYA_SUBMODEL_GGUF}" ]]; then
    printf '%s\n' "$SAYA_SUBMODEL_GGUF"; return 0
  fi
  for cand in "$model_dir"/*.gguf; do
    if [[ -f "$cand" ]]; then printf '%s\n' "$cand"; return 0; fi
  done
  return 1
}

case "${1:-}" in
  start)
    exec 9>"$model_dir/start.lock"
    flock 9
    if systemctl --user is-active --quiet "$unit.service"; then
      printf 'NPC sub-model service already active on 127.0.0.1:%s\n' "$port"
      exit 0
    fi
    llama=$(find_llama) || { printf 'llama-server binary not found under %s; NPC turns will auto-fallback to :18082.\n' "$tools" >&2; exit 1; }
    gguf=$(find_gguf) || { printf 'No .gguf weight placed in %s yet; NPC turns will auto-fallback to :18082.\n' "$model_dir" >&2; exit 1; }
    systemd-run --user --collect --unit="$unit" --property=Restart=on-failure --property=RestartSec=5s \
      "$llama" --model "$gguf" --alias saya-npc-submodel --host 127.0.0.1 --port "$port" \
      --n-gpu-layers 99 --ctx-size 16384 --parallel 2 --threads 4 --jinja --reasoning-budget 0
    for _ in {1..45}; do
      if curl --noproxy '*' -fsS --max-time 1 "http://127.0.0.1:$port/health" >/dev/null 2>&1; then
        printf 'NPC sub-model ready at http://127.0.0.1:%s\n' "$port"
        exit 0
      fi
      sleep 0.5
    done
    journalctl --user -u "$unit" -n 20 --no-pager >&2
    exit 1
    ;;
  stop)
    if systemctl --user is-active --quiet "$unit.service"; then
      systemctl --user stop "$unit.service"
    fi
    ;;
  status)
    curl --noproxy '*' -fsS --max-time 3 "http://127.0.0.1:$port/health" && printf '\n'
    ;;
  *)
    printf 'Usage: %s start|stop|status\n' "$0" >&2
    exit 2
    ;;
esac
