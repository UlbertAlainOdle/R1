using System;
using System.Collections.Generic;
using System.Reflection;
using AIChara;
using AIProject;
using AIProject.CaptionScript;
using AIProject.Scene;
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
        private static GameObject hotkeyShieldObj;
        private static GameObject quickChipsContainer;
        private static GameObject hSubtitleBanner;
        private static Text hSubtitleText;
        private static InputField inputField;
        private static Button sendButton;
        private static Button closeButton;
        private static Text targetLabel;
        private static Text statusHintLabel;
        private static Font uiFont;
        private static readonly List<string> LatestDynamicChoices = new List<string>();
        private static int releaseHotkeyShieldAtFrame = -100;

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
        private static int suppressGameKeysUntilFrame = -100;
        private static float lastDialogueActivityUnscaled = -999f;

        // Cursor & third-party first-person camera (`AI_PovX.dll`) sync while UI input lock is active
        private static bool wasInputLockActive;
        private static bool povXChecked;
        private static FieldInfo povXShowCursorField;
        private static bool savedPovXShowCursor;

        internal static bool IsInputLockActive
        {
            get
            {
                if (DearLinkPlugin.EnabledEntry == null || !DearLinkPlugin.EnabledEntry.Value)
                    return false;
                return IsBarOpen || DearLinkPanel.IsOpen || Time.frameCount <= suppressGameKeysUntilFrame;
            }
        }

        internal static bool ShouldUnlockCursor
        {
            get
            {
                if (DearLinkPlugin.EnabledEntry == null || !DearLinkPlugin.EnabledEntry.Value)
                    return false;
                return IsBarOpen || DearLinkPanel.IsOpen;
            }
        }

        internal static float LastDialogueActivityUnscaled
        {
            get { return lastDialogueActivityUnscaled; }
        }

        internal static bool IsWaitingOrSpeaking
        {
            get { return waitingResponse || pttRecording; }
        }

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

        internal static void TouchDialogueActivity()
        {
            lastDialogueActivityUnscaled = Time.unscaledTime;
        }

        internal static void Dispose()
        {
            if (canvasObj != null)
            {
                UnityEngine.Object.Destroy(canvasObj);
                canvasObj = null;
                barPanel = null;
                hotkeyShieldObj = null;
                quickChipsContainer = null;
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
                AgentActor closingGirl = activeGirl;
                MarkEscapeSuppressed();
                CloseInputBar();
                if (closingGirl != null && PerceptionAndArbiter.HasActivePromptedInviteFor(closingGirl))
                    PerceptionAndArbiter.ConfirmPendingFaceToFaceInvite(false, string.Empty);
                ev.Use();
                return true;
            }

            bool isEnter = ev.keyCode == KeyCode.Return
                || ev.keyCode == KeyCode.KeypadEnter
                || ev.character == '\n'
                || ev.character == '\r';

            if (isEnter)
            {
                if (Time.frameCount <= openedAtFrame + 1)
                {
                    ev.Use();
                    return true;
                }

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

        private static void SyncCursorAndPovXState()
        {
            bool unlockNow = ShouldUnlockCursor;
            if (!povXChecked)
            {
                povXChecked = true;
                try
                {
                    Type povCtrl = AccessTools.TypeByName("AI_PovX.Controller");
                    if (povCtrl != null)
                        povXShowCursorField = AccessTools.Field(povCtrl, "showCursor");
                }
                catch
                {
                }
            }

            if (unlockNow && !wasInputLockActive)
            {
                wasInputLockActive = true;
                if (povXShowCursorField != null)
                {
                    try
                    {
                        savedPovXShowCursor = (bool)povXShowCursorField.GetValue(null);
                        povXShowCursorField.SetValue(null, true);
                    }
                    catch
                    {
                    }
                }
                Cursor.lockState = CursorLockMode.None;
                Cursor.visible = true;
            }
            else if (unlockNow)
            {
                if (povXShowCursorField != null)
                {
                    try { povXShowCursorField.SetValue(null, true); } catch { }
                }
                if (Cursor.lockState != CursorLockMode.None)
                    Cursor.lockState = CursorLockMode.None;
                if (!Cursor.visible)
                    Cursor.visible = true;
            }
            else if (wasInputLockActive)
            {
                wasInputLockActive = false;
                if (povXShowCursorField != null)
                {
                    try { povXShowCursorField.SetValue(null, savedPovXShowCursor); } catch { }
                }
            }
        }

        internal static void EnforceCursorInLateUpdate()
        {
            SyncCursorAndPovXState();
        }

        internal static void Tick()
        {
            SyncCursorAndPovXState();

            if (releaseHotkeyShieldAtFrame > 0 && Time.frameCount > releaseHotkeyShieldAtFrame)
            {
                releaseHotkeyShieldAtFrame = -100;
                if (!IsBarOpen && EventSystem.current != null && hotkeyShieldObj != null
                    && EventSystem.current.currentSelectedGameObject == hotkeyShieldObj)
                {
                    EventSystem.current.SetSelectedGameObject(null);
                }
            }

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

            // Keep `InputField` selected ONLY when nothing else (like a QuickChip or Send/Close button)
            // is actively clicked/selected, so mouse clicks on chips above the bar work on the first click!
            if (inputField != null
                && EventSystem.current != null
                && EventSystem.current.currentSelectedGameObject == null
                && !UnityEngine.Input.GetMouseButton(0)
                && !UnityEngine.Input.GetMouseButton(1))
            {
                FocusInputField();
            }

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

            // Auto-close input bar if communication ended while activeSceneMode was opened from comm
            if (activeSceneMode == "island" && activeGirl != null && activeGirl.IsAdvEvent)
            {
                CloseInputBar();
                return;
            }

            if (UnityEngine.Input.GetKeyDown(KeyCode.Escape))
            {
                AgentActor closingGirl = activeGirl;
                MarkEscapeSuppressed();
                CloseInputBar();
                if (closingGirl != null && PerceptionAndArbiter.HasActivePromptedInviteFor(closingGirl))
                    PerceptionAndArbiter.ConfirmPendingFaceToFaceInvite(false, string.Empty);
                return;
            }

            if (Time.frameCount > openedAtFrame + 1
                && (UnityEngine.Input.GetKeyDown(KeyCode.Return) || UnityEngine.Input.GetKeyDown(KeyCode.KeypadEnter))
                && string.IsNullOrEmpty(UnityEngine.Input.compositionString))
            {
                TrySubmitFromCurrentInput();
            }
        }

        /// <summary>
        /// Automatically invoked when the player touches/contacts a girl (`StartCommunication` /
        /// `StartDateCommunication` or close encounter): opens the dialogue bar immediately and lets
        /// the AI greet first based on current time/distance/recent player actions!
        /// </summary>
        internal static void OnContactStarted(AgentActor girl)
        {
            if (girl == null || PerceptionAndArbiter.IsHSceneActive())
                return;

            int key = PerceptionAndArbiter.FindActorKey(girl);
            PerceptionAndArbiter.NotifyUserContactWithGirl(girl, key);

            if (DearLinkPlugin.AutoOpenOnContactEntry == null || DearLinkPlugin.AutoOpenOnContactEntry.Value)
            {
                OpenInputBar(girl, key);
            }

            // Let AI proactively greet on contact if we haven't just spoken moments ago!
            // If a special witnessed/afterglow/completed-activity hook is waiting, consume it immediately!
            if (!waitingResponse && (Time.unscaledTime - lastDialogueActivityUnscaled) >= 20f)
            {
                SpecialTopicHook hook = IslandEventJournal.TryConsumeSpecialProactiveTopic(girl.CharaName);
                if (hook != null)
                {
                    TriggerProactiveMessage(girl, key, "special_" + hook.TriggerKind, hook.PromptHint);
                }
                else
                {
                    TriggerProactiveMessage(girl, key, "contact_greeting", "博士刚刚走近并与你接触开启面对面交流，请结合你们之前发生过的事或当下情境自然开口，不要只机械复读天气或饥饿");
                }
            }
        }

        internal static void TriggerProactiveMessage(AgentActor girl, int girlKey, string triggerKind, string reasonHint)
        {
            if (girl == null || girl.ChaControl == null || waitingResponse || pttRecording || PerceptionAndArbiter.IsHSceneActive())
                return;

            PerceptionAndArbiter.NotifyUserSpoke();
            TouchDialogueActivity();
            waitingResponse = true;

            ChaControl cha = girl.ChaControl;
            string dispName = girl.CharaName ?? "她";
            string promptTag = "[PROACTIVE:" + triggerKind + "] " + (reasonHint ?? string.Empty);
            string reqJson = PerceptionAndArbiter.BuildChatRequestJsonForCha(cha, girlKey, dispName, promptTag, false, "island");

            BridgeClient.SendChatAsync(reqJson, reply =>
            {
                waitingResponse = false;
                AudioClip clip = BridgeClient.ConsumeAttachedClip();
                if (reply == null || !reply.Ok || string.IsNullOrEmpty(reply.ReplyText))
                    return;
                TouchDialogueActivity();
                string speaker = string.IsNullOrEmpty(reply.SpeakerName) ? dispName : reply.SpeakerName;
                if (!string.IsNullOrEmpty(reply.Action) && reply.Action.StartsWith("invite_", StringComparison.Ordinal))
                {
                    PerceptionAndArbiter.BeginProactiveFaceToFaceInvite(
                        girl,
                        girlKey,
                        reply.Action,
                        speaker,
                        reply.ReplyText,
                        reply.Emotion,
                        reply.Blush,
                        clip,
                        reply.Choices);
                    return;
                }

                IslandEventJournal.RecordDialogueExchange(girl, speaker, string.Empty, reply.ReplyText, reply.Action);
                PerceptionAndArbiter.ApplyConversationalGameplayFeedback(girl, reply.Emotion, reply.Blush, reply.Action, false);
                PresentReply(girl, speaker, reply.ReplyText, reply.Emotion, reply.Blush, clip, reply.Choices);
                if (!string.IsNullOrEmpty(reply.Action) && reply.Action != "none")
                    PerceptionAndArbiter.ScheduleOrExecuteIntent(girl, girlKey, reply.Action, speaker, reply.ReplyText, false);
            });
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

            bool hasPendingInvite = sceneMode == "island" && girl != null && PerceptionAndArbiter.HasActivePromptedInviteFor(girl);
            if (hasPendingInvite)
            {
                string inviteDesc = PerceptionAndArbiter.GetActivePromptedInviteDesc(girl);
                targetLabel.text = "「" + activeDisplayName + "」走到你面前邀请（" + inviteDesc + "）：";
                statusHintLabel.text = "点上方 [✅ 好呀，带我去吧！] 自动跟随前往 ｜ 或直接打字回应 ｜ Esc 婉拒";
            }
            else
            {
                targetLabel.text = (sceneMode == "hscene" ? "耳畔私语「" : "对「") + activeDisplayName + "」说：";
                statusHintLabel.text = "Enter 或点[发送]发出 ｜ 上方快捷词一键互动 ｜ 按住 V 语音 ｜ Esc 关闭";
            }
            if (!barPanel.activeSelf)
                inputField.text = string.Empty;
            barPanel.SetActive(true);
            RefreshQuickActionChips(girl, sceneMode, LatestDynamicChoices);

            FocusInputField();

            if (girl != null)
                OrientGirlTowardPlayer(girl);
        }

        internal static void OpenPendingInvitePrompt(AgentActor girl, int girlKey)
        {
            if (girl == null || PerceptionAndArbiter.IsHSceneActive())
                return;
            OpenInputBarInternal(girl, girl.ChaControl, girl.CharaName, girlKey, "island");
        }

        internal static void CloseInputBar()
        {
            bool wasOpen = barPanel != null && barPanel.activeSelf;
            if (barPanel != null)
                barPanel.SetActive(false);
            if (wasOpen)
                suppressGameKeysUntilFrame = Time.frameCount + 2;
            if (EventSystem.current != null)
            {
                // Hold `BepInEx.InputHotkeyBlock`'s `InputField` check for 1 extra frame so closing via
                // `KeypadEnter` / `Return` / `Escape` never leaks into `AgentTrainer` (`KeypadEnter`) on the same frame!
                if (wasOpen && hotkeyShieldObj != null)
                {
                    EventSystem.current.SetSelectedGameObject(hotkeyShieldObj);
                    releaseHotkeyShieldAtFrame = Time.frameCount + 1;
                }
                else if (inputField != null && EventSystem.current.currentSelectedGameObject == inputField.gameObject)
                {
                    EventSystem.current.SetSelectedGameObject(null);
                }
            }
        }

        internal static void BeginPushToTalk()
        {
            if (pttRecording || waitingResponse || IsInputFocused)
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

            PerceptionAndArbiter.NotifyUserSpoke();
            TouchDialogueActivity();
            pttRecording = true;
            DisplayAppropriateCaption(activeDisplayName, "（正在倾听……松开 V 键发送）", true, activeSceneMode == "hscene");

            BridgeClient.StartPushToTalkAsync((ok, err) =>
            {
                if (!ok)
                {
                    pttRecording = false;
                    DisplayAppropriateCaption(activeDisplayName, "（语音录制未启动：" + err + "，可按 F8 点[一键重连桥接]）", false, activeSceneMode == "hscene");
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
            TouchDialogueActivity();
            DisplayAppropriateCaption(dispName, "（…思考中…）", true, mode == "hscene");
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

            PerceptionAndArbiter.NotifyUserSpoke();
            TouchDialogueActivity();
            if (inputField != null)
                inputField.text = string.Empty;

            // Fast-path response when answering an active face-to-face invitation from Saya!
            if (mode == "island" && girl != null && PerceptionAndArbiter.HasActivePromptedInviteFor(girl))
            {
                if (PerceptionAndArbiter.IsImmediateInviteAcceptUtterance(userText))
                {
                    MapUIContainer.AddLog("你", userText, null);
                    CloseInputBar();
                    PerceptionAndArbiter.ConfirmPendingFaceToFaceInvite(true, userText);
                    return;
                }
                if (PerceptionAndArbiter.IsImmediateInviteDeclineUtterance(userText))
                {
                    MapUIContainer.AddLog("你", userText, null);
                    CloseInputBar();
                    PerceptionAndArbiter.ConfirmPendingFaceToFaceInvite(false, userText);
                    return;
                }
            }

            waitingResponse = true;

            // In H-scene or free walk, close input bar after send; inside active island comm, keep it ready!
            bool stayOpenInComm = mode == "island" && PerceptionAndArbiter.IsMapReady() && Map.Instance.Player.CommCompanion == girl;
            if (!stayOpenInComm)
                CloseInputBar();
            else
                FocusInputField();

            if (mode != "hscene")
                MapUIContainer.AddLog("你", userText, null);
            DisplayAppropriateCaption(dispName, "（…）", true, mode == "hscene");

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

            TouchDialogueActivity();
            if (!string.IsNullOrEmpty(reply.RecognizedText) && mode != "hscene")
                MapUIContainer.AddLog("你（语音）", reply.RecognizedText, null);

            if (!reply.Ok || string.IsNullOrEmpty(reply.ReplyText))
            {
                string err = string.IsNullOrEmpty(reply.Error) ? "未知错误" : reply.Error;
                DisplayAppropriateCaption(dispName, "（未收到回复：" + err + "。可按 F8 打开面板点[一键重连/重启桥接]）", false, mode == "hscene");
                return;
            }

            string speaker = string.IsNullOrEmpty(reply.SpeakerName) ? dispName : reply.SpeakerName;
            string effectiveUserText = !string.IsNullOrEmpty(reply.RecognizedText) ? reply.RecognizedText : userUtterance;
            IslandEventJournal.RecordDialogueExchange(girl, speaker, effectiveUserText, reply.ReplyText, reply.Action);
            if (mode == "island" && girl != null)
                PerceptionAndArbiter.ApplyConversationalGameplayFeedback(girl, reply.Emotion, reply.Blush, reply.Action, true);

            if (mode == "hscene")
            {
                PresentHWhisperReply(cha, speaker, reply.ReplyText, reply.Blush, voiceClip);
                return;
            }

            PresentReply(girl, speaker, reply.ReplyText, reply.Emotion, reply.Blush, voiceClip, reply.Choices);
            if (girl != null && PerceptionAndArbiter.HasActivePromptedInviteFor(girl))
            {
                if (!PerceptionAndArbiter.IsImmediateInviteDeclineUtterance(effectiveUserText))
                {
                    CloseInputBar();
                    PerceptionAndArbiter.ConfirmPendingFaceToFaceInvite(true, effectiveUserText);
                    return;
                }
                CloseInputBar();
                PerceptionAndArbiter.ConfirmPendingFaceToFaceInvite(false, effectiveUserText);
                return;
            }

            if (!string.IsNullOrEmpty(reply.Action) && reply.Action != "none" && girl != null)
            {
                bool userRequestedOrConfirmed = PerceptionAndArbiter.DidUserInitiateOrConfirmInvite(effectiveUserText, reply.Action);
                bool userExplicitAction = PerceptionAndArbiter.DidUserExplicitlyRequestAnyAction(effectiveUserText, reply.Action);

                // Single-Transaction Guard (v5.2): if the player and girl are ALREADY mid-activity
                // (following, eating together, resting, sleeping, or executing an agreed action),
                // casual dialogue MUST NOT spawn a competing second invitation or yank her away!
                bool ongoingCoEvent = PerceptionAndArbiter.IsBusyInActiveCoActivity(girl, girlKey);
                bool isCancelOrOverride = reply.Action == "stop_follow" || reply.Action == "release_to_native" || userExplicitAction;
                if (ongoingCoEvent && !isCancelOrOverride)
                    return;

                if (userRequestedOrConfirmed || !reply.Action.StartsWith("invite_", StringComparison.Ordinal))
                    CloseInputBar();
                PerceptionAndArbiter.ScheduleOrExecuteIntent(girl, girlKey, reply.Action, speaker, reply.ReplyText, userRequestedOrConfirmed);
            }
        }

        internal static void PresentHWhisperReply(ChaControl cha, string speakerName, string replyText, float blush, AudioClip voiceClip)
        {
            TouchDialogueActivity();
            ShowHSubtitleBanner(speakerName, replyText);
            if (cha != null)
            {
                cha.ChangeHohoAkaRate(Mathf.Clamp01(Mathf.Max(0.45f, blush)));
                if (voiceClip != null)
                    VoiceCoordinator.PlayCustomClip(cha, voiceClip, true);
            }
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
            TouchDialogueActivity();
            ShowNativeCaption(speakerName, replyText, false);
            MapUIContainer.AddLog(speakerName, replyText, null);

            if (girl != null && girl.ChaControl != null)
            {
                ApplyExpressionAndBlush(girl.ChaControl, emotion, blush);
                OrientGirlTowardPlayer(girl);
                if (voiceClip != null)
                {
                    bool closeMode = PerceptionAndArbiter.IsMapReady()
                        && Map.Instance.Player != null
                        && (Map.Instance.Player.CommCompanion == girl || Vector3.Distance(girl.Position, Map.Instance.Player.Position) <= 4f);
                    VoiceCoordinator.PlayCustomClip(girl.ChaControl, voiceClip, closeMode);
                }
            }

            LatestDynamicChoices.Clear();
            if (choices != null)
            {
                for (int i = 0; i < choices.Count && i < 4; i++)
                {
                    if (!string.IsNullOrEmpty(choices[i]))
                        LatestDynamicChoices.Add(choices[i]);
                }
            }

            if (IsBarOpen && activeSceneMode == "island")
            {
                RefreshQuickActionChips(girl ?? activeGirl, "island", LatestDynamicChoices);
            }
            else if (LatestDynamicChoices.Count > 0
                     && PerceptionAndArbiter.IsMapReady()
                     && Map.Instance.Player != null
                     && Map.Instance.Player.CommCompanion == girl)
            {
                // Only touch native `ChoiceUI` when genuinely inside native `CommCompanion` mode!
                PresentNativeChoices(girl, LatestDynamicChoices);
            }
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
            float secs = Mathf.Clamp(4.0f + (message != null ? message.Length * 0.14f : 3f), 4.5f, 13f);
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
                            float secs = keepOpenLonger ? 20f : Mathf.Clamp(4.0f + (message != null ? message.Length * 0.14f : 3f), 4.8f, 14f);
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

                int key = PerceptionAndArbiter.FindActorKey(girl);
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

        private static void RefreshQuickActionChips(AgentActor girl, string sceneMode, List<string> dynamicChoices)
        {
            if (quickChipsContainer == null)
                return;

            for (int i = quickChipsContainer.transform.childCount - 1; i >= 0; i--)
                UnityEngine.Object.Destroy(quickChipsContainer.transform.GetChild(i).gameObject);

            if (sceneMode == "hscene")
            {
                quickChipsContainer.SetActive(false);
                return;
            }

            List<KeyValuePair<string, string>> chips = new List<KeyValuePair<string, string>>(4);
            bool hasPendingInvite = girl != null && PerceptionAndArbiter.HasActivePromptedInviteFor(girl);
            if (hasPendingInvite)
            {
                chips.Add(new KeyValuePair<string, string>("✅ 好呀，带我去吧！", "__ACCEPT_PENDING_INVITE__"));
                chips.Add(new KeyValuePair<string, string>("❌ 先不了，等会儿", "__DECLINE_PENDING_INVITE__"));
            }

            if (!hasPendingInvite && dynamicChoices != null && dynamicChoices.Count > 0)
            {
                for (int i = 0; i < dynamicChoices.Count && chips.Count < 3; i++)
                {
                    string c = dynamicChoices[i].Trim();
                    if (!string.IsNullOrEmpty(c))
                    {
                        string shortLabel = c.Length > 11 ? (c.Substring(0, 10) + "…") : c;
                        chips.Add(new KeyValuePair<string, string>("💬 " + shortLabel, c));
                    }
                }
            }

            bool isPaired = girl != null
                && PerceptionAndArbiter.IsMapReady()
                && Map.Instance.Player != null
                && (Map.Instance.Player.Partner == girl || girl.Mode == AIProject.Definitions.Desire.ActionType.Date);
            bool intimate = girl != null && PerceptionAndArbiter.IsIntimatePartner(girl);

            if (isPaired)
            {
                if (chips.Count < 4) chips.Add(new KeyValuePair<string, string>("🍽 一起吃饭", "我们一起去吃点东西吧"));
                if (chips.Count < 4) chips.Add(new KeyValuePair<string, string>("🛋 坐下歇会", "我们去那边坐下歇一会儿吧"));
                if (chips.Count < 4) chips.Add(new KeyValuePair<string, string>("🌿 自由活动", "不用跟着我啦，你在附近自由活动吧"));
                if (chips.Count < 4) chips.Add(new KeyValuePair<string, string>("✨ 聊聊刚才", "还记得我们刚才一起经历的事吗？"));
            }
            else
            {
                if (intimate && chips.Count < 4)
                    chips.Add(new KeyValuePair<string, string>("🤝 牵手散步", "牵着我的手一起去散步走走吧"));
                if (chips.Count < 4)
                    chips.Add(new KeyValuePair<string, string>("👣 陪我同行", "跟我来，陪我一起去岛上转转吧"));
                if (chips.Count < 4)
                    chips.Add(new KeyValuePair<string, string>("🍽 一起吃饭", "要不要一起去吃点东西呀？"));
                if (chips.Count < 4)
                    chips.Add(new KeyValuePair<string, string>("💭 你在忙啥", "你现在在想什么、准备做什么呀？"));
            }

            quickChipsContainer.SetActive(chips.Count > 0);
            float xOffset = 0f;
            for (int i = 0; i < chips.Count && i < 4; i++)
            {
                string label = chips[i].Key;
                string utter = chips[i].Value;
                float btnW = Mathf.Clamp(26f + label.Length * 13.5f, 118f, 210f);
                if (xOffset + btnW > 776f)
                    break;

                GameObject chipObj = new GameObject("QuickChip_" + i, typeof(RectTransform), typeof(Image), typeof(Button));
                chipObj.transform.SetParent(quickChipsContainer.transform, false);
                RectTransform crt = chipObj.GetComponent<RectTransform>();
                crt.anchorMin = new Vector2(0f, 0f);
                crt.anchorMax = new Vector2(0f, 1f);
                crt.pivot = new Vector2(0f, 0.5f);
                crt.anchoredPosition = new Vector2(xOffset, 0f);
                crt.sizeDelta = new Vector2(btnW, 0f);
                Image cImg = chipObj.GetComponent<Image>();
                if (utter == "__ACCEPT_PENDING_INVITE__")
                    cImg.color = new Color32(36, 126, 84, 242);
                else if (utter == "__DECLINE_PENDING_INVITE__")
                    cImg.color = new Color32(96, 52, 62, 232);
                else
                    cImg.color = new Color32(42, 54, 72, 228);

                GameObject cTxtObj = new GameObject("Text", typeof(RectTransform), typeof(Text));
                cTxtObj.transform.SetParent(chipObj.transform, false);
                RectTransform trt = cTxtObj.GetComponent<RectTransform>();
                trt.anchorMin = Vector2.zero;
                trt.anchorMax = Vector2.one;
                trt.offsetMin = new Vector2(6f, 2f);
                trt.offsetMax = new Vector2(-6f, -2f);
                Text ct = cTxtObj.GetComponent<Text>();
                ct.font = uiFont;
                ct.fontSize = 13;
                ct.color = utter == "__ACCEPT_PENDING_INVITE__"
                    ? new Color32(236, 255, 242, 255)
                    : new Color32(215, 234, 255, 255);
                ct.alignment = TextAnchor.MiddleCenter;
                ct.text = label;

                Button btn = chipObj.GetComponent<Button>();
                btn.targetGraphic = cImg;
                btn.onClick.AddListener(() =>
                {
                    if (utter == "__ACCEPT_PENDING_INVITE__")
                    {
                        CloseInputBar();
                        PerceptionAndArbiter.ConfirmPendingFaceToFaceInvite(true, "好呀，带我去吧！");
                        return;
                    }
                    if (utter == "__DECLINE_PENDING_INVITE__")
                    {
                        CloseInputBar();
                        PerceptionAndArbiter.ConfirmPendingFaceToFaceInvite(false, "先不了，等会儿再说吧");
                        return;
                    }
                    if (!waitingResponse)
                        SubmitText(utter);
                });

                xOffset += btnW + 8f;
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

            // Invisible 0x0 InputField shield for 1-frame post-close `BepInEx.InputHotkeyBlock` protection
            hotkeyShieldObj = new GameObject("HotkeyBlockShield", typeof(RectTransform), typeof(InputField));
            hotkeyShieldObj.transform.SetParent(canvasObj.transform, false);
            hotkeyShieldObj.GetComponent<RectTransform>().sizeDelta = Vector2.zero;
            InputField shieldField = hotkeyShieldObj.GetComponent<InputField>();
            shieldField.readOnly = true;

            hSubtitleBanner = new GameObject("HWhisperBanner", typeof(RectTransform), typeof(Image));
            hSubtitleBanner.transform.SetParent(canvasObj.transform, false);
            RectTransform hbRt = hSubtitleBanner.GetComponent<RectTransform>();
            hbRt.anchorMin = new Vector2(0.5f, 0f);
            hbRt.anchorMax = new Vector2(0.5f, 0f);
            hbRt.pivot = new Vector2(0.5f, 0f);
            hbRt.anchoredPosition = new Vector2(0f, 58f);
            hbRt.sizeDelta = new Vector2(920f, 50f);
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

            // Positioned slightly left of center (`x = -110`) so right-side `CommCommandList` stays 100% clickable!
            barPanel = new GameObject("InputBarPanel", typeof(RectTransform), typeof(Image));
            barPanel.transform.SetParent(canvasObj.transform, false);
            RectTransform panelRt = barPanel.GetComponent<RectTransform>();
            panelRt.anchorMin = new Vector2(0.5f, 0f);
            panelRt.anchorMax = new Vector2(0.5f, 0f);
            panelRt.pivot = new Vector2(0.5f, 0f);
            panelRt.anchoredPosition = new Vector2(-110f, 232f);
            panelRt.sizeDelta = new Vector2(780f, 76f);
            Image bg = barPanel.GetComponent<Image>();
            bg.color = new Color32(22, 24, 30, 230);

            quickChipsContainer = new GameObject("QuickChipsRow", typeof(RectTransform));
            quickChipsContainer.transform.SetParent(barPanel.transform, false);
            RectTransform qcRt = quickChipsContainer.GetComponent<RectTransform>();
            qcRt.anchorMin = new Vector2(0f, 1f);
            qcRt.anchorMax = new Vector2(1f, 1f);
            qcRt.pivot = new Vector2(0f, 0f);
            qcRt.anchoredPosition = new Vector2(2f, 6f);
            qcRt.sizeDelta = new Vector2(-4f, 28f);
            quickChipsContainer.SetActive(false);

            GameObject headerObj = new GameObject("TargetLabel", typeof(RectTransform), typeof(Text));
            headerObj.transform.SetParent(barPanel.transform, false);
            RectTransform hRt = headerObj.GetComponent<RectTransform>();
            hRt.anchorMin = new Vector2(0f, 1f);
            hRt.anchorMax = new Vector2(0.48f, 1f);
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
            sRt.anchorMin = new Vector2(0.48f, 1f);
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
            ph.fontSize = 15;
            ph.fontStyle = FontStyle.Italic;
            ph.color = new Color32(140, 145, 160, 180);
            ph.alignment = TextAnchor.MiddleLeft;
            ph.text = "直接打字按 Enter 发送（右侧原版菜单仍可直接点击）…";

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
                    AgentActor closingGirl = activeGirl;
                    MarkEscapeSuppressed();
                    CloseInputBar();
                    if (closingGirl != null && PerceptionAndArbiter.HasActivePromptedInviteFor(closingGirl))
                        PerceptionAndArbiter.ConfirmPendingFaceToFaceInvite(false, string.Empty);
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

            int key = PerceptionAndArbiter.FindActorKey(companion);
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

    // Contact-triggered automatic dialogue opening on native communication entry!
    [HarmonyPatch(typeof(AgentActor), "StartCommunication")]
    internal static class AutoOpenOnStartCommPatch
    {
        private static void Postfix(AgentActor __instance)
        {
            if (DearLinkPlugin.EnabledEntry != null && DearLinkPlugin.EnabledEntry.Value)
                NativeDialogueUI.OnContactStarted(__instance);
        }
    }

    [HarmonyPatch(typeof(AgentActor), "StartDateCommunication")]
    internal static class AutoOpenOnStartDateCommPatch
    {
        private static void Postfix(AgentActor __instance)
        {
            if (DearLinkPlugin.EnabledEntry != null && DearLinkPlugin.EnabledEntry.Value)
                NativeDialogueUI.OnContactStarted(__instance);
        }
    }

    [HarmonyPatch(typeof(AgentActor), "EndCommunication")]
    internal static class AutoCloseOnEndCommPatch
    {
        private static void Postfix()
        {
            if (NativeDialogueUI.IsBarOpen)
                NativeDialogueUI.CloseInputBar();
        }
    }

    [HarmonyPatch(typeof(AgentActor), "CancelCommunication")]
    internal static class AutoCloseOnCancelCommPatch
    {
        private static void Postfix()
        {
            if (NativeDialogueUI.IsBarOpen)
                NativeDialogueUI.CloseInputBar();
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

    // =========================================================================
    // Complete Cursor Unlock & Game Input Isolation Patches (v5.2):
    // When our dialogue input bar or control panel is open, cleanly detach the
    // mouse from the crosshair (`MapScene.IsCursorLock` + `GameCursor.MouseLocked`),
    // freeze camera rotation (`CustomAxisState` reads `Manager.Input.State`), and
    // block ALL game movement / Shift / WASD / Action / System hotkeys without
    // mutating `Manager.Input._state`!
    // =========================================================================
    [HarmonyPatch(typeof(MapScene), "IsCursorLock", MethodType.Getter)]
    internal static class UnlockCursorOnDearUiPatch
    {
        private static bool Prefix(ref bool __result)
        {
            if (NativeDialogueUI.ShouldUnlockCursor)
            {
                __result = false;
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(GameCursor), "MouseLocked", MethodType.Setter)]
    internal static class BlockGameCursorLockPatch
    {
        private static void Prefix(ref bool value)
        {
            if (NativeDialogueUI.ShouldUnlockCursor && value)
                value = false;
        }
    }

    [HarmonyPatch(typeof(Manager.Input), "State", MethodType.Getter)]
    internal static class BlockInputStateWhileTypingPatch
    {
        private static bool Prefix(ref Manager.Input.ValidType __result)
        {
            if (NativeDialogueUI.IsInputLockActive)
            {
                __result = Manager.Input.ValidType.None;
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(Manager.Input), "SendPressedSystemEvent")]
    internal static class BlockSystemInputEventWhileTypingPatch
    {
        private static bool Prefix()
        {
            return !NativeDialogueUI.IsInputLockActive;
        }
    }

    [HarmonyPatch(typeof(Manager.Input), "SendPressedActionEventToSelectedObject")]
    internal static class BlockActionInputEventWhileTypingPatch
    {
        private static bool Prefix()
        {
            return !NativeDialogueUI.IsInputLockActive;
        }
    }

    [HarmonyPatch(typeof(Manager.Input), "MoveAxis", MethodType.Getter)]
    internal static class BlockMoveAxisWhileTypingPatch
    {
        private static bool Prefix(ref Vector2 __result)
        {
            if (NativeDialogueUI.IsInputLockActive)
            {
                __result = Vector2.zero;
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(Manager.Input), "CameraAxis", MethodType.Getter)]
    internal static class BlockCameraAxisWhileTypingPatch
    {
        private static bool Prefix(ref Vector2 __result)
        {
            if (NativeDialogueUI.IsInputLockActive)
            {
                __result = Vector2.zero;
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(Manager.Input), "MouseAxis", MethodType.Getter)]
    internal static class BlockMouseAxisWhileTypingPatch
    {
        private static bool Prefix(ref Vector2 __result)
        {
            if (NativeDialogueUI.IsInputLockActive)
            {
                __result = Vector2.zero;
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(Manager.Input), "LeftStickAxis", MethodType.Getter)]
    internal static class BlockLeftStickAxisWhileTypingPatch
    {
        private static bool Prefix(ref Vector2 __result)
        {
            if (NativeDialogueUI.IsInputLockActive)
            {
                __result = Vector2.zero;
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(Manager.Input), "IsPressedCancel")]
    internal static class BlockInputCancelOnEscapePatch
    {
        private static bool Prefix(ref bool __result)
        {
            if (NativeDialogueUI.ShouldSuppressEscape || NativeDialogueUI.IsInputLockActive)
            {
                __result = false;
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(Manager.Input), "IsPressedAction")]
    internal static class BlockInputActionWhileTypingPatch
    {
        private static bool Prefix(ref bool __result)
        {
            if (NativeDialogueUI.IsInputLockActive)
            {
                __result = false;
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(Manager.Input), "IsPressedSubmit")]
    internal static class BlockInputSubmitWhileTypingPatch
    {
        private static bool Prefix(ref bool __result)
        {
            if (NativeDialogueUI.IsInputLockActive)
            {
                __result = false;
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(Manager.Input), "IsPressedHorizontal")]
    internal static class BlockInputHorizontalWhileTypingPatch
    {
        private static bool Prefix(ref bool __result)
        {
            if (NativeDialogueUI.IsInputLockActive)
            {
                __result = false;
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(Manager.Input), "IsPressedVertical")]
    internal static class BlockInputVerticalWhileTypingPatch
    {
        private static bool Prefix(ref bool __result)
        {
            if (NativeDialogueUI.IsInputLockActive)
            {
                __result = false;
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(Manager.Input), "GetAnyDown")]
    internal static class BlockInputAnyDownWhileTypingPatch
    {
        private static bool Prefix(ref bool __result)
        {
            if (NativeDialogueUI.IsInputLockActive)
            {
                __result = false;
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(Manager.Input), "ScrollValue")]
    internal static class BlockInputScrollWhileTypingPatch
    {
        private static bool Prefix(ref float __result)
        {
            if (NativeDialogueUI.IsInputLockActive)
            {
                __result = 0f;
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
            if (NativeDialogueUI.IsInputLockActive || (key == KeyCode.Escape && NativeDialogueUI.ShouldSuppressEscape))
            {
                __result = false;
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(Manager.Input), "IsPressedKey", new Type[] { typeof(ActionID) })]
    internal static class BlockInputPressedKeyActionIdPatch
    {
        private static bool Prefix(ref bool __result)
        {
            if (NativeDialogueUI.IsInputLockActive)
            {
                __result = false;
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(Manager.Input), "IsPressedKey", new Type[] { typeof(string) })]
    internal static class BlockInputPressedKeyStringPatch
    {
        private static bool Prefix(ref bool __result)
        {
            if (NativeDialogueUI.IsInputLockActive)
            {
                __result = false;
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(Manager.Input), "IsPressedKey", new Type[] { typeof(int) })]
    internal static class BlockInputPressedKeyIntPatch
    {
        private static bool Prefix(ref bool __result)
        {
            if (NativeDialogueUI.IsInputLockActive)
            {
                __result = false;
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(Manager.Input), "IsDown", new Type[] { typeof(KeyCode) })]
    internal static class BlockInputDownKeyCodePatch
    {
        private static bool Prefix(ref bool __result)
        {
            if (NativeDialogueUI.IsInputLockActive)
            {
                __result = false;
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(Manager.Input), "IsDown", new Type[] { typeof(ActionID) })]
    internal static class BlockInputDownActionIdPatch
    {
        private static bool Prefix(ref bool __result)
        {
            if (NativeDialogueUI.IsInputLockActive)
            {
                __result = false;
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(Manager.Input), "IsDown", new Type[] { typeof(string) })]
    internal static class BlockInputDownStringPatch
    {
        private static bool Prefix(ref bool __result)
        {
            if (NativeDialogueUI.IsInputLockActive)
            {
                __result = false;
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(Manager.Input), "IsDown", new Type[] { typeof(int) })]
    internal static class BlockInputDownIntPatch
    {
        private static bool Prefix(ref bool __result)
        {
            if (NativeDialogueUI.IsInputLockActive)
            {
                __result = false;
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(Manager.Input), "GetAxis", new Type[] { typeof(ActionID) })]
    internal static class BlockInputGetAxisActionIdPatch
    {
        private static bool Prefix(ref float __result)
        {
            if (NativeDialogueUI.IsInputLockActive)
            {
                __result = 0f;
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(Manager.Input), "GetAxis", new Type[] { typeof(string) })]
    internal static class BlockInputGetAxisStringPatch
    {
        private static bool Prefix(ref float __result)
        {
            if (NativeDialogueUI.IsInputLockActive)
            {
                __result = 0f;
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(Manager.Input), "GetAxis", new Type[] { typeof(int) })]
    internal static class BlockInputGetAxisIntPatch
    {
        private static bool Prefix(ref float __result)
        {
            if (NativeDialogueUI.IsInputLockActive)
            {
                __result = 0f;
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(Manager.Input), "GetAxisRaw", new Type[] { typeof(ActionID) })]
    internal static class BlockInputGetAxisRawActionIdPatch
    {
        private static bool Prefix(ref float __result)
        {
            if (NativeDialogueUI.IsInputLockActive)
            {
                __result = 0f;
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(Manager.Input), "GetAxisRaw", new Type[] { typeof(string) })]
    internal static class BlockInputGetAxisRawStringPatch
    {
        private static bool Prefix(ref float __result)
        {
            if (NativeDialogueUI.IsInputLockActive)
            {
                __result = 0f;
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(Manager.Input), "GetAxisRaw", new Type[] { typeof(int) })]
    internal static class BlockInputGetAxisRawIntPatch
    {
        private static bool Prefix(ref float __result)
        {
            if (NativeDialogueUI.IsInputLockActive)
            {
                __result = 0f;
                return false;
            }
            return true;
        }
    }
}
