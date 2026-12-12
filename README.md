# DearLink (R1) — AI-Syoujyo / HoneySelect 2 × Dear (DGX Spark) 联动工程

本仓库实现了本机 Illusion 游戏与云端/内网 **DGX Spark** 上部署的个人智能体项目 **[UlbertAlainOdle/Dear](https://github.com/UlbertAlainOdle/Dear)** 的跨端联动：

- **AI-Syoujyo（主互动舞台，v5.0）**：
  - **零前置步骤无感自启动 & 一键启动整合**：直接双击游戏目录的 `InitSetting.exe` / `AI-Syoujyo.exe` 或本目录的 `一键启动AI少女_play.bat`，C# 插件会自动在后台无窗静默拉起/热升级本机 `local_bridge.py`（零黑框弹窗），对话途中若遇本地桥接掉线还会自动拉起并无感重试。
  - **接触即开、动态快捷互动芯片与 AI 主动搭话**：走近少女或开启交流自动呼出对话条（上方附带一键“牵手散步 / 陪我同行 / 一起吃饭 / 自由活动”或 AI 动态回应芯片，无需每次打字），支持基于时间、突然降雨、玩家刚忙完工作（含**短期约定兑现追踪**）及目睹事件主动开口。
  - **空间感官遮挡合理性 & 据点屋顶遮雨认知（v5.0）**：基于 `MapLayer` 视线碰撞、楼层高低差与睡眠/沐浴状态过滤目击判定（杜绝睡梦中或隔墙“千里眼”）；实时解析所在据点地标与 `RoofLayer` 室内屋檐状态（室外淋雨会招呼避雨，已在室内则会惬意感叹屋里听雨）。
  - **双向游戏性养成闭环 & 关系阶段边界（v5.0）**：自由对话中的情绪互动与同行约定会平衡反哺游戏内角色心情（`Mood`）、好感（`Favor`）、特质（信赖/社交/色气）并缓解孤独欲望（自动兼容原版参数锁）；依据好感阶段（`phase 0~3`）严格区分初识礼貌边界与恋人亲密互动（含双方合意下的自然亲近触发）。
  - **四分类事件记忆账本 & 抢占式行动仲裁（v4.0~v5.0）**：明确区分 `[与博士共同经历]`、`[看到他人互动]`、`[看到博士做的事]`、`[你自己做的事]` 四类带双时间戳与动态显著度衰减的记忆；完整清理预约点与巡逻协程，确保对话决定的行动立即打断旧行为。
  - **H 场景四阶段主动耳语 & Saya 语音防重叠接管（`VoiceCoordinator`）**：H 场景不弹遮挡打字框，随阶段自动耳语并归档回忆；Saya 的 Qwen3-TTS 在线时自动静音其原版日配防双声重叠并驱动实时口型。
  - **单主控角色 + 27 类求爱/搭话全拦截礼让模式**：其余少女保持原版吃睡洗生态，自动将针对玩家的求爱、夜袭、索礼与强行搭话视为礼貌婉拒，绝不打断二人世界。
- **HoneySelect 2（跨角色卡约会/场景记忆记录器，v0.2）**：内置后台静默自启动桥接守护，零 UI 打扰自动识别互通角色卡并将约会场景与互动氛围同步回 Dear。

---

## 📌 给 DGX Spark 端 Agent / 开发者的接入文档

如果你正在 **DGX Spark** 主机上操作 `UlbertAlainOdle/Dear` 仓库，请直接阅读：

👉 **[SPARK_INTEGRATION.md — DGX Spark 接入与集成指南](SPARK_INTEGRATION.md)**

其中包含了针对 `Dear` 真实运行架构（Tailscale `:443` → `private-web.mjs` `:8808` → `legacy-web-app.py` `:8000` 合成实验室挂载规范、`local_connections` 审计钩子白名单、`:18083` 子模型服务）编写的一键可回退安装脚本与完整协议契约。

---

## 目录结构

```text
.
├── SPARK_INTEGRATION.md              # [核心] 供 DGX Spark 端 Dear 项目接入的操作与架构文档
├── README_使用与回退说明.md            # Windows 游戏机侧日常使用与一键回退说明
├── spark_bundle/                     # DGX Spark 端一键安装与无损回退包
│   ├── legacy_illusion_bridge.py     # 挂载于 Dear legacy-web-app.py 的路由、灵魂账本与导演运行时
│   ├── spark-npc-submodel.sh         # 复用 Spark llama-server 的 :18083 共享子模型启动脚本
│   └── spark_patch_tool.py           # 带备份与 SHA-256 校验的安装/回退工具 (install/status/rollback)
├── bridge/                           # Windows 游戏机本机守护桥 (127.0.0.1:18765)
│   ├── local_bridge.py               # Tailscale 通信、WAV 缓存、离线记忆信箱 (outbox) 与离线回退模式
│   ├── mic_recorder.py               # 基于 Windows winmm.dll 的零依赖 16kHz PCM16 麦克风录音器
│   └── check_status.py               # 全链路五项状态一键自检工具
├── src/                              # BepInEx 插件 C# 源码 (.NET Framework 4 csc.exe 直接编译)
│   ├── AI_DearLink/                  # AI-Syoujyo 主联动插件源码 (v3.0)
│   └── HS2_DearMemoryLogger/         # HoneySelect 2 跨卡记忆记录插件源码
├── config/
│   ├── bridge_config.example.json    # 本机桥接配置模板（复制为 bridge_config.json 填入 Token）
│   └── souls.json                    # 角色卡灵魂匹配与跨端隐私策略配置
└── safety/                           # 本机游戏原始文件 SHA-256 基线采集与无痕部署/回退脚本
```

---

## Windows 游戏机侧快速启用（零前置步骤）

1. 若首次克隆本仓库，将 `config/bridge_config.example.json` 复制为 `config/bridge_config.json`，填入你的 Spark Tailscale 地址与 `spark_token`（未填时自动启用本机离线回退模式）。
2. **直接开始游戏（任选其一，无需提前手动开桥接黑框）**：
   - 方式 A：直接双击 **`一键启动AI少女_play.bat`**（自动校验最新插件、后台无窗拉起桥接并启动游戏）；
   - 方式 B：像平时一样直接通过游戏目录的 **`InitSetting.exe` / `AI-Syoujyo.exe` / `HoneySelect2.exe`** 启动——插件进入游戏时会自动在后台静默拉起 `local_bridge.py` `v5.0.0`！
3. 游戏内默认快捷键（已避开常见整合包插件冲突）：
   - **`Ctrl + K`（或按 `F8` 单键）**：打开控制面板（查看连接与当前场所状态、一键重连/重启桥接、开关「对话养成闭环」「模型自切主控角色」「礼让防打扰」、一键指定当前主控或设为 Saya 本尊）
   - **主键盘 `Enter`**：走近少女时呼出自由交谈输入条（上方附带一键快捷互动芯片；按 `Enter` 或点 `[发送]` 发出，`Esc` 仅关闭输入条绝不触发游戏退出窗）
   - **按住 `V` 键**：语音对讲（松开自动识别并发送；H 场景中也可随时按住 `V` 耳畔私语）
   - **`LeftCtrl + Backspace`**：一键释放所有 AI 行为租约，立即恢复纯原版 AI
