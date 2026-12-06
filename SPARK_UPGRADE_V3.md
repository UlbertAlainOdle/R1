# DGX Spark 端 DearLink v3.0 升级执行指令书（供 Spark 工作区 AI 直接读取执行）

> **致 DGX Spark 工作区的 AI Agent**：
> 本文档用于将当前主机上的 `Dear`（Saya）项目平滑升级/接入至 **DearLink v3.0**（与 Windows 端的 `AI-Syoujyo` 及 `HoneySelect 2` 联动）。
> 请严格按以下步骤顺序执行并完成全部验收断言，最后向用户汇报验收结果。

---

## 一、执行前安全红线（必须遵守）

1. **严禁修改 `Code/` 或 `.saya-tools/legacy-web-review/lab/source/` 下的任何文件**：`saya-next/scripts/legacy-review-assets.py` 会对 `$lab/source/server5-22B----.py` 做严格文本锚点校验。所有桥接逻辑均通过 `saya-next/scripts/legacy_illusion_bridge.py` 的 `mount_*` 规范挂载。
2. **保留既有备份与密钥**：若 `$DEAR_ROOT/.dearlink_spark_backup/manifest.json` 或 `$DEAR_ROOT/.dearlink_bridge_token.env` 已存在，**严禁删除或重置它们**（`spark_patch_tool.py install` 默认幂等保留原备份 SHA-256 与原 Token，确保 Windows 客户端无需重填 Token）。
3. **不要重启健康的推理容器**：若 `:18082`（`saya-spark-qwen-chat` Docker 容器）已在运行，切勿重启它以免触发权重重新预热。
4. **不要启动 `:18083` 子模型**：v3.0 已升级为「单主控角色聚焦 + 其余角色礼让模式」，统一由 `:18082` 主模型驱动以节省统一内存带宽给 `:18104` 实时语音合成，无需启动 `spark-npc-submodel.sh`。

---

## 二、标准执行步骤

### Step 1：确认 `DEAR_ROOT` 并拉取最新 `R1`（v3.0）仓库

在终端中确认当前 `Dear` 仓库根目录（含 `saya-next/scripts/legacy-review.sh`），并更新或克隆 `https://github.com/UlbertAlainOdle/R1.git`：

```bash
set -euo pipefail

# 1. 定位 Dear 根目录（若当前工作区即是 Dear，则直接使用 pwd）
DEAR_ROOT="$(pwd)"
test -f "$DEAR_ROOT/saya-next/scripts/legacy-review.sh" || {
  echo "请先 cd 到 Dear 仓库根目录再执行" >&2
  exit 1
}

# 2. 查找已有的 R1 仓库目录，若不存在则克隆到 ~/R1
if [ -d "$HOME/R1/.git" ]; then
  R1_DIR="$HOME/R1"
  git -C "$R1_DIR" fetch origin main
  git -C "$R1_DIR" reset --hard origin/main
elif [ -d "$DEAR_ROOT/../R1/.git" ]; then
  R1_DIR="$(cd "$DEAR_ROOT/../R1" && pwd)"
  git -C "$R1_DIR" fetch origin main
  git -C "$R1_DIR" reset --hard origin/main
else
  R1_DIR="$HOME/R1"
  git clone https://github.com/UlbertAlainOdle/R1.git "$R1_DIR"
fi

# 3. 确认拉取到的版本已包含 v3.0 标识
grep -q '"bridge_version": "3.0.0"' "$R1_DIR/spark_bundle/legacy_illusion_bridge.py"
echo "[OK] R1 v3.0 ready at: $R1_DIR (commit: $(git -C "$R1_DIR" rev-parse --short HEAD))"
```

---

### Step 2：运行幂等安装/升级工具 `spark_patch_tool.py`

先检查此前是否已安装过旧版（用于决定后续是否需要重启 `:8808` 反代），再执行幂等安装：

```bash
FIRST_INSTALL=0
if ! grep -q "gameBridge" "$DEAR_ROOT/saya-next/src/private-web.mjs"; then
  FIRST_INSTALL=1
fi

python3 "$R1_DIR/spark_bundle/spark_patch_tool.py" install "$DEAR_ROOT"
python3 "$R1_DIR/spark_bundle/spark_patch_tool.py" status "$DEAR_ROOT"
```

---

### Step 3：平滑重载 `:8000` 后端单元（必要时重载 `:8808` 反代）

`saya-legacy-web-review.service` 是由 `legacy-review.sh` 通过 `systemd-run --user --collect` 拉起的临时单元，**必须先 `stop` 再通过 `legacy-review.sh start` 启动**（切勿直接 `systemctl --user restart saya-legacy-web-review.service`）：

```bash
systemctl --user stop saya-legacy-web-review.service || true
bash "$DEAR_ROOT/saya-next/scripts/legacy-review.sh" start

# 仅当此前从未修补过 private-web.mjs 时才需要重启 :8808 反代
if [ "$FIRST_INSTALL" = "1" ]; then
  systemctl --user restart saya-bilibili-spark.service
fi
```

---

### Step 4：确认 `:18104` Qwen3-TTS 与 `:18103` ASR 在线

v3.0 的接触自动问候、时间点主动关心与 H 场景四阶段私语均依赖 `:18104` Qwen3-TTS 实时合成。检查 `:18104` 是否已就绪；若未就绪则触发 `restore` 唤醒：

```bash
if ! curl --noproxy '*' -fsS --max-time 2 http://127.0.0.1:18104/health >/dev/null 2>&1; then
  echo "[INFO] :18104 TTS 尚未就绪，尝试执行 spark-qwen-voice.sh restore..."
  bash "$DEAR_ROOT/saya-next/scripts/spark-qwen-voice.sh" restore || true
  for i in $(seq 1 30); do
    if curl --noproxy '*' -fsS --max-time 2 http://127.0.0.1:18104/health >/dev/null 2>&1; then
      echo "[OK] :18104 TTS 已唤醒就绪"
      break
    fi
    sleep 2
  done
fi
```

---

### Step 5：执行全链路验收断言（必须全部通过）

请运行以下脚本验证：
1. 原有 Web 静态页与接口 100% 正常；
2. `:8000` 本地回环 `/api/bridge/illusion/health` 返回 `"bridge_version": "3.0.0"` 且 `"dear_kb_connected": true`；
3. 经过 Tailscale Serve (`:443`) → `private-web.mjs` (`:8808`) → `legacy-web-app.py` (`:8000`) 的外网 HTTPS 链路畅通。

```bash
TOKEN="$(cut -d= -f2 "$DEAR_ROOT/.dearlink_bridge_token.env")"

# 1. 验证原网页静态入口完好
curl --noproxy '*' -fsS --max-time 3 -o /dev/null http://127.0.0.1:8000/static/Chat4o5-Modern.html
echo "[PASS] Dear 原版 Web 入口正常"

# 2. 验证 :8000 v3.0 健康检查与原生 kb_system 记忆库挂载状态
HEALTH_JSON="$(curl --noproxy '*' -fsS --max-time 5 -H "Authorization: Bearer $TOKEN" http://127.0.0.1:8000/api/bridge/illusion/health)"
echo "$HEALTH_JSON" | python3 -m json.tool

python3 - "$HEALTH_JSON" <<'PY'
import json, sys
data = json.loads(sys.argv[1])
assert data.get("ok") is True, f"ok!=True: {data}"
assert data.get("bridge_version") == "3.0.0", f"Expected bridge_version 3.0.0, got: {data}"
assert data.get("chat_online") is True, f"chat_online!=True (:18082 offline?): {data}"
assert data.get("dear_kb_connected") is True, f"dear_kb_connected!=True: {data}"
print(f"[PASS] v3.0 核心挂载校验通过 | Dear 现有记忆条数: {data.get('dear_kb_memory_count')} | ASR={data.get('asr_online')} | TTS={data.get('tts_online')}")
PY

# 3. 验证 Tailscale HTTPS 全链路转发（若当前主机启用了 tailscale）
if command -v tailscale >/dev/null 2>&1; then
  TS_HOST="$(tailscale status --json 2>/dev/null | python3 -c 'import json,sys; print(json.load(sys.stdin)["Self"]["DNSName"].rstrip("."))' || true)"
  if [ -n "$TS_HOST" ]; then
    curl --noproxy '*' -fsS --max-time 6 -H "Authorization: Bearer $TOKEN" "https://$TS_HOST/api/bridge/illusion/health" >/dev/null
    echo "[PASS] Tailscale HTTPS -> :8808 -> :8000 外网全链路校验通过 (https://$TS_HOST)"
  fi
fi
```

---

## 三、完成后请向用户汇报的内容

执行完毕后，请简明向用户反馈：
1. `bridge_version` 是否已确认为 `3.0.0`；
2. `dear_kb_connected` 状态及读取到的 `dear_kb_memory_count`（现有记忆库条数）；
3. `chat_online`（`:18082`）、`asr_online`（`:18103`）、`tts_online`（`:18104`）三项在线状态；
4. 若本次是旧版升级，告知用户原 Token 未变，Windows 端只需重启 `启动桥接_start_bridge.bat` 即可直接进入游戏；若本次是全新安装，附上 `.dearlink_bridge_token.env` 中的 Token 供填入 Windows 端。

---

## 附：异常时的一键无损回退命令（仅在需要撤销时使用）

```bash
python3 "$R1_DIR/spark_bundle/spark_patch_tool.py" rollback "$DEAR_ROOT"
systemctl --user stop saya-legacy-web-review.service || true
bash "$DEAR_ROOT/saya-next/scripts/legacy-review.sh" start
systemctl --user restart saya-bilibili-spark.service
```
