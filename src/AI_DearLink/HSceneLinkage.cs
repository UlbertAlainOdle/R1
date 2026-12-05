using System;
using System.Reflection;
using System.Text;
using AIChara;
using HarmonyLib;
using UnityEngine;

namespace DearLink.AI
{
    /// <summary>
    /// Phase 5 H-Scene Linkage for AI-Syoujyo.
    /// Strictly yields to AI_AutoHPoint, AI_H_PoseTransitionRecovery, and AI_H_DialogueRecovery:
    /// - Never touches ADV.TextScenario during H or post-H end phase (NowStateIsEnd == true)
    /// - Allows safe whisper chat + Qwen-TTS voice on ChaControl.asVoice during active H loops
    /// - Archives finished island H-episodes into Dear's cross-game memory store
    /// </summary>
    internal static class HSceneLinkage
    {
        private static readonly FieldInfo ChaFemalesField = AccessTools.Field(typeof(HScene), "chaFemales");
        private static readonly FieldInfo NowStateIsEndField = AccessTools.Field(typeof(HScene), "NowStateIsEnd");

        private static HScene activeScene;
        private static float startedRealtime;
        private static int orgasmCount;
        private static int poseCount;
        private static bool inPostHEndPhase;

        internal static bool CanInteractInHScene
        {
            get
            {
                if (DearLinkPlugin.AllowHSceneWhisperEntry == null || !DearLinkPlugin.AllowHSceneWhisperEntry.Value)
                    return false;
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

        internal static void OnStart(HScene scene)
        {
            activeScene = scene;
            startedRealtime = Time.realtimeSinceStartup;
            orgasmCount = 0;
            poseCount = 1;
            inPostHEndPhase = false;

            if (!CanInteractInHScene)
                NativeDialogueUI.CloseInputBar();

            ChaControl cha = GetPrimaryFemale();
            if (cha != null && cha.fileParam != null && !string.IsNullOrEmpty(cha.fileParam.fullname))
                IslandEventJournal.RecordSharedPlayerEvent(cha.fileParam.fullname, "与玩家进入了亲密独处（H场景）");
        }

        internal static void OnPoseChange()
        {
            if (activeScene != null)
                poseCount++;
        }

        internal static void OnOrgasm()
        {
            if (activeScene != null)
                orgasmCount++;
        }

        internal static void OnBeginEndPhase()
        {
            if (activeScene == null || inPostHEndPhase)
                return;
            inPostHEndPhase = true;
            FlushEpisode();
        }

        internal static void OnCloseH()
        {
            if (activeScene != null && !inPostHEndPhase)
                FlushEpisode();
            activeScene = null;
            inPostHEndPhase = false;
        }

        private static void FlushEpisode()
        {
            int duration = Mathf.Max(1, Mathf.RoundToInt(Time.realtimeSinceStartup - startedRealtime));
            if (duration < 20)
                return;

            ChaControl cha = GetPrimaryFemale();
            if (cha == null || cha.fileParam == null)
                return;

            string fullName = (cha.fileParam.fullname ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(fullName))
                return;
            string dataId = cha.chaFile != null ? (cha.chaFile.dataID ?? string.Empty) : string.Empty;

            string epId = "ais_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_" + Guid.NewGuid().ToString("N").Substring(0, 6);
            string env = PerceptionAndArbiter.DescribeEnvironment();
            int mins = Mathf.Max(1, Mathf.RoundToInt(duration / 60f));
            string stamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm");

            string summary = string.Format(
                "{0} 岛上亲密记忆：在海岛（{1}）与 {2} 缠绵了约 {3} 分钟（变换 {4} 次姿势，绝顶 {5} 次）。",
                stamp, env, fullName, mins, poseCount, orgasmCount);
            string romantic = string.Format(
                "{0} 在小岛（{1}）和博士共度了一段亲密温暖的时光。",
                stamp, env);

            StringBuilder sb = new StringBuilder(640);
            sb.Append("{")
              .Append("\"episode_id\":\"").Append(BridgeClient.JsonEscape(epId)).Append("\",")
              .Append("\"game\":\"AI-Syoujyo\",")
              .Append("\"map_name\":\"海岛居所（").Append(BridgeClient.JsonEscape(env)).Append("）\",")
              .Append("\"duration_seconds\":").Append(duration).Append(",")
              .Append("\"orgasm_count\":").Append(orgasmCount).Append(",")
              .Append("\"include_saya\":true,")
              .Append("\"persona_ids\":[\"saya\"],")
              .Append("\"participants\":[{\"persona_id\":\"saya\",\"display_name\":\"").Append(BridgeClient.JsonEscape(fullName))
              .Append("\",\"data_id\":\"").Append(BridgeClient.JsonEscape(dataId)).Append("\"}],")
              .Append("\"summary\":\"").Append(BridgeClient.JsonEscape(summary)).Append("\",")
              .Append("\"romantic_summary\":\"").Append(BridgeClient.JsonEscape(romantic)).Append("\"")
              .Append("}");

            IslandEventJournal.RecordSharedPlayerEvent(
                fullName,
                string.Format("刚刚在海岛（{0}）与玩家亲密缠绵了约 {1} 分钟（变换 {2} 次姿势，高潮 {3} 次）", env, mins, poseCount, orgasmCount));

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
