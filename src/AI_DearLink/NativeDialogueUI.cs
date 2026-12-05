using System;
using System.Collections.Generic;
using AIChara;
using AIProject;
using AIProject.CaptionScript;
using AIProject.UI;
using HarmonyLib;
using Manager;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using Map = Manager.Map;

namespace DearLink.AI
{
    internal static class NativeDialogueUI
    {
        private static GameObject canvasObj;
        private static GameObject barPanel;
        private static GameObject hSubtitleBanner;
        private static Text hSubtitleText;
        private static InputField inputField;
        private static Button sendButton;
        private static Button closeButton;
        private static Text targetLabel;
        private static Text statusHintLabel;
        private static Font uiFont;

        private static AgentActor activeGirl;
        private static ChaControl activeCha;
        private static string activeDisplayName;
        private static int activeGirlKey = -1;
        private static string activeSceneMode = "island";

        private static bool waitingResponse;
        private static bool pttRecording;
        private static float autoHideCaptionAtUnscaled;
        private static bool openedCaptionOutsideComm;
        private static float hideHBannerAtUnscaled;

        private static int openedAtFrame = -100;
        private static int suppressEscUntilFrame = -100;
        private static float suppressEscUntilUnscaled = -100f;

        internal static bool IsInputFocused
        {
            get { return barPanel != null && barPanel.activeSelf && inputField != null && inputField.isFocused; }
        }

        internal static bool IsBarOpen
        {
            get { return barPanel != null && barPanel.activeSelf; }
        }

        internal static bool ShouldSuppressEscape
        {
            get
            {
                if (DearLinkPlugin.EnabledEntry == null || !DearLinkPlugin.EnabledEntry.Value)
                    return false;
                return IsBarOpen
                    || DearLinkPanel.IsOpen
                    || Time.frameCount <= suppressEscUntilFrame
                    || Time.unscaledTime <= suppressEscUntilUnscaled;
            }
        }

        internal static void MarkEscapeSuppressed()
        {
            suppressEscUntilFrame = Time.frameCount + 5;
            suppressEscUntilUnscaled = Time.unscaledTime + 0.24f;
        }

        internal static void Dispose()
        {
            if (canvasObj != null)
            {
                UnityEngine.Object.Destroy(canvasObj);
                canvasObj = null;
                barPanel = null;
                hSubtitleBanner = null;
                inputField = null;
                sendButton = null;
                closeButton = null;
            }
        }

        internal static bool HandleGuiEvent(Event ev)
        {
            if (!IsBarOpen || ev == null)
                return false;

            if (ev.type != UnityEngine.EventType.KeyDown)
                return false;

            if (ev.keyCode == KeyCode.Escape)
            {
                MarkEscapeSuppressed();
                CloseInputBar();
                ev.Use();
                return true;
            }

            bool isEnter = ev.keyCode == KeyCode.Return
                || ev.keyCode == KeyCode.KeypadEnter
                || ev.character == '\n'
                || ev.character == '\r';

            if (isEnter)
            {
                // Ignore the exact frame the bar was opened via Enter so opening never instantly submits.
                if (Time.frameCount <= openedAtFrame + 1)
                {
                    ev.Use();
                    return true;
                }

                // Do not prematurely send while Chinese/Japanese IME candidate composition is active.
                string imeComp = UnityEngine.Input.compositionString;
                if (!string.IsNullOrEmpty(imeComp))
                    return false;

                TrySubmitFromCurrentInput();
                ev.Use();
                return true;
            }

            return false;
        }

        internal static void TrySubmitFromCurrentInput()
        {
            if (!IsBarOpen || waitingResponse || inputField == null)
                return;

            string text = (inputField.text ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(text))
            {
                SubmitText(text);
            }
            else
            {
                // Keep focus inside the input box if user pressed Enter on empty text.
                FocusInputField();
            }
        }

        private static void FocusInputField()
        {
            if (inputField == null || !IsBarOpen)
                return;
            if (EventSystem.current != null && EventSystem.current.currentSelectedGameObject != inputField.gameObject)
                EventSystem.current.SetSelectedGameObject(inputField.gameObject);
            inputField.ActivateInputField();
        }

        internal static void Tick()
        {
            if (openedCaptionOutsideComm && Time.unscaledTime >= autoHideCaptionAtUnscaled)
            {
                openedCaptionOutsideComm = false;
                if (PerceptionAndArbiter.IsMapReady() && Map.Instance.Player.CommCompanion == null)
                    HideAmbientCaption();
            }

            if (hSubtitleBanner != null && hSubtitleBanner.activeSelf && Time.unscaledTime >= hideHBannerAtUnscaled)
            {
                hSubtitleBanner.SetActive(false);
            }

            if (!IsBarOpen)
                return;

            if (PerceptionAndArbiter.IsHSceneActive() && !HSceneLinkage.CanInteractInHScene)
            {
                CloseInputBar();
                return;
            }

            if (!PerceptionAndArbiter.IsMapReady() && !HSceneLinkage.CanInteractInHScene)
            {
                CloseInputBar();
                return;
            }

            if (UnityEngine.Input.GetKeyDown(KeyCode.Escape))
            {
                MarkEscapeSuppressed();
                CloseInputBar();
                return;
            }

            if (Time.frameCount > openedAtFrame + 1
                && (UnityEngine.Input.GetKeyDown(KeyCode.Return) || UnityEngine.Input.GetKeyDown(KeyCode.KeypadEnter))
                && string.IsNullOrEmpty(UnityEngine.Input.compositionString))
            {
                TrySubmitFromCurrentInput();
            }
        }

        internal static void OpenForNearestOrCompanion()
        {
            if (PerceptionAndArbiter.IsHSceneActive())
            {
                if (!HSceneLinkage.CanInteractInHScene)
                    return;
                ChaControl hGirl = HSceneLinkage.GetPrimaryFemale();
                if (hGirl != null)
                {
                    string hName = hGirl.fileParam != null ? hGirl.fileParam.fullname : "她";
                    OpenInputBarInternal(null, hGirl, hName, -1, "hscene");
                }
                return;
            }

            int key;
            AgentActor girl = PerceptionAndArbiter.ResolveTargetGirl(out key);
            if (girl == null)
            {
                MapUIContainer.AddNotify("附近 12 米内没有可交谈的少女。");
                return;
            }
            OpenInputBar(girl, key);
        }

        internal static void OpenInputBar(AgentActor girl, int girlKey)
        {
            if (girl == null)
                return;
            if (PerceptionAndArbiter.IsHSceneActive() && !HSceneLinkage.CanInteractInHScene)
                return;
            OpenInputBarInternal(girl, girl.ChaControl, girl.CharaName, girlKey, "island");
        }

        private static void OpenInputBarInternal(AgentActor girl, ChaControl cha, string name, int girlKey, string sceneMode)
        {
            EnsureCanvas();
            activeGirl = girl;
            activeCha = cha;
            activeDisplayName = name ?? "她";
            activeGirlKey = girlKey;
            activeSceneMode = sceneMode;
            openedAtFrame = Time.frameCount;

            targetLabel.text = (sceneMode == "hscene" ? "耳畔私语「" : "对「") + activeDisplayName + "」说：";
            statusHintLabel.text = "Enter 或点[发送]发出 ｜ Esc 关闭 ｜ 按住 V 语音";
            inputField.text = string.Empty;
            barPanel.SetActive(true);

            FocusInputField();

            if (girl != null)
                OrientGirlTowardPlayer(girl);
        }

        internal static void CloseInputBar()
        {
            if (barPanel != null)
                barPanel.SetActive(false);
            if (EventSystem.current != null && inputField != null && EventSystem.current.currentSelectedGameObject == inputField.gameObject)
                EventSystem.current.SetSelectedGameObject(null);
        }

        internal static void BeginPushToTalk()
        {
            if (pttRecording || waitingResponse || IsBarOpen)
                return;

            if (PerceptionAndArbiter.IsHSceneActive())
            {
                if (!HSceneLinkage.CanInteractInHScene)
                    return;
                ChaControl hGirl = HSceneLinkage.GetPrimaryFemale();
                if (hGirl == null)
                    return;
                activeGirl = null;
                activeCha = hGirl;
                activeDisplayName = hGirl.fileParam != null ? hGirl.fileParam.fullname : "她";
                activeGirlKey = -1;
                activeSceneMode = "hscene";
            }
            else
            {
                int key;
                AgentActor girl = PerceptionAndArbiter.ResolveTargetGirl(out key);
                if (girl == null)
                {
                    MapUIContainer.AddNotify("请先走近要交谈的少女再按 V 说话。");
                    return;
                }
                activeGirl = girl;
                activeCha = girl.ChaControl;
                activeDisplayName = girl.CharaName;
                activeGirlKey = key;
                activeSceneMode = "island";
                OrientGirlTowardPlayer(girl);
            }

            pttRecording = true;
            DisplayAppropriateCaption(activeDisplayName, "（正在倾听你的声音……松开 V 键发送）", true, activeSceneMode == "hscene");

            BridgeClient.StartPushToTalkAsync((ok, err) =>
            {
                if (!ok)
                {
                    pttRecording = false;
                    DisplayAppropriateCaption(activeDisplayName, "（语音录制未启动：" + err + "，请确认已运行启动桥接脚本）", false, activeSceneMode == "hscene");
                }
            });
        }

        internal static void EndPushToTalk()
        {
            if (!pttRecording)
                return;
            pttRecording = false;

            AgentActor girl = activeGirl;
            ChaControl cha = activeCha;
            string dispName = activeDisplayName;
            int girlKey = activeGirlKey;
            string mode = activeSceneMode;
            if (cha == null)
                return;

            waitingResponse = true;
            DisplayAppropriateCaption(dispName, "（正在识别语音并思考……）", true, mode == "hscene");
            string reqJson = PerceptionAndArbiter.BuildChatRequestJsonForCha(cha, girlKey, dispName, string.Empty, true, mode);
            BridgeClient.StopPushToTalkAndChatAsync(reqJson, reply =>
            {
                waitingResponse = false;
                AudioClip clip = BridgeClient.ConsumeAttachedClip();
                HandleReply(girl, cha, dispName, girlKey, mode, reply.RecognizedText, reply, clip);
            });
        }

        private static void SubmitText(string userText)
        {
            if (activeCha == null && activeGirl == null)
                return;

            AgentActor girl = activeGirl;
            ChaControl cha = activeCha != null ? activeCha : (girl != null ? girl.ChaControl : null);
            string dispName = activeDisplayName;
            int girlKey = activeGirlKey;
            string mode = activeSceneMode;

            waitingResponse = true;
            if (inputField != null)
                inputField.text = string.Empty;
            CloseInputBar();

            if (mode != "hscene")
                MapUIContainer.AddLog("你", userText, null);
            DisplayAppropriateCaption(dispName, "（…思考中…）", true, mode == "hscene");

            string reqJson = PerceptionAndArbiter.BuildChatRequestJsonForCha(cha, girlKey, dispName, userText, false, mode);
            BridgeClient.SendChatAsync(reqJson, reply =>
            {
                waitingResponse = false;
                AudioClip clip = BridgeClient.ConsumeAttachedClip();
                HandleReply(girl, cha, dispName, girlKey, mode, userText, reply, clip);
            });
        }

        private static void HandleReply(
            AgentActor girl,
            ChaControl cha,
            string dispName,
            int girlKey,
            string mode,
            string userUtterance,
            ChatReplyPayload reply,
            AudioClip voiceClip)
        {
            if (reply == null)
                return;

            if (!string.IsNullOrEmpty(reply.RecognizedText) && mode != "hscene")
                MapUIContainer.AddLog("你（语音）", reply.RecognizedText, null);

            if (!reply.Ok || string.IsNullOrEmpty(reply.ReplyText))
            {
                string err = string.IsNullOrEmpty(reply.Error) ? "未知错误" : reply.Error;
                DisplayAppropriateCaption(dispName, "（未收到回复：" + err + "。请确认 启动桥接_start_bridge.bat 已开启）", false, mode == "hscene");
                return;
            }

            string speaker = string.IsNullOrEmpty(reply.SpeakerName) ? dispName : reply.SpeakerName;
            string effectiveUserText = !string.IsNullOrEmpty(reply.RecognizedText) ? reply.RecognizedText : userUtterance;
            IslandEventJournal.RecordDialogueExchange(girl, speaker, effectiveUserText, reply.ReplyText, reply.Action);

            if (mode == "hscene")
            {
                ShowHSubtitleBanner(speaker, reply.ReplyText);
                if (cha != null)
                {
                    cha.ChangeHohoAkaRate(Mathf.Clamp01(Mathf.Max(0.45f, reply.Blush)));
                    if (voiceClip != null)
                        PlayVoiceWithLipSync(cha, voiceClip);
                }
                return;
            }

            PresentReply(girl, speaker, reply.ReplyText, reply.Emotion, reply.Blush, voiceClip, reply.Choices);
            if (!string.IsNullOrEmpty(reply.Action) && reply.Action != "none" && girl != null)
                PerceptionAndArbiter.ScheduleOrExecuteIntent(girl, girlKey, reply.Action, speaker, reply.ReplyText);
        }

        internal static void PresentReply(
            AgentActor girl,
            string speakerName,
            string replyText,
            string emotion,
            float blush,
            AudioClip voiceClip,
            List<string> choices)
        {
            ShowNativeCaption(speakerName, replyText, false);
            MapUIContainer.AddLog(speakerName, replyText, null);

            if (girl != null && girl.ChaControl != null)
            {
                ApplyExpressionAndBlush(girl.ChaControl, emotion, blush);
                OrientGirlTowardPlayer(girl);
                if (voiceClip != null)
                    PlayVoiceWithLipSync(girl.ChaControl, voiceClip);
            }

            if (choices != null && choices.Count > 0 && PerceptionAndArbiter.IsMapReady())
                PresentNativeChoices(girl, choices);
        }

        internal static void ShowAmbientCaptionAfterCommExit(string speakerName, string replyText)
        {
            ShowNativeCaption(speakerName, replyText, false);
        }

        private static void DisplayAppropriateCaption(string speakerName, string message, bool keepOpenLonger, bool isHScene)
        {
            if (isHScene)
                ShowHSubtitleBanner(speakerName, message);
            else
                ShowNativeCaption(speakerName, message, keepOpenLonger);
        }

        private static void ShowHSubtitleBanner(string speakerName, string message)
        {
            EnsureCanvas();
            hSubtitleText.text = "【" + speakerName + "】 " + message;
            hSubtitleBanner.SetActive(true);
            float secs = Mathf.Clamp(4.5f + (message != null ? message.Length * 0.14f : 3f), 5f, 15f);
            hideHBannerAtUnscaled = Time.unscaledTime + secs;
        }

        private static void ShowNativeCaption(string speakerName, string message, bool keepOpenLonger)
        {
            bool shownInNativeAdv = false;
            try
            {
                if (Singleton<Manager.ADV>.IsInstance() && Singleton<Manager.ADV>.Instance.Captions != null)
                {
                    Captions caps = Singleton<Manager.ADV>.Instance.Captions;
                    CaptionSystem cs = caps.CaptionSystem;
                    if (cs != null)
                    {
                        caps.CanvasGroupON();
                        cs.Visible = true;
                        cs.SetName(speakerName ?? string.Empty);
                        cs.SetText(message ?? string.Empty, false);
                        shownInNativeAdv = true;

                        bool inComm = PerceptionAndArbiter.IsMapReady() && Map.Instance.Player.CommCompanion != null;
                        if (!inComm)
                        {
                            openedCaptionOutsideComm = true;
                            float secs = keepOpenLonger ? 25f : Mathf.Clamp(4.5f + (message != null ? message.Length * 0.14f : 3f), 5.5f, 16f);
                            autoHideCaptionAtUnscaled = Time.unscaledTime + secs;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                DearLinkPlugin.Log.LogWarning("[DearLink] Native CaptionSystem fallback: " + ex.Message);
            }

            if (!shownInNativeAdv)
                MapUIContainer.AddNotify(speakerName + "：" + message);
        }

        private static void HideAmbientCaption()
        {
            try
            {
                if (Singleton<Manager.ADV>.IsInstance() && Singleton<Manager.ADV>.Instance.Captions != null)
                {
                    Captions caps = Singleton<Manager.ADV>.Instance.Captions;
                    if (caps.CaptionSystem != null)
                        caps.CaptionSystem.Clear();
                    caps.CanvasGroupOFF();
                }
            }
            catch
            {
            }
        }

        private static void PresentNativeChoices(AgentActor girl, List<string> choices)
        {
            try
            {
                if (MapUIContainer.ChoiceUI == null || choices == null || choices.Count == 0 || girl == null)
                    return;

                int key = -1;
                foreach (KeyValuePair<int, AgentActor> kv in Map.Instance.AgentTable)
                {
                    if (kv.Value == girl) { key = kv.Key; break; }
                }

                CommCommandList.CommandInfo[] infos = new CommCommandList.CommandInfo[choices.Count];
                for (int i = 0; i < choices.Count; i++)
                {
                    string choiceText = choices[i];
                    infos[i] = new CommCommandList.CommandInfo(choiceText, () => true, _ =>
                    {
                        MapUIContainer.SetActiveChoiceUI(false);
                        activeGirl = girl;
                        activeCha = girl.ChaControl;
                        activeDisplayName = girl.CharaName;
                        activeGirlKey = key;
                        activeSceneMode = "island";
                        SubmitText(choiceText);
                    });
                }
                MapUIContainer.RefreshChoices(0, infos);
                MapUIContainer.SetActiveChoiceUI(true, "回应");
            }
            catch
            {
            }
        }

        private static void PlayVoiceWithLipSync(ChaControl cha, AudioClip clip)
        {
            try
            {
                AudioSource src = cha.asVoice;
                if (src == null)
                    return;
                if (src.isPlaying)
                    src.Stop();
                src.spatialBlend = 0.65f;
                src.minDistance = 1.5f;
                src.maxDistance = 18f;
                src.clip = clip;
                src.Play();
            }
            catch (Exception ex)
            {
                DearLinkPlugin.Log.LogWarning("[DearLink] Voice playback warning: " + ex.Message);
            }
        }

        private static void ApplyExpressionAndBlush(ChaControl cha, string emotion, float blush)
        {
            try
            {
                cha.ChangeHohoAkaRate(Mathf.Clamp01(blush));
                switch (emotion ?? "neutral")
                {
                    case "happy":
                        cha.ChangeEyebrowPtn(1, true);
                        cha.ChangeEyesPtn(1, true);
                        cha.ChangeMouthPtn(1, true);
                        break;
                    case "shy":
                    case "tender":
                        cha.ChangeEyebrowPtn(2, true);
                        cha.ChangeEyesPtn(0, true);
                        cha.ChangeMouthPtn(1, true);
                        break;
                    case "sad":
                        cha.ChangeEyebrowPtn(3, true);
                        cha.ChangeEyesPtn(3, true);
                        cha.ChangeMouthPtn(4, true);
                        break;
                    case "angry":
                        cha.ChangeEyebrowPtn(4, true);
                        cha.ChangeEyesPtn(4, true);
                        cha.ChangeMouthPtn(3, true);
                        break;
                    case "surprised":
                        cha.ChangeEyebrowPtn(5, true);
                        cha.ChangeEyesPtn(5, true);
                        cha.ChangeMouthPtn(2, true);
                        break;
                    default:
                        cha.ChangeEyebrowPtn(0, true);
                        cha.ChangeEyesPtn(0, true);
                        cha.ChangeMouthPtn(0, true);
                        break;
                }
            }
            catch
            {
            }
        }

        private static void OrientGirlTowardPlayer(AgentActor girl)
        {
            try
            {
                if (girl == null || girl.ChaControl == null || !PerceptionAndArbiter.IsMapReady())
                    return;
                PlayerActor player = Map.Instance.Player;
                if (player == null || player.CameraControl == null || player.CameraControl.CameraComponent == null)
                    return;
                Transform cam = player.CameraControl.CameraComponent.transform;
                girl.ChaControl.ChangeLookEyesTarget(1, cam, 0.5f, 0f, 1f, 2f);
                girl.ChaControl.ChangeLookEyesPtn(1);
                girl.ChaControl.ChangeLookNeckTarget(1, cam, 0.5f, 0f, 1f, 0.8f);
                girl.ChaControl.ChangeLookNeckPtn(1, 1f);
            }
            catch
            {
            }
        }

        private static Button CreateBarButton(Transform parent, string objName, string label, Color32 bgColor, Vector2 rightOffset, Vector2 size, UnityEngine.Events.UnityAction onClick)
        {
            GameObject btnObj = new GameObject(objName, typeof(RectTransform), typeof(Image), typeof(Button));
            btnObj.transform.SetParent(parent, false);
            RectTransform rt = btnObj.GetComponent<RectTransform>();
            rt.anchorMin = new Vector2(1f, 0f);
            rt.anchorMax = new Vector2(1f, 0f);
            rt.pivot = new Vector2(1f, 0f);
            rt.anchoredPosition = rightOffset;
            rt.sizeDelta = size;
            Image img = btnObj.GetComponent<Image>();
            img.color = bgColor;

            GameObject txtObj = new GameObject("Label", typeof(RectTransform), typeof(Text));
            txtObj.transform.SetParent(btnObj.transform, false);
            RectTransform tRt = txtObj.GetComponent<RectTransform>();
            tRt.anchorMin = Vector2.zero;
            tRt.anchorMax = Vector2.one;
            tRt.offsetMin = Vector2.zero;
            tRt.offsetMax = Vector2.zero;
            Text t = txtObj.GetComponent<Text>();
            t.font = uiFont;
            t.fontSize = 15;
            t.color = Color.white;
            t.alignment = TextAnchor.MiddleCenter;
            t.text = label;

            Button btn = btnObj.GetComponent<Button>();
            btn.onClick.AddListener(onClick);
            return btn;
        }

        private static void EnsureCanvas()
        {
            if (canvasObj != null)
                return;

            uiFont = Font.CreateDynamicFontFromOSFont(new[] { "Microsoft YaHei", "SimHei", "Arial" }, 16);

            canvasObj = new GameObject("AI1116_DearLink_Canvas", typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler), typeof(GraphicRaycaster));
            UnityEngine.Object.DontDestroyOnLoad(canvasObj);
            Canvas canvas = canvasObj.GetComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 1450;

            CanvasScaler scaler = canvasObj.GetComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);

            hSubtitleBanner = new GameObject("HWhisperBanner", typeof(RectTransform), typeof(Image));
            hSubtitleBanner.transform.SetParent(canvasObj.transform, false);
            RectTransform hbRt = hSubtitleBanner.GetComponent<RectTransform>();
            hbRt.anchorMin = new Vector2(0.5f, 0f);
            hbRt.anchorMax = new Vector2(0.5f, 0f);
            hbRt.pivot = new Vector2(0.5f, 0f);
            hbRt.anchoredPosition = new Vector2(0f, 62f);
            hbRt.sizeDelta = new Vector2(960f, 52f);
            Image hbImg = hSubtitleBanner.GetComponent<Image>();
            hbImg.color = new Color32(18, 16, 24, 195);
            hbImg.raycastTarget = false;

            GameObject hbTxtObj = new GameObject("HWhisperText", typeof(RectTransform), typeof(Text));
            hbTxtObj.transform.SetParent(hSubtitleBanner.transform, false);
            RectTransform hbtRt = hbTxtObj.GetComponent<RectTransform>();
            hbtRt.anchorMin = Vector2.zero;
            hbtRt.anchorMax = Vector2.one;
            hbtRt.offsetMin = new Vector2(18f, 4f);
            hbtRt.offsetMax = new Vector2(-18f, -4f);
            hSubtitleText = hbTxtObj.GetComponent<Text>();
            hSubtitleText.font = uiFont;
            hSubtitleText.fontSize = 19;
            hSubtitleText.color = new Color32(255, 224, 242, 255);
            hSubtitleText.alignment = TextAnchor.MiddleCenter;
            hSubtitleText.raycastTarget = false;
            hSubtitleBanner.SetActive(false);

            barPanel = new GameObject("InputBarPanel", typeof(RectTransform), typeof(Image));
            barPanel.transform.SetParent(canvasObj.transform, false);
            RectTransform panelRt = barPanel.GetComponent<RectTransform>();
            panelRt.anchorMin = new Vector2(0.5f, 0f);
            panelRt.anchorMax = new Vector2(0.5f, 0f);
            panelRt.pivot = new Vector2(0.5f, 0f);
            panelRt.anchoredPosition = new Vector2(0f, 235f);
            panelRt.sizeDelta = new Vector2(860f, 78f);
            Image bg = barPanel.GetComponent<Image>();
            bg.color = new Color32(22, 24, 30, 232);

            GameObject headerObj = new GameObject("TargetLabel", typeof(RectTransform), typeof(Text));
            headerObj.transform.SetParent(barPanel.transform, false);
            RectTransform hRt = headerObj.GetComponent<RectTransform>();
            hRt.anchorMin = new Vector2(0f, 1f);
            hRt.anchorMax = new Vector2(0.50f, 1f);
            hRt.pivot = new Vector2(0f, 1f);
            hRt.anchoredPosition = new Vector2(16f, -6f);
            hRt.sizeDelta = new Vector2(0f, 22f);
            targetLabel = headerObj.GetComponent<Text>();
            targetLabel.font = uiFont;
            targetLabel.fontSize = 15;
            targetLabel.color = new Color32(240, 215, 165, 255);
            targetLabel.alignment = TextAnchor.MiddleLeft;

            GameObject hintObj = new GameObject("StatusHint", typeof(RectTransform), typeof(Text));
            hintObj.transform.SetParent(barPanel.transform, false);
            RectTransform sRt = hintObj.GetComponent<RectTransform>();
            sRt.anchorMin = new Vector2(0.50f, 1f);
            sRt.anchorMax = new Vector2(1f, 1f);
            sRt.pivot = new Vector2(1f, 1f);
            sRt.anchoredPosition = new Vector2(-16f, -6f);
            sRt.sizeDelta = new Vector2(0f, 22f);
            statusHintLabel = hintObj.GetComponent<Text>();
            statusHintLabel.font = uiFont;
            statusHintLabel.fontSize = 13;
            statusHintLabel.color = new Color32(180, 188, 200, 220);
            statusHintLabel.alignment = TextAnchor.MiddleRight;

            GameObject inputBox = new GameObject("DearInputField", typeof(RectTransform), typeof(Image), typeof(InputField));
            inputBox.transform.SetParent(barPanel.transform, false);
            RectTransform iRt = inputBox.GetComponent<RectTransform>();
            iRt.anchorMin = new Vector2(0f, 0f);
            iRt.anchorMax = new Vector2(1f, 0f);
            iRt.pivot = new Vector2(0f, 0f);
            iRt.anchoredPosition = new Vector2(16f, 8f);
            iRt.sizeDelta = new Vector2(-156f, 36f);
            Image iBg = inputBox.GetComponent<Image>();
            iBg.color = new Color32(38, 42, 52, 255);

            GameObject textObj = new GameObject("Text", typeof(RectTransform), typeof(Text));
            textObj.transform.SetParent(inputBox.transform, false);
            RectTransform tRt = textObj.GetComponent<RectTransform>();
            tRt.anchorMin = Vector2.zero;
            tRt.anchorMax = Vector2.one;
            tRt.offsetMin = new Vector2(12f, 4f);
            tRt.offsetMax = new Vector2(-12f, -4f);
            Text txt = textObj.GetComponent<Text>();
            txt.font = uiFont;
            txt.fontSize = 17;
            txt.color = Color.white;
            txt.alignment = TextAnchor.MiddleLeft;
            txt.supportRichText = false;

            GameObject phObj = new GameObject("Placeholder", typeof(RectTransform), typeof(Text));
            phObj.transform.SetParent(inputBox.transform, false);
            RectTransform pRt = phObj.GetComponent<RectTransform>();
            pRt.anchorMin = Vector2.zero;
            pRt.anchorMax = Vector2.one;
            pRt.offsetMin = new Vector2(12f, 4f);
            pRt.offsetMax = new Vector2(-12f, -4f);
            Text ph = phObj.GetComponent<Text>();
            ph.font = uiFont;
            ph.fontSize = 16;
            ph.fontStyle = FontStyle.Italic;
            ph.color = new Color32(140, 145, 160, 180);
            ph.alignment = TextAnchor.MiddleLeft;
            ph.text = "输入想对她说的话，按 Enter 或点击右侧[发送]…";

            inputField = inputBox.GetComponent<InputField>();
            inputField.textComponent = txt;
            inputField.placeholder = ph;
            inputField.lineType = InputField.LineType.SingleLine;

            sendButton = CreateBarButton(
                barPanel.transform,
                "SendButton",
                "发送",
                new Color32(58, 122, 185, 255),
                new Vector2(-56f, 8f),
                new Vector2(76f, 36f),
                () => TrySubmitFromCurrentInput());

            closeButton = CreateBarButton(
                barPanel.transform,
                "CloseButton",
                "×",
                new Color32(72, 62, 68, 255),
                new Vector2(-14f, 8f),
                new Vector2(36f, 36f),
                () =>
                {
                    MarkEscapeSuppressed();
                    CloseInputBar();
                });

            barPanel.SetActive(false);
        }

        internal static void InjectCommMenuOption(ref CommCommandList.CommandInfo[] options)
        {
            if (options == null || options.Length == 0 || !PerceptionAndArbiter.IsMapReady())
                return;
            if (PerceptionAndArbiter.IsHSceneActive())
                return;

            AgentActor companion = Map.Instance.Player.CommCompanion as AgentActor;
            if (companion == null)
                return;

            for (int i = 0; i < options.Length; i++)
            {
                if (options[i] != null && options[i].Name == "自由交谈")
                    return;
            }

            int key = -1;
            foreach (KeyValuePair<int, AgentActor> kv in Map.Instance.AgentTable)
            {
                if (kv.Value == companion) { key = kv.Key; break; }
            }

            CommCommandList.CommandInfo dearItem = new CommCommandList.CommandInfo(
                "自由交谈",
                () => true,
                _ => OpenInputBar(companion, key));

            CommCommandList.CommandInfo[] expanded = new CommCommandList.CommandInfo[options.Length + 1];
            expanded[0] = dearItem;
            Array.Copy(options, 0, expanded, 1, options.Length);
            options = expanded;
        }
    }

    [HarmonyPatch(typeof(MapUIContainer), "RefreshCommands")]
    internal static class CommMenuInjectPatch
    {
        private static void Prefix(ref CommCommandList.CommandInfo[] options)
        {
            if (DearLinkPlugin.EnabledEntry != null && DearLinkPlugin.EnabledEntry.Value)
                NativeDialogueUI.InjectCommMenuOption(ref options);
        }
    }

    [HarmonyPatch(typeof(AIProject.GameUtil), "GameEnd", new Type[] { typeof(bool) })]
    internal static class BlockGameEndOnEscapePatch
    {
        private static bool Prefix()
        {
            return !NativeDialogueUI.ShouldSuppressEscape;
        }
    }

    [HarmonyPatch(typeof(Manager.Scene), "GameEnd", new Type[] { typeof(bool) })]
    internal static class BlockSceneGameEndOnEscapePatch
    {
        private static bool Prefix()
        {
            return !NativeDialogueUI.ShouldSuppressEscape;
        }
    }

    [HarmonyPatch(typeof(MapUIContainer), "SwitchSystemMenu")]
    internal static class BlockSwitchSystemMenuOnEscapePatch
    {
        private static bool Prefix()
        {
            return !NativeDialogueUI.ShouldSuppressEscape;
        }
    }

    [HarmonyPatch(typeof(Manager.Input), "IsPressedCancel")]
    internal static class BlockInputCancelOnEscapePatch
    {
        private static bool Prefix(ref bool __result)
        {
            if (NativeDialogueUI.ShouldSuppressEscape)
            {
                __result = false;
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(Manager.Input), "IsPressedKey", new Type[] { typeof(KeyCode) })]
    internal static class BlockInputEscapeKeyPatch
    {
        private static bool Prefix(KeyCode key, ref bool __result)
        {
            if (key == KeyCode.Escape && NativeDialogueUI.ShouldSuppressEscape)
            {
                __result = false;
                return false;
            }
            return true;
        }
    }
}
