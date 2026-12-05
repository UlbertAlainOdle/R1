# DearLink (R1) — AI-Syoujyo / HoneySelect 2 × Dear (DGX Spark) 联动工程

本仓库实现了本机 Illusion 游戏与云端/内网 **DGX Spark** 上部署的个人智能体项目 **[UlbertAlainOdle/Dear](https://github.com/UlbertAlainOdle/Dear)** 的跨端联动：

- **AI-Syoujyo（主互动舞台，v2.0）**：接入游戏原生右侧交流菜单与底部 `ADV` 对话窗口、绕过 `InputHotkeyBlock` 且隔离 `Esc` 退出键误触的 uGUI 输入条（含可视化发送/关闭按钮与中文输入法组词保护）、按键语音输入（`16kHz` -> Spark Paraformer ASR）、Saya 克隆语音流式对口型（`24kHz` Qwen3-TTS -> `ChaControl.asVoice`）、**海岛 20 米目击圈实时事件记忆流（`IslandEventJournal`）**、**全维度自身状态与周围设施（含自建家具）感知**、**16 种安全原生动作（含跟随/牵手约会/料理/进食/饮水/沐浴/睡眠/逗宠/邀请同行等）与交流菜单平滑退出衔接**、自由漫步时的角色独立自主行动决策循环，以及与 `Dear` 原生 `kb_system`（V4 + 混合检索 + `mood_continuity`）的双向深度记忆互通（H 场景默认静默归档不弹窗打断）。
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
│   ├── AI_DearLink/                  # AI-Syoujyo 主联动插件源码 (v2.0)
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
   - **`LeftCtrl + K`**：打开控制面板（查看连接状态、一键将岛上任意少女设为 Saya 主角、切换隐私策略）
   - **主键盘 `Enter`**：走近少女时呼出自由交谈输入条（输入后按 `Enter` 或点击右侧 `[发送]` 发出，`Esc` 仅关闭输入条绝不触发游戏退出窗；H 场景默认静默记录记忆不弹窗）
   - **按住 `V` 键**：语音对讲（松开自动识别并发送）
   - **`LeftCtrl + Backspace`**：一键释放所有 AI 行为租约，立即恢复纯原版 AI
