# DearLink (R1) — AI-Syoujyo / HoneySelect 2 × Dear (DGX Spark) 联动工程

本仓库实现了本机 Illusion 游戏与云端/内网 **DGX Spark** 上部署的个人智能体项目 **[UlbertAlainOdle/Dear](https://github.com/UlbertAlainOdle/Dear)** 的跨端联动：

- **AI-Syoujyo（主互动舞台，v3.0）**：
  - **接触即开与 AI 主动搭话**：走近少女或开启交流自动呼出对话条（左置布局不遮挡右侧原版交流菜单）并触发 AI 先行问候；支持基于现实深夜时间、岛内早中晚饭点、突然下雨、以及看到玩家刚结束钓鱼/料理/建造/拍照等情境由 AI 主动发消息与语音。
  - **H 场景四阶段主动耳语机制**：进入 H 场景不自动弹出遮挡操作的打字框（支持按 `V` 语音或按 `Enter` 私语），AI 会随前戏开始、变换体位、快感濒临绝顶、高潮余韵四个阶段自动发出贴合状态的私语字幕与语音，结束后静默归档亲密回忆。
  - **Saya 语音与原版日配防重叠接管（`VoiceCoordinator`）+ 日常短句实时化**：为角色挂载独立口型同步声源，当 Saya 的 TTS 在线时自动将原版日配静音（保留原生协程生命周期不卡死状态机，TTS 离线时自动恢复原版语音）；日常对话压缩至 `8~32字` 自然口语短句以实现毫秒级实时语音来回。
  - **近距行为感知与第三方互动目击**：实时感知与博士（玩家）的距离区间、朝向移动、正在做的事（钓鱼/料理/合成/建造/拍照/翻箱等）以及 22 米内亲眼目睹博士与其他少女的送礼、夸奖、牵手等互动。
  - **单主控角色 + 其余角色轻微控制礼让模式 + 模型自动切换开关**：同一时刻聚焦主控 1 名角色，其余最多 7 名少女自动进入轻微控制礼让模式（保持吃睡洗原版生态，拦截上前打断玩家互动）；`LeftCtrl + K` 面板提供 **`模型自切主控角色`** 开关，开启后允许大模型根据情境自主交接主控焦点。
- **HoneySelect 2（跨角色卡约会/场景记忆记录器）**：零 UI 打扰的只读插件，通过双游戏互通角色卡（`fullname` / `dataID`）自动识别绑定少女（路人卡自动忽略），将 HS2 丰富的场景（温泉、旅馆、海滩等）与互动氛围生成情景记忆投递回 Dear，回到 AI-Syoujyo 岛上或日常聊天时自然延续回忆。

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

## Windows 游戏机侧快速启用

1. 若首次克隆本仓库，将 `config/bridge_config.example.json` 复制为 `config/bridge_config.json`，填入你的 Spark Tailscale 地址与 `spark_token`（未填时自动启用本机离线回退模式）。
2. 双击 `启动桥接_start_bridge.bat` 启动本机桥接守护进程，再双击 `一键自检_verify_all.bat` 核查连通性。
3. 游戏内默认快捷键（已避开常见整合包插件冲突）：
   - **`Ctrl + K`（或按 `F8` 单键）**：打开控制面板（查看连接状态、切换「模型自切主控角色」、切换「礼让防打扰」、一键指定当前主控或设为 Saya 本尊、切换跨端隐私策略）
   - **主键盘 `Enter`**：走近少女时呼出自由交谈输入条（开启面对面交流或近距接触时也会自动弹出并由 AI 先行问候；按 `Enter` 或点击右侧 `[发送]` 发出，`Esc` 仅关闭输入条绝不触发游戏退出窗）
   - **按住 `V` 键**：语音对讲（松开自动识别并发送；H 场景中也可随时按住 `V` 耳畔私语）
   - **`LeftCtrl + Backspace`**：一键释放所有 AI 行为租约，立即恢复纯原版 AI
