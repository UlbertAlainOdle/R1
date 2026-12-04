using System;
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
        public const string PluginVersion = "1.0.0";

        internal static ManualLogSource Log;
        internal static ConfigEntry<bool> EnabledEntry;
        internal static ConfigEntry<bool> AutonomousBehaviorEntry;
        internal static ConfigEntry<string> BridgeUrlEntry;
        internal static ConfigEntry<KeyboardShortcut> OpenInputShortcut;
        internal static ConfigEntry<KeyCode> PushToTalkKeyEntry;
        internal static ConfigEntry<KeyboardShortcut> ControlPanelShortcut;
        internal static ConfigEntry<KeyboardShortcut> EmergencyReleaseShortcut;

        private Harmony harmony;

        private void Awake()
        {
            Log = Logger;
            EnabledEntry = Config.Bind("General", "Enabled", true,
                "启用 DearLink 游戏对话与角色联动总开关。关闭后不拦截任何菜单或行为。");
            AutonomousBehaviorEntry = Config.Bind("General", "AutonomousBehavior", true,
                "允许 AI 在生理安全与白名单范围内执行柔和的欲望/原生行为切换（如跟随、做饭、休息）。");
            BridgeUrlEntry = Config.Bind("General", "BridgeUrl", "http://127.0.0.1:18765",
                "本机 DearLink Local Bridge 地址（仅限 127.0.0.1 回环）。");

            OpenInputShortcut = Config.Bind("Hotkeys", "OpenChatInput", new KeyboardShortcut(KeyCode.Return),
                "走近少女（或 H 场景内耳语）时呼出自由交谈输入条（默认主键盘 Enter，避开小键盘 KeypadEnter）。");
            PushToTalkKeyEntry = Config.Bind("Hotkeys", "PushToTalkKey", KeyCode.V,
                "按住说话热键（默认 V 键，松开自动识别并发送，避开鼠标侧键与所有现有插件）。");
            ControlPanelShortcut = Config.Bind("Hotkeys", "ToggleControlPanel",
                new KeyboardShortcut(KeyCode.K, KeyCode.LeftControl),
                "打开/关闭 DearLink 游戏内控制与主角绑定面板（默认 LeftCtrl + K）。");
            EmergencyReleaseShortcut = Config.Bind("Hotkeys", "EmergencyRelease",
                new KeyboardShortcut(KeyCode.Backspace, KeyCode.LeftControl),
                "一键急停释放所有 AI 行为租约并恢复纯原版行为树（默认 LeftCtrl + Backspace）。");

            BridgeClient.InitializePaths();
            harmony = new Harmony(PluginGuid);
            try
            {
                harmony.PatchAll(typeof(DearLinkPlugin).Assembly);
                Log.LogInfo(PluginName + " " + PluginVersion + " loaded. Enter=Chat, Hold V=Voice, Ctrl+K=Panel, Ctrl+Backspace=Release.");
            }
            catch (Exception ex)
            {
                harmony.UnpatchAll(PluginGuid);
                Log.LogError("Failed to patch; cleanly unpatched: " + ex);
            }
        }

        private void OnDestroy()
        {
            PerceptionAndArbiter.ReleaseAllLeases(true);
            NativeDialogueUI.Dispose();
            DearLinkPanel.Dispose();
            if (harmony != null)
                harmony.UnpatchAll(PluginGuid);
        }

        private void Update()
        {
            MainThreadDispatcher.Drain();

            if (EnabledEntry == null || !EnabledEntry.Value)
                return;

            if (EmergencyReleaseShortcut != null && EmergencyReleaseShortcut.Value.IsDown())
            {
                PerceptionAndArbiter.ReleaseAllLeases(true);
                NativeDialogueUI.CloseInputBar();
                AIProject.MapUIContainer.AddNotify("[DearLink] 已释放所有 AI 控制租约，恢复纯原版 AI。");
                return;
            }

            NativeDialogueUI.Tick();
            DearLinkPanel.Tick();
            PerceptionAndArbiter.Tick();

            if (NativeDialogueUI.IsInputFocused)
                return;

            if (ControlPanelShortcut != null && ControlPanelShortcut.Value.IsDown())
            {
                DearLinkPanel.Toggle();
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
