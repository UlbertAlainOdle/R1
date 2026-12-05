# DGX Spark 接入与集成指南（供 `UlbertAlainOdle/Dear` 侧 Agent / 维护者阅读）

> **致运行在 DGX Spark 上的 Agent / 开发者**：
> 本仓库（`UlbertAlainOdle/R1`）实现了 Windows 游戏端（**AI-Syoujyo** 主互动世界 + **HoneySelect 2** 跨卡外出记忆记录器）与 **DGX Spark 上的 `UlbertAlainOdle/Dear`（Saya）** 的联动桥接。
> 请严格按照本文档说明，将 `spark_bundle/` 安全、可回退地接入 DGX Spark 上的现有 `Dear` 部署中，**切勿破坏现有网页端、QQ 桥接、语音服务与合成实验室（Synthetic Lab）锚点**。

---

## 一、必须先了解的 `Dear` 现有运行拓扑与 4 个关键约束

在对 `Dear` 做任何改动前，请注意 Spark 当前生产环境的真实运行链路（见 `Dear/saya-next/scripts/spark-boot.sh`、`legacy-review.sh`、`legacy-web-app.py` 与 `saya-next/src/private-web.mjs`）：

```text
Windows 游戏机 (Local Bridge 127.0.0.1:18765)
   │  Tailscale HTTPS (https://saya.<tailnet>.ts.net/api/bridge/illusion/*)
   ▼
Tailscale Serve (:443, 自动注入 Tailscale-User-Login 头)
   │
   ▼
saya-bilibili-spark.service (127.0.0.1:8808 -> saya-next/src/private-web.mjs)
   │  [关键点 1] 默认对转发到 :8000 的 POST 强制要求浏览器 X-Saya-Web-Window 头且不转发 Authorization 头
   ▼
saya-legacy-web-review.service (127.0.0.1:8000 -> saya-next/scripts/legacy-web-app.py)
   │  [关键点 2] 实际运行代码来自 .saya-tools/legacy-web-review/lab/source（由 git archive 生成并受 legacy-review-assets.py 严格文本锚点校验！）
   │  [关键点 3] 挂有 sys.addaudithook(local_connections)，默认只放行回环 {chat_port, 18103, 18104, 8807}
   ├──► 127.0.0.1:18082  主对话模型 vLLM (qwen3.6-35b-a3b-nvfp4 / 27B) —— 扮演主角色 Saya + 低频世界导演
   ├──► 127.0.0.1:18083  [可选新增] 共享轻量 NPC 子模型 (llama-server 4B/8B GGUF) —— 驱动岛上其余最多 7 名少女
   ├──► 127.0.0.1:18103  Sherpa-ONNX Paraformer 中文 ASR (单并发锁)
   └──► 127.0.0.1:18104  Qwen3-TTS-1.7B 流式语音网关 (24kHz mono s16le PCM，单并发锁)
```

### 为什么绝不能直接改 `.saya-tools/legacy-web-review/lab/source`？
`Dear/saya-next/scripts/legacy-review-assets.py` 每次启动时都会对 `$lab/source/server5-22B----.py` 做严格的精确字符串替换校验；所有 Spark 原生扩展（如 `legacy_voice.py`、`legacy_backup.py`、`legacy_workspace.py`）都是放在 **`Dear/saya-next/scripts/`** 下，并在 **`legacy-web-app.py`** 中通过 `mount_*(original, state)` 挂载到 `original.app` 上的。

因此，本仓库的 `spark_bundle/` **100% 遵循 `Dear` 原生的 `mount_*` 扩展规范**，完全不触碰 `$lab/source`！

---

## 二、一键接入步骤（自带备份与 SHA-256 校验，可随时一键回退）

### Step 1：在 DGX Spark 上拉取/更新本仓库并执行安装工具

假设 `Dear` 仓库位于 `~/Dear`（请按 Spark 上的实际路径替换）：

```bash
# 首次接入：
git clone https://github.com/UlbertAlainOdle/R1.git ~/R1
python3 ~/R1/spark_bundle/spark_patch_tool.py install ~/Dear

# 已接入 v1.0 升级到 v2.0（保留原 Token 与原备份 SHA-256，幂等覆盖更新）：
git -C ~/R1 pull
python3 ~/R1/spark_bundle/spark_patch_tool.py install ~/Dear
systemctl --user stop saya-legacy-web-review.service || true
bash ~/Dear/saya-next/scripts/legacy-review.sh start
```

`spark_patch_tool.py install` 会自动完成以下工作（并在 `~/Dear/.dearlink_spark_backup/manifest.json` 保存原文件备份与原始 SHA-256）：
1. 复制 [`spark_bundle/legacy_illusion_bridge.py`](spark_bundle/legacy_illusion_bridge.py) 到 `Dear/saya-next/scripts/legacy_illusion_bridge.py`；
2. 复制 [`spark_bundle/spark-npc-submodel.sh`](spark_bundle/spark-npc-submodel.sh) 到 `Dear/saya-next/scripts/spark-npc-submodel.sh`；
3. 生成 256 位随机密钥存入 `Dear/.dearlink_bridge_token.env`（权限 `0600`），并注入 `Dear/saya-next/scripts/legacy-review.sh` 的启动环境变量 `SAYA_GAME_BRIDGE_TOKEN` 与 `SAYA_SUBMODEL_PORT=18083`；
4. 在 `Dear/saya-next/scripts/legacy-web-app.py` 中：
   - 将 `int(os.environ.get('SAYA_SUBMODEL_PORT', '18083'))` 加入 `local_connections` 审计钩子回环白名单；
   - 调用 `mount_illusion_bridge(original, state, benchmark_voice=benchmark_voice)` 挂载 `/api/bridge/illusion/*`；
5. 在 `Dear/saya-next/src/private-web.mjs` 中：
   - 识别 `/api/bridge/illusion/*` 路径（仍受第 67 行 `req.headers['tailscale-user-login'] === owner` Tailscale 账号强校验保护！），放行其 `GET/POST` 路由至 `legacyPort`（`:8000`）并转发 `authorization` 请求头，免除浏览器专属的 `X-Saya-Web-Window` 头限制。

### Step 2：平滑重载两个用户态服务

**重要注意**：`saya-legacy-web-review.service` 是通过 `systemd-run --user --collect` 创建的临时单元（Transient Unit），直接 `systemctl --user restart` 不会重新读取 `legacy-review.sh` 里新增的环境变量。请按如下标准方式重载：

```bash
# 1. 停止旧的 :8000 单元并通过 legacy-review.sh 重新拉起（注入新环境变量与新路由）
systemctl --user stop saya-legacy-web-review.service || true
bash ~/Dear/saya-next/scripts/legacy-review.sh start

# 2. 重启 :8808 私网反代单元使 private-web.mjs 放行 /api/bridge/illusion/*
systemctl --user restart saya-bilibili-spark.service
```

*(如果 `Dear` 在你的 Spark 上有现有的测试套件，安装后可顺手跑一遍既有 smoke 测试确认原网页/语音 100% 不受影响。)*

### Step 3：本机回环自检（验证接口已就绪）

```bash
TOKEN=$(cut -d= -f2 ~/Dear/.dearlink_bridge_token.env)

# 1. 验证 :8000 本地回环健康检查
curl --noproxy '*' -fsS -H "Authorization: Bearer $TOKEN" http://127.0.0.1:8000/api/bridge/illusion/health && echo

# 2. 验证经过 Tailscale Serve -> :8808 -> :8000 的完整外网链路
TS_HOST=$(tailscale status --json | python3 -c 'import json,sys; print(json.load(sys.stdin)["Self"]["DNSName"].rstrip("."))')
curl --noproxy '*' -fsS -H "Authorization: Bearer $TOKEN" "https://$TS_HOST/api/bridge/illusion/health" && echo
```

期望返回（JSON）：
```json
{
  "ok": true,
  "chat_port": 18082,
  "chat_online": true,
  "submodel_port": 18083,
  "submodel_online": false,
  "asr_online": true,
  "tts_online": true,
  "privacy_mode": "romantic_summary"
}
```
最后，将 `TOKEN`（`~/Dear/.dearlink_bridge_token.env` 中的值）交付给用户填入 Windows 游戏机的 `E:\Illusion\DearLink\config\bridge_config.json` -> `"spark_token"` 字段即可！

---

## 三、（可选但推荐）启动 `:18083` 共享轻量 NPC 子模型

### 1. 为什么要做单实例共享子模型？
- Windows 端 `AI-Syoujyo` 安装了 `AI_ExtraGirls`，岛上最多同时有 **8 名少女**（1 名主角色 Saya + 最多 7 名 NPC 少女）。
- DGX Spark（GB10）拥有 **128GB 统一内存**（容量充裕，扣掉 `:18082` vLLM 的 60% 预留和 TTS 后仍余 ~38GB），但 **约 273 GB/s 的内存带宽是共享瓶颈**。
- 因此**严禁起多个子模型进程**：只需复用主机现成编译好的 `.saya-tools/llama.cpp*/build/bin/llama-server`，在 `127.0.0.1:18083` 启动 **1 个 `Qwen3-4B-Instruct`（推荐 `Q5_K_M` 或 `Q8_0` GGUF，仅占 3.5~5GB）或 `Qwen3-8B` 实例**，通过各少女独立的 JSON 档案分时复用。
- **未启动时的自动兜底**：即使暂未放置 `.gguf` 权重，`legacy_illusion_bridge.py` 也会自动将 NPC 少女请求回退到 `:18082` 主模型（仍保持视角与记忆隔离），不会报错阻塞。

### 2. 启用命令
确认 Spark 上是否已有现成 GGUF 小模型，或将一个 `Qwen3-4B-Instruct` GGUF 放入 `.saya-tools/spark-npc-submodel/`：

```bash
mkdir -p ~/.saya-tools/spark-npc-submodel
# 放入或软链一个 4B/8B 量化 .gguf 文件到 ~/Dear/../.saya-tools/spark-npc-submodel/
bash ~/Dear/saya-next/scripts/spark-npc-submodel.sh start
bash ~/Dear/saya-next/scripts/spark-npc-submodel.sh status
```
*注：脚本已默认加上 `--reasoning-budget 0` 关闭长思维链，保证游戏内 NPC 少女在 `0.2~0.4s` 内秒回，且 `legacy_illusion_bridge.py` 内置了带宽错峰锁——当主角色 Saya 正在流式说话或合成语音时，后台少女偶遇与导演调度会自动延后礼让。*

---

## 四、接口协议与数据存储说明（供后续在 Spark 侧扩展调优）

### 1. 数据落盘位置（完全隔离，不污染主会话）
所有游戏联动状态均存放在 `$lab/state/knowledge_base/games/illusion/` 下：
- `souls.json`：主角色 Saya 绑定规则（支持用户在游戏内按 `LeftCtrl + K` 在线一键切换绑定角色）与跨端记忆隐私模式（`romantic_summary` | `game_only` | `full`）；
- `personas/<persona_id>.json`：每位少女独立的性格标签、对玩家的印象、**最多 5 条滚动私人心事队列（`private_thoughts`）**、最近 12 条跨游戏回忆（含 AI-Syoujyo 与 HoneySelect 2）及最近 16 条对话上下文；
- `episodes_ledger.json`：基于 `episode_id` 的幂等去重账本（防止 Windows 离线信箱重试时重复写入）。
- **与 Saya 主记忆库（`kb_system` / Memory V4 / 网页 / QQ / 情绪系统）的深度互通（v2.0）**：
  1. **原生记忆读取召回**：每次在岛上与主角色 Saya 交谈时，`DearMemoryAdapter` 会优先调用 `kb_system.build_memory_v4_context_with_audit`（当 `memory_v4_read_enabled` 开启时）并补充 `kb_system.get_relevant_memories`（分层核心记忆 + SQLite FTS5 + 向量嵌入检索），同时注入 `mood_continuity` 的实时跨端情绪状态，使游戏内的 Saya 完整记得网页端/QQ 端聊过的偏好、约定与近况。
  2. **原生记忆产生与归档**：
     - 玩家在游戏聊天中说出显式记忆指令（如“记住我喜欢……”）时，直接走 `saya_app.services.chat_memory_writes.capture_before_answer` 原生事务账本（`memory3.sqlite3`）；
     - 对话中出现值得长期保存的事实/约定时自动提炼写入 `kb_system`，全部游戏对话独立落入 `session_mc_illusion_YYYYMMDD.jsonl`（遵循 `Dear` 游戏会话命名空间，绝不污染 Web 左侧普通聊天列表），并定期/跨日自动汇总归档（`source="session_archive"`）；
     - 跨游戏事件（AI-Syoujyo H 场景与 HoneySelect 2 外出）在 `include_saya == true` 且 `privacy_mode != "game_only"` 时，通过 `with bind_origin(None): kb.add_memory(..., source="session_archive", category="event")` 安全写入（自动同步 SQLite FTS5、向量库、记忆图谱与 Memory V4）；
     - 每次对话后通过 `mood_continuity.update_from_motion` 将游戏内情绪回写至 `emotion_engine`。

### 2. HTTP 路由契约（前缀 `/api/bridge/illusion`，均需 `Authorization: Bearer <TOKEN>`）

| 方法与路径 | 请求体摘要 | 返回体摘要 / 行为 |
| --- | --- | --- |
| `GET /health` | — | `{ok, chat_online, submodel_online, asr_online, tts_online, privacy_mode}` |
| `GET /souls` | — | 查看当前绑定的主角配置及已生成的各少女档案与私人心事 |
| `POST /souls/bind_main` | `{fullname, data_id, privacy_mode}` | 在线绑定哪张角色卡对应 Saya 主角，或切换跨端隐私模式 |
| `POST /perception` | `{weather_desc, self_feeling, in_comm, nearby_girls, events:[...]}` | 接收 20 米在场感知与离散事件（`item_delivered` 道具道谢、`girl_encounter` 少女偶遇心事演化、`day_transition` 唤醒 27B 每日导演），返回待执行下行指令 `{ok, commands:[...]}` |
| `POST /chat` | `{soul, message, scene_mode:"island"\|"hscene", perception, recent_cross_game_memories}` | Saya 走 `:18082`（拼入 `original.api_system_prompt` 人格底座），其余少女优先走 `:18083`；返回 `{reply_text, emotion, blush, action, choices}` |
| `POST /episodes` | `{episode_id, game:"HoneySelect2"\|"AI-Syoujyo", map_name, include_saya, persona_ids, participants, summary, romantic_summary}` | 幂等归档跨游戏外出/亲密记忆，更新对应少女心事槽与关系印象 |
| `POST /asr` | 原始 `audio/wav`（`16kHz mono PCM16`） | 带 **5 秒异步排队锁** 转发至 `127.0.0.1:18103/asr`（避免瞬时 `429 voice_busy`） |
| `POST /tts/stream` | `{text, mood}` | 带 **5 秒排队锁 + 新句打断取消机制** 转发至 `127.0.0.1:18104/stream`，流式返回 `24kHz s16le` PCM |

---

## 五、一键无痕回退（Rollback）

如果任何时候需要撤销本次接入，只需在 Spark 上执行：

```bash
python3 ~/R1/spark_bundle/spark_patch_tool.py rollback ~/Dear
systemctl --user stop saya-legacy-web-review.service || true
bash ~/Dear/saya-next/scripts/legacy-review.sh start
systemctl --user restart saya-bilibili-spark.service
```

脚本会移除新增脚本，从 `.dearlink_spark_backup/` 恢复所有原文件并强制校验原始 SHA-256 100% 一致。
