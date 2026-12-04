# AI-Syoujyo（主互动）+ HS2（跨卡记忆）× Dear 联动总体设计方案（v0.2）

> 状态：结合全量插件/脚本盘点更新版（v0.2）
> 核心定位：
> - **AI-Syoujyo（主舞台）**：完整双向文字/语音对话、原生窗口交互、主从模型驱动多少女自主活动、保留原生生存生态。
> - **HoneySelect 2（特别外出/约会记忆源）**：不重做复杂对话与 AI 操控，依托**互通人物卡**自动识别角色，将“带她去了哪个场景、发生了怎样的亲密互动”浓缩为情景记忆同步回 Dear，回到 AI-Syoujyo 岛上或日常聊天时自然延续。

---

## 一、全量插件与脚本盘点后的关键新发现（对架构影响巨大）

完整扫描 `AI1116\BepInEx\Plugins`（146 个 DLL）、`BepInEx\config`（79 份配置）、`AI1116\scripts`（14 个实时热加载脚本）以及 `HoneySelect 2`（226 个插件）后，发现你当前的环境已经不是“原版游戏”，而是**高度定制化的规则生态**。以下 7 个发现直接修正并增强了我们的设计：

### 1. 岛上少女上限已扩至 **8 人**（`AI_ExtraGirls.cfg: Free Roam Girl Count = 8`）
- **现状**：不再是原版的 4 人，岛上最多同时存在 **8 名自由活动少女**，且 `Map.Instance.AgentTable` 的编号可能不连续（你现有的 `scripts\AIMode控制.cs` 已专门为此做过列表适配）。
- **设计修正**：
  - **遍历规范**：严禁写死 `0..3` 下标，一律按 `AgentTable` 实际键值动态枚举。
  - **算力与唤醒策略**：1 名主角色（Saya，走 27B/35B）+ 最多 **7 名子角色**（共享 Spark `:18083` 的单个 4B/8B 子模型）。7 名子角色**绝不后台高频轮询**，严格采用**“事件与在场按需唤醒”**（仅当进入玩家 20 米圈、发生少女间偶遇、或每日结算时才调用一次子模型），单次只跑 1 条子模型请求，无论岛上是 4 人还是 8 人，显存与带宽开销恒定。

### 2. 现有 `scripts\*` 脚本中已有可直接复用的经验与必须避开的坑
- **`max_talk_motivation.cs`（重大利好）**：已将 `AgentData.TalkMotivation` 恒定锁定为 `1000000f`。原版“聊两句就嫌烦锁死对话”的限制已被解除；只需在异常锁死时额外复位 `AgentData.LockTalk = false` 即可无限次自然交谈。
- **`AIMode控制.cs`（现成行为切换范式 + 家具陷阱预警）**：
  - 该脚本已验证在当前整合包中最稳妥的行为切换六步法：`ClearAnimalRoutePoints() -> ClearWalkPath() -> SetDesire(key, 0f) -> ActivateNavMeshAgent() -> EnableBehavior() -> ChangeBehavior(mode)`，且每秒将 `_searchCoolTimeDuration` 置 0。
  - **避坑**：本地文档明确记录 `SearchGame`（找地方玩）在遇到特定模组建筑（如墙洞）时会把女孩自己卡死——因此 **AI 自主行为白名单中应剔除 `SearchGame`**，改用更安全的 `SearchBreak` / `SearchEat` / `SearchCook` / `SearchPlayerToTalk` / `WalkWithAgent`。
- **`feel_ctrl.cs`（热键大雷，幸好查到）**：鼠标侧键 **`Mouse3` / `Mouse4`** 已被该脚本绑定为“H 场景一键拉满女方/男方快感条”！**绝对不能把按住说话绑在鼠标侧键上**，否则一按说话就会秒绝顶。
- **`scale_time.cs`（时间流速缩放）**：小键盘 `+ / -` 会动态修改 `Time.timeScale`（最高可加速数倍）。因此插件内**所有网络超时、语音流缓冲、LLM 等待计时一律必须用 `Time.unscaledTime`**（与你写的 `AgentWelfare.cs` 保持一致），而判断角色寻路是否卡死才用受流速影响的 `Time.time`。

### 3. `CareBairPackage`（v1.4.3）与输入焦点拦截（极其关键的 UI 细节）
- **潜在冲突**：你开启了 `CareBairPackage` 的 `AltDialogMenu`（默认自动弹出，`Tab` 显隐，**`W` 上移、`D` 确认**），同时还有 `Graphics`（`O`）、`DHH`（`P`）、`BetterHScenes`（`M`）、`PoVX`（`, / . / Z`）。如果用传统 `OnGUI` 画打字框，玩家用拼音打 `w / d / m / o / p / z` 时会疯狂误触七八个插件菜单！
- **完美解法**：你的游戏已装有 `BepInEx.InputHotkeyBlock.dll`！它会自动监测 **Unity 原生 uGUI `InputField` 的焦点状态**——只要我们的聊天输入条做成 **uGUI `InputField`**（而非 `IMGUI`），玩家打字瞬间 `InputHotkeyBlock` 就会自动屏蔽其他插件的 `Input.GetKey*` 热键（对使用 `Rewired` 的 `IslandSettingsPanel` `Ctrl+W` 我们在代码里加一行焦点判断即可），彻底告别打字误触！

### 4. H 场景多插件协同生态（`UnrestrictedH` + `AI_H_HideOthers` + `AutoHPoint` + `DHH_MadWorld`）
- 你的 `CareBairPackage` 开启了 **`不冻结非参与者 = true`（`Dont Freeze Non-Participants`）**，同时装有你自研的 `AI_H_HideOthers`、`AI_AutoHPoint`、`AI_H_DialogueRecovery`、`AI_H_PoseTransitionRecovery` 以及 `DHH_MadWorld`（含爆衣与特殊战斗循环）、`AI_ReverseTrap`。
- **协同规则**：
  1. 一旦 `HSceneManager.isHScene` 为真，**其余未参与 H 的岛上少女禁止发起 `SearchPlayerToTalk` / `ChaseToTalk`**（防止她们在后台跑进 H 点触发 `HideOthers` 反复显隐或打乱现场）；
  2. 当 `DHH_MadWorld`、`AIVMDPlayer`（`F9` 跳舞）或 `CharaAnime`（`Shift+M` 动作）接管角色动画时，插件自动将该少女标为 **“外部演出占用（External Stage Lock）”**，暂停 AI 行为意图下发，演出结束再恢复。

### 5. 环境季节与状态系统比原版更丰富
- 你装了 `AI_EnvironmentalSeasons`（冲绳纬度昼夜季节模拟，冷热阈值 `18℃ / 27℃`）、`AI1116_WeatherLock`（当前锁在 `Storm` 风暴）以及 `AI1116_AgentWelfare`（饥饿/体力保底 5，自动从玩家背包交付索要物品）。
- **联动加成**：可以把**季节、气温、风暴/晴雨**直接转化为自然环境描写喂给 AI（例如外面暴风雨时，少女更倾向在屋里避雨聊天）；当 `AgentWelfare` 自动交付了她想要的道具时，插件捕获该事件通知 AI 说一句道谢，让你的自研插件与 AI 产生化学反应！

### 6. 双游戏均已安装 `AIAPI / HS2API` 与 `ExtensibleSaveFormat`（跨游戏灵魂绑定神器）
- `AI-Syoujyo`（438 张女卡）与 `HoneySelect 2`（1,080 张女卡）目前已有 **43 张完全同名人物卡**，且两边都装了 `ExtensibleSaveFormat` 和 `CharacterReplacer` / `CharLoader`。这为我们做 **HS2 角色卡互通与外出记忆同步**提供了原生级技术支撑（详见第四节）。

### 7. 全插件热键排重表（为你筛出的零冲突键位）
- **已被占用的按键**：`F1`、`F4~F6`、`F9~F11`、`Pause`、`Tab`、`W/D`（快捷菜单激活时）、`LeftAlt`、`LeftControl`、`Ctrl+Space`、`Ctrl+W`、`Ctrl+End`、`Shift+M`、`Shift+U`、`O`、`P`、`M`、`G`、`, / . / Z`、`Mouse3 / Mouse4`、以及**整个右侧小键盘区**（`Keypad 0~9, +-*/., Enter`）。
- **推荐给 Dear 联动的干净热键**：
  - **`V` 键（按住说话）**：全插件无占用，符合主流游戏直觉；
  - **主键盘 `Enter`（回车呼出打字框）**：与小键盘 `KeypadEnter`（`AgentTrainer`）完全区分，打完回车直接发送；
  - **`Ctrl + Backspace`（全局 AI 急停 / 切换纯原版模式）**：一键释放所有 AI 接管。

---

## 二、总体架构（AI-Syoujyo 主舞台 + HS2 记忆支线）

```mermaid
flowchart TB
  subgraph Spark["DGX Spark（Dear 核心与双模型服务）"]
    BridgeAPI["/api/bridge/illusion/*<br/>统一角色灵魂账本 · 视野过滤 · 跨游戏记忆中心"]
    MainLLM["主模型 vLLM :18082<br/>Qwen3.6 27B / 35B-A3B<br/>主角色 Saya 直控 + 岛屿低频导演"]
    SubLLM["共享子模型 llama-server :18083<br/>Qwen3-4B/8B（单实例多路复用）<br/>其余最多 7 名岛上少女自治"]
    Speech["语音引擎<br/>ASR :18103 ｜ Qwen3-TTS :18104"]
    BridgeAPI --> MainLLM
    BridgeAPI --> SubLLM
    BridgeAPI --> Speech
  end

  subgraph PC["本机 Windows"]
    LocalBridge["Illusion Local Bridge（Python 常驻守护）<br/>Tailscale WSS · 麦克风采集 · PCM 音频流缓冲<br/>本地离线记忆信箱（Outbox Spool）"]
    Cards[("互通角色卡（PNG）<br/>姓名匹配 + ExtendedSave 灵魂标签")]

    subgraph AIS["AI-Syoujyo（主互动世界）"]
      AISPlugin["AI1116_DearLink.dll<br/>原生 ADV 对话 + uGUI 防误触输入条<br/>ChaControl 语音口型表情<br/>欲望注入 + 插件让路仲裁器"]
    end

    subgraph HS2["HoneySelect 2（特别约会/场景记录器）"]
      HS2Plugin["HS2_DearMemoryLogger.dll（极简只读插件）<br/>识别互通角色卡 · 识别 50+ 地图场景<br/>汇总互动氛围/体位倾向/高潮状态 → 生成外出记忆"]
    end

    Cards -. "同一人物灵魂" .-> AISPlugin
    Cards -. "同一人物灵魂" .-> HS2Plugin
    AISPlugin <== "127.0.0.1 WS（实时双向）" ==> LocalBridge
    HS2Plugin -- "本地 HTTP / 离线信箱 JSON（单向上报）" --> LocalBridge
  end

  LocalBridge <== "Tailscale HTTPS / WSS" ==> BridgeAPI
```

---

## 三、AI-Syoujyo 主舞台核心机制（精选定稿）

### 1. 主从多角色分工：“1 主角直控 + N 子角色自治 + 原生生存打底”
- **底层（70% 日常时间）**：保留游戏原生行为树 + 你的 `AgentWelfare` 保护。饥饿（`<25`）、困倦（`<20`）、洗澡、如厕由原生 AI 优先接管，AI 不强拉硬拽。
- **主角色（Saya，`:18082` 大模型直控）**：享有一对一深度上下文、Qwen3-TTS 真人克隆语音、跨端记忆（网页/QQ/AI-Syoujyo/HS2 四端贯通）与主动找你互动的最高优先级。
- **其余少女（1~7 人，`:18083` 子模型自治）**：
  - 每人维护一份轻量档案：`原版人物卡性格 + 对玩家与他人的关系印象 + 3~5 条滚动私人心事槽`。
  - **27B 主模型兼任“每日低频导演”**：仅在每天入睡结算或长时间冷场时读一次全岛简报，给 1~2 名少女的心事槽埋下新动机（如“想送玩家自己做的料理”、“看见玩家总陪 Saya 有点吃味”），碰到玩家后怎么说、怎么演由子模型独立生成，既有故事线又不是提线木偶。

### 2. 原生对话窗 + 零误触输入 + 语音口型
- **显示层**：走近少女打开右侧原生 `CommCommandList` 交流菜单时注入 `「自由交谈」`，文本与互动选项直接渲染进原版底部 `ADV.TextScenario` 对话窗口。
- **输入层**：按 `Enter` 在原生字幕框上方浮出贴合原版 UI 皮肤的 **uGUI `InputField`**（自动联动 `BepInEx.InputHotkeyBlock` 屏蔽所有插件快捷键）；或直接按住 `V` 说话，由本机 Bridge 录音送 Spark `:18103` 秒转文字。
- **表现层**：Saya 的 `24kHz` 流式语音注入 `ChaControl.asVoice` 原生驱动口型开合，同步切换眼神（`ChangeLookEyesTarget`）、表情与脸红度（`ChangeHohoAkaRate`）；其余少女默认采用“中文原生字幕 + 匹配情绪的原版日语 CV 语气词”（零排队延迟、不撞 TTS 单路锁）。

### 3. 角色认知边界（知道多少最好？）
- **模糊体感，禁喂裸数值**：把饥饿、体力、气温、好感阶段全部转译成自然语言感受（如“外面下着暴风雨有点凉”、“肚子微饿”）。
- **20 米感官可达圈**：不在场的角色**真不知道**你和别人在海边做了什么——保留真实的信息差、悬念和“你刚才去哪儿啦？”的日常对话张力。
- **玩家插件操作脱敏**：玩家用 `FasterWarp`/`AIMode` 瞬移、用 `WeatherLock`/`F10` 改天气时间、用 `AgentTrainer` 调数值、用 `ClothState` 换装时，仲裁器无条件让出控制权，并将结果包装成世界内自然情景（“你来到身边”、“换了身装扮”、“天气变了”），绝不报错或跳戏。

---

## 四、HoneySelect 2 跨游戏角色卡互通与记忆记录方案（新增重点）

完全赞同你对 HS2 的定位：**HS2 没有自由探索生态，但它拥有 AI-Syoujyo 荒岛上没有的 50 多种现代/幻想约会与私密场景（温泉、海景旅馆、和室、泳池、教室、保健室、办公室、电车、夜晚公园等）**。把它做成**“带岛上女孩外出约会 / 度过特别时光的记忆发生器”**，性价比极高且体验非常奇妙！

### 1. 两个游戏怎么认出“她是同一个女孩”？（双保险身份识别）
利用两款游戏共用的 `AIChara.ChaFileControl` 与 `ExtensibleSaveFormat`：
1. **第一优先级（灵魂标签 `ExtendedSave`）**：通过 `AIAPI` / `HS2API` 的角色卡扩展存档接口，在绑定角色的 PNG 卡内写入一个极小的 `PluginData`（GUID: `local.dear.soul_link`，含 `persona_id: "saya"` 或 `"npc_02"`）。只要这张卡在两个游戏的 `UserData\chara\female` 之间复制（哪怕你在 HS2 捏人界面给她换了新发型、新泳装重新保存），灵魂标签都会自动保留，**100% 精准认人**！
2. **第二优先级（零配置姓名匹配）**：即使没提前打标签，只要卡内角色姓名（`ChaFileParameter.fullname`）与登记在册的少女一致（例如同名卡），自动匹配对应角色；如果是你在 HS2 随便挑的路人卡，插件识别为“未绑定角色”，**静默跳过不记任何日志**，绝不污染记忆库。

### 2. `HS2_DearMemoryLogger.dll` 记录什么、不做什么？
- **不做的事**：不接管 HS2 UI、不弹输入框打断体验、不跑行为控制、不合成语音。整个插件代码量不到 400 行，极度稳定。
- **自动采集的四要素**（通过 Hook `Manager.BaseMap` 与 `HScene` / `HSceneManager`）：
  1. **和谁（Who）**：识别在场的绑定少女（兼容 `HS2_ExtraGroups` / `HS2_HCharaSwitcher` 中途换人或多人同场，自动记录是否有两名岛上少女同行）。
  2. **去了哪里（Where）**：读取 `BaseMap.Instance.Info` 的地图编号与中文场景名（如 `温泉`、`高级旅馆客房`、`黄昏海滩`、`私密和室`）。
  3. **氛围与经过（What & Mood）**：
     - 少女在 HS2 当前的心境状态（`HSceneManager.FemaleState`：好意 / 淫乱 / 害羞嫌恶 / 隶属 等）与服装类型（日常便装 / 泳装 / 礼服等）；
     - 互动的大致节奏与倾向（仅做高雅的语义归纳，例如：*“以温柔爱抚与拥抱为主”*、*“激烈而深入地缠绵了许久（高潮 N 次）”*，兼容你 HS2 里的 `HS2_BetterHScenes` 与 `HS2TakeChargePlugin` 女方主导状态）。
  4. **何时归档（When）**：当一次 H 场景正常结束（`EndHScene`）或退出 HS2 时，自动生成一条结构化 JSON 事件写入本机 `e:\Illusion\shared_episodes\outbox\` 并由 `Local Bridge` 推送至 Spark。
     - *贴心细节（离线信箱）*：就算你玩 HS2 时没开 Spark 或没开 Bridge，事件也会先存在本机 `outbox` 文件夹里，下次启动 Bridge 时自动补传，永不丢记忆！

### 3. 这条记忆回到 AI-Syoujyo 和 QQ 里会产生什么效果？
- **在世界观里的自然映射**：在 Prompt 里将 HS2 事件定义为**“你和她离开荒岛日常，去特别场景共度的一段私密约会/梦境时光”**。
- **回到 AI-Syoujyo 岛上时**：
  - 她的私人心事槽与关系温度会自动更新——比如刚在 HS2 温泉旅馆温柔亲密过，回到岛上见到你时，她会脸红微笑（自动调高初始 `HohoAkaRate` 与好感印象），主动跑过来小声提起“上次在温泉那边……真的好舒服呀”；如果是两名认识的少女在 HS2 同场过，她们在岛上偶遇时甚至会有微妙的害羞反应！
- **在日常 QQ / 网页端（可控隐私过滤）**：
  - 对 Saya 主记忆库写入一条**脱敏后的浪漫摘要**（如 `“12月4日，和博士一起去了温泉旅馆共度了非常亲密温柔的二人时光”`），让她在日常聊天中心情更好、关系更亲昵，同时支持一键开关决定是否保留露骨细节。

---

## 五、分阶段落地方案（更新版）

| 阶段 | 内容 | 难度 |
| --- | --- | --- |
| **Phase 1：Saya 单人原生对话 + 语音闭环（AI-Syoujyo）** | 本机 `Local Bridge` + `AI1116_DearLink` 基础版：原生 `CommCommandList`/`ADV` 窗口、uGUI 防误触输入条（兼容 `InputHotkeyBlock`）、`V` 键 Paraformer 语音输入、Qwen3-TTS 口型表情同步。 | ★★★☆☆ |
| **Phase 2：HS2 跨卡灵魂绑定 + 外出记忆记录器** | 开发极简 `HS2_DearMemoryLogger.dll` + 双端 `soul_link` 人物卡识别 + 本地离线信箱 `outbox` + Spark 侧外出记忆写入与回流验证。（体量小、见效快，建议提前到第 2 阶段！） | ★★☆☆☆ |
| **Phase 3：岛屿在场感知 + 插件脱敏让路** | 20 米在场视野裁剪、季节/风暴/体感自然语言化、`FasterWarp`/`WeatherLock`/`AgentWelfare`/`VMD` 动作让路与事件融合。 | ★★★☆☆ |
| **Phase 4：安全自主行动 + 8 少女生态（子模型 + 27B 导演）** | Spark 部署 `:18083` 共享子模型；打通安全欲望注入（排除 `SearchGame` 卡墙陷阱）+ 看门狗（基于 `unscaledTime` 兼容变速脚本）+ 最多 7 名子少女私人心事队列与每日导演调度。 | ★★★★☆ |
| **Phase 5：AI-Syoujyo H 场景联动精修** | 在严格兼容 `AutoHPoint`、`DialogueRecovery`、`HideOthers` 与 `DHH_MadWorld` 的前提下，加入 H 场景内情绪互动语音。 | ★★★☆☆ |

---

## 六、下次开干前需要你确认的 4 个小问题

1. **当前存档人数与主卡**：你目前常玩的 AI-Syoujyo 存档里实际放了几位少女？哪张人物卡准备作为 **Saya 本尊**（或者你准备新捏/导入一张专属 Saya 卡同时放进两个游戏）？
2. **子少女语音方案**：岛上其余少女采用**“中文原生对话框字幕 + 原版日语 CV 情绪语气词”**，Saya 独占中文克隆真声——这个搭配符合你的预期吗？
3. **HS2 记忆隐私尺度**：HS2 产生的约会/亲密记忆同步给 Saya 后，在 **网页/QQ 日常聊天**里是只保留“去了哪里约会、感情升温”的含蓄印象，还是允许她在私聊里直白回忆细节？
4. **快捷键确认**：`V`（按住说话）、主键盘 `Enter`（打开打字条）、`Ctrl+Backspace`（AI 急停）这组完全避开你现有 14 个脚本与插件的热键是否顺手？
