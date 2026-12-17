# DearLink 项目交接说明（截至 v5.2.0）

> 本文档完整记录了 **DearLink**（`E:\Illusion\DearLink`，公开仓库 `https://github.com/UlbertAlainOdle/R1`）截至 **`v5.2.0`** 的所有架构设计、代码改动、原版字节码约束、第三方插件防冲突护盾、零侵入游戏一键端与原版隔离机制，以及后续接手时的关键注意事项。

---

## 1. 项目概览与当前状态

| 项目项 | 当前状态 |
| :--- | :--- |
| **工作区路径** | `E:\Illusion\DearLink` |
| **目标游戏 1** | 《AI少女》（`E:\Illusion\AI-Syoujyo\AI1116`，Unity 2018 / BepInEx 5.x），静息态目录 **100% 纯净原版**；通过一键端按次隔离加载 `staging\AI1116_DearLink.dll`（`v5.2.0`）并在退出时自动清除 |
| **目标游戏 2** | 《HoneySelect 2》（`E:\Illusion\HoneySelect 2`，BepInEx 5.x），静息态目录 **100% 纯净原版**；通过一键端按次隔离加载 `staging\HS2_DearMemoryLogger.dll`（`v0.3.0`）并在退出时自动清除 |
| **游戏一键端** | `DearLink_游戏一键端.bat`（总控菜单） / `一键启动AI少女_play.bat` / `一键启动HS2_play.bat`（配合 `safety/launch_game.ps1` + `safety/cleanup_watcher.ps1` + `DEARLINK_SESSION=1` 双重原版隔离） |
| **本地桥接守护进程** | `bridge/local_bridge.py`（`v5.2.0`，仅监听 `127.0.0.1:18765`，零前置步骤由一键端或插件静默自启） |
| **远端 AI 服务端** | NVIDIA DGX Spark 上的 **Dear (Saya)** 项目（`https://github.com/UlbertAlainOdle/Dear`），通过 Tailscale HTTPS 接入 `/api/bridge/illusion/*`（主模型 vLLM `:18082` + ASR `:18103` + Qwen3-TTS `:18104`） |
| **Git 远程仓库** | `https://github.com/UlbertAlainOdle/R1`（`main` 分支） |
| **无损安全基线** | `safety/baseline_manifest.json`（仅本地保存，未入库），任何原版游戏文件、角色卡、存档与脚本均 **0 修改** |

### 本地私有文件与保密红线（严禁提交到公开仓库）
以下文件已通过 `.gitignore` 或人工控制保留在本地，交接后切勿误提交：
- `config/bridge_config.json`（包含真实的 Tailscale Spark 域名与鉴权 Token）
- `config/souls.json`（工作区本地包含用户私有主控角色卡绑定，**始终保持未暂存状态**）
- `data/`（包含 `island_event_ledger.json`、`discovered_souls.json`、`outbox/`、`sent_episodes/`、`logs/local_bridge.log`）
- `safety/baseline_manifest.json`（本机原版文件哈希快照）

---

## 2. 三端整体架构与数据流

```mermaid
flowchart LR
    subgraph Game["Windows 游戏端 (Unity 2018 / .NET 4.x / BepInEx)"]
        AI["AI1116_DearLink.dll (v5.1.0)\n感知/行为仲裁/原版UI/语音协调/H联动"]
        HS2["HS2_DearMemoryLogger.dll (v0.2.0)\n亲密事件离线记忆采集"]
    end

    subgraph Bridge["Windows 本机桥接 (127.0.0.1:18765)"]
        LB["local_bridge.py (v5.1.0)\nWinMM 麦克风PTT / WAV缓存 / 4类记忆台账\n意图推断与关系门控 / 离线 Outbox 队列"]
    end

    subgraph Spark["DGX Spark 远端 (Dear / Saya)"]
        API["legacy_illusion_bridge.py\n/chat /perception /episodes /asr /tts/stream"]
        LLM["vLLM 主模型 + Dear 长期记忆库"]
        AUDIO["ASR (:18103) & Qwen3-TTS (:18104)"]
    end

    AI <-->|"HTTP JSON + WAV (回环无代理)"| LB
    HS2 -->|"POST /episodes"| LB
    LB <-->|"Tailscale HTTPS (绕过系统代理)"| API
    API <--> LLM
    API <--> AUDIO
```

---

## 3. 版本演进与修改账本（v1.0 → v5.1.0）

| 版本 | 核心提交 | 主要变更摘要 |
| :--- | :--- | :--- |
| **v1.0 ~ v2.0** | 初始提交 ~ `7ae203b` 前 | 搭建三端基础架构、无损安全基线（`capture_baseline.ps1` / `manage_deployment.ps1`）、自由对话输入条、Enter 发送与 Esc 防退出游戏、H 场景感知、HS2 跨游戏记忆 Outbox、DGX Spark 接入补丁包（`spark_bundle/`）。 |
| **v3.0** | `7ae203b`, `f5d13b7`, `d59ea37` | 接触自动呼出对话并主动问候；基于现实/游戏时间、天气、距离、玩家刚结束动作的主动搭话；H 场景阶段化耳畔私语；`VoiceCoordinator` 防双语重叠静音；单主控角色 + 其余角色礼让模式 + 模型自主切换焦点开关；修复 `SetVoiceTransform` Harmony 参数名（`trfVoice`）并增加逐类 `try/catch` 隔离与 `F8` 备用面板热键。 |
| **v4.0** | `f9fc4f2` | 强抢占式行为打断（释放 `CurrentPoint`/`BookingActionPoint`/中止巡逻协程/压制竞争 `DesireTable`）；27 类求爱/搭话/逆推/夜袭拦截礼让护盾；原生生理阈值校准与 10 分钟感官适应冷却（消除反复喊饿）；4 类带时间戳与动态显著度衰减的记忆台账（`SELF`/`PLAYER`/`OTHERS`/`SHARED`，本地持久化到 `data/island_event_ledger.json`，无需重部署 Spark 即可生效）；特殊事件主动话题钩子。 |
| **v5.0.0** | `99ef4e3` | 零前置步骤静默自启本机桥接（`BridgeClient.EnsureBridgeOnlineAsync` + `pythonw.exe` 无窗日志 + `/admin/shutdown` 自动热升级）；新增 `safety/launch_game.ps1` 与 `一键启动AI少女_play.bat`；面板新增 `[一键重连/重启桥接]`；空间物理合理性（`MapLayer` 视线遮挡 + `RoofLayer` 室内屋檐判定 + 地标感知）；对话情绪反哺游戏 `Mood`/`Favor`/`FlavorSkill` 数值闭环；短期约定追踪与快捷互动词条。 |
| **v5.0.1** | `9c7234a` | 扫描全部 384 个已装游戏插件后新增 4 项单边防冲突护盾：`AI_Subtitles.dll`（静音日配同步隐藏外置日文字幕）、`AI1116_AgentWelfare.dll`（心愿自动交付加 `<= 4.2m` 在场校验）、`AgentTrainer.dll` / `HideAllUI`（输入框焦点 + 关闭后 1 帧 `HotkeyBlockShield` 防 `KeypadEnter`/`Space` 漏键）、`AI_PovX.dll`（面板/对话条打开时解锁鼠标光标）。 |
| **v5.1.0** | `27f8dd0`, `d494751` | **彻底重构邀请与进食状态机**：基于 `Assembly-CSharp.dll` 字节码实现面对面走近邀请（`PendingFaceToFaceInvite` + `[✅ 好呀，带我去吧！]`/`[❌ 先不了]`）与原版 `ChangeAbductMode` 玩家自动跟随（`PlayerController.ChangeState("Follow")` + `TakeEatPoint`/`TakeBreakPoint`/`TakeSleepPoint`/`TakeHPoint`）；实现 `SearchEatSpot (75)` 餐桌直达与姿态匹配食物兜底（彻底消除全图乱跑），并同步加固饮水/料理/休息/洗澡/睡觉直达与后台 `/perception` 防打断；修复 `REFUSAL_RE` 对“要不要”的正则误伤。 |
| **v5.2.0** | 最新提交 | **打字全输入/准心隔离 + 单事务防并发邀约 + 全行为树加固 + 零侵入游戏一键端**：新增 28 个输入/准心隔离补丁（`MapScene.IsCursorLock`、`GameCursor.MouseLocked`、`Manager.Input.State/MoveAxis/CameraAxis/IsDown/IsPressedKey/GetAxis/ScrollValue`、`AI_PovX.Controller.showCursor` 同步，共 55 个 Harmony 补丁类 0 错误），彻底解决打字按 Shift/WASD 触发移动与鼠标锁死准心无法点按快捷条问题；实现 `IsBusyInActiveCoActivity` 单事务锁、65s 主动邀约冷却、单次 `/perception` 限 1 条动作、进行中事件禁止闲聊派生新邀约；加固 `GotoBath (98)`、`ShallowSleep (31)`、`AnimalManager` 宠物直达、`HPoint` 校验与 `Take*Point` 门廊防卡死；打造 `DearLink_游戏一键端.bat` + `cleanup_watcher.ps1` + `DEARLINK_SESSION=1` 双重隔离，确保直接打开原版游戏 100% 零残留零影响。 |

---

## 4. 全部源码与文件职责清单

### 4.1 《AI少女》主插件（`src/AI_DearLink/` → `staging/AI1116_DearLink.dll`）
- **`DearLinkPlugin.cs`**（184 行）：BepInEx 插件入口（GUID `local.dear.ailink`，`v5.1.0`），管理全部 Config 开关与热键（`Enter` 聊天、`V` 按住说话、`Ctrl+K` / `F8` 控制面板、`Ctrl+Shift+R` 紧急释放），逐类隔离应用全部 27 个 Harmony 补丁类。
- **`PerceptionAndArbiter.cs`**（3513 行）：核心大脑与行为仲裁器。
  - 空间真实感检测：`IsUnderRoofOrIndoors`（`RoofLayer` 射线）、`HasRealisticSightAwareness`（`MapLayer` 视线与高度差校验，睡着/昏倒不感知外界）、`DescribeLocationAndShelter`（据点地标）。
  - 单主控与 27 类礼让护盾：`SoftCourtesyChangeBehaviorPatch`、`SoftCourtesyBlockRevRapePatch`、`SoftCourtesyBlockSleepingPlayerAdvPatch`、`MaintainSoftCourtesyModeOnOtherGirls`。
  - 面对面邀请与玩家自动跟随：`BeginProactiveFaceToFaceInvite`、`MaintainPendingFaceToFaceInvite`、`ConfirmPendingFaceToFaceInvite`、`ExecuteConfirmedPlayerAbductInvite`（1:1 复现 `StartEventADV::ChangeAbductMode`）、`"Follow"` 防卡死安全监控。
  - 零乱跑设施直达：`ExecuteDirectEatIntent`（`SearchEatSpot (75)` + 餐桌 `EatDishID`/`EatDeskID`/`EatChairID` 姿态检测 + 背包/食品柜/兜底食物供应 + `EndTaskEatThere (72)` 野外兜底）、`EnsureDrinkItemInPocket`（`SearchDrinkSpot (81)`）、`EnsureCookIngredientsIfNeeded`（`SearchCook`）、`FindBestAgentActionPoint` / `FindBestPlayerDateActionPoint` / `FindBestHizamakuraActionPoint`。
  - 对话数值反哺闭环：`ApplyConversationalGameplayFeedback`（尊重 `ParameterLock` 与 22 秒节流）。
  - 主动搭话调度：`CheckProactiveTimeAndProximityTriggers`（含自适应防打扰退避 `unansweredProactiveCount`）。
- **`IslandEventJournal.cs`**（1226 行）：4 类事件时间戳日志（`SELF` / `PLAYER` / `OTHERS` / `SHARED`）+ 玩家忙碌态检测（钓鱼/料理/建筑/拍照/菜单）+ 特殊主动话题钩子（目睹玩家与他人互动、刚做完饭/洗完澡/亲密余韵）+ 短期约定追踪。
- **`NativeDialogueUI.cs`**（1185 行）：底部自由对话条、原生 `CaptionSystem` 字幕对接、快捷互动词条、面对面邀请确认按钮（`[✅ 好呀，带我去吧！]` / `[❌ 先不了，等会儿]`）、`InputField` 持久焦点与 1 帧 `HotkeyBlockShield`、接触自动呼出与 `Esc` 拦截补丁。
- **`BridgeClient.cs`**（707 行）：异步 HTTP 客户端（Unity 主线程队列 `MainThreadDispatcher`）、`EnsureBridgeOnlineAsync` 零步骤静默拉起 `local_bridge.py`、版本比对（`ExpectedBridgeVersion = "5.1.0"`）与 `/admin/shutdown` 自动热升级、断线重试与 WAV 解码。
- **`DearLinkPanel.cs`**（405 行）：`Ctrl+K` / `F8` 游戏内控制面板，支持查看连接状态、`[一键重连/重启桥接]`、将当前/选中少女绑定为 Saya 主魂、切换当前主控角色、开关模型自主切换/礼让模式/数值反哺/主动搭话/语音平衡策略。
- **`HSceneLinkage.cs`**（351 行）：H 场景状态机监听（开始/换体位/高潮临近/高潮余韵/结束）、阶段化主动耳畔私语、结束后生成亲密回忆 Episode 写入 Outbox。
- **`VoiceCoordinator.cs`**（253 行）：`auto_saya_only` 语音平衡策略（Saya 在线时静音其原版日配防双声重叠，并同步隐藏 `AI_Subtitles.dll` 对应日文字幕；TTS 离线时自动恢复原版语音）。
- **`build.ps1`**（44 行）：调用系统 .NET 4.x `csc.exe` 编译 `AI1116_DearLink.dll`（引用 `UnityEngine.PhysicsModule.dll` 等游戏 Managed DLL 与 BepInEx/Harmony）。

### 4.2 《HoneySelect 2》插件（`src/HS2_DearMemoryLogger/` → `staging/HS2_DearMemoryLogger.dll`）
- **`HS2_DearMemoryLogger.cs`**（605 行，`v0.2.0`）：监听 HS2 亲密互动并在结束时上报跨游戏 Episode 到本机桥接（带 `EnsureBridgeOnlineAsync` 自动拉起与本地 Outbox 兜底）。
- **`build.ps1`**（24 行）：编译 HS2 插件。

### 4.3 本机桥接守护进程（`bridge/`）
- **`local_bridge.py`**（1477 行，`v5.1.0`）：
  - Headless `pythonw.exe` 安全日志（`_SafeLogSink` → `data/logs/local_bridge.log`）、单例端口复用与 `/admin/shutdown` 热升级。
  - `/status`、`/chat`、`/perceive`、`/episodes`、`/ptt/start`、`/ptt/stop_and_chat`、`/audio/<id>.wav`、`/souls/bind_main`。
  - `DynamicEventMemoryLedger`（`data/island_event_ledger.json`）：本地持久化 4 类事件、半衰期显著度排序、提及降权防刷屏、饥饿/疲惫/沐浴感官冷却，以及在不重部署 Spark 的前提下清洗 `/chat` 的 `self_state`（剥离原始 `hunger` 整数防模型反复喊饿）并注入 `location_desc` 与待兑现约定。
  - `infer_action_from_turn`：双向对话→意图推断（含关系阶段门控 `enforce_relationship_plausibility`、`gather_items` 误判进食纠偏、修复 `(?<!要)不要(?!紧|客气)` 拒绝正则）。
- **`mic_recorder.py`**（157 行）：Windows `winmm.dll` 16kHz 单声道 PCM16 录音（免额外第三方 Python 依赖）。
- **`check_status.py`**（101 行）：命令行自检脚本。

### 4.4 DGX Spark 服务端补丁包（`spark_bundle/`）
- **`legacy_illusion_bridge.py`**（1384 行）：挂载在 Spark `Dear` 后端 `/api/bridge/illusion/*` 的桥接路由与记忆融合逻辑。
- **`spark_patch_tool.py`**（213 行）& **`spark-npc-submodel.sh`**（62 行）：Spark 侧自动化挂载与副模型启动脚本。
- **`SPARK_INTEGRATION.md`** & **`SPARK_UPGRADE_V3.md`**：给 Spark 侧 AI/运维阅读执行的接入与升级手册。

### 4.5 部署、安全基线与一键启动（`safety/` & 根目录 `.bat`）
- **`safety/capture_baseline.ps1`**：记录两款游戏原始文件 SHA256 基线至 `safety/baseline_manifest.json`。
- **`safety/manage_deployment.ps1`**：支持 `-Action deploy | rollback | verify`，部署前检查游戏进程，校验全部原版文件未被改动。
- **`safety/launch_game.ps1`**：UTF-8 BOM 脚本，自动同步最新 DLL、按版本检查并无窗拉起 `local_bridge.py`、启动游戏。
- 根目录纯 ASCII 批处理入口：`一键启动AI少女_play.bat`、`启动桥接_start_bridge.bat`、`一键部署_deploy.bat`、`一键自检_verify_all.bat`、`一键回退_rollback.bat`、`推送至GitHub_push_R1.bat`。

---

## 5. 后续接手必看：关键技术约束与避坑清单

1. **Harmony 补丁参数名必须与 `Assembly-CSharp.dll` 字节码完全一致**：
   - Unity 2018 的 HarmonyX/Harmony 注入按参数名匹配（曾因 `SetVoiceTransform` 写成 `trans` 而非 `trfVoice` 导致 `Awake` 崩溃）。
   - 每次修改补丁后**必须**用 `Mono.Cecil` 扫描 `staging/AI1116_DearLink.dll` 的全部 `HarmonyPatch` 目标类、方法名与参数名，确保 `errors = 0`。
2. **原版 `AI-Syoujyo` 行为树核心字节码规则**：
   - `AgentActor.ChangeBehavior(Desire.ActionType.Normal)` 会重置 `Partner`、`TargetInSightActionPoint`、`TargetInSightActor`、`EventKey`；`ChangeBehavior(nonNormal)` 在非 `44/75/6/72` 模式下会清空 `AgentData.CarryingItem`。因此**必须先 `ChangeBehavior(Normal)`（如需重置），再设置 `Partner`/`CarryingItem`/`TargetInSightActionPoint`/`Reserver`，最后调用目标 `ChangeBehavior(targetMode)`**。
   - `EnterActionPoint::OnUpdate` 每帧检查 `TargetInSightActionPoint.Reserver == agent`，若未设置 `Reserver = girl` 会立即清空目标并失败。
   - 双人邀请不要调用 `InviteEat/InviteBreak/InviteSleep`（那是第一阶段日文 ADV），必须用 `ChangeAbductMode` 序列 + `TakeEatPoint (129)` / `TakeBreakPoint (130)` / `TakeSleepPoint (127)` / `TakeHPoint (117)`；且 `TakeEatPoint`/`TakeSleepPoint` 校验 `PlayerDateEventType[playerSex]`，`TakeBreakPoint` 校验 `PlayerProfile.HizamakuraPTID`。
3. **第三方插件防冲突不可轻易移除**：
   - 用户环境同时装有 `AI_Subtitles.dll`、`AI1116_AgentWelfare.dll`（`Hunger floor = 5`、`Auto deliver = true`）、`AgentTrainer.dll`、`HideAllUI`、`AI_PovX.dll`、`AI1116_WeatherLock.dll`（`Mode = Storm`）。上述 4 项护盾与暴风雨兜底逻辑均针对这些真实已装插件设计，改动时需保留。
4. **无须强求重部署 Spark**：
   - 当前 `local_bridge.py` 已在 Windows 侧完成了生理字段脱敏、地标注入、4 类记忆台账与意图纠偏，与运行中的 Spark 后端完全兼容；若将来同步升级 Spark，可将 `spark_bundle/legacy_illusion_bridge.py` 同步到 Spark 侧。
5. **`.bat` 文件编码**：
   - Windows CMD 默认 GBK，根目录 `.bat` 必须保持纯 ASCII（中文界面逻辑统一写在 UTF-8 BOM 的 `.ps1` 中通过 `powershell -NoProfile -ExecutionPolicy Bypass -File` 调用）。

---

## 6. 常用开发与验收命令速查

```powershell
# 1. 编译 AI 少女插件
& 'E:\Illusion\DearLink\src\AI_DearLink\build.ps1'

# 2. 编译 HS2 插件
& 'E:\Illusion\DearLink\src\HS2_DearMemoryLogger\build.ps1'

# 3. 部署到游戏目录并验证原版文件 100% 完整（需先关闭游戏）
& 'E:\Illusion\DearLink\safety\manage_deployment.ps1' -Action deploy
& 'E:\Illusion\DearLink\safety\manage_deployment.ps1' -Action verify

# 4. 彻底无损回退（移除所有 DearLink 插件，游戏恢复初始状态）
& 'E:\Illusion\DearLink\safety\manage_deployment.ps1' -Action rollback

# 5. 检查本地桥接与 Spark 连通状态
Invoke-RestMethod -Uri 'http://127.0.0.1:18765/status' | ConvertTo-Json

# 6. 一键启动桥接并启动 AI 少女
& 'E:\Illusion\DearLink\safety\launch_game.ps1' -Target AI
```

---

## 7. 对比原版的修改范围与自研代码归属（零侵入核对表）

### 7.1 对两款原版游戏目录的磁盘改动范围
- **原版文件改动数：`0`**（已通过 `safety/manage_deployment.ps1 -Action verify` 对比 `safety/baseline_manifest.json` 校验）。
  - 两款游戏的 `Assembly-CSharp.dll`、游戏脚本、Unity 资源包、已有第三方 BepInEx 插件（384 个 DLL）、角色卡、存档、配置文件均 **100% 保持原样，未修改任何 1 字节**。
- **磁盘上唯一新增的 2 个外部插件文件**（均为本项目从零编写）：
  1. `E:\Illusion\AI-Syoujyo\AI1116\BepInEx\Plugins\AI1116_DearLink.dll`（由 `src/AI_DearLink/*.cs` 编译）
  2. `E:\Illusion\HoneySelect 2\BepInEx\plugins\HS2_DearMemoryLogger.dll`（由 `src/HS2_DearMemoryLogger/HS2_DearMemoryLogger.cs` 编译）
- **完全可逆**：执行 `一键回退_rollback.bat`（或直接删除上述 2 个 DLL + 可选删除 `BepInEx/config/local.dear.*.cfg`）即 100% 恢复原版状态。

### 7.2 运行时内存 Hook 范围（仅在游戏运行期间通过 Harmony 挂载）
所有对原版逻辑的拦截与扩展均为**纯运行时内存补丁**，共涉及以下精确钩子点：

- **《AI少女》（`AI1116_DearLink.dll`，共 27 个 Harmony 补丁）**：
  - **H 场景状态观测（5 个，纯 Postfix 只读记录，不改动 H 玩法流程）**：
    `HScene.SetStartVoice`、`HScene.ChangeAnimation`、`HSceneFlagCtrl.AddOrgasm`、`HScene.EndProc`、`HScene.CloseADV`
  - **岛屿互动事件采集（7 个，纯 Postfix 只读记录，不拦截原版执行）**：
    `AgentActor.StartTalk(string, string)`、`AgentActor.PresentADV`、`AgentActor.StartScroungeEvent`、`AgentActor.ActivatePairing(int, bool)`、`AgentActor.DeactivatePairing(int)`、`AgentActor.ApplyFoodParameter(StuffItem)`、`AgentActor.ApplyDrinkParameter(StuffItem)`
  - **对话 UI 接入与防误退出（10 个）**：
    `AgentActor.StartCommunication` / `StartDateCommunication` / `EndCommunication` / `CancelCommunication`（自动呼出/关闭输入条）；
    `MapUIContainer.RefreshCommands`（在原版对话菜单首项注入“自由交谈”）；
    `GameUtil.GameEnd(bool)`、`Manager.Scene.GameEnd(bool)`、`MapUIContainer.SwitchSystemMenu`、`Manager.Input.IsPressedCancel`、`Manager.Input.IsPressedKey(KeyCode)`（仅在输入条/面板打开期间拦截 `Esc`，防止退出游戏）
  - **其余角色礼让防打扰（3 个，仅在开启礼让开关且对象为非主控角色时生效）**：
    `AgentActor.ChangeBehavior(Desire.ActionType)`（拦截非主控角色对玩家的 27 类求爱/搭话/逆推/邀请并重置为 `Normal`）、`AgentActor.CanRevRape`、`AgentActor.AdvEventStart_SleepingPlayer(PlayerActor)`
  - **语音防双声重叠（2 个，仅在 `auto_saya_only` 且 Saya TTS 在线时静音其原版日配与外置日文字幕）**：
    `Manager.Voice.Play`、`ChaControl.SetVoiceTransform(Transform)`
- **《HoneySelect 2》（`HS2_DearMemoryLogger.dll`，共 4 个纯只读观测补丁）**：
  - `HScene.SetStartAnimationInfo`、`HScene.ChangeAnimation`、`HSceneFlagCtrl.AddOrgasm`、`HSceneManager.EndHScene`

### 7.3 本项目（`E:\Illusion\DearLink` / `R1`）与远端 `Dear` 的代码归属
- **全部由本轮会话从零编写（100% 自研新增）**：
  - `src/AI_DearLink/` 下全部 9 个 C# 源文件与 `build.ps1`
  - `src/HS2_DearMemoryLogger/` 下全部源码与 `build.ps1`
  - `bridge/` 下全部 3 个 Python 文件（`local_bridge.py`、`mic_recorder.py`、`check_status.py`）
  - `safety/` 下全部部署、基线校验、一键启动与推送脚本
  - `spark_bundle/` 下全部 3 个 Spark 侧接入文件（`legacy_illusion_bridge.py`、`spark_patch_tool.py`、`spark-npc-submodel.sh`）
  - 根目录全部 `.bat` 快捷脚本、配置模板及 `docs/`、`SPARK_INTEGRATION.md`、`SPARK_UPGRADE_V3.md`、`HANDOFF.md`
- **未直接改动原版 `Dear`（DGX Spark）仓库核心代码**：
  - Spark 端原有 `Dear` 主对话、人设、记忆库、ASR/TTS 服务逻辑保持原样；仅通过 `spark_bundle/spark_patch_tool.py` 在 Spark 侧以独立路由 `/api/bridge/illusion/*` 挂载 `legacy_illusion_bridge.py` 进行桥接。


---

## 8. 当前实测观察与后续可继续优化方向

1. **正在进行的 v5.1.0 实机验收关注点**：
   - 观察自定义房屋（如 `p_ai_hi_brickhouse07_00`）中双人共餐（`TakeEatPoint` -> `StartEatEvent`）、膝枕/单人椅休息兜底（`TakeBreakPoint` / 引导 `SearchBreak` + 自动归还 WASD）、独自进食（`SearchEatSpot (75)`）的动画与寻路流畅度。
   - 观察在 `AI1116_WeatherLock = Storm` 下，自定义房屋内被标记为 `Outdoor` 的餐桌是否均能通过预绑定 `TargetInSightActionPoint` 正常触发共餐与独食。
2. **可选的下一阶段增强**：
   - 为 `invite_break` 在无双人膝枕沙发时，进一步探索自动让玩家也坐到相邻空闲单人椅（若 2.5m 内存在第二把空闲椅），提升共同休息沉浸感。
   - 将 `spark_bundle/legacy_illusion_bridge.py` 的 v5.1 提示词与防重复逻辑择机同步到 DGX Spark 端，进一步降低主模型重复提及生理状态的概率。
   - 在游戏内 `DearLinkPanel` 增加一个“当前动作/寻路状态调试一行显示”（展示 `Mode`、`StateType`、`TargetInSightActionPoint`、`CarryingItem` 与 `PendingInvite`），方便后续排障时无需翻看 `LogOutput.log`。
