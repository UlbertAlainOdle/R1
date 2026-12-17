using System;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace DearLink.AI
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    [BepInProcess("AI-Syoujyo.exe")]
    public sealed class DearLinkPlugin : BaseUnityPlugin
    {
        public const string PluginGuid = "local.dear.ailink";
        public const string PluginName = "AI1116 Dear Link";
        public const string PluginVersion = "5.2.0";

        internal static ManualLogSource Log;
        internal static bool IsIsolatedSessionActive;
        internal static ConfigEntry<bool> EnabledEntry;
        internal static ConfigEntry<bool> AutoStartLocalBridgeEntry;
        internal static ConfigEntry<bool> EnableGameplayStatFeedbackEntry;
        internal static ConfigEntry<bool> AutonomousBehaviorEntry;
        internal static ConfigEntry<bool> AutoOpenOnContactEntry;
        internal static ConfigEntry<bool> EnableProactiveSpeechEntry;
        internal static ConfigEntry<bool> AllowHSceneWhisperEntry;
        internal static ConfigEntry<bool> EnableHSceneProactiveEntry;
        internal static ConfigEntry<bool> SoftCourtesyOtherGirlsEntry;
        internal static ConfigEntry<bool> AllowModelSwitchFocusEntry;
        internal static ConfigEntry<string> NativeVoiceBalanceEntry;
        internal static ConfigEntry<int> AutonomousIntervalSecondsEntry;
        internal static ConfigEntry<string> BridgeUrlEntry;
        internal static ConfigEntry<KeyboardShortcut> OpenInputShortcut;
        internal static ConfigEntry<KeyCode> PushToTalkKeyEntry;
        internal static ConfigEntry<KeyboardShortcut> ControlPanelShortcut;
        internal static ConfigEntry<KeyboardShortcut> EmergencyReleaseShortcut;

        private Harmony harmony;
        private float lastPanelToggleUnscaled = -10f;

        private void Awake()
        {
            Log = Logger;
            // Dual-layer vanilla isolation guard (v5.2):
            // Only activate when launched via the DearLink One-Click Launcher (`DEARLINK_SESSION=1`),
            // ensuring that launching vanilla `AI-Syoujyo.exe` / `InitSetting.exe` directly NEVER loads
            // any Harmony patches, UI, voice hooks, or background bridge processes!
            string sessionFlag = Environment.GetEnvironmentVariable("DEARLINK_SESSION");
            if (!string.Equals(sessionFlag, "1", StringComparison.Ordinal))
            {
                IsIsolatedSessionActive = false;
                Log.LogInfo(PluginName + " " + PluginVersion + ": Vanilla launch detected (DEARLINK_SESSION!=1); staying 100% dormant.");
                this.enabled = false;
                Destroy(this);
                return;
            }

            IsIsolatedSessionActive = true;
            EnabledEntry = Config.Bind("General", "Enabled", true,
                "启用 DearLink 游戏对话与角色联动总开关。关闭后不拦截任何菜单、语音或行为。");
            AutoStartLocalBridgeEntry = Config.Bind("General", "AutoStartLocalBridge", true,
                "零前置步骤自启动：打开游戏时若检测到本机 127.0.0.1:18765 桥接未启动或版本较旧，自动在后台无窗静默拉起 local_bridge.py。");
            EnableGameplayStatFeedbackEntry = Config.Bind("Gameplay", "EnableConversationalStatFeedback", true,
                "双向游戏性闭环：允许自由对话中的情绪共鸣与结伴互动自然反哺角色游戏内的心情(Mood)、好感(Favor)与特质(信赖/社交/色气)。");
            AutonomousBehaviorEntry = Config.Bind("General", "AutonomousBehavior", true,
                "允许当前主控 AI 角色根据自身状态、环境与想法自主做出合理行动与互动决策。");
            AutoOpenOnContactEntry = Config.Bind("General", "AutoOpenOnContact", true,
                "与角色接触开启面对面交流时自动呼出对话条并触发 AI 主动问候（无需手动点选菜单）。");
            EnableProactiveSpeechEntry = Config.Bind("General", "EnableProactiveSpeech", true,
                "允许 AI 主控角色根据现实/游戏时间、走近接触、天气变化与玩家刚完成的动作主动开口搭话。");
            AllowHSceneWhisperEntry = Config.Bind("HScene", "AllowHSceneWhisper", true,
                "允许在 H 场景中按 V 语音或按 Enter 进行耳畔私语（不会自动弹出打字框遮挡 H 操作）。");
            EnableHSceneProactiveEntry = Config.Bind("HScene", "EnableHSceneProactiveWhispers", true,
                "允许在 H 场景各阶段（前戏开始、变换体位、快感濒临高潮、高潮余韵）主动发出贴合情境的私语与语音。");
            SoftCourtesyOtherGirlsEntry = Config.Bind("MultiGirl", "SoftCourtesyForOtherGirls", true,
                "单主控礼让模式：除当前主控角色外的其余少女进入轻微控制模式（保持原版吃睡洗生态，但禁止上前强行搭话打断玩家与主控角色的互动）。");
            AllowModelSwitchFocusEntry = Config.Bind("MultiGirl", "AllowModelSwitchControlledGirl", false,
                "是否允许大模型根据情境（如当前角色去睡觉/洗澡或远离玩家，而另一名少女就在玩家身旁）自行决定切换当前主控角色。可在 Ctrl+K 面板随时开关。");
            NativeVoiceBalanceEntry = Config.Bind("Voice", "NativeVoiceBalance", "auto_saya_only",
                "Saya 语音与原版游戏日配平衡策略：auto_saya_only（默认：Saya 的 TTS 在线时自动静音其原版日配防双声重叠，TTS 离线时恢复原版）、keep_both（保留双语音）。");
            AutonomousIntervalSecondsEntry = Config.Bind("General", "AutonomousDecisionIntervalSeconds", 42,
                new ConfigDescription(
                    "自由活动时主控角色自主思考下一步行动的最小间隔秒数。",
                    new AcceptableValueRange<int>(20, 180)));
            BridgeUrlEntry = Config.Bind("General", "BridgeUrl", "http://127.0.0.1:18765",
                "本机 DearLink Local Bridge 地址（仅限 127.0.0.1 回环）。");

            OpenInputShortcut = Config.Bind("Hotkeys", "OpenChatInput", new KeyboardShortcut(KeyCode.Return),
                "走近少女时手动呼出自由交谈输入条（默认主键盘 Enter）。");
            PushToTalkKeyEntry = Config.Bind("Hotkeys", "PushToTalkKey", KeyCode.V,
                "按住说话热键（默认 V 键，松开自动识别并发送）。");
            ControlPanelShortcut = Config.Bind("Hotkeys", "ToggleControlPanel",
                new KeyboardShortcut(KeyCode.K, KeyCode.LeftControl),
                "打开/关闭 DearLink 游戏内控制面板（同时支持左右 Ctrl+K 与 F8 备用单键）。");
            EmergencyReleaseShortcut = Config.Bind("Hotkeys", "EmergencyRelease",
                new KeyboardShortcut(KeyCode.Backspace, KeyCode.LeftControl),
                "一键急停释放所有 AI 行为租约并恢复纯原版行为树（默认 LeftCtrl + Backspace）。");

            BridgeClient.InitializePaths();
            if (EnabledEntry.Value && AutoStartLocalBridgeEntry.Value)
                BridgeClient.EnsureBridgeOnlineAsync(false);
            harmony = new Harmony(PluginGuid);
            int patchedCount = 0;
            Type[] allTypes = typeof(DearLinkPlugin).Assembly.GetTypes();
            for (int i = 0; i < allTypes.Length; i++)
            {
                Type t = allTypes[i];
                if (t.GetCustomAttributes(typeof(HarmonyPatch), false).Length == 0)
                    continue;
                try
                {
                    harmony.PatchAll(t);
                    patchedCount++;
                }
                catch (Exception ex)
                {
                    Log.LogError("Failed to patch " + t.Name + ": " + ex.Message);
                }
            }
            Log.LogInfo(PluginName + " " + PluginVersion + " loaded (" + patchedCount + " Harmony patch classes active). Ctrl+K / F8=Panel, Enter=Chat, Hold V=Voice.");
        }

        private void OnDestroy()
        {
            if (!IsIsolatedSessionActive)
                return;
            PerceptionAndArbiter.ReleaseAllLeases(true);
            NativeDialogueUI.Dispose();
            DearLinkPanel.Dispose();
            if (harmony != null)
                harmony.UnpatchAll(PluginGuid);
        }

        private void LateUpdate()
        {
            if (!IsIsolatedSessionActive || EnabledEntry == null || !EnabledEntry.Value)
                return;
            NativeDialogueUI.EnforceCursorInLateUpdate();
        }

        private void TryTogglePanelDebounced()
        {
            if ((Time.unscaledTime - lastPanelToggleUnscaled) < 0.25f)
                return;
            lastPanelToggleUnscaled = Time.unscaledTime;
            DearLinkPanel.Toggle();
        }

        private void OnGUI()
        {
            if (EnabledEntry == null || !EnabledEntry.Value)
                return;

            Event ev = Event.current;
            if (ev == null)
                return;

            if (NativeDialogueUI.HandleGuiEvent(ev))
                return;

            if (DearLinkPanel.HandleGuiEvent(ev))
                return;

            // Reliable fallback for Ctrl+K (Left or Right Ctrl) and F8 via IMGUI Event,
            // bypassing InputHotkeyBlock and LeftCtrl modifier quirks.
            if (ev.type == UnityEngine.EventType.KeyDown && !NativeDialogueUI.IsInputFocused)
            {
                bool ctrlHeld = ev.control || UnityEngine.Input.GetKey(KeyCode.LeftControl) || UnityEngine.Input.GetKey(KeyCode.RightControl);
                if ((ctrlHeld && ev.keyCode == KeyCode.K) || ev.keyCode == KeyCode.F8)
                {
                    TryTogglePanelDebounced();
                    ev.Use();
                }
            }
        }

        private void Update()
        {
            MainThreadDispatcher.Drain();

            if (EnabledEntry == null || !EnabledEntry.Value)
                return;

            BridgeClient.PollStatusPeriodically();

            if (EmergencyReleaseShortcut != null && EmergencyReleaseShortcut.Value.IsDown())
            {
                PerceptionAndArbiter.ReleaseAllLeases(true);
                NativeDialogueUI.CloseInputBar();
                AIProject.MapUIContainer.AddNotify("[DearLink] 已释放所有 AI 控制租约，恢复纯原版 AI。");
                return;
            }

            NativeDialogueUI.Tick();
            DearLinkPanel.Tick();
            HSceneLinkage.Tick();
            PerceptionAndArbiter.Tick();

            if (NativeDialogueUI.IsInputFocused)
                return;

            bool ctrlDown = UnityEngine.Input.GetKey(KeyCode.LeftControl) || UnityEngine.Input.GetKey(KeyCode.RightControl);
            if ((ControlPanelShortcut != null && ControlPanelShortcut.Value.IsDown())
                || (ctrlDown && UnityEngine.Input.GetKeyDown(KeyCode.K))
                || UnityEngine.Input.GetKeyDown(KeyCode.F8))
            {
                TryTogglePanelDebounced();
                return;
            }

            bool canChatHere = PerceptionAndArbiter.IsMapReady() || HSceneLinkage.CanInteractInHScene;
            if (!canChatHere)
                return;

            if (!NativeDialogueUI.IsBarOpen && OpenInputShortcut != null && OpenInputShortcut.Value.IsDown())
            {
                NativeDialogueUI.OpenForNearestOrCompanion();
                return;
            }

            KeyCode pttKey = PushToTalkKeyEntry != null ? PushToTalkKeyEntry.Value : KeyCode.V;
            if (pttKey != KeyCode.None)
            {
                if (UnityEngine.Input.GetKeyDown(pttKey))
                    NativeDialogueUI.BeginPushToTalk();
                else if (UnityEngine.Input.GetKeyUp(pttKey))
                    NativeDialogueUI.EndPushToTalk();
            }
        }
    }
}
