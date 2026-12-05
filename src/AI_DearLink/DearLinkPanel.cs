using System;
using System.Collections.Generic;
using AIChara;
using AIProject;
using UnityEngine;
using UnityEngine.UI;
using Map = Manager.Map;
using Path = System.IO.Path;

namespace DearLink.AI
{
    /// <summary>
    /// In-Game DearLink Control & Soul Binding Panel (default hotkey: LeftCtrl + K).
    /// Lets the player inspect Spark/Bridge readiness, bind any island girl as Saya in 1 click,
    /// toggle autonomous behavior / TTS / cross-channel privacy mode, or release all AI leases.
    /// </summary>
    internal static class DearLinkPanel
    {
        private static GameObject canvasObj;
        private static GameObject panelObj;
        private static Text statusText;
        private static Button autoToggleBtn;
        private static Button ttsToggleBtn;
        private static Button privacyBtn;
        private static Transform rosterContainer;
        private static Font panelFont;

        private static BridgeStatusSnapshot latestStatus = new BridgeStatusSnapshot();
        private static float nextRefreshUnscaled;

        internal static bool IsOpen
        {
            get { return panelObj != null && panelObj.activeSelf; }
        }

        internal static void Toggle()
        {
            if (IsOpen)
            {
                Hide();
                return;
            }
            EnsureBuilt();
            panelObj.SetActive(true);
            RefreshNow();
        }

        internal static void Hide()
        {
            if (panelObj != null)
                panelObj.SetActive(false);
        }

        internal static void Dispose()
        {
            if (canvasObj != null)
            {
                UnityEngine.Object.Destroy(canvasObj);
                canvasObj = null;
                panelObj = null;
            }
        }

        internal static bool HandleGuiEvent(Event ev)
        {
            if (!IsOpen || ev == null)
                return false;

            if (ev.type == UnityEngine.EventType.KeyDown && ev.keyCode == KeyCode.Escape)
            {
                NativeDialogueUI.MarkEscapeSuppressed();
                Hide();
                ev.Use();
                return true;
            }
            return false;
        }

        internal static void Tick()
        {
            if (!IsOpen)
                return;

            if (Time.unscaledTime >= nextRefreshUnscaled)
            {
                nextRefreshUnscaled = Time.unscaledTime + 3.5f;
                RefreshNow();
            }

            if (UnityEngine.Input.GetKeyDown(KeyCode.Escape))
            {
                NativeDialogueUI.MarkEscapeSuppressed();
                Hide();
            }
        }

        private static void RefreshNow()
        {
            RebuildRosterRows();
            UpdateButtonsUI();
            BridgeClient.FetchStatusAsync(snap =>
            {
                latestStatus = snap ?? new BridgeStatusSnapshot();
                if (IsOpen)
                {
                    UpdateStatusHeader();
                    UpdateButtonsUI();
                    RebuildRosterRows();
                }
            });
        }

        private static void UpdateStatusHeader()
        {
            if (statusText == null)
                return;
            if (!latestStatus.BridgeOnline)
            {
                statusText.text = "桥接状态：<color=#ff8888>本机 Bridge 未启动</color>（请双击 启动桥接_start_bridge.bat）";
                return;
            }
            string sparkPart = latestStatus.SparkOnline
                ? "<color=#88ee99>DGX Spark 已连接</color>"
                : "<color=#ffd27f>本机离线回退模式</color>";
            string subPart = latestStatus.SubModelOnline ? "子模型:在线" : "子模型:主模代管";
            string voicePart = (latestStatus.AsrOnline ? "ASR:就绪 " : "") + (latestStatus.TtsOnline ? "TTS:就绪" : "");
            statusText.text = string.Format(
                "桥接：在线 ｜ {0} ｜ 主角：{1}\n{2}  {3}  待传记忆：{4}",
                sparkPart, latestStatus.MainSayaName, subPart, voicePart, latestStatus.OutboxPending);
        }

        private static void UpdateButtonsUI()
        {
            if (autoToggleBtn != null)
            {
                bool autoOn = DearLinkPlugin.AutonomousBehaviorEntry == null || DearLinkPlugin.AutonomousBehaviorEntry.Value;
                autoToggleBtn.GetComponentInChildren<Text>().text = autoOn ? "AI自主行动：● 开启" : "AI自主行动：○ 关闭";
            }
            if (ttsToggleBtn != null)
            {
                ttsToggleBtn.GetComponentInChildren<Text>().text = latestStatus.TtsEnabled ? "Saya语音(TTS)：● 开启" : "Saya语音(TTS)：○ 关闭";
            }
            if (privacyBtn != null)
            {
                string label = latestStatus.PrivacyMode == "game_only"
                    ? "跨端记忆：仅限游戏内"
                    : latestStatus.PrivacyMode == "full"
                        ? "跨端记忆：完整互通"
                        : "跨端记忆：含蓄浪漫摘要";
                privacyBtn.GetComponentInChildren<Text>().text = label;
            }
        }

        private static void CyclePrivacyMode()
        {
            string next = latestStatus.PrivacyMode == "romantic_summary"
                ? "game_only"
                : latestStatus.PrivacyMode == "game_only"
                    ? "full"
                    : "romantic_summary";
            BridgeClient.UpdateRuntimeConfigAsync("{\"privacy_for_main_memory\":\"" + next + "\"}", snap =>
            {
                latestStatus = snap;
                UpdateButtonsUI();
            });
        }

        private static void ToggleTts()
        {
            bool next = !latestStatus.TtsEnabled;
            BridgeClient.UpdateRuntimeConfigAsync("{\"enable_tts_for_main_saya\":" + (next ? "true" : "false") + "}", snap =>
            {
                latestStatus = snap;
                UpdateButtonsUI();
            });
        }

        private static void RebuildRosterRows()
        {
            if (rosterContainer == null)
                return;
            for (int i = rosterContainer.childCount - 1; i >= 0; i--)
                UnityEngine.Object.Destroy(rosterContainer.GetChild(i).gameObject);

            if (!PerceptionAndArbiter.IsMapReady())
            {
                CreateLabel(rosterContainer, "（进入海岛地图后此处将列出全部在场少女）", 0f, -6f, 410f, 26f, 13, TextAnchor.MiddleCenter, new Color32(170, 175, 190, 220));
                return;
            }

            int rowIdx = 0;
            foreach (KeyValuePair<int, AgentActor> kv in Map.Instance.AgentTable)
            {
                AgentActor girl = kv.Value;
                if (girl == null)
                    continue;
                int key = kv.Key;
                string fullName = girl.CharaName;
                ChaFile chaFile = girl.ChaControl != null ? girl.ChaControl.chaFile : null;
                string dataId = chaFile != null ? (chaFile.dataID ?? string.Empty) : string.Empty;
                string cardFile = chaFile != null ? Path.GetFileName(chaFile.charaFileName ?? string.Empty) : string.Empty;

                bool isSaya = string.Equals(fullName, latestStatus.MainSayaName, StringComparison.OrdinalIgnoreCase);
                string lease = PerceptionAndArbiter.GetActiveLeaseSummary(key);
                string act = string.IsNullOrEmpty(lease) ? PerceptionAndArbiter.DescribeActivity(girl) : ("AI:" + lease);

                float y = -rowIdx * 30f;
                string prefix = isSaya ? "★ [Saya] " : ("#" + key + " ");
                Color textCol = isSaya ? new Color32(255, 220, 140, 255) : new Color32(230, 234, 240, 255);
                CreateLabel(rosterContainer, prefix + fullName + " — " + act, 6f, y, 295f, 26f, 13, TextAnchor.MiddleLeft, textCol);

                string btnText = isSaya ? "当前主角" : "设为 Saya";
                Button bindBtn = CreateButton(rosterContainer, btnText, 308f, y - 2f, 102f, 24f, () =>
                {
                    BridgeClient.BindMainSayaAsync(fullName, dataId, cardFile, (ok, boundName) =>
                    {
                        if (ok)
                        {
                            latestStatus.MainSayaName = boundName;
                            MapUIContainer.AddNotify("[DearLink] 已将「" + boundName + "」绑定为 Saya 主角（双游戏生效）。");
                            RefreshNow();
                        }
                        else
                        {
                            MapUIContainer.AddNotify("[DearLink] 绑定未成功，请先运行 启动桥接_start_bridge.bat。");
                        }
                    });
                });
                if (isSaya)
                    bindBtn.image.color = new Color32(82, 105, 75, 255);

                rowIdx++;
                if (rowIdx >= 8)
                    break;
            }
        }

        private static void EnsureBuilt()
        {
            if (canvasObj != null)
                return;

            panelFont = Font.CreateDynamicFontFromOSFont(new[] { "Microsoft YaHei", "SimHei", "Arial" }, 15);
            canvasObj = new GameObject("AI1116_DearLink_ControlPanel", typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler), typeof(GraphicRaycaster));
            UnityEngine.Object.DontDestroyOnLoad(canvasObj);

            Canvas canvas = canvasObj.GetComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 1460;

            CanvasScaler scaler = canvasObj.GetComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);

            panelObj = new GameObject("Panel", typeof(RectTransform), typeof(Image));
            panelObj.transform.SetParent(canvasObj.transform, false);
            RectTransform rt = panelObj.GetComponent<RectTransform>();
            rt.anchorMin = new Vector2(1f, 1f);
            rt.anchorMax = new Vector2(1f, 1f);
            rt.pivot = new Vector2(1f, 1f);
            rt.anchoredPosition = new Vector2(-24f, -86f);
            rt.sizeDelta = new Vector2(444f, 435f);
            panelObj.GetComponent<Image>().color = new Color32(24, 27, 34, 238);

            CreateLabel(panelObj.transform, "DearLink 联动控制面板  (LeftCtrl + K)", 16f, -8f, 360f, 24f, 15, TextAnchor.MiddleLeft, new Color32(245, 222, 170, 255));
            CreateButton(panelObj.transform, "×", 404f, -8f, 28f, 22f, Hide);

            statusText = CreateLabel(panelObj.transform, "正在查询本机 Bridge 与 Spark 状态…", 16f, -36f, 412f, 42f, 13, TextAnchor.UpperLeft, Color.white);
            statusText.supportRichText = true;

            autoToggleBtn = CreateButton(panelObj.transform, "AI自主行动：● 开启", 16f, -84f, 198f, 26f, () =>
            {
                if (DearLinkPlugin.AutonomousBehaviorEntry != null)
                {
                    DearLinkPlugin.AutonomousBehaviorEntry.Value = !DearLinkPlugin.AutonomousBehaviorEntry.Value;
                    if (!DearLinkPlugin.AutonomousBehaviorEntry.Value)
                        PerceptionAndArbiter.ReleaseAllLeases(true);
                    UpdateButtonsUI();
                }
            });

            ttsToggleBtn = CreateButton(panelObj.transform, "Saya语音(TTS)：● 开启", 228f, -84f, 200f, 26f, ToggleTts);
            privacyBtn = CreateButton(panelObj.transform, "跨端记忆：含蓄浪漫摘要", 16f, -116f, 264f, 26f, CyclePrivacyMode);
            CreateButton(panelObj.transform, "释放全部AI租约", 288f, -116f, 140f, 26f, () =>
            {
                PerceptionAndArbiter.ReleaseAllLeases(true);
                MapUIContainer.AddNotify("[DearLink] 已释放所有 AI 租约，恢复纯原版行为树。");
                RebuildRosterRows();
            });

            CreateLabel(panelObj.transform, "岛上少女列表（点击「设为 Saya」可随时指定主角色）：", 16f, -150f, 412f, 22f, 13, TextAnchor.MiddleLeft, new Color32(180, 190, 210, 240));

            GameObject rosterObj = new GameObject("Roster", typeof(RectTransform));
            rosterObj.transform.SetParent(panelObj.transform, false);
            RectTransform rRt = rosterObj.GetComponent<RectTransform>();
            rRt.anchorMin = new Vector2(0f, 1f);
            rRt.anchorMax = new Vector2(0f, 1f);
            rRt.pivot = new Vector2(0f, 1f);
            rRt.anchoredPosition = new Vector2(14f, -176f);
            rRt.sizeDelta = new Vector2(416f, 244f);
            rosterContainer = rosterObj.transform;

            panelObj.SetActive(false);
        }

        private static Text CreateLabel(Transform parent, string content, float x, float y, float w, float h, int size, TextAnchor align, Color color)
        {
            GameObject go = new GameObject("Label", typeof(RectTransform), typeof(Text));
            go.transform.SetParent(parent, false);
            RectTransform rt = go.GetComponent<RectTransform>();
            rt.anchorMin = new Vector2(0f, 1f);
            rt.anchorMax = new Vector2(0f, 1f);
            rt.pivot = new Vector2(0f, 1f);
            rt.anchoredPosition = new Vector2(x, y);
            rt.sizeDelta = new Vector2(w, h);
            Text t = go.GetComponent<Text>();
            t.font = panelFont;
            t.fontSize = size;
            t.alignment = align;
            t.color = color;
            t.text = content;
            return t;
        }

        private static Button CreateButton(Transform parent, string label, float x, float y, float w, float h, UnityEngine.Events.UnityAction onClick)
        {
            GameObject go = new GameObject("Button", typeof(RectTransform), typeof(Image), typeof(Button));
            go.transform.SetParent(parent, false);
            RectTransform rt = go.GetComponent<RectTransform>();
            rt.anchorMin = new Vector2(0f, 1f);
            rt.anchorMax = new Vector2(0f, 1f);
            rt.pivot = new Vector2(0f, 1f);
            rt.anchoredPosition = new Vector2(x, y);
            rt.sizeDelta = new Vector2(w, h);
            Image img = go.GetComponent<Image>();
            img.color = new Color32(58, 64, 78, 255);

            Button btn = go.GetComponent<Button>();
            btn.targetGraphic = img;
            btn.onClick.AddListener(onClick);

            GameObject txtGo = new GameObject("Text", typeof(RectTransform), typeof(Text));
            txtGo.transform.SetParent(go.transform, false);
            RectTransform trt = txtGo.GetComponent<RectTransform>();
            trt.anchorMin = Vector2.zero;
            trt.anchorMax = Vector2.one;
            trt.offsetMin = new Vector2(4f, 2f);
            trt.offsetMax = new Vector2(-4f, -2f);
            Text t = txtGo.GetComponent<Text>();
            t.font = panelFont;
            t.fontSize = 13;
            t.alignment = TextAnchor.MiddleCenter;
            t.color = Color.white;
            t.text = label;
            return btn;
        }
    }
}
