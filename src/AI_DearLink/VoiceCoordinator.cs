using System;
using System.Collections.Generic;
using System.Reflection;
using AIChara;
using HarmonyLib;
using UnityEngine;

namespace DearLink.AI
{
    /// <summary>
    /// Balances Saya's Qwen3-TTS voice and native AI-Syoujyo Japanese CV voices:
    /// 1. Gives each character a dedicated child AudioSource (`DearLink_CustomVoice`) bound via
    ///    `ChaControl.SetVoiceTransform` so `UpdateBlendShapeVoice` drives accurate real-time lip-sync
    ///    even when native `asVoice` is null.
    /// 2. Eliminates double-speaking / voice overlap: when Saya's TTS is active & online (or while any
    ///    character is currently speaking a DearLink voice line), native `Manager.Voice.Play` AudioSources
    ///    for that character are muted (`mute = true, volume = 0f`) in a Postfix—preserving 100% of
    ///    native ADV / HScene coroutine lifecycles so state machines never stall!
    /// 3. Automatically restores native game voice if Spark TTS is offline or turned off by the user.
    /// </summary>
    internal static class VoiceCoordinator
    {
        private static readonly Dictionary<int, AudioSource> CustomSourcesByChaId = new Dictionary<int, AudioSource>();
        private static bool subtitlesReflectionResolved;
        private static FieldInfo subtitlesPaneField;

        internal static int GetExternalSubtitleChildCount()
        {
            try
            {
                GameObject pane = ResolveExternalSubtitlesPane();
                if (pane != null)
                    return pane.transform.childCount;
            }
            catch
            {
            }
            return -1;
        }

        internal static void SuppressMutedExternalSubtitlesSince(int childCountBeforePlay)
        {
            if (childCountBeforePlay < 0)
                return;
            try
            {
                GameObject pane = ResolveExternalSubtitlesPane();
                if (pane == null)
                    return;
                int nowCount = pane.transform.childCount;
                for (int i = childCountBeforePlay; i < nowCount; i++)
                {
                    Transform child = pane.transform.GetChild(i);
                    if (child != null && child.gameObject != null)
                        child.gameObject.SetActive(false);
                }
            }
            catch
            {
            }
        }

        private static GameObject ResolveExternalSubtitlesPane()
        {
            if (!subtitlesReflectionResolved)
            {
                subtitlesReflectionResolved = true;
                Type capType = AccessTools.TypeByName("KK_Plugins.Subtitles+Caption")
                    ?? AccessTools.TypeByName("KK_Plugins.Subtitles.Caption");
                if (capType != null)
                    subtitlesPaneField = AccessTools.Field(capType, "Pane");
            }
            return subtitlesPaneField != null ? (subtitlesPaneField.GetValue(null) as GameObject) : null;
        }

        internal static bool IsSayaCharacter(ChaControl cha)
        {
            if (cha == null || cha.fileParam == null)
                return false;
            string fullName = (cha.fileParam.fullname ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(fullName))
                return false;
            string mainName = BridgeClient.LatestStatus != null ? BridgeClient.LatestStatus.MainSayaName : "Saya";
            if (!string.IsNullOrEmpty(mainName) && string.Equals(fullName, mainName, StringComparison.OrdinalIgnoreCase))
                return true;
            return string.Equals(fullName, "Saya", StringComparison.OrdinalIgnoreCase)
                || string.Equals(fullName, "沙耶", StringComparison.OrdinalIgnoreCase)
                || string.Equals(fullName, "纱耶", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool IsSayaTtsLive()
        {
            BridgeStatusSnapshot st = BridgeClient.LatestStatus;
            if (st == null)
                return false;
            return st.BridgeOnline && st.SparkOnline && st.TtsEnabled && st.TtsOnline;
        }

        internal static bool IsPlayingCustomVoice(ChaControl cha)
        {
            if (cha == null)
                return false;
            AudioSource src;
            if (CustomSourcesByChaId.TryGetValue(cha.GetInstanceID(), out src) && src != null)
                return src.isPlaying;
            return false;
        }

        internal static AudioSource GetOrCreateCustomSource(ChaControl cha)
        {
            if (cha == null)
                return null;
            int id = cha.GetInstanceID();
            AudioSource src;
            if (CustomSourcesByChaId.TryGetValue(id, out src) && src != null)
                return src;

            GameObject go = new GameObject("DearLink_CustomVoice");
            go.transform.SetParent(cha.transform, false);
            if (cha.cmpBoneBody != null && cha.cmpBoneBody.targetEtc != null && cha.cmpBoneBody.targetEtc.trfHeadParent != null)
                go.transform.position = cha.cmpBoneBody.targetEtc.trfHeadParent.position;

            src = go.AddComponent<AudioSource>();
            src.playOnAwake = false;
            src.loop = false;
            src.rolloffMode = AudioRolloffMode.Linear;
            src.minDistance = 1.8f;
            src.maxDistance = 20f;
            CustomSourcesByChaId[id] = src;
            return src;
        }

        internal static void PlayCustomClip(ChaControl cha, AudioClip clip, bool closeIntimateMode)
        {
            if (cha == null || clip == null)
                return;
            try
            {
                AudioSource customSrc = GetOrCreateCustomSource(cha);
                if (customSrc == null)
                    return;

                // Mute any currently playing native clip on cha.asVoice without destroying its lifecycle
                if (cha.asVoice != null && cha.asVoice != customSrc && cha.asVoice.isPlaying)
                {
                    cha.asVoice.mute = true;
                    cha.asVoice.volume = 0f;
                }

                if (customSrc.isPlaying)
                    customSrc.Stop();

                customSrc.spatialBlend = closeIntimateMode ? 0.2f : 0.62f;
                customSrc.volume = 1.0f;
                customSrc.mute = false;
                customSrc.clip = clip;

                // Bind ChaControl lip-sync (`UpdateBlendShapeVoice`) to our custom AudioSource
                cha.SetVoiceTransform(customSrc.transform);
                customSrc.Play();
            }
            catch (Exception ex)
            {
                DearLinkPlugin.Log.LogWarning("[DearLink] VoiceCoordinator PlayCustomClip warning: " + ex.Message);
            }
        }

        internal static bool ShouldProtectCustomLipSync(ChaControl cha, Transform incomingTransform)
        {
            if (DearLinkPlugin.EnabledEntry == null || !DearLinkPlugin.EnabledEntry.Value || cha == null)
                return false;
            AudioSource customSrc;
            if (!CustomSourcesByChaId.TryGetValue(cha.GetInstanceID(), out customSrc) || customSrc == null)
                return false;
            if (incomingTransform == customSrc.transform)
                return false;
            return customSrc.isPlaying;
        }

        internal static bool ShouldMuteNativeClip(Transform voiceTrans)
        {
            if (DearLinkPlugin.EnabledEntry == null || !DearLinkPlugin.EnabledEntry.Value)
                return false;

            string mode = DearLinkPlugin.NativeVoiceBalanceEntry != null
                ? (DearLinkPlugin.NativeVoiceBalanceEntry.Value ?? "auto_saya_only")
                : "auto_saya_only";
            if (mode == "keep_both")
                return false;

            ChaControl cha = ResolveCharacterFromVoiceTransform(voiceTrans);
            if (cha == null)
                return false;

            // Always prevent simultaneous overlap while a custom clip is actively speaking on this character.
            if (IsPlayingCustomVoice(cha))
                return true;

            // When Saya's Qwen3-TTS is online & enabled, mute native Japanese CV lines on Saya so two
            // different voices/languages never come out of Saya's mouth!
            if (IsSayaCharacter(cha) && IsSayaTtsLive())
            {
                if (mode == "auto_saya_only" || mode == "mute_all_saya_native")
                    return true;
            }

            return false;
        }

        private static ChaControl ResolveCharacterFromVoiceTransform(Transform voiceTrans)
        {
            try
            {
                if (voiceTrans != null)
                {
                    ChaControl cha = voiceTrans.GetComponentInParent<ChaControl>();
                    if (cha != null)
                        return cha;
                }

                if (PerceptionAndArbiter.IsHSceneActive())
                    return HSceneLinkage.GetPrimaryFemale();

                if (PerceptionAndArbiter.IsMapReady())
                {
                    AIProject.AgentActor comm = Manager.Map.Instance.Player.CommCompanion as AIProject.AgentActor;
                    if (comm != null && comm.ChaControl != null)
                        return comm.ChaControl;
                    if (Singleton<Manager.ADV>.IsInstance() && Singleton<Manager.ADV>.Instance.TargetCharacter != null)
                        return Singleton<Manager.ADV>.Instance.TargetCharacter.ChaControl;
                }
            }
            catch
            {
            }
            return null;
        }
    }

    [HarmonyPatch(typeof(Manager.Voice), "Play")]
    internal static class MuteOverlappingNativeVoicePatch
    {
        private static void Prefix(out int __state)
        {
            __state = VoiceCoordinator.GetExternalSubtitleChildCount();
        }

        private static void Postfix(Transform voiceTrans, Transform __result, int __state)
        {
            if (__result == null)
                return;
            try
            {
                if (VoiceCoordinator.ShouldMuteNativeClip(voiceTrans))
                {
                    AudioSource src = __result.GetComponent<AudioSource>();
                    if (src != null)
                    {
                        src.mute = true;
                        src.volume = 0f;
                    }
                    // Prevent `AI_Subtitles.dll` (`KK_Plugins.Subtitles`) from displaying translated subtitles
                    // for muted Japanese voice lines that would collide with Saya's Qwen3-TTS dialogue/H-whispers!
                    VoiceCoordinator.SuppressMutedExternalSubtitlesSince(__state);
                }
            }
            catch
            {
            }
        }
    }

    [HarmonyPatch(typeof(ChaControl), "SetVoiceTransform", new Type[] { typeof(Transform) })]
    internal static class ProtectCustomLipSyncTransformPatch
    {
        private static bool Prefix(ChaControl __instance, Transform trfVoice)
        {
            return !VoiceCoordinator.ShouldProtectCustomLipSync(__instance, trfVoice);
        }
    }
}
