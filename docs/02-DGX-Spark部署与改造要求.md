# DGX Spark 主机部署与改造要求清单（v0.1）

> 适用机器：运行 `UlbertAlainOdle/Dear` 的 **NVIDIA DGX Spark（GB10 Grace Blackwell / ARM64 `aarch64` / `sm_121a` / 128GB 统一内存）**
> 目标：在不破坏现有网页端、QQ 桥接与语音稳定性的前提下，支持本机 **AI-Syoujyo（主互动世界，最高 8 名自由活动少女）** 的低延迟对话、双向语音、子模型自治，以及 **HoneySelect 2（跨角色卡外出约会/亲密记忆记录器）** 的幂等情景记忆归档。

---

## 一、DGX Spark 现有运行拓扑盘点（基于仓库脚本核实）

从仓库 `saya-next/scripts/*` 与 `Code/saya_app/*` 梳理出你当前 Spark 主机上的实际服务栈如下：

| 服务 / 单元 | 默认监听地址 | 作用与现状 |
| --- | --- | --- |
| **Tailscale Serve 入口** | `https://saya.<tailnet>.ts.net` | 对内网设备提供自动签发证书的 HTTPS / WSS 反向代理，**是本机游戏连入 Spark 最理想的安全通道**。 |
| **主对话大模型（Docker vLLM）**<br>`saya-spark-qwen-chat` | `127.0.0.1:18082` | 镜像 `mia-vllm-gb10-linear-b12x`（针对 GB10 `sm_121a` 编译），设置 `--gpu-memory-utilization 0.60`、4GB FP8 KV Cache、`max-model-len 32768`、`max-num-seqs 4`，已开启 `qwen3_coder` 工具解析与 MTP 投机解码，默认关闭慢思考（`enable_thinking: false`）。 |
| **备用/旧日本地推理**<br>`saya-legacy-model-review` | `127.0.0.1:18081` | `llama.cpp-b8240/build/bin/llama-server`（当未固定走 `18082` 时启用）。 |
| **Python 核心后端（FastAPI）**<br>`saya-legacy-web-review` | `127.0.0.1:8000` | 由 `legacy-web-app.py` 包装 `server5-22B----.py` 启动，承载记忆库、多智能体、`/api/bridge/*` 与语音转发。 |
| **工作台服务（Node.js）**<br>`saya-bilibili-spark` | `127.0.0.1:8807` / `8808` | `saya-next/src/server.mjs`，负责研究工作台、B 站与通知。 |
| **中文语音识别（ASR）**<br>`saya-spark-voice` | `127.0.0.1:18103` | `sherpa-onnx` 运行 `paraformer-zh-small`（CPU `int8`，3 线程），接收 `16kHz mono PCM16 WAV`。 |
| **克隆语音合成（TTS）**<br>`saya-spark-qwen-engine/gateway-original` | 网关 `127.0.0.1:18104`<br>引擎 `127.0.0.1:18105` | `Qwen3-TTS-1.7B` 流式引擎，输出 `24kHz mono s16le` 裸 PCM 音频流。 |

---

## 二、128GB 统一内存与带宽预算规划（关键硬件约束）

DGX Spark 的核心硬件特征是 **128GB 容量极大，但 LPDDR5x 统一内存带宽（约 273 GB/s）由 CPU、主模型、TTS 与子模型共同分摊**：

### 1. 内存容量账本（完全充裕）
- **主模型 vLLM（`:18082`）**：`--gpu-memory-utilization 0.60` 预留约 **76.8 GB**（含权重、FP8 KV Cache 与 CUDA Graph）。
- **Qwen3-TTS-1.7B（`:18105`）**：约 **5 ~ 7 GB**。
- **Linux 系统 + Docker + Python/Node + Sherpa-ONNX ASR**：约 **6 ~ 8 GB**。
- **剩余可用统一内存**：约 **36 ~ 40 GB**。

### 2. 子模型（NPC 少女小模型，支撑最多 7 名子角色）的部署铁律
1. **严禁为每个少女单独起一个模型进程**：本机 `AI_ExtraGirls` 已将岛上人数上限开到 **8 人**（1 名主角色 Saya + 最多 7 名子角色）。如果起多个小模型进程，不仅浪费内存页缓存，更会在并发时打满 273 GB/s 内存带宽，导致 Saya 主语音卡顿。
2. **推荐方案：单实例共享 NPC 子模型服务（监听 `127.0.0.1:18083`，按事件懒唤醒）**
   - 7 名子角色平时由游戏原生行为树驱动（零推理消耗），仅在进入玩家 20 米圈搭话、少女偶遇、或接收 HS2 外出记忆更新印象时，才借用 `:18083` 跑一次单轮推理，因此 **1 个 4B/8B 实例轻松支撑 7~12 名角色**。
   - **模型选型建议**：`Qwen3-4B-Instruct`（`Q5_K_M` / `Q8_0` GGUF 或 NVFP4，仅占 **3.5 ~ 5 GB** 内存）或 `Qwen3-8B`（约 **6 ~ 8 GB**）。
   - **推理后端建议**：**优先直接复用主机现成的 `.saya-tools/llama.cpp-b8240/build/bin/llama-server`！**
     - 理由：① 你机器上已经编译好了适配 GB10 ARM64 CUDA 的 `llama-server` 二进制，零新容器折腾成本；② `llama-server` 原生提供 OpenAI 兼容 `/v1/chat/completions`、JSON Schema 强约束输出（`response_format` 保证 100% 吐出合法动作 JSON，绝不胡言乱语导致插件解析失败），且空闲时零显存碎片；③ 4B 模型在 GB10 上生成速度可达 **70~110 tokens/s**，单句台词 + 动作意图仅需 `0.2~0.3 秒`！
   - **启动参数建议**（写成 `saya-spark-npc-submodel.service`）：
     ```bash
     llama-server \
       --model /path/to/qwen3-4b-instruct-q5_k_m.gguf \
       --alias saya-npc-submodel \
       --host 127.0.0.1 --port 18083 \
       --n-gpu-layers 99 --ctx-size 16384 --parallel 2 \
       --threads 4 --jinja --reasoning-budget 0
     ```
     *注：`--reasoning-budget 0` 必须加上，关闭子模型的长思维链，保证游戏内秒回。*

### 3. 推理错峰调度要求
- 当主模型（`:18082`）与 TTS（`:18105`）正在为玩家流式生成 Saya 的语音回复时，后端调度器自动将 NPC 子模型（`:18083`）的后台“非紧急心事更新/偶遇闲聊”推迟 2~3 秒执行，避免争抢内存带宽。

---

## 三、Dear 现有代码在 Spark 上的 5 项必改点（排雷清单）

在审计仓库脚本时，发现了 **5 处如果不提前处理就会直接拦截游戏联动的硬限制**，后续实施时按此清单逐条打通即可：

### 必改点 1：放行 `legacy-web-app.py` 的本地端口审计钩子（Audit Hook）
- **现状问题**：`saya-next/scripts/legacy-web-app.py` 第 34–44 行挂载了 `sys.addaudithook(local_connections)`，硬编码只允许 `:8000` 后端连接本机 `{18081/18082, 18103, 18104, 8807}` 端口。一旦后端去请求新增的 `:18083` 子模型端口，Python 会立刻抛出 `PermissionError`！
- **改造要求**：将子模型端口 `18083`（或通过环境变量 `SAYA_SUBMODEL_PORT=18083`）加入 `local_connections` 的回环白名单集合。

### 必改点 2：新增独立鉴权的统一 Illusion 游戏桥路由（同时服务 AI-Syoujyo 与 HS2）
- **现状问题**：`saya-next/scripts/legacy_voice.py` 第 22 行对 `/api/voice/asr` 和 `/api/voice/stream` 强制校验浏览器专属请求头 `X-Saya-Web-Window`。如果游戏本机直接调这个接口会被 `403` 拦截，或者跟打开的网页抢窗口锁。
- **改造要求**：
  - 在 `Code/saya_app/routers/` 下新增专用路由 `/api/bridge/illusion/*`，使用独立的环境变量密钥 `SAYA_GAME_BRIDGE_TOKEN`（`Authorization: Bearer <token>`）鉴权，**与网页端的 `X-Saya-Web-Window` 完全解耦**：
    - `WS /api/bridge/illusion/ws`：供 **AI-Syoujyo** 实时双向通信（状态感知上行、对话与欲望意图下行）。
    - `POST /api/bridge/illusion/asr` & `POST /api/bridge/illusion/tts/stream`：游戏专属语音识别与流式合成代理。
    - `POST /api/bridge/illusion/episodes`：供 **HoneySelect 2（以及 AI-Syoujyo 退游结算）** 投递跨游戏外出/亲密情景记忆包（携带唯一 `episode_id` 做幂等去重，完美配合本机离线信箱 `outbox` 重试补传）。
    - `GET/PUT /api/bridge/illusion/souls`：互通角色卡灵魂注册表（维护 `soul_id / card_fullname -> persona_id` 映射，让两个游戏认出同一个女孩）。

### 必改点 3：开启受控的分层跨游戏记忆归档（兼容 AI-Syoujyo 与 HS2）
- **现状问题**：`saya-next/scripts/legacy-review.sh` 第 72 行当前写死了环境变量 `SAYA_GAME_MEMORY=0`，这会导致 `Code/saya_app/services/game_memory.py` 跳过所有游戏事件写入。
- **改造要求**：
  - 建立独立存储目录 `knowledge_base/games/illusion/`：
    - `souls.json`：记录绑定少女的身份卡标识（姓名 + `ExtendedSave` 灵魂 ID）、原版性格槽与人设提示词；
    - `personas/<persona_id>.json`：存放各少女（含 Saya 与最多 7 名子角色）的**游戏内专属状态**（对玩家关系印象、3~5 条私人心事槽、最近来自 AI-Syoujyo 岛上与 **HS2 特别场景**的完整互动记忆流水）；
  - **对 Saya 主记忆库（QQ/网页共享库）的双层隐私脱敏写入**：
    - 当收到来自 HS2 的约会/H 记忆或 AI-Syoujyo 的退游结算，且参与角色包含 `saya` 时：完整细节留在 `personas/saya.json`（供回到 AI-Syoujyo 岛上互动时直白回忆），同时按隐私配置向 Saya 主记忆库写入一条温和的摘要记忆（带 `source="game_illusion"` 标签，例如“和博士去温泉旅馆度过了亲密的二人时光”），既让 QQ/网页聊天有情感延续，又不污染工作记忆。

### 必改点 4：为 TTS `:18104` 和 ASR `:18103` 增加轻量排队等待（避免 `429 voice_busy`）
- **现状问题**：`spark-qwen-gateway.py`（第 76 行）和 `spark-voice-worker.py`（第 93 行）都使用了非阻塞锁——只要上一句还没合成完，新请求立刻直接报错 `429 voice_busy`。游戏里连续对话很容易触发。
- **改造要求**：在游戏桥接层加一个 **最多等待 5 秒的异步 FIFO 小队列**（当玩家打断开启新一轮发言时，主动 `cancel` 上一轮未播完的流，立即让出 TTS 锁）。

### 必改点 5：网络与 Tailscale 映射检查
- **连接方向**：**Spark 不需要主动连回你的 Windows 游戏机**（无需折腾 Windows 防火墙入站或公网穿透）。由本机 Windows 上的 `local_bridge` 通过 **Tailscale** 主动发起 HTTPS + WSS 长连接到 `https://saya.<tailnet>.ts.net/api/bridge/illusion/ws`。
- **延迟与代理注意**：
  - 确保你玩游戏的 Windows 电脑已登录同一个 Tailscale 账号，实测 `tailscale ping saya` 走直连（Direct）还是中继（DERP）。如果是同局域网或直连洞通，延迟仅 `1~15ms`；若走海外 DERP 节点，语音流会有波动，届时可配置本机 Clash/代理规则对 `*.ts.net` 强制 `DIRECT` 不走科学上网代理（防止代理劫持 Tailscale 流量，这也是 `spark-boot.sh` 里处处写 `--noproxy '*'` 的原因）。

---

## 四、Spark 主机新增目录与服务规划建议

为了保持你 Spark 上 `.saya-tools` 与 `Code` 现有的整洁隔离风格，建议后续在 Spark 上采用如下非侵入式布局：

```text
.saya-tools/
├── spark-qwen-chat/          # [已有] 主模型 27B/35B vLLM (:18082)
├── spark-npc-submodel/       # [新增] 存放 4B/8B GGUF 权重与启动锁 (:18083)
├── spark-qwen-voice/         # [已有] Qwen3-TTS (:18104/:18105)
└── spark-voice-models/       # [已有] Sherpa-ONNX Paraformer ASR (:18103)

Code/saya_app/
├── routers/
│   └── illusion_bridge.py    # [新增] 统一游戏 WSS 通道(AI-Syoujyo)、HS2 记忆投递接口、语音流转发
└── services/
    ├── illusion_souls.py     # [新增] 跨游戏角色卡灵魂绑定表 + 双层记忆分流(游戏细节库 vs Saya主库)
    ├── aishoujo_world.py     # [新增] 岛屿状态账本(支持8人)、20米视野裁剪、插件操作脱敏
    ├── aishoujo_npcs.py      # [新增] 最多7名子少女独立档案、心事队列、HS2回流印象、:18083 调用
    └── aishoujo_director.py  # [新增] :18082 低频世界导演调度与退游记忆浓缩
```

---

## 五、正式动工前的 Spark 环境快速自检命令

下次准备开始写代码前，你可以在 DGX Spark 终端跑一下这组只读检查命令，把输出发给我即可精确对齐所有路径与余量：

```bash
# 1. 查看当前活跃的 systemd 用户服务与端口占用
systemctl --user list-units 'saya-*' --no-pager
ss -tlnp | grep -E '8000|8807|18081|18082|18103|18104|18105'

# 2. 查看 128GB 统一内存当前实际占用余量（所有服务跑满状态下）
free -h && nvidia-smi

# 3. 确认现成 llama-server 二进制与本地是否已有 4B/7B/8B 小模型权重可复用
ls -lh ~/.saya-tools/llama.cpp*/build/bin/llama-server ~/Dear/../.saya-tools/ 2>/dev/null || true
```
