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
    /// In-Game DearLink Control Panel v3.0 (LeftCtrl + K):
    /// - Shows Spark/Bridge/Voice status & current Active Focus Girl vs Saya Avatar
    /// - Toggles: AI Autonomous Agency, Saya TTS Voice, Native CV Mute Balance,
    ///   Soft Courtesy Non-Interference Mode, and **Model Auto-Switch Active Girl**!
    /// - Roster: 1-click `[设为Saya]` (binds Saya soul + KB + voice) AND `[主控此人]` (switches spotlight focus).
    /// </summary>
    internal static class DearLinkPanel
    {
        private static GameObject canvasObj;
        private static GameObject panelObj;
        private static Text statusText;
        private static Button autoToggleBtn;
        private static Button ttsToggleBtn;
        private static Button modelSwitchBtn;
        private static Button courtesyBtn;
        private static Button privacyBtn;
        private static Button statFeedbackBtn;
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

            // Keep cursor unlocked & clickable even when `AI_PovX` first-person camera mode is active
            if (!Cursor.visible || Cursor.lockState != CursorLockMode.None)
            {
                Cursor.visible = true;
                Cursor.lockState = CursorLockMode.None;
            }

            if (Time.unscaledTime >= nextRefreshUnscaled)
            {
                nextRefreshUnscaled = Time.unscaledTime + 3.0f;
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
                statusText.text = "桥接状态：<color=#ffaa77>本机 Bridge 未连接</color>（插件正在后台自动拉起，或点击下方[重连桥接]）";
                return;
            }
            string sparkPart = latestStatus.SparkOnline
                ? "<color=#88ee99>DGX Spark 在线</color>"
                : "<color=#ffd27f>离线回退模式</color>";
            string focusName = PerceptionAndArbiter.GetActiveControlledGirlName();
            string locPart = PerceptionAndArbiter.GetActiveGirlLocationShort();
            string voicePart = (latestStatus.AsrOnline ? "ASR:就绪 " : "") + (latestStatus.TtsOnline ? "TTS:就绪(防重叠)" : "TTS:未启");
            statusText.text = string.Format(
                "桥接 v{0}：{1} ｜ Saya：{2} ｜ 主控：<color=#9ad8ff>{3}</color>\n{4} ｜ 场所：{5} ｜ 待传记忆：{6}",
                string.IsNullOrEmpty(latestStatus.BridgeVersion) ? "5.0" : latestStatus.BridgeVersion,
                sparkPart, latestStatus.MainSayaName, focusName, voicePart, locPart, latestStatus.OutboxPending);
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
            if (modelSwitchBtn != null)
            {
                bool sw = DearLinkPlugin.AllowModelSwitchFocusEntry != null && DearLinkPlugin.AllowModelSwitchFocusEntry.Value;
                modelSwitchBtn.GetComponentInChildren<Text>().text = sw ? "模型自切主控角色：● 允许" : "模型自切主控角色：○ 锁定用户指定";
                modelSwitchBtn.image.color = sw ? new Color32(62, 108, 86, 255) : new Color32(58, 64, 78, 255);
            }
            if (courtesyBtn != null)
            {
                bool ct = DearLinkPlugin.SoftCourtesyOtherGirlsEntry == null || DearLinkPlugin.SoftCourtesyOtherGirlsEntry.Value;
                courtesyBtn.GetComponentInChildren<Text>().text = ct ? "其余角色礼让防打扰：● 开启" : "其余角色礼让防打扰：○ 关闭";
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
            if (statFeedbackBtn != null)
            {
                bool fb = DearLinkPlugin.EnableGameplayStatFeedbackEntry == null || DearLinkPlugin.EnableGameplayStatFeedbackEntry.Value;
                statFeedbackBtn.GetComponentInChildren<Text>().text = fb ? "对话养成闭环：● 开启" : "对话养成闭环：○ 关闭";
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
                CreateLabel(rosterContainer, "（进入海岛地图后此处将列出全部在场少女）", 0f, -6f, 440f, 26f, 13, TextAnchor.MiddleCenter, new Color32(170, 175, 190, 220));
                return;
            }

            int focusKey = PerceptionAndArbiter.GetActiveControlledActorKey();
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
                bool isFocus = key == focusKey;
                string lease = PerceptionAndArbiter.GetActiveLeaseSummary(key);
                string act = string.IsNullOrEmpty(lease) ? PerceptionAndArbiter.DescribeActivity(girl) : ("AI:" + lease);

                float y = -rowIdx * 30f;
                string badge = isSaya && isFocus ? "★[Saya/主控] "
                    : isSaya ? "★[Saya] "
                    : isFocus ? "◆[当前主控] "
                    : "[礼让] ";
                Color textCol = isFocus
                    ? new Color32(155, 225, 255, 255)
                    : (isSaya ? new Color32(255, 220, 140, 255) : new Color32(220, 224, 232, 240));
                CreateLabel(rosterContainer, badge + fullName + " — " + act, 4f, y, 276f, 26f, 12, TextAnchor.MiddleLeft, textCol);

                Button focusBtn = CreateButton(rosterContainer, isFocus ? "主控中" : "设为主控", 284f, y - 2f, 76f, 24f, () =>
                {
                    PerceptionAndArbiter.SetActiveControlledActor(key, "面板手动指定");
                    UpdateStatusHeader();
                    RebuildRosterRows();
                });
                if (isFocus)
                    focusBtn.image.color = new Color32(52, 102, 138, 255);

                Button bindBtn = CreateButton(rosterContainer, isSaya ? "Saya本尊" : "设为Saya", 366f, y - 2f, 82f, 24f, () =>
                {
                    BridgeClient.BindMainSayaAsync(fullName, dataId, cardFile, (ok, boundName) =>
                    {
                        if (ok)
                        {
                            latestStatus.MainSayaName = boundName;
                            PerceptionAndArbiter.SetActiveControlledActor(key, "绑定为 Saya 本尊");
                            MapUIContainer.AddNotify("[DearLink] 已将「" + boundName + "」设为 Saya 本尊并切为主控角色。");
                            RefreshNow();
                        }
                        else
                        {
                            MapUIContainer.AddNotify("[DearLink] 绑定未成功，请确认本机桥接已启动。");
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
            rt.anchoredPosition = new Vector2(-24f, -76f);
            rt.sizeDelta = new Vector2(480f, 508f);
            panelObj.GetComponent<Image>().color = new Color32(24, 27, 34, 240);

            CreateLabel(panelObj.transform, "DearLink v5.0 联动与主控角色面板  (Ctrl+K 或 F8)", 16f, -8f, 412f, 24f, 15, TextAnchor.MiddleLeft, new Color32(245, 222, 170, 255));
            CreateButton(panelObj.transform, "×", 438f, -8f, 28f, 22f, () =>
            {
                NativeDialogueUI.MarkEscapeSuppressed();
                Hide();
            });

            statusText = CreateLabel(panelObj.transform, "正在查询本机 Bridge 与 Spark 状态…", 16f, -36f, 448f, 42f, 13, TextAnchor.UpperLeft, Color.white);
            statusText.supportRichText = true;

            autoToggleBtn = CreateButton(panelObj.transform, "AI自主行动：● 开启", 16f, -84f, 218f, 26f, () =>
            {
                if (DearLinkPlugin.AutonomousBehaviorEntry != null)
                {
                    DearLinkPlugin.AutonomousBehaviorEntry.Value = !DearLinkPlugin.AutonomousBehaviorEntry.Value;
                    if (!DearLinkPlugin.AutonomousBehaviorEntry.Value)
                        PerceptionAndArbiter.ReleaseAllLeases(true);
                    UpdateButtonsUI();
                }
            });

            ttsToggleBtn = CreateButton(panelObj.transform, "Saya语音(TTS)：● 开启", 246f, -84f, 218f, 26f, ToggleTts);

            modelSwitchBtn = CreateButton(panelObj.transform, "模型自切主控角色：○ 锁定用户指定", 16f, -116f, 236f, 26f, () =>
            {
                if (DearLinkPlugin.AllowModelSwitchFocusEntry != null)
                {
                    DearLinkPlugin.AllowModelSwitchFocusEntry.Value = !DearLinkPlugin.AllowModelSwitchFocusEntry.Value;
                    UpdateButtonsUI();
                }
            });

            courtesyBtn = CreateButton(panelObj.transform, "其余角色礼让防打扰：● 开启", 260f, -116f, 204f, 26f, () =>
            {
                if (DearLinkPlugin.SoftCourtesyOtherGirlsEntry != null)
                {
                    DearLinkPlugin.SoftCourtesyOtherGirlsEntry.Value = !DearLinkPlugin.SoftCourtesyOtherGirlsEntry.Value;
                    UpdateButtonsUI();
                }
            });

            privacyBtn = CreateButton(panelObj.transform, "跨端记忆：含蓄浪漫摘要", 16f, -148f, 218f, 26f, CyclePrivacyMode);
            statFeedbackBtn = CreateButton(panelObj.transform, "对话养成闭环：● 开启", 246f, -148f, 218f, 26f, () =>
            {
                if (DearLinkPlugin.EnableGameplayStatFeedbackEntry != null)
                {
                    DearLinkPlugin.EnableGameplayStatFeedbackEntry.Value = !DearLinkPlugin.EnableGameplayStatFeedbackEntry.Value;
                    UpdateButtonsUI();
                }
            });

            CreateButton(panelObj.transform, "一键重连/重启桥接", 16f, -180f, 218f, 26f, () =>
            {
                if (statusText != null)
                    statusText.text = "正在后台静默拉起/热重启本机 Bridge v5.0…";
                BridgeClient.EnsureBridgeOnlineAsync(true, snap =>
                {
                    latestStatus = snap ?? new BridgeStatusSnapshot();
                    UpdateStatusHeader();
                    UpdateButtonsUI();
                    MapUIContainer.AddNotify(latestStatus.BridgeOnline
                        ? "[DearLink] 本机桥接已就绪 (v" + latestStatus.BridgeVersion + ")"
                        : "[DearLink] 本机桥接未能启动，请检查 Python 环境。");
                });
            });

            CreateButton(panelObj.transform, "急停释放AI租约", 246f, -180f, 218f, 26f, () =>
            {
                PerceptionAndArbiter.ReleaseAllLeases(true);
                MapUIContainer.AddNotify("[DearLink] 已释放所有 AI 租约，恢复纯原版行为树。");
                RebuildRosterRows();
            });

            CreateLabel(panelObj.transform, "在场少女（单主控模式：其余少女自动处于轻微控制/礼让防打扰模式）：", 16f, -214f, 448f, 22f, 12, TextAnchor.MiddleLeft, new Color32(180, 190, 210, 240));

            GameObject rosterObj = new GameObject("Roster", typeof(RectTransform));
            rosterObj.transform.SetParent(panelObj.transform, false);
            RectTransform rRt = rosterObj.GetComponent<RectTransform>();
            rRt.anchorMin = new Vector2(0f, 1f);
            rRt.anchorMax = new Vector2(0f, 1f);
            rRt.pivot = new Vector2(0f, 1f);
            rRt.anchoredPosition = new Vector2(14f, -240f);
            rRt.sizeDelta = new Vector2(452f, 250f);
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
            trt.offsetMin = Vector2.zero;
            trt.offsetMax = Vector2.zero;
            Text t = txtGo.GetComponent<Text>();
            t.font = panelFont;
            t.fontSize = 12;
            t.alignment = TextAnchor.MiddleCenter;
            t.color = Color.white;
            t.text = label;
            return btn;
        }
    }
}
