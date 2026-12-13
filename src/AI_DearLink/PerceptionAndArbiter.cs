using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using AIChara;
using AIProject;
using AIProject.Animal;
using AIProject.Definitions;
using AIProject.SaveData;
using AIProject.Scene;
using HarmonyLib;
using Manager;
using UnityEngine;
using UnityEngine.AI;
using GameResources = Manager.Resources;
using Map = Manager.Map;
using Path = System.IO.Path;
using StatusType = AIProject.Definitions.Status.Type;
using FlavorType = AIProject.Definitions.FlavorSkill.Type;

namespace DearLink.AI
{
    internal sealed class ActionLease
    {
        public int ActorKey;
        public string Intent;
        public Desire.ActionType TargetMode;
        public float StartedUnscaledTime;
        public float ExpiresUnscaledTime;
        public float LastProgressScaledTime;
        public Vector3 LastProgressPos;
    }

    internal sealed class PendingPostCommAction
    {
        public AgentActor Girl;
        public int ActorKey;
        public string Intent;
        public string SpeakerName;
        public string ReplyText;
        public int Stage; // 0 = wait then exit comm; 1 = wait 0.16s after comm exit then execute intent
        public float ExecuteAtUnscaledTime;
    }

    internal static class PerceptionAndArbiter
    {
        private const float SensoryRadiusMeters = 24f;
        private const float FacilityScanRadiusMeters = 55f;
        private const float TeleportJumpThresholdMeters = 4.5f;
        private const float LeaseDurationSeconds = 65f;
        private const float LeaseArrivalGraceSeconds = 3.2f;
        private const float StallWindowScaledSeconds = 12f;
        private const float StallMinMoveMeters = 0.35f;
        private const float PerceptionSyncIntervalUnscaled = 6f;
        private const float FeelingRepeatCooldownSeconds = 600f; // 10 min sensory adaptation cooldown

        private static readonly MethodInfo EndCommunicationMethod = AccessTools.Method(typeof(AgentActor), "EndCommunication");
        private static readonly MethodInfo ActivatePairingMethod = AccessTools.Method(typeof(AgentActor), "ActivatePairing", new Type[] { typeof(int), typeof(bool) });
        private static readonly MethodInfo ScheduledDesireSetter = AccessTools.PropertySetter(typeof(AgentActor), "ScheduledDesire");
        private static readonly FieldInfo ActorScheduleField = AccessTools.Field(typeof(Actor), "_schedule");
        private static readonly FieldInfo ColdBorderField = AccessTools.Field(typeof(AgentProfile), "_coldTempBorder");
        private static readonly FieldInfo HotBorderField = AccessTools.Field(typeof(AgentProfile), "_hotTempBorder");

        private static readonly Dictionary<int, Vector3> LastPositions = new Dictionary<int, Vector3>();
        private static readonly Dictionary<int, ActionLease> ActiveLeases = new Dictionary<int, ActionLease>();
        private static readonly Dictionary<int, string> PendingScroungeItemByActor = new Dictionary<int, string>();
        private static readonly Dictionary<string, float> PairEncounterCooldown = new Dictionary<string, float>();
        private static readonly List<string> PendingEventJsons = new List<string>();
        private static readonly List<PendingPostCommAction> PendingCommActions = new List<PendingPostCommAction>();

        private static Vector3 lastPlayerPos;
        private static Vector3 recentPlayerMoveDelta;
        private static bool hasLastPlayerPos;
        private static int lastSimDay = -1;
        private static float nextPerceptionPushUnscaled;
        private static float nextAutonomousEvalUnscaled;

        // Single Primary Controlled Character (`ActiveControlledActorKey`)
        private static int activeControlledActorKey = -1;
        private static float lastCourtesySweepUnscaled;

        // Proactive Time / Proximity / Special Event Triggers + Adaptive Anti-Annoyance Backoff
        private static bool wasOutsideCloseContact = true;
        private static float lastProactiveFiredUnscaled = -999f;
        private static int unansweredProactiveCount;
        private static float lastRealLateNightCareUnscaled = -3600f;
        private static string lastGameTimeSlotKey = string.Empty;
        private static float lastCommentedPlayerActionUnscaled = -999f;
        private static float lastCommentedWeatherUnscaled = -999f;

        // Sensory Adaptation Cooldowns (prevents repeating "我好饿" / "好累" on every turn!)
        private static float lastHungerMentionUnscaled = -9999f;
        private static float lastTiredMentionUnscaled = -9999f;
        private static float lastDirtyMentionUnscaled = -9999f;
        private static float lastTempMentionUnscaled = -9999f;
        private static readonly Dictionary<int, float> LastStatFeedbackByActor = new Dictionary<int, float>();

        internal static bool IsMapReady()
        {
            return MapScene.IsInstance()
                && MapScene.Instance.isLoadEnd
                && !MapScene.Instance.IsLoading
                && Map.IsInstance()
                && Map.Instance.Player != null
                && Map.Instance.AgentTable != null;
        }

        internal static bool IsHSceneActive()
        {
            return Singleton<HSceneManager>.IsInstance() && HSceneManager.isHScene;
        }

        internal static void NotifyUserSpoke()
        {
            unansweredProactiveCount = 0;
        }

        internal static void NotifyTopicMentionedInSpeech(string text)
        {
            if (string.IsNullOrEmpty(text))
                return;
            float now = Time.unscaledTime;
            if (ContainsAny(text, new[] { "饿", "肚子", "吃饭", "吃点", "食物", "料理", "做饭" }))
                lastHungerMentionUnscaled = now;
            if (ContainsAny(text, new[] { "累", "疲倦", "困", "睡", "歇会", "休息" }))
                lastTiredMentionUnscaled = now;
            if (ContainsAny(text, new[] { "汗", "洗澡", "沐浴", "泡澡", "黏糊" }))
                lastDirtyMentionUnscaled = now;
            if (ContainsAny(text, new[] { "冷", "热", "凉", "晒" }))
                lastTempMentionUnscaled = now;
        }

        internal static int FindActorKey(AgentActor actor)
        {
            if (actor == null || !IsMapReady())
                return -1;
            foreach (KeyValuePair<int, AgentActor> kv in Map.Instance.AgentTable)
            {
                if (kv.Value == actor)
                    return kv.Key;
            }
            return -1;
        }

        internal static int GetActiveControlledActorKey()
        {
            int key;
            AgentActor girl = GetActiveControlledGirl(out key);
            return girl != null ? key : -1;
        }

        internal static string GetActiveControlledGirlName()
        {
            int key;
            AgentActor girl = GetActiveControlledGirl(out key);
            return girl != null ? girl.CharaName : "未分配";
        }

        internal static string GetActiveGirlLocationShort()
        {
            int key;
            AgentActor girl = GetActiveControlledGirl(out key);
            return girl != null ? DescribeLocationAndShelter(girl) : "未进入地图";
        }

        internal static bool IsIntimatePartner(AgentActor girl)
        {
            if (girl == null || girl.ChaControl == null)
                return false;
            if (VoiceCoordinator.IsSayaCharacter(girl.ChaControl))
                return true;
            int phase = girl.ChaControl.fileGameInfo != null ? girl.ChaControl.fileGameInfo.phase : 0;
            int favor = girl.ChaControl.fileGameInfo2 != null ? girl.ChaControl.fileGameInfo2.Favor : 0;
            return phase >= 2 || favor >= 50;
        }

        /// <summary>
        /// Checks whether `actorPos` is under an overhead roof/building (`RoofLayer`) or inside an indoor `MapArea`.
        /// Prevents nonsensical "let's go find a roof to hide from the rain!" lines when already indoors!
        /// </summary>
        internal static bool IsUnderRoofOrIndoors(Vector3 worldPos, Actor actor = null)
        {
            try
            {
                if (actor != null && (actor.AreaType == MapArea.AreaType.Indoor || actor.AreaType == MapArea.AreaType.Private))
                    return true;
                if (GameResources.IsInstance() && GameResources.Instance.DefinePack != null && GameResources.Instance.DefinePack.MapDefines != null)
                {
                    int roofMask = GameResources.Instance.DefinePack.MapDefines.RoofLayer;
                    if (roofMask != 0 && Physics.Raycast(worldPos + new Vector3(0f, 0.35f, 0f), Vector3.up, 85f, roofMask))
                        return true;
                }
            }
            catch
            {
            }
            return false;
        }

        /// <summary>
        /// Spatial &amp; Consciousness Plausibility Filter (v5.0):
        /// Eliminates "x-ray vision while asleep" and "seeing through solid house walls / cliffs":
        /// - Sleeping (`State.Type.Sleep`) or collapsed (`State.Type.Collapse`) girls NEVER witness outside events.
        /// - Bathing / toilet girls only perceive events in the immediate same room (`<= 4.5m`).
        /// - Enforces vertical floor/cliff height bound (`|dy| <= 3.8m`) and `MapLayer` wall line-of-sight for `> 4.2m`.
        /// </summary>
        internal static bool HasRealisticSightAwareness(AgentActor observer, Vector3 targetPos, float maxRadius)
        {
            if (observer == null)
                return false;

            State.Type st = observer.StateType;
            if (st == State.Type.Sleep || st == State.Type.Collapse)
                return false;

            Vector3 obsPos = observer.Position;
            float dist = Vector3.Distance(obsPos, targetPos);
            if (dist > maxRadius)
                return false;

            float dy = Mathf.Abs(obsPos.y - targetPos.y);
            if (dy > 3.8f)
                return false;

            if (st == State.Type.Bath || st == State.Type.Toilet)
                return dist <= 4.5f && dy <= 2.4f;

            if (dist <= 4.2f)
                return true;

            try
            {
                if (GameResources.IsInstance() && GameResources.Instance.DefinePack != null && GameResources.Instance.DefinePack.MapDefines != null)
                {
                    int mapMask = GameResources.Instance.DefinePack.MapDefines.MapLayer;
                    if (mapMask != 0)
                    {
                        Vector3 eyeA = obsPos + new Vector3(0f, 1.48f, 0f);
                        Vector3 eyeB = targetPos + new Vector3(0f, 1.42f, 0f);
                        if (!Physics.Linecast(eyeA, eyeB, mapMask))
                            return true;
                        // Second slightly higher sample so low railings/tables don't block genuine open sightlines
                        Vector3 highA = obsPos + new Vector3(0f, 1.76f, 0f);
                        Vector3 highB = targetPos + new Vector3(0f, 1.72f, 0f);
                        if (!Physics.Linecast(highA, highB, mapMask))
                            return true;
                        return false;
                    }
                }
            }
            catch
            {
            }
            return true;
        }

        internal static string DescribeLocationAndShelter(Actor subject)
        {
            if (subject == null || !IsMapReady())
                return "海岛";

            Vector3 pos = subject.Position;
            bool indoors = IsUnderRoofOrIndoors(pos, subject);
            string shelterTag = indoors ? "室内/屋檐下" : "露天户外";
            string landmark = string.Empty;
            float bestDist = float.MaxValue;

            try
            {
                PointManager pm = Map.Instance.PointAgent;
                Dictionary<int, string> baseNames = (GameResources.IsInstance() && GameResources.Instance.itemIconTables != null)
                    ? GameResources.Instance.itemIconTables.BaseName
                    : null;

                if (pm != null && pm.BasePoints != null)
                {
                    for (int i = 0; i < pm.BasePoints.Length; i++)
                    {
                        BasePoint bp = pm.BasePoints[i];
                        if (bp == null) continue;
                        float d = Vector3.Distance(pos, bp.Position);
                        if (d < bestDist)
                        {
                            bestDist = d;
                            string resolvedName = null;
                            if (baseNames == null || !baseNames.TryGetValue(bp.ID, out resolvedName) || string.IsNullOrEmpty(resolvedName))
                                resolvedName = bp.IsHousing ? ("据点#" + (bp.ID + 1)) : ("地标#" + (bp.ID + 1));
                            landmark = resolvedName;
                        }
                    }
                }
            }
            catch
            {
            }

            if (string.IsNullOrEmpty(landmark))
                return "海岛探索区·" + shelterTag;
            if (bestDist <= 30f)
                return landmark + "·" + shelterTag;
            if (bestDist <= 85f)
                return landmark + "周边·" + shelterTag;
            return "远离据点的海岛野外·" + shelterTag;
        }

        /// <summary>
        /// Closed-Loop Conversational Gameplay Feedback (v5.0):
        /// Translates meaningful free-chat emotional resonance &amp; accepted co-interactions into balanced
        /// AI-Syoujyo stats (`Mood`, `Favor`, `Reliability`/`Sociability`/`Pheromone` FlavorSkills, and
        /// easing `Lonely` desire), while strictly respecting native `ParameterLock` and a 22s per-actor cap!
        /// </summary>
        internal static void ApplyConversationalGameplayFeedback(
            AgentActor girl,
            string emotion,
            float blush,
            string executedAction,
            bool wasUserInitiated)
        {
            if (girl == null || girl.AgentData == null || girl.ChaControl == null)
                return;
            if (DearLinkPlugin.EnableGameplayStatFeedbackEntry != null && !DearLinkPlugin.EnableGameplayStatFeedbackEntry.Value)
                return;

            try
            {
                if (girl.AgentData.ParameterLock)
                    return;
                if (Manager.Config.GameData != null && Manager.Config.GameData.ParameterLock)
                    return;

                int key = FindActorKey(girl);
                float now = Time.unscaledTime;
                float prevTs;
                if (key >= 0 && LastStatFeedbackByActor.TryGetValue(key, out prevTs) && (now - prevTs) < 22f)
                    return;
                if (key >= 0)
                    LastStatFeedbackByActor[key] = now;

                string emo = (emotion ?? "neutral").ToLowerInvariant();
                string act = executedAction ?? "none";
                bool hasCoAction = act == "follow_player" || act == "date_pair_walk"
                    || act.StartsWith("invite_");

                Dictionary<int, float> stats = girl.AgentData.StatsTable;
                ChaFileGameInfo2 g2 = girl.ChaControl.fileGameInfo2;

                // Always ease `Lonely` desire when Doctor actually talks with her!
                if (wasUserInitiated && girl.AgentData.DesireTable != null)
                {
                    int lonelyKey = Desire.GetDesireKey(Desire.Type.Lonely);
                    float curLonely;
                    if (lonelyKey >= 0 && girl.AgentData.DesireTable.TryGetValue(lonelyKey, out curLonely) && curLonely > 10f)
                        girl.SetDesire(lonelyKey, curLonely * 0.45f);
                }

                if (emo == "angry" || emo == "sad")
                {
                    if (stats != null && stats.ContainsKey((int)StatusType.Mood))
                        stats[(int)StatusType.Mood] = Mathf.Clamp(stats[(int)StatusType.Mood] - 3.0f, 5f, 100f);
                    return;
                }

                float moodDelta = (emo == "happy" || emo == "tender" || hasCoAction) ? 4.5f : (wasUserInitiated ? 2.0f : 0f);
                if (moodDelta > 0f && stats != null && stats.ContainsKey((int)StatusType.Mood))
                    stats[(int)StatusType.Mood] = Mathf.Clamp(stats[(int)StatusType.Mood] + moodDelta, 0f, 100f);

                if (!wasUserInitiated && !hasCoAction)
                    return;

                if (emo == "shy" || blush >= 0.45f || act == "date_pair_walk" || act == "invite_h")
                {
                    if (g2 != null)
                        g2.Favor = Mathf.Clamp(g2.Favor + 2, 0, 100);
                    girl.AddFlavorSkill(FlavorType.Pheromone, 2);
                    if (IsIntimatePartner(girl) && stats != null && stats.ContainsKey((int)StatusType.Immoral))
                        stats[(int)StatusType.Immoral] = Mathf.Clamp(stats[(int)StatusType.Immoral] + 2.5f, 0f, 100f);
                }
                else if (emo == "happy" || emo == "tender" || hasCoAction)
                {
                    if (g2 != null)
                        g2.Favor = Mathf.Clamp(g2.Favor + 2, 0, 100);
                    girl.AddFlavorSkill(FlavorType.Reliability, 2);
                    girl.AddFlavorSkill(FlavorType.Sociability, 1);
                }
                else if (wasUserInitiated)
                {
                    if (g2 != null)
                        g2.Favor = Mathf.Clamp(g2.Favor + 1, 0, 100);
                    girl.AddFlavorSkill(FlavorType.Sociability, 1);
                }
            }
            catch
            {
            }
        }

        internal static AgentActor GetActiveControlledGirl(out int actorKey)
        {
            actorKey = -1;
            if (!IsMapReady())
                return null;

            AgentActor current;
            if (activeControlledActorKey >= 0 && Map.Instance.AgentTable.TryGetValue(activeControlledActorKey, out current) && current != null)
            {
                actorKey = activeControlledActorKey;
                return current;
            }

            int firstKey = -1;
            AgentActor firstGirl = null;
            foreach (KeyValuePair<int, AgentActor> kv in Map.Instance.AgentTable)
            {
                if (kv.Value == null || kv.Value.ChaControl == null)
                    continue;
                if (firstGirl == null)
                {
                    firstKey = kv.Key;
                    firstGirl = kv.Value;
                }
                if (VoiceCoordinator.IsSayaCharacter(kv.Value.ChaControl))
                {
                    activeControlledActorKey = kv.Key;
                    actorKey = kv.Key;
                    return kv.Value;
                }
            }

            if (firstGirl != null)
            {
                activeControlledActorKey = firstKey;
                actorKey = firstKey;
                return firstGirl;
            }
            return null;
        }

        internal static void SetActiveControlledActor(int actorKey, string reason)
        {
            if (!IsMapReady())
                return;
            AgentActor target;
            if (!Map.Instance.AgentTable.TryGetValue(actorKey, out target) || target == null)
                return;
            if (activeControlledActorKey == actorKey)
                return;

            if (activeControlledActorKey >= 0 && ActiveLeases.ContainsKey(activeControlledActorKey))
            {
                AgentActor prev;
                Map.Instance.AgentTable.TryGetValue(activeControlledActorKey, out prev);
                ReleaseLease(activeControlledActorKey, prev, true);
            }

            activeControlledActorKey = actorKey;
            wasOutsideCloseContact = true;
            unansweredProactiveCount = 0;
            DearLinkPlugin.Log.LogInfo("[DearLink] Active controlled character -> " + target.CharaName + " (" + reason + ")");
        }

        internal static void NotifyUserContactWithGirl(AgentActor girl, int key)
        {
            if (girl == null || key < 0)
                return;
            unansweredProactiveCount = 0;
            if (VoiceCoordinator.IsSayaCharacter(girl.ChaControl))
            {
                activeControlledActorKey = key;
            }
            else if (DearLinkPlugin.AllowModelSwitchFocusEntry != null && DearLinkPlugin.AllowModelSwitchFocusEntry.Value)
            {
                SetActiveControlledActor(key, "玩家主动上前接触");
            }
        }

        /// <summary>
        /// Complete classification of ALL 27 player-targeting courtship, seduction, reverse-rape,
        /// H-invitation, co-sleep/yobai, date-invitation, gift/gimme pestering, and forced encounter modes.
        /// Non-active girls are still 100% free to eat, cook, bathe, sleep, gather, and socialize with OTHER NPC girls!
        /// </summary>
        internal static bool IsPlayerIntrusiveActionType(Desire.ActionType mode)
        {
            switch (mode)
            {
                // Courtship / H / Seduction / Yobai / Reverse-Rape
                case Desire.ActionType.SearchH:
                case Desire.ActionType.SearchRevRape:
                case Desire.ActionType.ReverseRape:
                case Desire.ActionType.TakeHPoint:
                case Desire.ActionType.InviteSleepH:
                case Desire.ActionType.TakeSleepHPoint:
                case Desire.ActionType.ComeSleepTogether:
                case Desire.ActionType.ChaseYobai:
                // Unsolicited Co-Activity / Date Invitations to Player
                case Desire.ActionType.InviteSleep:
                case Desire.ActionType.TakeSleepPoint:
                case Desire.ActionType.InviteEat:
                case Desire.ActionType.TakeEatPoint:
                case Desire.ActionType.InviteBreak:
                case Desire.ActionType.TakeBreakPoint:
                case Desire.ActionType.ChaseToPairWalk:
                // Forced Talk / Gift / Gimme / Peeping / Yandere Interruptions
                case Desire.ActionType.SearchPlayerToTalk:
                case Desire.ActionType.ChaseToTalk:
                case Desire.ActionType.Encounter:
                case Desire.ActionType.WithPlayer:
                case Desire.ActionType.SearchGift:
                case Desire.ActionType.GiftForceEncounter:
                case Desire.ActionType.GiftStandby:
                case Desire.ActionType.SearchBirthdayGift:
                case Desire.ActionType.BirthdayGift:
                case Desire.ActionType.SearchGimme:
                case Desire.ActionType.Ovation:
                case Desire.ActionType.PhotoEncounter:
                case Desire.ActionType.FoundPeeping:
                case Desire.ActionType.YandereWarp:
                    return true;
                default:
                    return false;
            }
        }

        internal static bool IsCourtesyProtectedNonActiveGirl(AgentActor candidate)
        {
            if (DearLinkPlugin.EnabledEntry == null || !DearLinkPlugin.EnabledEntry.Value)
                return false;
            if (DearLinkPlugin.SoftCourtesyOtherGirlsEntry == null || !DearLinkPlugin.SoftCourtesyOtherGirlsEntry.Value)
                return false;
            if (!IsMapReady() || candidate == null)
                return false;

            int activeKey;
            AgentActor activeGirl = GetActiveControlledGirl(out activeKey);
            if (activeGirl == null || candidate == activeGirl)
                return false;

            PlayerActor player = Map.Instance.Player;
            if (player == null)
                return false;

            // Never block if the player explicitly initiated conversation or pairing with this candidate!
            if (player.CommCompanion == candidate || player.Partner == candidate)
                return false;

            return true;
        }

        /// <summary>
        /// Politely treats a non-active girl's courtship / invitation / approach as "already declined":
        /// clears her H / Lonely / Gift / Want desires and player sight target so she doesn't re-roll
        /// `SearchH` or `SearchPlayerToTalk` on the very next tick, returning her to peaceful island ecology.
        /// </summary>
        internal static void ApplyPoliteAutoRejectionState(AgentActor other)
        {
            if (other == null)
                return;
            try
            {
                other.ClearDesire(Desire.Type.H);
                other.ClearDesire(Desire.Type.Lonely);
                other.ClearDesire(Desire.Type.Gift);
                other.ClearDesire(Desire.Type.Want);

                PlayerActor player = IsMapReady() ? Map.Instance.Player : null;
                if (other.TargetInSightActor != null && (player == null || other.TargetInSightActor == player))
                    other.TargetInSightActor = null;
                if (other.CommandPartner != null && (player == null || other.CommandPartner == player))
                    other.CommandPartner = null;

                other.MotivationInEncounter = 0f;
                other.StopPlayerPatrol();

                if (other.AgentData != null)
                {
                    other.AgentData.LockTalk = true;
                    other.AgentData.TalkElapsedTime = 0f;
                }
            }
            catch
            {
            }
        }

        internal static bool ShouldBlockOtherGirlInterruption(AgentActor candidate, Desire.ActionType incomingMode)
        {
            if (!IsPlayerIntrusiveActionType(incomingMode))
                return false;
            if (!IsCourtesyProtectedNonActiveGirl(candidate))
                return false;

            ApplyPoliteAutoRejectionState(candidate);
            return true;
        }

        internal static string GetActiveLeaseSummary(int actorKey)
        {
            ActionLease lease;
            return ActiveLeases.TryGetValue(actorKey, out lease) ? lease.Intent : string.Empty;
        }

        internal static void Tick()
        {
            if (!IsMapReady())
            {
                ActiveLeases.Clear();
                LastPositions.Clear();
                PendingScroungeItemByActor.Clear();
                PendingCommActions.Clear();
                IslandEventJournal.ClearOnMapUnload();
                activeControlledActorKey = -1;
                hasLastPlayerPos = false;
                lastSimDay = -1;
                unansweredProactiveCount = 0;
                return;
            }

            if (IsHSceneActive())
            {
                PendingCommActions.Clear();
                if (ActiveLeases.Count > 0)
                    ReleaseAllLeases(false);
                return;
            }

            IslandEventJournal.Tick();
            DrainPendingPostCommActions();
            DetectTeleportsAndMaintainLeases();
            MaintainSoftCourtesyModeOnOtherGirls();
            DetectDiscreteIslandEvents();
            CheckProactiveTimeAndProximityTriggers();

            if (Time.unscaledTime >= nextPerceptionPushUnscaled || PendingEventJsons.Count > 0)
            {
                nextPerceptionPushUnscaled = Time.unscaledTime + PerceptionSyncIntervalUnscaled;
                int activeKey;
                AgentActor activeGirl = GetActiveControlledGirl(out activeKey);
                string snap = BuildWorldSnapshotJson(activeGirl, true, string.Empty);
                if (!string.IsNullOrEmpty(snap))
                    BridgeClient.PushPerceptionAsync(snap, ApplyDownwardCommands);
            }
        }

        private static void MaintainSoftCourtesyModeOnOtherGirls()
        {
            if (DearLinkPlugin.SoftCourtesyOtherGirlsEntry != null && !DearLinkPlugin.SoftCourtesyOtherGirlsEntry.Value)
                return;
            if (Time.unscaledTime < lastCourtesySweepUnscaled)
                return;
            lastCourtesySweepUnscaled = Time.unscaledTime + 1.0f;

            PlayerActor player = Map.Instance.Player;
            int activeKey;
            AgentActor activeGirl = GetActiveControlledGirl(out activeKey);
            if (player == null || activeGirl == null)
                return;

            foreach (KeyValuePair<int, AgentActor> kv in Map.Instance.AgentTable)
            {
                AgentActor other = kv.Value;
                if (other == null || other == activeGirl || player.CommCompanion == other || player.Partner == other)
                    continue;

                // Clear any lingering player lock-on sight target before native UpdateEncounter / courtship fires!
                if (other.TargetInSightActor == player)
                {
                    ApplyPoliteAutoRejectionState(other);
                }

                // If another girl already entered ANY courtship / H / invitation / talk / pestering mode,
                // treat as politely declined and return her to peaceful Normal island life!
                if (IsPlayerIntrusiveActionType(other.Mode))
                {
                    try
                    {
                        ApplyPoliteAutoRejectionState(other);
                        other.ChangeBehavior(Desire.ActionType.Normal);
                    }
                    catch
                    {
                    }
                    continue;
                }

                // If player is actively conversing or paired with activeGirl and an idle girl crowds within 2.8m, nudge her to give space
                if ((player.CommCompanion == activeGirl || player.Partner == activeGirl)
                    && other.StateType != State.Type.Sleep && other.StateType != State.Type.Bath && other.StateType != State.Type.Cook
                    && other.CurrentPoint == null
                    && Vector3.Distance(other.Position, player.Position) < 2.8f)
                {
                    try
                    {
                        ApplyPoliteAutoRejectionState(other);
                        other.ChangeBehavior(Desire.ActionType.SearchBreak);
                    }
                    catch
                    {
                    }
                }
            }
        }

        private static float ComputeAdaptiveProactiveCooldown()
        {
            if (unansweredProactiveCount <= 0)
                return 52f;
            if (unansweredProactiveCount == 1)
                return 145f;
            return 310f;
        }

        private static void FireTrackedProactive(AgentActor girl, int girlKey, string triggerKind, string promptHint)
        {
            lastProactiveFiredUnscaled = Time.unscaledTime;
            unansweredProactiveCount = Mathf.Min(4, unansweredProactiveCount + 1);
            NativeDialogueUI.TriggerProactiveMessage(girl, girlKey, triggerKind, promptHint);
        }

        private static void CheckProactiveTimeAndProximityTriggers()
        {
            if (DearLinkPlugin.EnableProactiveSpeechEntry != null && !DearLinkPlugin.EnableProactiveSpeechEntry.Value)
                return;
            if (NativeDialogueUI.IsWaitingOrSpeaking || NativeDialogueUI.IsBarOpen)
                return;

            int activeKey;
            AgentActor activeGirl = GetActiveControlledGirl(out activeKey);
            PlayerActor player = Map.Instance.Player;
            if (activeGirl == null || player == null)
                return;

            State.Type st = activeGirl.StateType;
            if (st == State.Type.Sleep || st == State.Type.Bath || st == State.Type.Collapse || st == State.Type.Toilet)
                return;
            if (player.CommCompanion != null && player.CommCompanion != activeGirl)
                return;

            // Respect when Doctor is concentrating on fishing, building, menus, crafting, etc.!
            if (IslandEventJournal.IsPlayerBusyWithFocusedTask(player))
                return;

            float dist = Vector3.Distance(activeGirl.Position, player.Position);
            if (dist > 8.0f)
                wasOutsideCloseContact = true;

            // Plausibility check: never trigger proactive dialogue across cliffs/floors or solid house walls!
            if (!HasRealisticSightAwareness(activeGirl, player.Position, 15.5f))
                return;

            float sinceChat = Time.unscaledTime - NativeDialogueUI.LastDialogueActivityUnscaled;
            float sinceProactive = Time.unscaledTime - lastProactiveFiredUnscaled;
            float adaptiveCooldown = ComputeAdaptiveProactiveCooldown();

            // 1. Physical close-proximity face-to-face contact (`>8m -> <=2.6m`):
            // Prioritizes special witnessed / afterglow / just-finished-activity topics!
            if (wasOutsideCloseContact && dist <= 2.6f && player.CommCompanion == null && sinceChat >= 24f && sinceProactive >= 35f)
            {
                wasOutsideCloseContact = false;
                if (DearLinkPlugin.AutoOpenOnContactEntry == null || DearLinkPlugin.AutoOpenOnContactEntry.Value)
                    NativeDialogueUI.OpenInputBar(activeGirl, activeKey);

                SpecialTopicHook contactHook = IslandEventJournal.TryConsumeSpecialProactiveTopic(activeGirl.CharaName);
                if (contactHook != null)
                {
                    FireTrackedProactive(activeGirl, activeKey, "special_" + contactHook.TriggerKind, contactHook.PromptHint);
                }
                else
                {
                    FireTrackedProactive(
                        activeGirl,
                        activeKey,
                        "close_contact",
                        "博士刚刚走到你面前不到 2.5 米处与你照面，请结合当前所在场所、你们之前共同发生过的互动或刚做完的事自然开口（不要每次只说天气或肚子饿）");
                }
                return;
            }

            if (dist > 15f || sinceChat < 36f || sinceProactive < adaptiveCooldown)
                return;

            // 2. Native-inspired Special Event Dialogue Hook (witnessed Doctor with another girl,
            //    Saya just finished cooking/bathing/waking/recovering, or recent intimate afterglow)!
            SpecialTopicHook pendingSpecial = IslandEventJournal.TryConsumeSpecialProactiveTopic(activeGirl.CharaName);
            if (pendingSpecial != null && dist <= 13f)
            {
                FireTrackedProactive(activeGirl, activeKey, "special_" + pendingSpecial.TriggerKind, pendingSpecial.PromptHint);
                return;
            }

            // 3. Doctor just finished a visible activity nearby (`Fishing`, `Cook`, `Craft`, `Housing`, `Photo`)
            //    If they had a pending deferred promise ("等忙完一起去吃饭/散步"), fulfill it right now!
            if (dist <= 13f
                && !string.IsNullOrEmpty(IslandEventJournal.LastCompletedPlayerAction)
                && IslandEventJournal.LastCompletedPlayerActionUnscaled > lastCommentedPlayerActionUnscaled
                && (Time.unscaledTime - IslandEventJournal.LastCompletedPlayerActionUnscaled) >= 2.0f
                && (Time.unscaledTime - IslandEventJournal.LastCompletedPlayerActionUnscaled) <= 22f)
            {
                lastCommentedPlayerActionUnscaled = Time.unscaledTime;
                string pendingPromise = IslandEventJournal.TryConsumePendingPromiseForGirl(activeGirl.CharaName);
                if (!string.IsNullOrEmpty(pendingPromise))
                {
                    FireTrackedProactive(
                        activeGirl,
                        activeKey,
                        "promise_follow_up",
                        "你在近处看到博士刚刚忙完了「" + IslandEventJournal.LastCompletedPlayerAction + "」，而你们刚才约好了「" + pendingPromise + "」，请开心地主动提起并邀请博士一起去兑现约定");
                }
                else
                {
                    FireTrackedProactive(
                        activeGirl,
                        activeKey,
                        "observed_player_action",
                        "你在近处看到博士刚刚结束了「" + IslandEventJournal.LastCompletedPlayerAction + "」，请自然搭话关心成果或提议接下来一起做点什么");
                }
                return;
            }

            // 4. Sudden Rain / Storm reaction when within 15m -> distinguishes outdoors vs already indoors under a roof!
            if ((IslandEventJournal.LastWeatherChange == Weather.Rain || IslandEventJournal.LastWeatherChange == Weather.Storm)
                && IslandEventJournal.LastWeatherChangeUnscaled > lastCommentedWeatherUnscaled
                && (Time.unscaledTime - IslandEventJournal.LastWeatherChangeUnscaled) < 25f)
            {
                lastCommentedWeatherUnscaled = Time.unscaledTime;
                bool girlIndoors = IsUnderRoofOrIndoors(activeGirl.Position, activeGirl);
                bool playerIndoors = IsUnderRoofOrIndoors(player.Position, player);
                if (!girlIndoors || !playerIndoors)
                {
                    FireTrackedProactive(
                        activeGirl,
                        activeKey,
                        "weather_change_shelter",
                        "岛上刚刚突然变天下雨了而你们还在露天户外，请主动招呼附近的博士一起去屋檐下或室内坐下避雨（可搭配 action: invite_break）");
                }
                else
                {
                    FireTrackedProactive(
                        activeGirl,
                        activeKey,
                        "weather_change_indoors",
                        "外面刚刚下起雨来了，幸好你和博士此刻已经在室内屋檐下不会被淋湿，请自然感叹一句在屋里听雨很惬意（不要再说去找屋檐避雨）");
                }
                return;
            }

            if (sinceChat < 80f || sinceProactive < Mathf.Max(95f, adaptiveCooldown))
                return;

            // 5. Real-world late-night care (23:30 ~ 04:30 local clock, max once every 50 min)
            DateTime realNow = DateTime.Now;
            bool isRealLateNight = (realNow.Hour == 23 && realNow.Minute >= 30) || realNow.Hour < 5;
            if (isRealLateNight && (Time.unscaledTime - lastRealLateNightCareUnscaled) >= 3000f)
            {
                lastRealLateNightCareUnscaled = Time.unscaledTime;
                FireTrackedProactive(
                    activeGirl,
                    activeKey,
                    "real_late_night",
                    "现实时间已是深夜 " + realNow.ToString("HH:mm") + "，请温柔自然地关心还在玩游戏的博士别太熬夜");
                return;
            }

            // 6. In-game time-of-day / mealtime co-interaction invitations (relationship-stage aware!)
            if (unansweredProactiveCount >= 2)
                return;

            try
            {
                EnvironmentSimulator sim = Map.Instance.Simulator;
                if (sim != null)
                {
                    int h = sim.Now.Hour;
                    string slot = (h >= 6 && h <= 8) ? "morning"
                        : (h == 12) ? "noon_meal"
                        : (h >= 18 && h <= 19) ? "evening_meal"
                        : (h >= 22) ? "night_rest"
                        : string.Empty;

                    if (!string.IsNullOrEmpty(slot))
                    {
                        string slotKey = sim.Now.DayOfYear + "_" + slot;
                        if (slotKey != lastGameTimeSlotKey)
                        {
                            lastGameTimeSlotKey = slotKey;
                            bool intimate = IsIntimatePartner(activeGirl);
                            string hint = slot == "morning" ? "现在是海岛清晨，主动向附近的博士道早安，问问今天想一起去哪里转转"
                                : slot == "noon_meal" ? "到了海岛正午时分，主动问附近的博士要不要一起去吃点东西（可搭配 action: invite_eat）"
                                : slot == "evening_meal" ? "海岛到了傍晚时分，主动和附近的博士聊聊今天一起做过的事或约他一起吃晚饭"
                                : (intimate
                                    ? "海岛夜深了，主动轻声问附近的博士要不要一起回屋休息（可搭配 action: invite_sleep）"
                                    : "海岛夜深了，礼貌温柔地跟附近的博士道声晚安，提醒他早点休息");
                            FireTrackedProactive(activeGirl, activeKey, "game_time_" + slot, hint);
                        }
                    }
                }
            }
            catch
            {
            }
        }

        internal static void ScheduleOrExecuteIntent(AgentActor girl, int actorKey, string intent, string speakerName, string replyText)
        {
            if (girl == null || string.IsNullOrEmpty(intent) || intent == "none")
                return;
            if (!IsMapReady() || IsHSceneActive())
                return;

            PlayerActor player = Map.Instance.Player;
            bool inCommWithGirl = player != null && player.CommCompanion == girl;
            if (!inCommWithGirl)
            {
                bool ok = TryExecuteIntent(girl, actorKey, intent, true);
                if (ok)
                {
                    string actDesc = IslandEventJournal.DescribeIntentChinese(intent);
                    if (!string.IsNullOrEmpty(actDesc))
                        MapUIContainer.AddNotify("「" + girl.CharaName + "」" + actDesc);
                }
                return;
            }

            for (int i = PendingCommActions.Count - 1; i >= 0; i--)
            {
                if (PendingCommActions[i].Girl == girl)
                    PendingCommActions.RemoveAt(i);
            }

            PendingCommActions.Add(new PendingPostCommAction
            {
                Girl = girl,
                ActorKey = actorKey,
                Intent = intent,
                SpeakerName = speakerName,
                ReplyText = replyText,
                Stage = 0,
                ExecuteAtUnscaledTime = Time.unscaledTime + 0.80f
            });
        }

        /// <summary>
        /// Two-stage post-communication handoff:
        /// Stage 0 exits native communication (`EndCommunication`), which internally schedules a
        /// `NextFrame` behavior tree transition to `Normal`/`PrevMode`.
        /// Stage 1 waits `0.18s` for `EndCommunication` to settle, then executes our preemptive
        /// `TryExecuteIntent` so the character reliably aborts her prior task and performs the agreed action!
        /// </summary>
        private static void DrainPendingPostCommActions()
        {
            if (PendingCommActions.Count == 0)
                return;

            for (int i = PendingCommActions.Count - 1; i >= 0; i--)
            {
                PendingPostCommAction item = PendingCommActions[i];
                if (Time.unscaledTime < item.ExecuteAtUnscaledTime)
                    continue;

                if (item.Girl == null || !IsMapReady() || IsHSceneActive())
                {
                    PendingCommActions.RemoveAt(i);
                    continue;
                }

                PlayerActor player = Map.Instance.Player;
                if (item.Stage == 0)
                {
                    if (player != null && player.CommCompanion == item.Girl)
                    {
                        ExitCommunicationCleanly(item.Girl);
                        item.Stage = 1;
                        item.ExecuteAtUnscaledTime = Time.unscaledTime + 0.18f;
                        if (!string.IsNullOrEmpty(item.ReplyText))
                            NativeDialogueUI.ShowAmbientCaptionAfterCommExit(item.SpeakerName, item.ReplyText);
                        continue;
                    }
                    item.Stage = 1;
                }

                PendingCommActions.RemoveAt(i);
                bool ok = TryExecuteIntent(item.Girl, item.ActorKey, item.Intent, true);
                if (ok)
                {
                    string actDesc = IslandEventJournal.DescribeIntentChinese(item.Intent);
                    if (!string.IsNullOrEmpty(actDesc))
                        MapUIContainer.AddNotify("「" + item.Girl.CharaName + "」" + actDesc);
                }
            }
        }

        private static void ExitCommunicationCleanly(AgentActor girl)
        {
            try
            {
                MapUIContainer.SetActiveChoiceUI(false);
                NativeDialogueUI.CloseInputBar();
                if (EndCommunicationMethod != null)
                    EndCommunicationMethod.Invoke(girl, null);

                PlayerActor player = Map.Instance.Player;
                if (player != null)
                {
                    if (player.CommCompanion == girl)
                        player.CommCompanion = null;
                    if (Singleton<Manager.ADV>.IsInstance() && Singleton<Manager.ADV>.Instance.TargetCharacter == girl)
                        Singleton<Manager.ADV>.Instance.TargetCharacter = null;
                }
            }
            catch (Exception ex)
            {
                DearLinkPlugin.Log.LogWarning("[DearLink] ExitCommunicationCleanly warning: " + ex.Message);
            }
        }

        private static void DetectDiscreteIslandEvents()
        {
            try
            {
                EnvironmentSimulator sim = Map.Instance.Simulator;
                if (sim != null)
                {
                    int day = sim.Now.DayOfYear;
                    if (lastSimDay >= 0 && day != lastSimDay)
                    {
                        IslandEventJournal.RecordGlobalEvent("海岛迎来了新的一天", 0.30f, 15f);
                        EnqueueEvent("{\"type\":\"day_transition\"}");
                    }
                    lastSimDay = day;
                }
            }
            catch
            {
            }

            List<KeyValuePair<int, AgentActor>> allGirls = new List<KeyValuePair<int, AgentActor>>();
            foreach (KeyValuePair<int, AgentActor> kv in Map.Instance.AgentTable)
            {
                int key = kv.Key;
                AgentActor actor = kv.Value;
                if (actor == null || actor.AgentData == null)
                    continue;
                allGirls.Add(kv);

                ItemScrounge scrounge = actor.AgentData.ItemScrounge;
                bool activeReq = scrounge != null && scrounge.isEvent && !scrounge.isEnd && scrounge.ItemList != null && scrounge.ItemList.Count > 0;
                if (activeReq)
                {
                    if (!PendingScroungeItemByActor.ContainsKey(key))
                        PendingScroungeItemByActor[key] = IslandEventJournal.ResolveStuffItemName(scrounge.ItemList[0]);
                }
                else if (PendingScroungeItemByActor.ContainsKey(key))
                {
                    string deliveredItem = PendingScroungeItemByActor[key];
                    PendingScroungeItemByActor.Remove(key);
                    // Compatibility guard for `AI1116_AgentWelfare.dll` (`[Item requests] Auto deliver = true`):
                    // Only attribute a wish fulfillment to the Doctor if the Doctor was actually right beside/conversing
                    // with her (not when `AutoItemRequests.TryComplete` auto-deducted items from remote storage!).
                    PlayerActor pl = Map.Instance.Player;
                    bool playerPresentForHandOver = pl != null
                        && (pl.CommCompanion == actor || Vector3.Distance(actor.Position, pl.Position) <= 4.2f);
                    if (playerPresentForHandOver)
                    {
                        IslandEventJournal.RecordSharedPlayerEvent(
                            actor.CharaName,
                            "心愿物品「" + deliveredItem + "」得到了博士的满足",
                            0.92f,
                            160f,
                            "witnessed_wish_gift_other");
                        EnqueueEvent("{"
                            + "\"type\":\"item_delivered\","
                            + "\"actor_key\":" + key + ","
                            + "\"girl_name\":\"" + BridgeClient.JsonEscape(actor.CharaName) + "\","
                            + "\"item_name\":\"" + BridgeClient.JsonEscape(deliveredItem) + "\""
                            + "}");
                    }
                }
            }

            for (int i = 0; i < allGirls.Count; i++)
            {
                for (int j = i + 1; j < allGirls.Count; j++)
                {
                    AgentActor a = allGirls[i].Value;
                    AgentActor b = allGirls[j].Value;
                    if (Vector3.Distance(a.Position, b.Position) > 3.2f)
                        continue;
                    bool socialState = a.StateType == State.Type.Commun || b.StateType == State.Type.Commun
                        || a.Mode == Desire.ActionType.WalkWithAgent || b.Mode == Desire.ActionType.WalkWithAgent;
                    if (!socialState)
                        continue;

                    string pairId = allGirls[i].Key < allGirls[j].Key
                        ? allGirls[i].Key + "_" + allGirls[j].Key
                        : allGirls[j].Key + "_" + allGirls[i].Key;
                    float prevTs;
                    if (PairEncounterCooldown.TryGetValue(pairId, out prevTs) && (Time.unscaledTime - prevTs) < 420f)
                        continue;
                    PairEncounterCooldown[pairId] = Time.unscaledTime;

                    IslandEventJournal.RecordNpcPairEvent(a, b, "在岛上偶遇闲聊了几句", 60f);
                    EnqueueEvent("{"
                        + "\"type\":\"girl_encounter\","
                        + "\"persona_a\":\"npc_" + BridgeClient.JsonEscape(a.CharaName) + "\","
                        + "\"name_a\":\"" + BridgeClient.JsonEscape(a.CharaName) + "\","
                        + "\"persona_b\":\"npc_" + BridgeClient.JsonEscape(b.CharaName) + "\","
                        + "\"name_b\":\"" + BridgeClient.JsonEscape(b.CharaName) + "\""
                        + "}");
                }
            }
        }

        private static void EnqueueEvent(string evJson)
        {
            if (PendingEventJsons.Count < 8)
                PendingEventJsons.Add(evJson);
        }

        internal static AgentActor ResolveTargetGirl(out int actorKey)
        {
            actorKey = -1;
            if (!IsMapReady())
                return null;

            PlayerActor player = Map.Instance.Player;
            AgentActor commGirl = player.CommCompanion as AgentActor;
            if (commGirl == null && Singleton<Manager.ADV>.IsInstance())
                commGirl = Singleton<Manager.ADV>.Instance.TargetCharacter;

            if (commGirl != null)
            {
                actorKey = FindActorKey(commGirl);
                return commGirl;
            }

            int focusKey;
            AgentActor focusGirl = GetActiveControlledGirl(out focusKey);
            if (focusGirl != null && Vector3.Distance(focusGirl.Position, player.Position) <= 8f)
            {
                actorKey = focusKey;
                return focusGirl;
            }

            AgentActor best = null;
            float bestScore = float.MaxValue;
            Vector3 pPos = player.Position;
            Vector3 forward = player.CameraControl != null && player.CameraControl.CameraComponent != null
                ? player.CameraControl.CameraComponent.transform.forward
                : player.Forward;

            foreach (KeyValuePair<int, AgentActor> kv in Map.Instance.AgentTable)
            {
                AgentActor a = kv.Value;
                if (a == null || a.ChaControl == null)
                    continue;
                Vector3 delta = a.Position - pPos;
                float dist = delta.magnitude;
                if (dist > 12f)
                    continue;
                float anglePenalty = Vector3.Dot(forward.normalized, delta.normalized) > 0.35f ? 0f : 4f;
                float focusBonus = (kv.Key == focusKey) ? -2.5f : 0f;
                float score = dist + anglePenalty + focusBonus;
                if (score < bestScore)
                {
                    bestScore = score;
                    best = a;
                    actorKey = kv.Key;
                }
            }
            return best;
        }

        internal static string BuildChatRequestJsonForCha(ChaControl cha, int slotKey, string fallbackName, string message, bool autoChatFlag, string sceneMode)
        {
            ChaFileParameter param = cha != null ? cha.fileParam : null;
            ChaFile chaFile = cha != null ? cha.chaFile : null;
            string fullName = param != null && !string.IsNullOrEmpty(param.fullname) ? param.fullname : (fallbackName ?? string.Empty);
            string cardFile = chaFile != null ? Path.GetFileName(chaFile.charaFileName ?? string.Empty) : string.Empty;
            string dataId = chaFile != null ? (chaFile.dataID ?? string.Empty) : string.Empty;
            int personality = param != null ? param.personality : 0;
            int birthM = param != null ? param.birthMonth : 0;
            int birthD = param != null ? param.birthDay : 0;

            AgentActor matchingAgent = null;
            if (IsMapReady() && slotKey >= 0)
                Map.Instance.AgentTable.TryGetValue(slotKey, out matchingAgent);

            StringBuilder sb = new StringBuilder(2816);
            sb.Append("{");
            if (autoChatFlag)
                sb.Append("\"auto_chat\":true,");
            sb.Append("\"scene_mode\":\"").Append(BridgeClient.JsonEscape(sceneMode ?? "island")).Append("\",");
            if (!string.IsNullOrEmpty(message))
                sb.Append("\"message\":\"").Append(BridgeClient.JsonEscape(message)).Append("\",");
            sb.Append("\"girl\":{")
              .Append("\"slot_index\":").Append(slotKey).Append(",")
              .Append("\"fullname\":\"").Append(BridgeClient.JsonEscape(fullName)).Append("\",")
              .Append("\"data_id\":\"").Append(BridgeClient.JsonEscape(dataId)).Append("\",")
              .Append("\"card_file\":\"").Append(BridgeClient.JsonEscape(cardFile)).Append("\",")
              .Append("\"personality\":").Append(personality).Append(",")
              .Append("\"birth_month\":").Append(birthM).Append(",")
              .Append("\"birth_day\":").Append(birthD)
              .Append("},");
            if (sceneMode == "hscene")
                sb.Append("\"h_context\":\"").Append(BridgeClient.JsonEscape(HSceneLinkage.BuildHStateContextDescription())).Append("\",");
            sb.Append("\"perception\":").Append(BuildWorldSnapshotJson(matchingAgent, false, message ?? string.Empty));
            sb.Append("}");
            return sb.ToString();
        }

        internal static string BuildWorldSnapshotJson(AgentActor focusGirl, bool drainEvents, string chatQueryHint = "")
        {
            if (!IsMapReady())
                return "{}";

            PlayerActor player = Map.Instance.Player;
            Vector3 refPos = focusGirl != null ? focusGirl.Position : player.Position;
            string focusName = focusGirl != null ? focusGirl.CharaName : string.Empty;
            bool forChat = !drainEvents;

            string weatherDesc = DescribeEnvironment();
            string locationDesc = DescribeLocationAndShelter((Actor)focusGirl ?? (Actor)player);
            string selfFeeling = focusGirl != null ? DescribeBodyFeeling(focusGirl, forChat) : "状态平稳";
            bool allowModelSwitch = DearLinkPlugin.AllowModelSwitchFocusEntry != null && DearLinkPlugin.AllowModelSwitchFocusEntry.Value;

            StringBuilder sb = new StringBuilder(3200);
            sb.Append("{");
            sb.Append("\"weather_desc\":\"").Append(BridgeClient.JsonEscape(weatherDesc)).Append("\",");
            sb.Append("\"location_desc\":\"").Append(BridgeClient.JsonEscape(locationDesc)).Append("\",");
            sb.Append("\"real_local_time\":\"").Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm")).Append("\",");
            sb.Append("\"self_feeling\":\"").Append(BridgeClient.JsonEscape(selfFeeling)).Append("\",");
            sb.Append("\"in_comm\":").Append(player.CommCompanion != null ? "true" : "false").Append(",");
            sb.Append("\"active_focus_girl\":\"").Append(BridgeClient.JsonEscape(GetActiveControlledGirlName())).Append("\",");
            sb.Append("\"allow_model_switch_focus\":").Append(allowModelSwitch ? "true" : "false").Append(",");
            sb.Append("\"player_state\":").Append(BuildPlayerContextJson(focusGirl, player)).Append(",");

            if (focusGirl != null)
            {
                sb.Append("\"self_state\":").Append(BuildDetailedSelfStateJson(focusGirl, forChat)).Append(",");
                sb.Append("\"nearby_facilities\":").Append(BuildNearbyFacilitiesJson(focusGirl.Position)).Append(",");
            }

            List<string> timeline = IslandEventJournal.GetWitnessedTimelineForGirl(focusName, 14, chatQueryHint);
            sb.Append("\"session_events\":[");
            for (int i = 0; i < timeline.Count; i++)
            {
                if (i > 0) sb.Append(",");
                sb.Append("\"").Append(BridgeClient.JsonEscape(timeline[i])).Append("\"");
            }
            sb.Append("],");
            sb.Append("\"structured_events\":").Append(IslandEventJournal.BuildStructuredEventsJsonForGirl(focusName, 16)).Append(",");

            sb.Append("\"nearby_girls\":[");
            bool first = true;
            foreach (KeyValuePair<int, AgentActor> kv in Map.Instance.AgentTable)
            {
                AgentActor other = kv.Value;
                if (other == null || other == focusGirl)
                    continue;
                float distToObserver = Vector3.Distance(refPos, other.Position);
                float distToPlayer = Vector3.Distance(player.Position, other.Position);
                if (distToObserver > SensoryRadiusMeters && (!allowModelSwitch || distToPlayer > 24f))
                    continue;
                if (!first) sb.Append(",");
                first = false;
                sb.Append("{\"actor_key\":").Append(kv.Key)
                  .Append(",\"name\":\"").Append(BridgeClient.JsonEscape(other.CharaName))
                  .Append("\",\"distance_m\":").Append(Mathf.RoundToInt(distToObserver))
                  .Append(",\"distance_to_player_m\":").Append(Mathf.RoundToInt(distToPlayer))
                  .Append(",\"activity\":\"").Append(BridgeClient.JsonEscape(DescribeActivity(other))).Append("\"}");
            }
            sb.Append("]");

            if (drainEvents)
            {
                string autoJson = CollectAutonomousCandidateJson();
                if (!string.IsNullOrEmpty(autoJson))
                    sb.Append(",\"autonomous_candidate\":").Append(autoJson);

                if (PendingEventJsons.Count > 0)
                {
                    sb.Append(",\"events\":[");
                    for (int i = 0; i < PendingEventJsons.Count; i++)
                    {
                        if (i > 0) sb.Append(",");
                        sb.Append(PendingEventJsons[i]);
                    }
                    sb.Append("]");
                    PendingEventJsons.Clear();
                }
            }
            sb.Append("}");
            return sb.ToString();
        }

        private static string BuildPlayerContextJson(AgentActor observer, PlayerActor player)
        {
            if (player == null)
                return "{}";
            if (observer == null)
                return "{\"current_activity\":\"" + BridgeClient.JsonEscape(IslandEventJournal.DescribeLivePlayerActivity(player)) + "\"}";

            Vector3 toPlayer = player.Position - observer.Position;
            float dist = toPlayer.magnitude;
            string distStr = dist.ToString("0.0", CultureInfo.InvariantCulture);

            string zone = dist < 2.5f ? "贴身接触距离（近在咫尺）"
                : dist < 6.5f ? "就在身旁几步之内"
                : dist <= 22f ? "视线可及的不远处"
                : "距离较远（视线之外）";

            string orient = "站立或自由活动";
            bool isPaired = player.Partner == observer || observer.Mode == Desire.ActionType.Date;
            if (player.CommCompanion == observer)
                orient = "正与你面对面近距离交谈";
            else if (isPaired)
                orient = "正与你并肩同行";
            else if (dist <= 22f)
            {
                if (recentPlayerMoveDelta.sqrMagnitude > 0.02f)
                {
                    float approachDot = Vector3.Dot(recentPlayerMoveDelta.normalized, (-toPlayer).normalized);
                    if (approachDot > 0.45f) orient = "正朝你这边走来";
                    else if (approachDot < -0.45f) orient = "正往远处走开";
                }
                else
                {
                    float faceDot = Vector3.Dot(player.Forward.normalized, (-toPlayer).normalized);
                    orient = faceDot > 0.4f ? "正面向你这边" : "正背对或侧对着你";
                }
            }

            bool hasClearSight = HasRealisticSightAwareness(observer, player.Position, 24f);
            string liveAct = hasClearSight
                ? IslandEventJournal.DescribeLivePlayerActivity(player)
                : (dist <= 24f ? "与博士之间有墙壁或高低地形阻隔，暂时看不见博士具体在做什么" : "距离超过视线范围，暂时看不清博士在做什么");
            bool busy = IslandEventJournal.IsPlayerBusyWithFocusedTask(player);
            bool pIndoors = IsUnderRoofOrIndoors(player.Position, player);

            StringBuilder sb = new StringBuilder(340);
            sb.Append("{")
              .Append("\"distance_m\":").Append(distStr).Append(",")
              .Append("\"zone\":\"").Append(BridgeClient.JsonEscape(zone)).Append("\",")
              .Append("\"has_line_of_sight\":").Append(hasClearSight ? "true" : "false").Append(",")
              .Append("\"is_indoors\":").Append(pIndoors ? "true" : "false").Append(",")
              .Append("\"relative_orientation\":\"").Append(BridgeClient.JsonEscape(orient)).Append("\",")
              .Append("\"is_busy_focused\":").Append(busy ? "true" : "false").Append(",")
              .Append("\"current_activity\":\"").Append(BridgeClient.JsonEscape(liveAct)).Append("\"")
              .Append("}");
            return sb.ToString();
        }

        private static string CollectAutonomousCandidateJson()
        {
            if (DearLinkPlugin.AutonomousBehaviorEntry != null && !DearLinkPlugin.AutonomousBehaviorEntry.Value)
                return null;
            if (NativeDialogueUI.IsBarOpen || NativeDialogueUI.IsWaitingOrSpeaking)
                return null;
            if (Time.unscaledTime < nextAutonomousEvalUnscaled)
                return null;

            int baseInterval = DearLinkPlugin.AutonomousIntervalSecondsEntry != null
                ? Mathf.Clamp(DearLinkPlugin.AutonomousIntervalSecondsEntry.Value, 20, 180)
                : 45;
            // Apply mild anti-annoyance pacing stretch if Doctor hasn't engaged with recent proactive messages
            int effectiveInterval = unansweredProactiveCount >= 2 ? Mathf.Max(baseInterval, 85) : baseInterval;

            int key;
            AgentActor actor = GetActiveControlledGirl(out key);
            PlayerActor player = Map.Instance.Player;
            if (actor == null || key < 0)
                return null;

            bool allowSwitch = DearLinkPlugin.AllowModelSwitchFocusEntry != null && DearLinkPlugin.AllowModelSwitchFocusEntry.Value;
            bool canAct = CanActorDecideAutonomously(actor, key, player);
            if (!canAct && !allowSwitch)
                return null;

            nextAutonomousEvalUnscaled = Time.unscaledTime + effectiveInterval;

            ChaControl cha = actor.ChaControl;
            string dataId = (cha != null && cha.chaFile != null) ? (cha.chaFile.dataID ?? string.Empty) : string.Empty;
            int personality = (cha != null && cha.fileParam != null) ? cha.fileParam.personality : 0;
            List<string> witnessed = IslandEventJournal.GetWitnessedTimelineForGirl(actor.CharaName, 10, string.Empty);

            StringBuilder sb = new StringBuilder(1400);
            sb.Append("{")
              .Append("\"actor_key\":").Append(key).Append(",")
              .Append("\"can_act_now\":").Append(canAct ? "true" : "false").Append(",")
              .Append("\"unanswered_proactive_count\":").Append(unansweredProactiveCount).Append(",")
              .Append("\"fullname\":\"").Append(BridgeClient.JsonEscape(actor.CharaName)).Append("\",")
              .Append("\"data_id\":\"").Append(BridgeClient.JsonEscape(dataId)).Append("\",")
              .Append("\"personality\":").Append(personality).Append(",")
              .Append("\"self_feeling\":\"").Append(BridgeClient.JsonEscape(DescribeBodyFeeling(actor, false))).Append("\",")
              .Append("\"self_state\":").Append(BuildDetailedSelfStateJson(actor, false)).Append(",")
              .Append("\"player_state\":").Append(BuildPlayerContextJson(actor, player)).Append(",")
              .Append("\"nearby_facilities\":").Append(BuildNearbyFacilitiesJson(actor.Position)).Append(",")
              .Append("\"session_events\":[");
            for (int j = 0; j < witnessed.Count; j++)
            {
                if (j > 0) sb.Append(",");
                sb.Append("\"").Append(BridgeClient.JsonEscape(witnessed[j])).Append("\"");
            }
            sb.Append("]}");
            return sb.ToString();
        }

        private static bool CanActorDecideAutonomously(AgentActor actor, int actorKey, PlayerActor player)
        {
            if (actor == null || actor.AgentData == null)
                return false;
            if (player != null && player.CommCompanion == actor)
                return false;
            if (ActiveLeases.ContainsKey(actorKey))
                return false;

            State.Type st = actor.StateType;
            if (st == State.Type.Sleep || st == State.Type.Bath || st == State.Type.Toilet
                || st == State.Type.Cook || st == State.Type.Commun || st == State.Type.Collapse
                || st == State.Type.Cold || st == State.Type.Hurt)
                return false;

            if (actor.CurrentPoint != null || actor.IsEvent || actor.IsAdvEvent)
                return false;

            if ((player != null && player.Partner == actor) || actor.Mode == Desire.ActionType.Date)
                return false;

            return true;
        }

        /// <summary>
        /// Builds `self_state` JSON:
        /// - When `forChat == true`: suppresses noisy raw 0-100 physiological integers (`hunger: 38`) unless
        ///   a stat genuinely crossed its calibrated native action threshold AND is not on sensory-adaptation
        ///   cooldown! Instead exposes qualitative `body_summary`, relationship, and spatial state so the LLM
        ///   never fixates on mentioning hunger every single turn!
        /// - When `forChat == false` (autonomous background evaluation): exposes calibrated raw stats
        ///   (remapped above 60 if already on recent hunger/tiredness cooldown so she doesn't loop solo eating).
        /// </summary>
        private static string BuildDetailedSelfStateJson(AgentActor girl, bool forChat)
        {
            if (girl == null)
                return "{}";

            float hungerF = 65f, staminaF = 65f, moodF = 65f, tempF = 50f, motivationF = 65f, immoralF = 0f;
            bool isSick = false;
            if (girl.AgentData != null)
            {
                isSick = girl.AgentData.SickState != null && girl.AgentData.SickState.ID > -1;
                Dictionary<int, float> stats = girl.AgentData.StatsTable;
                if (stats != null)
                {
                    stats.TryGetValue((int)StatusType.Hunger, out hungerF);
                    stats.TryGetValue((int)StatusType.Physical, out staminaF);
                    stats.TryGetValue((int)StatusType.Mood, out moodF);
                    stats.TryGetValue((int)StatusType.Temperature, out tempF);
                    stats.TryGetValue((int)StatusType.Motivation, out motivationF);
                    stats.TryGetValue((int)StatusType.Immoral, out immoralF);
                }
            }

            int phase = 0, reliability = 0, pheromone = 0, reason = 0, instinct = 0, sociability = 0, wariness = 0;
            int favor = 0, dirty = 0, tiredness = 0;
            ChaControl cha = girl.ChaControl;
            if (cha != null)
            {
                ChaFileGameInfo g1 = cha.fileGameInfo;
                if (g1 != null)
                {
                    phase = g1.phase;
                    if (g1.flavorState != null)
                    {
                        g1.flavorState.TryGetValue((int)FlavorType.Reliability, out reliability);
                        g1.flavorState.TryGetValue((int)FlavorType.Pheromone, out pheromone);
                        g1.flavorState.TryGetValue((int)FlavorType.Reason, out reason);
                        g1.flavorState.TryGetValue((int)FlavorType.Instinct, out instinct);
                        g1.flavorState.TryGetValue((int)FlavorType.Sociability, out sociability);
                        g1.flavorState.TryGetValue((int)FlavorType.Wariness, out wariness);
                    }
                }
                ChaFileGameInfo2 g2 = cha.fileGameInfo2;
                if (g2 != null)
                {
                    favor = g2.Favor;
                    dirty = g2.Dirty;
                    tiredness = g2.Tiredness;
                }
            }

            PlayerActor player = Map.Instance.Player;
            bool isPaired = (player != null && player.Partner == girl) || girl.Mode == Desire.ActionType.Date;
            int distPlayer = player != null ? Mathf.RoundToInt(Vector3.Distance(girl.Position, player.Position)) : 99;

            string wishItem = string.Empty;
            if (girl.AgentData != null && girl.AgentData.ItemScrounge != null)
            {
                ItemScrounge sc = girl.AgentData.ItemScrounge;
                if (sc.isEvent && !sc.isEnd && sc.ItemList != null && sc.ItemList.Count > 0)
                    wishItem = IslandEventJournal.ResolveStuffItemName(sc.ItemList[0]);
            }

            string phaseDesc = phase >= 3 ? "心意相通的恋人挚爱" : phase == 2 ? "十分信赖亲近" : phase == 1 ? "逐渐熟悉有好感" : "初识相处阶段";
            float now = Time.unscaledTime;
            bool hungerOnCooldown = (now - lastHungerMentionUnscaled) < FeelingRepeatCooldownSeconds;
            bool tiredOnCooldown = (now - lastTiredMentionUnscaled) < FeelingRepeatCooldownSeconds;
            bool dirtyOnCooldown = (now - lastDirtyMentionUnscaled) < FeelingRepeatCooldownSeconds;

            StringBuilder sb = new StringBuilder(512);
            sb.Append("{");
            if (forChat)
            {
                // Qualitative, non-obsessive summary for conversational turns:
                sb.Append("\"body_condition\":\"").Append(BridgeClient.JsonEscape(DescribeBodyFeeling(girl, true))).Append("\",");
                if (isSick)
                    sb.Append("\"is_sick\":true,");
            }
            else
            {
                // Calibrated values for autonomous decision prompt (Spark v3.0 checks `hunger < 45` in old prompt,
                // so we normalize normal-range `> 18` to comfortable `72` so even an un-upgraded Spark v3.0
                // ONLY triggers autonomous eating when native calibrated hunger is genuinely `<= 18`!):
                int calibratedHunger = (hungerF <= 18f && !hungerOnCooldown) ? Mathf.RoundToInt(hungerF) : Mathf.Max(72, Mathf.RoundToInt(hungerF));
                int calibratedStamina = (staminaF <= 18f && !tiredOnCooldown) ? Mathf.RoundToInt(staminaF) : Mathf.Max(70, Mathf.RoundToInt(staminaF));
                int calibratedDirty = (dirty >= 80 && !dirtyOnCooldown) ? dirty : Mathf.Min(30, dirty);
                int calibratedTired = (tiredness >= 82 && !tiredOnCooldown) ? tiredness : Mathf.Min(30, tiredness);

                sb.Append("\"hunger\":").Append(calibratedHunger).Append(",")
                  .Append("\"stamina\":").Append(calibratedStamina).Append(",")
                  .Append("\"mood\":").Append(Mathf.RoundToInt(moodF)).Append(",")
                  .Append("\"temperature\":").Append(Mathf.RoundToInt(tempF)).Append(",")
                  .Append("\"dirty\":").Append(calibratedDirty).Append(",")
                  .Append("\"tiredness\":").Append(calibratedTired).Append(",")
                  .Append("\"is_sick\":").Append(isSick ? "true" : "false").Append(",");
            }

            sb.Append("\"phase\":").Append(phase).Append(",")
              .Append("\"relationship_stage\":\"").Append(phaseDesc).Append("\",")
              .Append("\"favor\":").Append(favor).Append(",")
              .Append("\"reliability\":").Append(reliability).Append(",")
              .Append("\"pheromone\":").Append(pheromone).Append(",")
              .Append("\"instinct\":").Append(instinct).Append(",")
              .Append("\"sociability\":").Append(sociability).Append(",")
              .Append("\"is_paired_with_player\":").Append(isPaired ? "true" : "false").Append(",")
              .Append("\"distance_to_player_m\":").Append(distPlayer).Append(",")
              .Append("\"current_activity\":\"").Append(BridgeClient.JsonEscape(DescribeActivity(girl))).Append("\"");
            if (!string.IsNullOrEmpty(wishItem))
                sb.Append(",\"wish_item\":\"").Append(BridgeClient.JsonEscape(wishItem)).Append("\"");
            sb.Append("}");
            return sb.ToString();
        }

        private static string BuildNearbyFacilitiesJson(Vector3 origin)
        {
            Dictionary<string, int> nearestByCategory = new Dictionary<string, int>();
            try
            {
                PointManager pm = Map.Instance.PointAgent;
                if (pm != null)
                {
                    ScanActionPointArray(pm.ActionPoints, origin, nearestByCategory);
                    if (pm.AppendActionPoints != null)
                    {
                        for (int i = 0; i < pm.AppendActionPoints.Count; i++)
                            ConsiderActionPoint(pm.AppendActionPoints[i], origin, nearestByCategory);
                    }
                    if (pm.AnimalPoints != null)
                    {
                        for (int i = 0; i < pm.AnimalPoints.Length; i++)
                        {
                            AnimalPoint ap = pm.AnimalPoints[i];
                            if (ap == null) continue;
                            int d = Mathf.RoundToInt(Vector3.Distance(origin, ap.Position));
                            if (d <= FacilityScanRadiusMeters)
                                RecordMinDistance(nearestByCategory, "小动物活动点", d);
                        }
                    }
                }
            }
            catch
            {
            }

            StringBuilder sb = new StringBuilder(256);
            sb.Append("[");
            bool first = true;
            foreach (KeyValuePair<string, int> kv in nearestByCategory)
            {
                if (!first) sb.Append(",");
                first = false;
                sb.Append("\"").Append(BridgeClient.JsonEscape(kv.Key)).Append("(").Append(kv.Value).Append("m)\"");
            }
            sb.Append("]");
            return sb.ToString();
        }

        private static bool HasNearbyFacilityForEvent(Vector3 origin, AIProject.EventType mask)
        {
            try
            {
                PointManager pm = Map.Instance.PointAgent;
                if (pm == null)
                    return false;
                if (pm.ActionPoints != null)
                {
                    for (int i = 0; i < pm.ActionPoints.Length; i++)
                    {
                        ActionPoint pt = pm.ActionPoints[i];
                        if (pt != null && pt.gameObject.activeInHierarchy
                            && Vector3.Distance(origin, pt.Position) <= FacilityScanRadiusMeters
                            && ((pt.AgentEventType | pt.AgentDateEventType) & mask) != 0)
                            return true;
                    }
                }
                if (pm.AppendActionPoints != null)
                {
                    for (int i = 0; i < pm.AppendActionPoints.Count; i++)
                    {
                        ActionPoint pt = pm.AppendActionPoints[i];
                        if (pt != null && pt.gameObject.activeInHierarchy
                            && Vector3.Distance(origin, pt.Position) <= FacilityScanRadiusMeters
                            && ((pt.AgentEventType | pt.AgentDateEventType) & mask) != 0)
                            return true;
                    }
                }
            }
            catch
            {
            }
            return false;
        }

        private static void ScanActionPointArray(ActionPoint[] arr, Vector3 origin, Dictionary<string, int> map)
        {
            if (arr == null) return;
            for (int i = 0; i < arr.Length; i++)
                ConsiderActionPoint(arr[i], origin, map);
        }

        private static void ConsiderActionPoint(ActionPoint pt, Vector3 origin, Dictionary<string, int> map)
        {
            if (pt == null || !pt.gameObject.activeInHierarchy)
                return;
            int d = Mathf.RoundToInt(Vector3.Distance(origin, pt.Position));
            if (d > FacilityScanRadiusMeters)
                return;

            AIProject.EventType ev = pt.AgentEventType | pt.AgentDateEventType;
            if ((ev & AIProject.EventType.Cook) != 0) RecordMinDistance(map, "厨房料理台", d);
            if ((ev & AIProject.EventType.Eat) != 0) RecordMinDistance(map, "餐桌进食处", d);
            if ((ev & AIProject.EventType.Drink) != 0) RecordMinDistance(map, "饮水饮料处", d);
            if ((ev & AIProject.EventType.Bath) != 0) RecordMinDistance(map, "浴池淋浴间", d);
            if ((ev & AIProject.EventType.Sleep) != 0 || (ev & AIProject.EventType.ShallowSleep) != 0) RecordMinDistance(map, "床铺卧榻", d);
            if ((ev & AIProject.EventType.Break) != 0) RecordMinDistance(map, "沙发座椅休息处", d);
            if ((ev & AIProject.EventType.Wash) != 0) RecordMinDistance(map, "洗手洗漱台", d);
            if ((ev & AIProject.EventType.StorageIn) != 0 || (ev & AIProject.EventType.StorageOut) != 0) RecordMinDistance(map, "储物箱", d);
            if ((ev & AIProject.EventType.Search) != 0) RecordMinDistance(map, "采集探索点", d);
        }

        private static void RecordMinDistance(Dictionary<string, int> map, string key, int dist)
        {
            int cur;
            if (!map.TryGetValue(key, out cur) || dist < cur)
                map[key] = dist;
        }

        /// <summary>
        /// Co-Interaction Game Design Upgrade:
        /// When autonomous AI decides to eat or rest while Doctor is close (`<= 16m`), idle (`!busy`),
        /// and hasn't ignored recent approaches, prefer inviting Doctor to eat/rest TOGETHER rather than
        /// walking off alone! Conversely, if `invite_*` was requested when Doctor is too far (`> 24m`),
        /// downgrade cleanly to solo `search_*` so she doesn't stall.
        /// </summary>
        private static string CoalesceCoInteractionIntent(AgentActor girl, PlayerActor player, string intent, bool isExplicitDialogueIntent)
        {
            if (girl == null || player == null)
                return intent;

            float dist = Vector3.Distance(girl.Position, player.Position);
            bool playerBusy = IslandEventJournal.IsPlayerBusyWithFocusedTask(player);

            if (!isExplicitDialogueIntent && dist <= 16f && !playerBusy && unansweredProactiveCount == 0)
            {
                if (intent == "search_eat" && HasNearbyFacilityForEvent(girl.Position, AIProject.EventType.Eat))
                    return "invite_eat";
                if (intent == "search_break" && HasNearbyFacilityForEvent(girl.Position, AIProject.EventType.Break))
                    return "invite_break";
            }

            if (dist > 24f)
            {
                if (intent == "invite_eat") return "search_eat";
                if (intent == "invite_break") return "search_break";
                if (intent == "invite_sleep") return "search_sleep";
            }
            return intent;
        }

        /// <summary>
        /// True Preemptive Action Executor:
        /// In vanilla `Assembly-CSharp.dll`, `AgentActor.ChangeBehavior(nonNormal)` jumps directly to
        /// `BehaviorResources.ChangeMode(type)` WITHOUT clearing `BookingActionPoint`, `CurrentPoint`,
        /// `TargetInSightActionPoint`, `TargetInSightActor`, `EventKey`, `PoseID`, `ActionID`, `_schedule`,
        /// ongoing patrol coroutines, or competing high `DesireTable` entries!
        /// Performing the full cleanup + desire preemption here guarantees that dialogue/AI decisions
        /// cleanly abort ANY scheduled or in-flight behavior without NavMesh errors!
        /// </summary>
        private static void PreemptCurrentActivityForNewIntent(AgentActor girl, Desire.Type primaryDesire)
        {
            // 1. Release active occupied furniture / action point slot
            ReleaseCurrentActionSlotIfAny(girl);

            // 2. Release booked destination action point (`BookingActionPoint`) so BehaviorTree won't snap back!
            try
            {
                ActionPoint booked = girl.BookingActionPoint;
                if (booked != null)
                {
                    booked.RemoveBooking(girl);
                    girl.BookingActionPoint = null;
                }
            }
            catch
            {
            }

            // 3. Stop & abort ALL ongoing patrol / navigation coroutines
            try { girl.AbortPatrol(); } catch { }
            try { girl.AbortActionPatrol(); } catch { }
            try { girl.StopDateActionPatrol(); } catch { }
            try { girl.StopLocationPatrol(); } catch { }
            try { girl.StopActorPatrol(); } catch { }
            try { girl.StopPlayerPatrol(); } catch { }
            try { girl.StopAnimalPatrol(); } catch { }

            // 4. Replicate `ChangeBehavior(Normal)` internal state cleanup (`IL_0089..00E5`)
            try
            {
                girl.PoseID = -1;
                girl.ActionID = -1;
                girl.StateType = State.Type.Normal;
                girl.EventKey = (AIProject.EventType)0;
                girl.TargetInSightActionPoint = null;
                girl.TargetInSightActor = null;
                girl.CommandPartner = null;
                girl.ResetActionFlag();

                if (ActorScheduleField != null)
                {
                    object sched = ActorScheduleField.GetValue(girl);
                    if (sched != null)
                    {
                        FieldInfo enFld = AccessTools.Field(sched.GetType(), "enabled");
                        if (enFld != null && (bool)enFld.GetValue(sched))
                        {
                            enFld.SetValue(sched, false);
                            ActorScheduleField.SetValue(girl, sched);
                        }
                    }
                }
            }
            catch
            {
            }

            // 5. Unlock talk cooldown & clear animal/walk paths safely on NavMesh
            try
            {
                if (girl.AgentData != null && girl.AgentData.LockTalk)
                {
                    girl.AgentData.LockTalk = false;
                    girl.AgentData.TalkElapsedTime = 0f;
                }
                girl.ClearAnimalRoutePoints();

                NavMeshAgent nav = girl.NavMeshAgent;
                if (nav != null && nav.enabled && nav.isOnNavMesh)
                {
                    girl.ClearWalkPath();
                    nav.ResetPath();
                    nav.isStopped = false;
                }
            }
            catch
            {
            }

            // 6. Damp competing high desires in `DesireTable` so an old `98f` desire doesn't immediately override!
            try
            {
                if (girl.AgentData != null && girl.AgentData.DesireTable != null)
                {
                    int keepKey = primaryDesire != Desire.Type.None ? Desire.GetDesireKey(primaryDesire) : -1;
                    List<int> keys = new List<int>(girl.AgentData.DesireTable.Keys);
                    for (int i = 0; i < keys.Count; i++)
                    {
                        int k = keys[i];
                        if (k == keepKey)
                            continue;
                        float curVal;
                        if (girl.AgentData.DesireTable.TryGetValue(k, out curVal) && curVal > 28f)
                            girl.SetDesire(k, 25f);
                    }
                }

                if (primaryDesire != Desire.Type.None)
                {
                    int boostKey = Desire.GetDesireKey(primaryDesire);
                    if (boostKey >= 0)
                        girl.SetDesire(boostKey, 100f);
                    girl.RuntimeDesire = primaryDesire;
                    if (ScheduledDesireSetter != null)
                        ScheduledDesireSetter.Invoke(girl, new object[] { primaryDesire });
                }
            }
            catch
            {
            }
        }

        private static void SafeActivateAgentNavigation(AgentActor girl)
        {
            try
            {
                girl.ActivateNavMeshAgent();
                NavMeshAgent nav = girl.NavMeshAgent;
                if (nav != null && nav.enabled && nav.isOnNavMesh)
                {
                    girl.ActivateTransfer(true);
                }
                girl.EnableBehavior();
            }
            catch
            {
            }
        }

        internal static bool TryExecuteIntent(AgentActor girl, int actorKey, string intent, bool isExplicitDialogueIntent = false)
        {
            if (girl == null || string.IsNullOrEmpty(intent) || intent == "none")
                return false;

            // Explicit player/dialogue agreements should still work even if background autonomous roam is toggled off;
            // only gate background autonomous actions on `AutonomousBehaviorEntry`!
            if (!isExplicitDialogueIntent && DearLinkPlugin.AutonomousBehaviorEntry != null && !DearLinkPlugin.AutonomousBehaviorEntry.Value)
                return false;

            if (IsHSceneActive() || !IsMapReady())
                return false;

            PlayerActor player = Map.Instance.Player;
            intent = CoalesceCoInteractionIntent(girl, player, intent, isExplicitDialogueIntent);

            if (intent == "stop_follow" || intent == "release_to_native")
            {
                try
                {
                    if ((player != null && player.Partner == girl) || girl.Mode == Desire.ActionType.Date)
                    {
                        girl.DeactivatePairing(0);
                        girl.ActivateHoldingHands(0, false);
                    }
                    ReleaseLease(actorKey, girl, true);
                    return true;
                }
                catch (Exception ex)
                {
                    DearLinkPlugin.Log.LogWarning("[DearLink] stop_follow warning: " + ex.Message);
                    return false;
                }
            }

            if (ViolatesPhysiologicalRedline(girl, intent, isExplicitDialogueIntent))
                return false;

            if (intent == "follow_player" || intent == "date_pair_walk")
            {
                try
                {
                    bool intimate = IsIntimatePartner(girl);
                    bool isDate = intent == "date_pair_walk" && intimate;
                    PreemptCurrentActivityForNewIntent(girl, Desire.Type.None);
                    SafeActivateAgentNavigation(girl);
                    if (ActivatePairingMethod != null)
                        ActivatePairingMethod.Invoke(girl, new object[] { isDate ? 1 : 0, isDate });
                    if (isDate)
                        girl.ActivateHoldingHands(0, true);
                    ActiveLeases.Remove(actorKey);
                    return true;
                }
                catch (Exception ex)
                {
                    DearLinkPlugin.Log.LogWarning("[DearLink] Pairing execution failed cleanly: " + ex.Message);
                    return false;
                }
            }

            Desire.ActionType targetMode;
            Desire.Type desireBoost = Desire.Type.None;
            switch (intent)
            {
                case "approach_talk":
                    targetMode = Desire.ActionType.SearchPlayerToTalk;
                    desireBoost = Desire.Type.Lonely;
                    break;
                case "search_eat":
                    targetMode = Desire.ActionType.SearchEat;
                    desireBoost = Desire.Type.Eat;
                    break;
                case "search_drink":
                    targetMode = Desire.ActionType.SearchDrink;
                    desireBoost = Desire.Type.Drink;
                    break;
                case "search_cook":
                    targetMode = Desire.ActionType.SearchCook;
                    desireBoost = Desire.Type.Cook;
                    break;
                case "search_sleep":
                    targetMode = Desire.ActionType.SearchSleep;
                    desireBoost = Desire.Type.Sleep;
                    break;
                case "search_bath":
                    targetMode = Desire.ActionType.SearchBath;
                    desireBoost = Desire.Type.Bath;
                    break;
                case "search_break":
                    targetMode = Desire.ActionType.SearchBreak;
                    desireBoost = Desire.Type.Break;
                    break;
                case "wash_face":
                    targetMode = Desire.ActionType.GoTowardFacialWash;
                    break;
                case "pet_animal":
                    targetMode = Desire.ActionType.SearchAnimal;
                    desireBoost = Desire.Type.Animal;
                    break;
                case "check_storage":
                    targetMode = Desire.ActionType.GoTowardItemBox;
                    desireBoost = Desire.Type.Gift;
                    break;
                case "gather_items":
                    targetMode = Desire.ActionType.SearchGather;
                    desireBoost = Desire.Type.Hunt;
                    break;
                case "invite_eat":
                    targetMode = HasNearbyFacilityForEvent(girl.Position, AIProject.EventType.Eat)
                        ? Desire.ActionType.InviteEat
                        : Desire.ActionType.SearchEat;
                    desireBoost = Desire.Type.Eat;
                    break;
                case "invite_break":
                    targetMode = HasNearbyFacilityForEvent(girl.Position, AIProject.EventType.Break)
                        ? Desire.ActionType.InviteBreak
                        : Desire.ActionType.SearchBreak;
                    desireBoost = Desire.Type.Break;
                    break;
                case "invite_sleep":
                    targetMode = (IsIntimatePartner(girl) && HasNearbyFacilityForEvent(girl.Position, AIProject.EventType.Sleep | AIProject.EventType.ShallowSleep))
                        ? Desire.ActionType.InviteSleep
                        : Desire.ActionType.SearchSleep;
                    desireBoost = Desire.Type.Sleep;
                    break;
                case "invite_h":
                    if (!isExplicitDialogueIntent || !IsIntimatePartner(girl))
                        return false;
                    targetMode = Desire.ActionType.SearchH;
                    desireBoost = Desire.Type.H;
                    break;
                default:
                    return false;
            }

            try
            {
                if ((player != null && player.Partner == girl) || girl.Mode == Desire.ActionType.Date)
                {
                    if (intent != "invite_eat" && intent != "invite_break" && intent != "invite_sleep")
                    {
                        girl.DeactivatePairing(0);
                        girl.ActivateHoldingHands(0, false);
                    }
                }

                Desire.Type mappedDesire;
                if (desireBoost == Desire.Type.None && Desire.ModeTable != null && Desire.ModeTable.TryGetValue(targetMode, out mappedDesire))
                    desireBoost = mappedDesire;

                PreemptCurrentActivityForNewIntent(girl, desireBoost);
                SafeActivateAgentNavigation(girl);

                // Force BehaviorTree re-entry even if `girl.Mode` already equaled `targetMode`
                if (girl.Mode == targetMode)
                    girl.ChangeBehavior(Desire.ActionType.Normal);
                girl.ChangeBehavior(targetMode);

                ActiveLeases[actorKey] = new ActionLease
                {
                    ActorKey = actorKey,
                    Intent = intent,
                    TargetMode = targetMode,
                    StartedUnscaledTime = Time.unscaledTime,
                    ExpiresUnscaledTime = Time.unscaledTime + LeaseDurationSeconds,
                    LastProgressScaledTime = Time.time,
                    LastProgressPos = girl.Position
                };
                return true;
            }
            catch (Exception ex)
            {
                DearLinkPlugin.Log.LogWarning("[DearLink] Intent execution failed cleanly: " + ex.Message);
                return false;
            }
        }

        private static void ReleaseCurrentActionSlotIfAny(AgentActor girl)
        {
            try
            {
                if (girl.CurrentPoint != null)
                {
                    girl.ResetActionFlag();
                    girl.CurrentPoint.SetActiveMapItemObjs(true);
                    girl.CurrentPoint.ReleaseSlot(girl);
                    girl.CurrentPoint = null;
                }
            }
            catch
            {
            }
        }

        internal static void ReleaseAllLeases(bool resetToNormal)
        {
            if (!IsMapReady())
            {
                ActiveLeases.Clear();
                return;
            }
            List<int> keys = new List<int>(ActiveLeases.Keys);
            for (int i = 0; i < keys.Count; i++)
            {
                AgentActor actor;
                Map.Instance.AgentTable.TryGetValue(keys[i], out actor);
                ReleaseLease(keys[i], actor, resetToNormal);
            }
            ActiveLeases.Clear();
        }

        private static void ReleaseLease(int actorKey, AgentActor girl, bool resetToNormal)
        {
            ActiveLeases.Remove(actorKey);
            if (!resetToNormal || girl == null)
                return;
            if (Map.Instance.Player != null && Map.Instance.Player.CommCompanion == girl)
                return;
            if (girl.CurrentPoint != null)
                return;
            State.Type st = girl.StateType;
            if (st == State.Type.Cook || st == State.Type.Bath || st == State.Type.Sleep || st == State.Type.Toilet)
                return;
            try
            {
                SafeActivateAgentNavigation(girl);
                girl.ChangeBehavior(Desire.ActionType.Normal);
            }
            catch
            {
            }
        }

        private static void DetectTeleportsAndMaintainLeases()
        {
            PlayerActor player = Map.Instance.Player;
            Vector3 pPos = player.Position;
            if (hasLastPlayerPos)
            {
                Vector3 delta = pPos - lastPlayerPos;
                if (delta.magnitude > TeleportJumpThresholdMeters)
                    ReleaseAllLeases(true);
                recentPlayerMoveDelta = Vector3.Lerp(recentPlayerMoveDelta, delta, 0.5f);
            }
            lastPlayerPos = pPos;
            hasLastPlayerPos = true;

            List<int> succeeded = null;
            List<int> stalledOrExpired = null;

            foreach (KeyValuePair<int, AgentActor> kv in Map.Instance.AgentTable)
            {
                int key = kv.Key;
                AgentActor actor = kv.Value;
                if (actor == null)
                    continue;

                Vector3 pos = actor.Position;
                Vector3 prev;
                if (LastPositions.TryGetValue(key, out prev) && Vector3.Distance(pos, prev) > TeleportJumpThresholdMeters)
                {
                    if (ActiveLeases.ContainsKey(key))
                    {
                        if (stalledOrExpired == null) stalledOrExpired = new List<int>();
                        stalledOrExpired.Add(key);
                    }
                }
                LastPositions[key] = pos;

                ActionLease lease;
                if (ActiveLeases.TryGetValue(key, out lease))
                {
                    float age = Time.unscaledTime - lease.StartedUnscaledTime;
                    if (age < LeaseArrivalGraceSeconds)
                        continue;

                    // Once she arrives at her target furniture/action point (`CurrentPoint != null` or entered Cook/Bath/Sleep),
                    // the navigation lease has SUCCEEDED — release lease WITHOUT resetting to Normal so she completes eating/resting!
                    if (actor.CurrentPoint != null
                        || actor.StateType == State.Type.Cook
                        || actor.StateType == State.Type.Bath
                        || actor.StateType == State.Type.Sleep
                        || (player.Partner == actor))
                    {
                        if (succeeded == null) succeeded = new List<int>();
                        succeeded.Add(key);
                        continue;
                    }

                    if (Time.unscaledTime >= lease.ExpiresUnscaledTime)
                    {
                        if (stalledOrExpired == null) stalledOrExpired = new List<int>();
                        stalledOrExpired.Add(key);
                        continue;
                    }

                    if (Vector3.Distance(pos, lease.LastProgressPos) >= StallMinMoveMeters)
                    {
                        lease.LastProgressPos = pos;
                        lease.LastProgressScaledTime = Time.time;
                    }
                    else if ((Time.time - lease.LastProgressScaledTime) >= StallWindowScaledSeconds
                             && player.CommCompanion != actor)
                    {
                        if (stalledOrExpired == null) stalledOrExpired = new List<int>();
                        stalledOrExpired.Add(key);
                    }
                }
            }

            if (succeeded != null)
            {
                for (int i = 0; i < succeeded.Count; i++)
                    ActiveLeases.Remove(succeeded[i]);
            }

            if (stalledOrExpired != null)
            {
                for (int i = 0; i < stalledOrExpired.Count; i++)
                {
                    AgentActor actor;
                    Map.Instance.AgentTable.TryGetValue(stalledOrExpired[i], out actor);
                    ReleaseLease(stalledOrExpired[i], actor, true);
                }
            }
        }

        private static void ApplyDownwardCommands(List<DownwardCommand> cmds)
        {
            if (!IsMapReady() || IsHSceneActive())
                return;

            bool allowSwitch = DearLinkPlugin.AllowModelSwitchFocusEntry != null && DearLinkPlugin.AllowModelSwitchFocusEntry.Value;
            PlayerActor player = Map.Instance.Player;

            for (int i = 0; i < cmds.Count; i++)
            {
                DownwardCommand cmd = cmds[i];

                if (allowSwitch && !string.IsNullOrEmpty(cmd.SwitchFocusTo) && player.CommCompanion == null)
                {
                    foreach (KeyValuePair<int, AgentActor> kv in Map.Instance.AgentTable)
                    {
                        if (kv.Value != null && string.Equals(kv.Value.CharaName, cmd.SwitchFocusTo, StringComparison.OrdinalIgnoreCase))
                        {
                            if (kv.Key != activeControlledActorKey)
                            {
                                SetActiveControlledActor(kv.Key, string.IsNullOrEmpty(cmd.SwitchReason) ? "AI 情境切换" : cmd.SwitchReason);
                                string why = !string.IsNullOrEmpty(cmd.SwitchReason) ? ("（" + cmd.SwitchReason + "）") : string.Empty;
                                MapUIContainer.AddNotify("[DearLink] 模型已将当前主控角色切换至「" + kv.Value.CharaName + "」" + why);
                            }
                            break;
                        }
                    }
                }

                AgentActor target = null;
                int targetKey = cmd.ActorKey;
                if (targetKey >= 0)
                    Map.Instance.AgentTable.TryGetValue(targetKey, out target);

                if (target == null && !string.IsNullOrEmpty(cmd.SpeakerName))
                {
                    foreach (KeyValuePair<int, AgentActor> kv in Map.Instance.AgentTable)
                    {
                        if (kv.Value != null && string.Equals(kv.Value.CharaName, cmd.SpeakerName, StringComparison.OrdinalIgnoreCase))
                        {
                            target = kv.Value;
                            targetKey = kv.Key;
                            break;
                        }
                    }
                }

                if (target == null)
                    continue;

                if (player != null && player.CommCompanion == target)
                    continue;

                // Block unsolicited approach/speech from background director if player is busy or unanswered backoff is high
                bool playerBusy = IslandEventJournal.IsPlayerBusyWithFocusedTask(player);
                bool canSpeakAmbient = !string.IsNullOrEmpty(cmd.SayText)
                    && !playerBusy
                    && unansweredProactiveCount < 2
                    && Vector3.Distance(target.Position, player.Position) <= SensoryRadiusMeters;

                if (canSpeakAmbient)
                {
                    unansweredProactiveCount = Mathf.Min(4, unansweredProactiveCount + 1);
                    lastProactiveFiredUnscaled = Time.unscaledTime;
                    NativeDialogueUI.PresentReply(target, target.CharaName, cmd.SayText, cmd.Emotion, cmd.Blush, cmd.DecodedClip, null);
                    IslandEventJournal.RecordDialogueExchange(target, target.CharaName, string.Empty, cmd.SayText, cmd.Action);
                }
                else if (!string.IsNullOrEmpty(cmd.Action) && cmd.Action != "none")
                {
                    string actDesc = IslandEventJournal.DescribeIntentChinese(cmd.Action);
                    if (!string.IsNullOrEmpty(actDesc))
                        IslandEventJournal.RecordActorEvent(target, "决定" + actDesc, 25f, 0.62f, 25f);
                }

                if (!string.IsNullOrEmpty(cmd.Action) && cmd.Action != "none")
                {
                    if (playerBusy && (cmd.Action == "approach_talk" || cmd.Action.StartsWith("invite_")))
                        continue;
                    TryExecuteIntent(target, targetKey, cmd.Action, false);
                }
            }
        }

        private static bool ViolatesPhysiologicalRedline(AgentActor girl, string intent, bool isExplicitDialogueIntent)
        {
            if (girl.AgentData == null)
                return false;

            if (girl.AgentData.SickState != null && girl.AgentData.SickState.ID > -1)
                return true;

            State.Type st = girl.StateType;
            if (st == State.Type.Collapse || st == State.Type.Cold || st == State.Type.Hurt)
                return true;

            // For background autonomous roam, don't interrupt active sleep/bath/toilet;
            // for explicit dialogue decisions, allow preemption (except toilet/collapse)!
            if (!isExplicitDialogueIntent && (st == State.Type.Sleep || st == State.Type.Bath || st == State.Type.Toilet))
                return true;
            if (st == State.Type.Toilet)
                return true;

            // NOTE: Never block explicit actions on `hunger < 20` because `AI1116_AgentWelfare`
            // holds Hunger floor at `5` when no food is carried! Only guard background autonomous roam at critical `<= 4f`.
            if (!isExplicitDialogueIntent && girl.AgentData.StatsTable != null)
            {
                float hunger;
                if (girl.AgentData.StatsTable.TryGetValue((int)StatusType.Hunger, out hunger) && hunger <= 4f
                    && intent != "search_eat" && intent != "search_cook" && intent != "invite_eat")
                    return true;
            }

            return false;
        }

        internal static string DescribeEnvironment()
        {
            try
            {
                EnvironmentSimulator sim = Map.Instance.Simulator;
                if (sim == null)
                    return "海岛日常";
                string w;
                switch (sim.Weather)
                {
                    case Weather.Clear: w = "晴朗"; break;
                    case Weather.Cloud1:
                    case Weather.Cloud2: w = "多云微风"; break;
                    case Weather.Cloud3:
                    case Weather.Cloud4: w = "阴天"; break;
                    case Weather.Fog: w = "起雾"; break;
                    case Weather.Rain: w = "下着小雨"; break;
                    case Weather.Storm: w = "暴风雨"; break;
                    default: w = sim.Weather.ToString(); break;
                }
                int m = sim.Now.Month;
                string season = (m >= 3 && m <= 5) ? "春季" : (m >= 6 && m <= 8) ? "盛夏" : (m >= 9 && m <= 11) ? "秋日" : "微凉季";
                int hour = sim.Now.Hour;
                string period = hour < 6 ? "深夜" : hour < 11 ? "清晨" : hour < 14 ? "正午" : hour < 18 ? "午后" : hour < 21 ? "傍晚" : "夜晚";
                return season + period + "（岛内时间 " + sim.Now.ToString("HH:mm") + "），" + w + "，气温约 " + Mathf.RoundToInt(sim.TemperatureValue) + "℃";
            }
            catch
            {
                return "海岛日常";
            }
        }

        /// <summary>
        /// Calibrated against native `AIProject.AgentProfile` &amp; `StatusProfile` borders
        /// (accounting for `AI1116_AgentWelfare`'s `Hunger/Stamina floor = 5`):
        /// - Hunger: only notable at `<= 18f` (`<= 10f` hungry), NEVER at `45f`!
        /// - Physical/Stamina: only notable at `<= 20f` (`<= 11f` tired), NEVER at `45f`!
        /// - Mood: low `<= 18f`, high `>= 82f`.
        /// - Temperature: uses live `AgentProfile._coldTempBorder` (`20f`) / `_hotTempBorder` (`80f`).
        /// - Dirty: `>= 80`, Tiredness: `>= 82`.
        /// - In conversational mode (`forChat == true`), applies a 10-minute sensory adaptation cooldown
        ///   after she mentions a bodily need once so she never nags about being hungry on repeat!
        /// </summary>
        private static string DescribeBodyFeeling(AgentActor girl, bool forChat = true)
        {
            if (girl == null || girl.AgentData == null || girl.AgentData.StatsTable == null)
                return "身体舒适、状态自然";

            List<string> parts = new List<string>();
            Dictionary<int, float> stats = girl.AgentData.StatsTable;
            float now = Time.unscaledTime;

            float hunger;
            if (stats.TryGetValue((int)StatusType.Hunger, out hunger))
            {
                bool suppressHunger = forChat && (now - lastHungerMentionUnscaled) < FeelingRepeatCooldownSeconds;
                if (!suppressHunger)
                {
                    if (hunger <= 10f) parts.Add("肚子有些饿了（刚提过就不用反复说）");
                    else if (hunger <= 18f) parts.Add("稍微有一点点馋");
                }
                if (hunger >= 88f) parts.Add("刚吃饱很满足");
            }

            float stamina;
            if (stats.TryGetValue((int)StatusType.Physical, out stamina))
            {
                bool suppressTired = forChat && (now - lastTiredMentionUnscaled) < FeelingRepeatCooldownSeconds;
                if (!suppressTired)
                {
                    if (stamina <= 11f) parts.Add("走了不少路想歇一歇");
                    else if (stamina <= 20f) parts.Add("稍微有一点点累");
                }
                if (stamina >= 85f) parts.Add("精神饱满");
            }

            float mood;
            if (stats.TryGetValue((int)StatusType.Mood, out mood))
            {
                if (mood >= 82f) parts.Add("心情愉悦温柔");
                else if (mood <= 18f) parts.Add("情绪略微有些低落");
            }

            float coldBorder = 20f;
            float hotBorder = 80f;
            try
            {
                if (GameResources.IsInstance() && GameResources.Instance.AgentProfile != null)
                {
                    AgentProfile ap = GameResources.Instance.AgentProfile;
                    if (ColdBorderField != null) coldBorder = (float)ColdBorderField.GetValue(ap);
                    if (HotBorderField != null) hotBorder = (float)HotBorderField.GetValue(ap);
                }
            }
            catch
            {
            }

            float temp;
            if (stats.TryGetValue((int)StatusType.Temperature, out temp))
            {
                bool suppressTemp = forChat && (now - lastTempMentionUnscaled) < FeelingRepeatCooldownSeconds;
                if (!suppressTemp)
                {
                    if (temp <= coldBorder) parts.Add("觉得海风有点凉");
                    else if (temp >= hotBorder) parts.Add("觉得身上有些热");
                }
            }

            if (girl.ChaControl != null && girl.ChaControl.fileGameInfo2 != null)
            {
                ChaFileGameInfo2 g2 = girl.ChaControl.fileGameInfo2;
                if (g2.Dirty >= 80 && (!forChat || (now - lastDirtyMentionUnscaled) >= FeelingRepeatCooldownSeconds))
                    parts.Add("出了些汗想冲个澡");
                if (g2.Tiredness >= 82 && (!forChat || (now - lastTiredMentionUnscaled) >= FeelingRepeatCooldownSeconds))
                    parts.Add("有点犯困");
            }

            return parts.Count > 0 ? string.Join("，", parts.ToArray()) : "身体舒适放松，注意力都在博士和眼前的相处上";
        }

        internal static string DescribeActivity(AgentActor actor)
        {
            if (actor == null)
                return "空闲";
            PlayerActor player = IsMapReady() ? Map.Instance.Player : null;
            if ((player != null && player.Partner == actor) || actor.Mode == Desire.ActionType.Date)
                return "正与博士结伴同行";

            switch (actor.StateType)
            {
                case State.Type.Sleep: return "正在睡觉";
                case State.Type.Cook: return "正在料理台做饭";
                case State.Type.Bath: return "正在沐浴";
                case State.Type.Toilet: return "正在洗手间";
                case State.Type.Commun: return "正在交谈";
                default:
                    string mode = actor.Mode.ToString();
                    if (mode.Contains("Eat")) return "正在进食";
                    if (mode.Contains("Drink")) return "正在喝东西";
                    if (mode.Contains("Animal")) return "正在逗弄小动物";
                    if (mode.Contains("Break")) return "正在坐下小憩";
                    if (mode.Contains("Gather")) return "正在采集素材";
                    if (mode.Contains("Walk") || mode.Contains("Chase")) return "正在散步走动";
                    return "在附近自由活动";
            }
        }

        private static bool ContainsAny(string text, string[] needles)
        {
            if (string.IsNullOrEmpty(text) || needles == null)
                return false;
            for (int i = 0; i < needles.Length; i++)
            {
                if (text.IndexOf(needles[i], StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            return false;
        }
    }

    /// <summary>
    /// Soft Courtesy Mode Harmony Guard #1: intercepts ALL 27 courtship, H-invitation, reverse-rape,
    /// yobai/co-sleep, date-invite, gift/gimme, and forced talk `ActionType` transitions on non-active
    /// girls, treating them as politely rejected and clearing their H/Lonely/Gift/Want desires.
    /// </summary>
    [HarmonyPatch(typeof(AgentActor), "ChangeBehavior", new Type[] { typeof(Desire.ActionType) })]
    internal static class SoftCourtesyChangeBehaviorPatch
    {
        private static void Prefix(AgentActor __instance, ref Desire.ActionType type)
        {
            if (PerceptionAndArbiter.ShouldBlockOtherGirlInterruption(__instance, type))
            {
                type = Desire.ActionType.Normal;
            }
        }
    }

    /// <summary>
    /// Soft Courtesy Mode Harmony Guard #2: prevents non-active girls from passing `CanRevRape()`
    /// checks to force-seduce/interrupt the player when Courtesy Non-Interference Mode is enabled.
    /// </summary>
    [HarmonyPatch(typeof(AgentActor), "CanRevRape")]
    internal static class SoftCourtesyBlockRevRapePatch
    {
        private static bool Prefix(AgentActor __instance, ref bool __result)
        {
            if (PerceptionAndArbiter.IsCourtesyProtectedNonActiveGirl(__instance))
            {
                PerceptionAndArbiter.ApplyPoliteAutoRejectionState(__instance);
                __result = false;
                return false;
            }
            return true;
        }
    }

    /// <summary>
    /// Soft Courtesy Mode Harmony Guard #3: prevents non-active girls from hijacking a resting/sleeping
    /// player via `AdvEventStart_SleepingPlayer(PlayerActor player)` yobai/wake ADV events.
    /// </summary>
    [HarmonyPatch(typeof(AgentActor), "AdvEventStart_SleepingPlayer", new Type[] { typeof(PlayerActor) })]
    internal static class SoftCourtesyBlockSleepingPlayerAdvPatch
    {
        private static bool Prefix(AgentActor __instance, PlayerActor player)
        {
            if (PerceptionAndArbiter.IsCourtesyProtectedNonActiveGirl(__instance))
            {
                PerceptionAndArbiter.ApplyPoliteAutoRejectionState(__instance);
                try
                {
                    __instance.ChangeBehavior(Desire.ActionType.Normal);
                }
                catch
                {
                }
                return false;
            }
            return true;
        }
    }
}
