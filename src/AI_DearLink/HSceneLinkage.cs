using System;
using System.Reflection;
using System.Text;
using AIChara;
using HarmonyLib;
using UnityEngine;

namespace DearLink.AI
{
    /// <summary>
    /// Stage-aware H-Scene Intimate Dialogue & Episodic Memory Linkage (v3.0):
    /// - Never auto-pops an intrusive typing box when H starts (preserving full mouse/camera H controls),
    ///   while allowing optional voice Push-to-Talk (`V`) or manual `Enter` whisper.
    /// - Proactively triggers short, breathless, stage-aware intimate lines (`h_start`, `h_pose_change`,
    ///   `h_near_climax`, `h_after_orgasm`) grounded in actual `HScene` / `HSceneFlagCtrl` state and
    ///   delivered via non-blocking subtitle banner + `VoiceCoordinator` (zero overlap with native H CV!).
    /// - Strictly never touches `ADV.TextScenario`, staying 100% compatible with `AI_AutoHPoint`,
    ///   `AI_H_PoseTransitionRecovery`, and `AI_H_DialogueRecovery`.
    /// </summary>
    internal static class HSceneLinkage
    {
        private static readonly FieldInfo ChaFemalesField = AccessTools.Field(typeof(HScene), "chaFemales");
        private static readonly FieldInfo NowStateIsEndField = AccessTools.Field(typeof(HScene), "NowStateIsEnd");
        private static readonly FieldInfo ModeField = AccessTools.Field(typeof(HScene), "mode");
        private static readonly FieldInfo CtrlFlagField = AccessTools.Field(typeof(HScene), "ctrlFlag");

        private static readonly FieldInfo FeelFField = AccessTools.Field(typeof(HSceneFlagCtrl), "feel_f");
        private static readonly FieldInfo FeelMField = AccessTools.Field(typeof(HSceneFlagCtrl), "feel_m");
        private static readonly FieldInfo IsInsertField = AccessTools.Field(typeof(HSceneFlagCtrl), "isInsert");
        private static readonly FieldInfo FastSpeedField = AccessTools.Field(typeof(HSceneFlagCtrl), "nowSpeedStateFast");
        private static readonly FieldInfo NowAnimInfoField = AccessTools.Field(typeof(HSceneFlagCtrl), "nowAnimationInfo");

        private static HScene activeScene;
        private static float startedRealtime;
        private static int orgasmCount;
        private static int poseCount;
        private static bool inPostHEndPhase;

        private static float lastHProactiveUnscaled;
        private static float pendingStageFireAtUnscaled;
        private static string pendingStageKind;
        private static bool whisperInFlight;
        private static bool nearClimaxSpokenThisLoop;

        internal static bool CanInteractInHScene
        {
            get
            {
                if (DearLinkPlugin.AllowHSceneWhisperEntry != null && !DearLinkPlugin.AllowHSceneWhisperEntry.Value)
                    return false;
                return IsActivePlayableH();
            }
        }

        private static bool IsActivePlayableH()
        {
            if (!PerceptionAndArbiter.IsHSceneActive() || activeScene == null || inPostHEndPhase)
                return false;
            try
            {
                if (NowStateIsEndField != null && (bool)NowStateIsEndField.GetValue(activeScene))
                    return false;
            }
            catch
            {
                return false;
            }
            return GetPrimaryFemale() != null;
        }

        internal static ChaControl GetPrimaryFemale()
        {
            if (activeScene == null || ChaFemalesField == null)
                return null;
            try
            {
                ChaControl[] females = ChaFemalesField.GetValue(activeScene) as ChaControl[];
                if (females != null)
                {
                    for (int i = 0; i < females.Length; i++)
                    {
                        if (females[i] != null && females[i].fileParam != null)
                            return females[i];
                    }
                }
            }
            catch
            {
            }
            return null;
        }

        internal static string BuildHStateContextDescription()
        {
            if (activeScene == null)
                return "亲密独处中";
            try
            {
                int mode = ModeField != null ? (int)ModeField.GetValue(activeScene) : 0;
                string modeLabel;
                switch (mode)
                {
                    case 0: modeLabel = "温柔爱抚前戏阶段"; break;
                    case 1: modeLabel = "亲密侍奉（奉仕）阶段"; break;
                    case 2: modeLabel = "深入交合（插入）阶段"; break;
                    case 4: modeLabel = "少女间亲昵阶段"; break;
                    default: modeLabel = "亲密缠绵阶段"; break;
                }

                string poseName = string.Empty;
                float feelF = 0f;
                float feelM = 0f;
                bool inserted = false;
                bool fast = false;

                object ctrlFlag = CtrlFlagField != null ? CtrlFlagField.GetValue(activeScene) : null;
                if (ctrlFlag != null)
                {
                    if (FeelFField != null) feelF = (float)FeelFField.GetValue(ctrlFlag);
                    if (FeelMField != null) feelM = (float)FeelMField.GetValue(ctrlFlag);
                    if (IsInsertField != null) inserted = (bool)IsInsertField.GetValue(ctrlFlag);
                    if (FastSpeedField != null) fast = (bool)FastSpeedField.GetValue(ctrlFlag);
                    if (NowAnimInfoField != null)
                    {
                        object animInfo = NowAnimInfoField.GetValue(ctrlFlag);
                        if (animInfo != null)
                        {
                            FieldInfo nameFld = AccessTools.Field(animInfo.GetType(), "nameAnimation");
                            if (nameFld != null)
                                poseName = (nameFld.GetValue(animInfo) as string) ?? string.Empty;
                        }
                    }
                }

                string feelDesc = feelF >= 0.8f ? "快感已濒临绝顶边缘、呼吸急促颤抖"
                    : feelF >= 0.45f ? "身体渐渐发热动情、呼吸微乱"
                    : "刚开始适应彼此体温、有些害羞";
                string paceDesc = fast ? "节奏较快而激烈" : "节奏轻柔缓慢";
                string insDesc = inserted ? "已紧密结合在一起，" : string.Empty;
                string posePart = !string.IsNullOrEmpty(poseName) ? ("（体位：" + poseName + "）") : string.Empty;

                return string.Format("{0}{1}，{2}{3}，{4}，本场已高潮 {5} 次",
                    modeLabel, posePart, insDesc, paceDesc, feelDesc, orgasmCount);
            }
            catch
            {
                return "亲密缠绵中";
            }
        }

        internal static void Tick()
        {
            if (!IsActivePlayableH())
                return;

            if (DearLinkPlugin.EnableHSceneProactiveEntry != null && !DearLinkPlugin.EnableHSceneProactiveEntry.Value)
                return;

            // Monitor female feel gauge for near-climax whisper once per loop
            if (!nearClimaxSpokenThisLoop && pendingStageKind == null && !whisperInFlight && (Time.unscaledTime - lastHProactiveUnscaled) >= 18f)
            {
                try
                {
                    object ctrlFlag = CtrlFlagField != null ? CtrlFlagField.GetValue(activeScene) : null;
                    if (ctrlFlag != null && FeelFField != null)
                    {
                        float feelF = (float)FeelFField.GetValue(ctrlFlag);
                        if (feelF >= 0.80f)
                        {
                            nearClimaxSpokenThisLoop = true;
                            QueueStageWhisper("h_near_climax", 0.3f);
                        }
                    }
                }
                catch
                {
                }
            }

            if (pendingStageKind != null && Time.unscaledTime >= pendingStageFireAtUnscaled && !whisperInFlight)
            {
                string kind = pendingStageKind;
                pendingStageKind = null;
                FireProactiveHWhisper(kind);
            }
        }

        private static void QueueStageWhisper(string stageKind, float delaySeconds)
        {
            if (DearLinkPlugin.EnableHSceneProactiveEntry != null && !DearLinkPlugin.EnableHSceneProactiveEntry.Value)
                return;
            if ((Time.unscaledTime - lastHProactiveUnscaled) < 18f && stageKind != "h_start" && stageKind != "h_after_orgasm")
                return;
            pendingStageKind = stageKind;
            pendingStageFireAtUnscaled = Time.unscaledTime + delaySeconds;
        }

        private static void FireProactiveHWhisper(string stageKind)
        {
            ChaControl cha = GetPrimaryFemale();
            if (cha == null || cha.fileParam == null || NativeDialogueUI.IsBarOpen)
                return;

            whisperInFlight = true;
            lastHProactiveUnscaled = Time.unscaledTime;

            string dispName = cha.fileParam.fullname ?? "她";
            string hContext = BuildHStateContextDescription();
            string promptTag = "[PROACTIVE_H:" + stageKind + "] 当前亲密状态：" + hContext;
            string reqJson = PerceptionAndArbiter.BuildChatRequestJsonForCha(cha, -1, dispName, promptTag, false, "hscene");

            BridgeClient.SendChatAsync(reqJson, reply =>
            {
                whisperInFlight = false;
                AudioClip clip = BridgeClient.ConsumeAttachedClip();
                if (!IsActivePlayableH() || reply == null || !reply.Ok || string.IsNullOrEmpty(reply.ReplyText))
                    return;
                string speaker = string.IsNullOrEmpty(reply.SpeakerName) ? dispName : reply.SpeakerName;
                NativeDialogueUI.PresentHWhisperReply(cha, speaker, reply.ReplyText, reply.Blush, clip);
            });
        }

        internal static void OnStart(HScene scene)
        {
            activeScene = scene;
            startedRealtime = Time.realtimeSinceStartup;
            orgasmCount = 0;
            poseCount = 1;
            inPostHEndPhase = false;
            nearClimaxSpokenThisLoop = false;
            whisperInFlight = false;
            pendingStageKind = null;

            // Never leave the keyboard input bar open on H entry so H controls stay unobstructed!
            NativeDialogueUI.CloseInputBar();

            ChaControl cha = GetPrimaryFemale();
            if (cha != null && cha.fileParam != null && !string.IsNullOrEmpty(cha.fileParam.fullname))
            {
                IslandEventJournal.RecordSharedPlayerEvent(
                    cha.fileParam.fullname,
                    "与博士开始了亲密独处（H场景）",
                    0.96f,
                    180f,
                    "witnessed_h_other",
                    28f);
                QueueStageWhisper("h_start", 2.8f);
            }
        }

        internal static void OnPoseChange()
        {
            if (activeScene == null)
                return;
            poseCount++;
            nearClimaxSpokenThisLoop = false;
            QueueStageWhisper("h_pose_change", 2.2f);
        }

        internal static void OnOrgasm()
        {
            if (activeScene == null)
                return;
            orgasmCount++;
            nearClimaxSpokenThisLoop = false;
            QueueStageWhisper("h_after_orgasm", 2.6f);
        }

        internal static void OnBeginEndPhase()
        {
            if (activeScene == null || inPostHEndPhase)
                return;
            inPostHEndPhase = true;
            pendingStageKind = null;
            NativeDialogueUI.CloseInputBar();
            FlushEpisode();
        }

        internal static void OnCloseH()
        {
            if (activeScene != null && !inPostHEndPhase)
                FlushEpisode();
            activeScene = null;
            inPostHEndPhase = false;
            pendingStageKind = null;
            whisperInFlight = false;
        }

        private static void FlushEpisode()
        {
            int duration = Mathf.Max(1, Mathf.RoundToInt(Time.realtimeSinceStartup - startedRealtime));
            if (duration < 15)
                return;

            ChaControl cha = GetPrimaryFemale();
            if (cha == null || cha.fileParam == null)
                return;

            string fullName = (cha.fileParam.fullname ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(fullName))
                return;
            string dataId = cha.chaFile != null ? (cha.chaFile.dataID ?? string.Empty) : string.Empty;
            bool isSaya = VoiceCoordinator.IsSayaCharacter(cha);

            string epId = "ais_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_" + Guid.NewGuid().ToString("N").Substring(0, 6);
            string env = PerceptionAndArbiter.DescribeEnvironment();
            int mins = Mathf.Max(1, Mathf.RoundToInt(duration / 60f));
            string stamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm");

            string summary = string.Format(
                "{0} 岛上亲密记忆：在海岛（{1}）与 {2} 亲密缠绵了约 {3} 分钟（变换 {4} 次姿势，高潮 {5} 次）。",
                stamp, env, fullName, mins, poseCount, orgasmCount);
            string romantic = string.Format(
                "{0} 在小岛（{1}）和博士共度了一段亲密而温柔的独处时光。",
                stamp, env);

            IslandEventJournal.RecordSharedPlayerEvent(
                fullName,
                string.Format("在海岛（{0}）与博士亲密缠绵了约 {1} 分钟（变换 {2} 次姿势，高潮 {3} 次）", env, mins, poseCount, orgasmCount),
                0.98f,
                210f,
                "witnessed_h_other",
                28f);

            string personaId = isSaya ? "saya" : ("npc_" + fullName);
            StringBuilder sb = new StringBuilder(640);
            sb.Append("{")
              .Append("\"episode_id\":\"").Append(BridgeClient.JsonEscape(epId)).Append("\",")
              .Append("\"game\":\"AI-Syoujyo\",")
              .Append("\"map_name\":\"海岛居所（").Append(BridgeClient.JsonEscape(env)).Append("）\",")
              .Append("\"duration_seconds\":").Append(duration).Append(",")
              .Append("\"orgasm_count\":").Append(orgasmCount).Append(",")
              .Append("\"include_saya\":").Append(isSaya ? "true" : "false").Append(",")
              .Append("\"persona_ids\":[\"").Append(BridgeClient.JsonEscape(personaId)).Append("\"],")
              .Append("\"participants\":[{\"persona_id\":\"").Append(BridgeClient.JsonEscape(personaId)).Append("\",\"display_name\":\"").Append(BridgeClient.JsonEscape(fullName))
              .Append("\",\"data_id\":\"").Append(BridgeClient.JsonEscape(dataId)).Append("\"}],")
              .Append("\"summary\":\"").Append(BridgeClient.JsonEscape(summary)).Append("\",")
              .Append("\"romantic_summary\":\"").Append(BridgeClient.JsonEscape(romantic)).Append("\"")
              .Append("}");

            BridgeClient.PostEpisodeAsync(epId, sb.ToString());
        }
    }

    [HarmonyPatch(typeof(HScene), "SetStartVoice")]
    internal static class HSceneStartHook
    {
        private static void Postfix(HScene __instance)
        {
            if (DearLinkPlugin.EnabledEntry != null && DearLinkPlugin.EnabledEntry.Value)
                HSceneLinkage.OnStart(__instance);
        }
    }

    [HarmonyPatch(typeof(HScene), "ChangeAnimation")]
    internal static class HSceneChangeAnimHook
    {
        private static void Postfix()
        {
            if (DearLinkPlugin.EnabledEntry != null && DearLinkPlugin.EnabledEntry.Value)
                HSceneLinkage.OnPoseChange();
        }
    }

    [HarmonyPatch(typeof(HSceneFlagCtrl), "AddOrgasm")]
    internal static class HSceneOrgasmHook
    {
        private static void Postfix()
        {
            if (DearLinkPlugin.EnabledEntry != null && DearLinkPlugin.EnabledEntry.Value)
                HSceneLinkage.OnOrgasm();
        }
    }

    [HarmonyPatch(typeof(HScene), "EndProc")]
    internal static class HSceneEndProcHook
    {
        private static void Prefix()
        {
            HSceneLinkage.OnBeginEndPhase();
        }
    }

    [HarmonyPatch(typeof(HScene), "CloseADV")]
    internal static class HSceneCloseHook
    {
        private static void Postfix()
        {
            HSceneLinkage.OnCloseH();
        }
    }
}
