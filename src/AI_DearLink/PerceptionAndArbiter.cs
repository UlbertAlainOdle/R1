using System;
using System.Collections.Generic;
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
        public float ExecuteAtUnscaledTime;
    }

    internal static class PerceptionAndArbiter
    {
        private const float SensoryRadiusMeters = 20f;
        private const float FacilityScanRadiusMeters = 52f;
        private const float TeleportJumpThresholdMeters = 4.5f;
        private const float LeaseDurationSeconds = 60f;
        private const float StallWindowScaledSeconds = 10f;
        private const float StallMinMoveMeters = 0.35f;
        private const float PerceptionSyncIntervalUnscaled = 6f;

        private static readonly MethodInfo EndCommunicationMethod = AccessTools.Method(typeof(AgentActor), "EndCommunication");
        private static readonly MethodInfo ActivatePairingMethod = AccessTools.Method(typeof(AgentActor), "ActivatePairing", new Type[] { typeof(int), typeof(bool) });

        private static readonly Dictionary<int, Vector3> LastPositions = new Dictionary<int, Vector3>();
        private static readonly Dictionary<int, ActionLease> ActiveLeases = new Dictionary<int, ActionLease>();
        private static readonly Dictionary<int, string> PendingScroungeItemByActor = new Dictionary<int, string>();
        private static readonly Dictionary<string, float> PairEncounterCooldown = new Dictionary<string, float>();
        private static readonly Dictionary<int, float> NextAutonomousEvalByActor = new Dictionary<int, float>();
        private static readonly List<string> PendingEventJsons = new List<string>();
        private static readonly List<PendingPostCommAction> PendingCommActions = new List<PendingPostCommAction>();

        private static Vector3 lastPlayerPos;
        private static bool hasLastPlayerPos;
        private static int lastSimDay = -1;
        private static float nextPerceptionPushUnscaled;
        private static int autonomousRoundRobinCursor;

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
                NextAutonomousEvalByActor.Clear();
                IslandEventJournal.ClearOnMapUnload();
                hasLastPlayerPos = false;
                lastSimDay = -1;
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
            DetectDiscreteIslandEvents();

            if (Time.unscaledTime >= nextPerceptionPushUnscaled || PendingEventJsons.Count > 0)
            {
                nextPerceptionPushUnscaled = Time.unscaledTime + PerceptionSyncIntervalUnscaled;
                string snap = BuildWorldSnapshotJson(null, true);
                if (!string.IsNullOrEmpty(snap))
                    BridgeClient.PushPerceptionAsync(snap, ApplyDownwardCommands);
            }
        }

        /// <summary>
        /// Schedules an AI-chosen action so that even if the player initiated free-chat inside
        /// the native Communication menu (CommCompanion == girl), her spoken line is shown first,
        /// communication is cleanly closed ~0.9s later, and the action immediately executes!
        /// </summary>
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
                TryExecuteIntent(girl, actorKey, intent);
                return;
            }

            // Replace any earlier pending action for the same girl.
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
                ExecuteAtUnscaledTime = Time.unscaledTime + 0.95f
            });
        }

        private static void DrainPendingPostCommActions()
        {
            if (PendingCommActions.Count == 0)
                return;

            for (int i = PendingCommActions.Count - 1; i >= 0; i--)
            {
                PendingPostCommAction item = PendingCommActions[i];
                if (Time.unscaledTime < item.ExecuteAtUnscaledTime)
                    continue;

                PendingCommActions.RemoveAt(i);
                if (item.Girl == null || !IsMapReady() || IsHSceneActive())
                    continue;

                PlayerActor player = Map.Instance.Player;
                bool exitedComm = false;
                if (player != null && player.CommCompanion == item.Girl)
                {
                    ExitCommunicationCleanly(item.Girl);
                    exitedComm = true;
                }

                bool ok = TryExecuteIntent(item.Girl, item.ActorKey, item.Intent);
                if (exitedComm && !string.IsNullOrEmpty(item.ReplyText))
                {
                    NativeDialogueUI.ShowAmbientCaptionAfterCommExit(item.SpeakerName, item.ReplyText);
                }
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
                        IslandEventJournal.RecordGlobalEvent("新的一天开始了");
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
                    IslandEventJournal.RecordActorEvent(actor, "心愿物品「" + deliveredItem + "」得到了满足", 5f);
                    if (Vector3.Distance(actor.Position, Map.Instance.Player.Position) <= SensoryRadiusMeters + 5f)
                    {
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

                    IslandEventJournal.RecordActorEvent(a, "在岛上与「" + b.CharaName + "」偶遇闲聊了几句", 60f);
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
                foreach (KeyValuePair<int, AgentActor> kv in Map.Instance.AgentTable)
                {
                    if (kv.Value == commGirl)
                    {
                        actorKey = kv.Key;
                        return commGirl;
                    }
                }
                return commGirl;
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
                float score = dist + anglePenalty;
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

            StringBuilder sb = new StringBuilder(2048);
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
            sb.Append("\"perception\":").Append(BuildWorldSnapshotJson(matchingAgent, false));
            sb.Append("}");
            return sb.ToString();
        }

        internal static string BuildChatRequestJson(AgentActor girl, int slotKey, string message, bool autoChatFlag)
        {
            ChaControl cha = girl != null ? girl.ChaControl : null;
            string name = girl != null ? girl.CharaName : string.Empty;
            return BuildChatRequestJsonForCha(cha, slotKey, name, message, autoChatFlag, "island");
        }

        internal static string BuildWorldSnapshotJson(AgentActor focusGirl, bool drainEvents)
        {
            if (!IsMapReady())
                return "{}";

            PlayerActor player = Map.Instance.Player;
            Vector3 refPos = focusGirl != null ? focusGirl.Position : player.Position;
            string focusName = focusGirl != null ? focusGirl.CharaName : string.Empty;

            string weatherDesc = DescribeEnvironment();
            string selfFeeling = focusGirl != null ? DescribeBodyFeeling(focusGirl) : "状态平稳";

            StringBuilder sb = new StringBuilder(2048);
            sb.Append("{");
            sb.Append("\"weather_desc\":\"").Append(BridgeClient.JsonEscape(weatherDesc)).Append("\",");
            sb.Append("\"self_feeling\":\"").Append(BridgeClient.JsonEscape(selfFeeling)).Append("\",");
            sb.Append("\"in_comm\":").Append(player.CommCompanion != null ? "true" : "false").Append(",");

            if (focusGirl != null)
            {
                sb.Append("\"self_state\":").Append(BuildDetailedSelfStateJson(focusGirl)).Append(",");
                sb.Append("\"nearby_facilities\":").Append(BuildNearbyFacilitiesJson(focusGirl.Position)).Append(",");
            }

            List<string> timeline = IslandEventJournal.GetWitnessedTimelineForGirl(focusName, 12);
            sb.Append("\"session_events\":[");
            for (int i = 0; i < timeline.Count; i++)
            {
                if (i > 0) sb.Append(",");
                sb.Append("\"").Append(BridgeClient.JsonEscape(timeline[i])).Append("\"");
            }
            sb.Append("],");

            sb.Append("\"nearby_girls\":[");
            bool first = true;
            foreach (KeyValuePair<int, AgentActor> kv in Map.Instance.AgentTable)
            {
                AgentActor other = kv.Value;
                if (other == null || other == focusGirl)
                    continue;
                float dist = Vector3.Distance(refPos, other.Position);
                if (dist > SensoryRadiusMeters)
                    continue;
                if (!first) sb.Append(",");
                first = false;
                sb.Append("{\"actor_key\":").Append(kv.Key)
                  .Append(",\"name\":\"").Append(BridgeClient.JsonEscape(other.CharaName))
                  .Append("\",\"distance_m\":").Append(Mathf.RoundToInt(dist))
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

        private static string CollectAutonomousCandidateJson()
        {
            if (DearLinkPlugin.AutonomousBehaviorEntry != null && !DearLinkPlugin.AutonomousBehaviorEntry.Value)
                return null;
            if (NativeDialogueUI.IsBarOpen)
                return null;

            PlayerActor player = Map.Instance.Player;
            int minInterval = DearLinkPlugin.AutonomousIntervalSecondsEntry != null
                ? Mathf.Clamp(DearLinkPlugin.AutonomousIntervalSecondsEntry.Value, 20, 180)
                : 45;

            List<KeyValuePair<int, AgentActor>> pool = new List<KeyValuePair<int, AgentActor>>();
            foreach (KeyValuePair<int, AgentActor> kv in Map.Instance.AgentTable)
            {
                if (kv.Value != null && kv.Value.ChaControl != null)
                    pool.Add(kv);
            }
            if (pool.Count == 0)
                return null;

            for (int offset = 0; offset < pool.Count; offset++)
            {
                int idx = (autonomousRoundRobinCursor + offset) % pool.Count;
                int key = pool[idx].Key;
                AgentActor actor = pool[idx].Value;

                float nextAllowed;
                if (NextAutonomousEvalByActor.TryGetValue(key, out nextAllowed) && Time.unscaledTime < nextAllowed)
                    continue;

                if (!CanActorDecideAutonomously(actor, key, player))
                    continue;

                autonomousRoundRobinCursor = (idx + 1) % pool.Count;
                NextAutonomousEvalByActor[key] = Time.unscaledTime + minInterval;

                ChaControl cha = actor.ChaControl;
                string dataId = (cha != null && cha.chaFile != null) ? (cha.chaFile.dataID ?? string.Empty) : string.Empty;
                int personality = (cha != null && cha.fileParam != null) ? cha.fileParam.personality : 0;
                List<string> witnessed = IslandEventJournal.GetWitnessedTimelineForGirl(actor.CharaName, 8);

                StringBuilder sb = new StringBuilder(1024);
                sb.Append("{")
                  .Append("\"actor_key\":").Append(key).Append(",")
                  .Append("\"fullname\":\"").Append(BridgeClient.JsonEscape(actor.CharaName)).Append("\",")
                  .Append("\"data_id\":\"").Append(BridgeClient.JsonEscape(dataId)).Append("\",")
                  .Append("\"personality\":").Append(personality).Append(",")
                  .Append("\"self_feeling\":\"").Append(BridgeClient.JsonEscape(DescribeBodyFeeling(actor))).Append("\",")
                  .Append("\"self_state\":").Append(BuildDetailedSelfStateJson(actor)).Append(",")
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

            return null;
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

            if (actor.IsEvent || actor.IsAdvEvent)
                return false;

            // If currently paired with player, let her keep walking with player unless spoken to.
            if ((player != null && player.Partner == actor) || actor.Mode == Desire.ActionType.Date)
                return false;

            return true;
        }

        private static string BuildDetailedSelfStateJson(AgentActor girl)
        {
            if (girl == null)
                return "{}";

            int hunger = 60, stamina = 60, mood = 60, temp = 50, motivation = 60, immoral = 0;
            bool isSick = false;
            if (girl.AgentData != null)
            {
                isSick = girl.AgentData.SickState != null && girl.AgentData.SickState.ID > -1;
                Dictionary<int, float> stats = girl.AgentData.StatsTable;
                if (stats != null)
                {
                    float v;
                    if (stats.TryGetValue((int)StatusType.Hunger, out v)) hunger = Mathf.RoundToInt(v);
                    if (stats.TryGetValue((int)StatusType.Physical, out v)) stamina = Mathf.RoundToInt(v);
                    if (stats.TryGetValue((int)StatusType.Mood, out v)) mood = Mathf.RoundToInt(v);
                    if (stats.TryGetValue((int)StatusType.Temperature, out v)) temp = Mathf.RoundToInt(v);
                    if (stats.TryGetValue((int)StatusType.Motivation, out v)) motivation = Mathf.RoundToInt(v);
                    if (stats.TryGetValue((int)StatusType.Immoral, out v)) immoral = Mathf.RoundToInt(v);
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

            StringBuilder sb = new StringBuilder(512);
            sb.Append("{")
              .Append("\"hunger\":").Append(hunger).Append(",")
              .Append("\"stamina\":").Append(stamina).Append(",")
              .Append("\"mood\":").Append(mood).Append(",")
              .Append("\"temperature\":").Append(temp).Append(",")
              .Append("\"motivation\":").Append(motivation).Append(",")
              .Append("\"immoral\":").Append(immoral).Append(",")
              .Append("\"dirty\":").Append(dirty).Append(",")
              .Append("\"tiredness\":").Append(tiredness).Append(",")
              .Append("\"is_sick\":").Append(isSick ? "true" : "false").Append(",")
              .Append("\"phase\":").Append(phase).Append(",")
              .Append("\"relationship_stage\":\"").Append(phaseDesc).Append("\",")
              .Append("\"favor\":").Append(favor).Append(",")
              .Append("\"reliability\":").Append(reliability).Append(",")
              .Append("\"pheromone\":").Append(pheromone).Append(",")
              .Append("\"reason\":").Append(reason).Append(",")
              .Append("\"instinct\":").Append(instinct).Append(",")
              .Append("\"sociability\":").Append(sociability).Append(",")
              .Append("\"wariness\":").Append(wariness).Append(",")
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

        internal static bool TryExecuteIntent(AgentActor girl, int actorKey, string intent)
        {
            if (girl == null || string.IsNullOrEmpty(intent) || intent == "none")
                return false;

            if (DearLinkPlugin.AutonomousBehaviorEntry != null && !DearLinkPlugin.AutonomousBehaviorEntry.Value)
                return false;

            if (IsHSceneActive() || !IsMapReady())
                return false;

            PlayerActor player = Map.Instance.Player;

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

            if (ViolatesPhysiologicalRedline(girl, intent))
            {
                DearLinkPlugin.Log.LogInfo("[DearLink] Yielded intent '" + intent + "' for " + girl.CharaName + " due to physiological/state redline.");
                return false;
            }

            // Native pairing actions ("跟我来 / 一起走 / 牵手约会散步")
            if (intent == "follow_player" || intent == "date_pair_walk")
            {
                try
                {
                    ReleaseCurrentActionSlotIfAny(girl);
                    if (girl.AgentData != null && girl.AgentData.LockTalk)
                    {
                        girl.AgentData.LockTalk = false;
                        girl.AgentData.TalkElapsedTime = 0f;
                    }
                    girl.ClearAnimalRoutePoints();
                    girl.ClearWalkPath();
                    girl.ActivateNavMeshAgent();
                    girl.EnableBehavior();
                    bool isDate = intent == "date_pair_walk";
                    if (ActivatePairingMethod != null)
                        ActivatePairingMethod.Invoke(girl, new object[] { isDate ? 1 : 0, isDate });
                    if (isDate && girl.ChaControl != null && girl.ChaControl.fileGameInfo != null && girl.ChaControl.fileGameInfo.phase >= 2)
                    {
                        girl.ActivateHoldingHands(0, true);
                    }
                    ActiveLeases.Remove(actorKey);
                    DearLinkPlugin.Log.LogInfo("[DearLink] Activated native pairing '" + intent + "' for " + girl.CharaName);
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
                    break;
                case "invite_eat":
                    targetMode = Desire.ActionType.InviteEat;
                    desireBoost = Desire.Type.Eat;
                    break;
                case "invite_break":
                    targetMode = Desire.ActionType.InviteBreak;
                    desireBoost = Desire.Type.Break;
                    break;
                case "invite_sleep":
                    targetMode = Desire.ActionType.InviteSleep;
                    desireBoost = Desire.Type.Sleep;
                    break;
                default:
                    return false;
            }

            try
            {
                // If she was previously paired with the player, cleanly unpair before going off to cook/bath/sleep.
                if ((player != null && player.Partner == girl) || girl.Mode == Desire.ActionType.Date)
                {
                    if (intent != "invite_eat" && intent != "invite_break" && intent != "invite_sleep")
                    {
                        girl.DeactivatePairing(0);
                        girl.ActivateHoldingHands(0, false);
                    }
                }

                ReleaseCurrentActionSlotIfAny(girl);

                if (girl.AgentData != null && girl.AgentData.LockTalk)
                {
                    girl.AgentData.LockTalk = false;
                    girl.AgentData.TalkElapsedTime = 0f;
                }

                girl.ClearAnimalRoutePoints();
                girl.ClearWalkPath();

                if (desireBoost != Desire.Type.None)
                {
                    int boostKey = Desire.GetDesireKey(desireBoost);
                    if (boostKey >= 0)
                        girl.SetDesire(boostKey, 95f);
                }

                Desire.Type mappedDesire;
                if (Desire.ModeTable != null && Desire.ModeTable.TryGetValue(targetMode, out mappedDesire))
                {
                    int ndesireKey = Desire.GetDesireKey(mappedDesire);
                    if (ndesireKey >= 0)
                        girl.SetDesire(ndesireKey, desireBoost != Desire.Type.None ? 95f : 65f);
                }

                girl.ActivateNavMeshAgent();
                girl.EnableBehavior();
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
                DearLinkPlugin.Log.LogInfo("[DearLink] Applied safe intent '" + intent + "' (" + targetMode + ") to " + girl.CharaName);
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
            // Do not interrupt if she already arrived at her target task (cooking, bathing, sleeping, eating)!
            State.Type st = girl.StateType;
            if (st == State.Type.Cook || st == State.Type.Bath || st == State.Type.Sleep || st == State.Type.Toilet)
                return;
            try
            {
                girl.ActivateNavMeshAgent();
                girl.EnableBehavior();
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
            if (hasLastPlayerPos && Vector3.Distance(pPos, lastPlayerPos) > TeleportJumpThresholdMeters)
                ReleaseAllLeases(true);
            lastPlayerPos = pPos;
            hasLastPlayerPos = true;

            List<int> expired = null;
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
                        if (expired == null) expired = new List<int>();
                        expired.Add(key);
                    }
                }
                LastPositions[key] = pos;

                ActionLease lease;
                if (ActiveLeases.TryGetValue(key, out lease))
                {
                    // Once she reaches an ActionPoint or enters Cook/Bath/Sleep, the navigation lease succeeded!
                    if (actor.CurrentPoint != null || actor.StateType == State.Type.Cook || actor.StateType == State.Type.Bath || actor.StateType == State.Type.Sleep)
                    {
                        if (expired == null) expired = new List<int>();
                        expired.Add(key);
                        continue;
                    }

                    if (Time.unscaledTime >= lease.ExpiresUnscaledTime)
                    {
                        if (expired == null) expired = new List<int>();
                        expired.Add(key);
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
                        DearLinkPlugin.Log.LogInfo("[DearLink] Watchdog released stalled lease on " + actor.CharaName);
                        if (expired == null) expired = new List<int>();
                        expired.Add(key);
                    }
                }
            }

            if (expired != null)
            {
                for (int i = 0; i < expired.Count; i++)
                {
                    AgentActor actor;
                    Map.Instance.AgentTable.TryGetValue(expired[i], out actor);
                    ReleaseLease(expired[i], actor, true);
                }
            }
        }

        private static void ApplyDownwardCommands(List<DownwardCommand> cmds)
        {
            if (!IsMapReady() || IsHSceneActive())
                return;

            for (int i = 0; i < cmds.Count; i++)
            {
                DownwardCommand cmd = cmds[i];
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

                // Never interrupt a girl currently in active player communication via background autonomous commands.
                if (Map.Instance.Player != null && Map.Instance.Player.CommCompanion == target)
                    continue;

                if (!string.IsNullOrEmpty(cmd.SayText) && Vector3.Distance(target.Position, Map.Instance.Player.Position) <= SensoryRadiusMeters)
                {
                    NativeDialogueUI.PresentReply(target, target.CharaName, cmd.SayText, cmd.Emotion, cmd.Blush, null, null);
                    IslandEventJournal.RecordDialogueExchange(target, target.CharaName, string.Empty, cmd.SayText, cmd.Action);
                }
                else if (!string.IsNullOrEmpty(cmd.Action) && cmd.Action != "none")
                {
                    string actDesc = IslandEventJournal.DescribeIntentChinese(cmd.Action);
                    if (!string.IsNullOrEmpty(actDesc))
                        IslandEventJournal.RecordActorEvent(target, "自主决定" + actDesc, 25f);
                }

                if (!string.IsNullOrEmpty(cmd.Action) && cmd.Action != "none")
                    TryExecuteIntent(target, targetKey, cmd.Action);
            }
        }

        private static bool ViolatesPhysiologicalRedline(AgentActor girl, string intent)
        {
            if (girl.AgentData == null || girl.AgentData.StatsTable == null)
                return false;

            if (girl.AgentData.SickState != null && girl.AgentData.SickState.ID > -1)
                return true;

            State.Type st = girl.StateType;
            if (st == State.Type.Sleep || st == State.Type.Bath || st == State.Type.Toilet || st == State.Type.Collapse || st == State.Type.Cold || st == State.Type.Hurt)
                return true;

            Dictionary<int, float> stats = girl.AgentData.StatsTable;
            float hunger;
            if (stats.TryGetValue((int)StatusType.Hunger, out hunger) && hunger < 20f
                && intent != "search_eat" && intent != "search_cook" && intent != "invite_eat")
                return true;

            float physical;
            if (stats.TryGetValue((int)StatusType.Physical, out physical) && physical < 15f
                && intent != "search_sleep" && intent != "search_break" && intent != "invite_sleep" && intent != "invite_break")
                return true;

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
                return season + period + "（" + sim.Now.ToString("HH:mm") + "），" + w + "，气温约 " + Mathf.RoundToInt(sim.TemperatureValue) + "℃";
            }
            catch
            {
                return "海岛日常";
            }
        }

        private static string DescribeBodyFeeling(AgentActor girl)
        {
            if (girl == null || girl.AgentData == null || girl.AgentData.StatsTable == null)
                return "精神尚可";

            List<string> parts = new List<string>();
            Dictionary<int, float> stats = girl.AgentData.StatsTable;
            float hunger;
            if (stats.TryGetValue((int)StatusType.Hunger, out hunger))
            {
                if (hunger < 25f) parts.Add("肚子明显饿了");
                else if (hunger < 45f) parts.Add("稍微有点饿");
                else if (hunger > 80f) parts.Add("吃得很饱");
            }
            float stamina;
            if (stats.TryGetValue((int)StatusType.Physical, out stamina))
            {
                if (stamina < 25f) parts.Add("身体很疲倦想休息");
                else if (stamina < 45f) parts.Add("稍微有点累");
                else if (stamina > 75f) parts.Add("精力充沛");
            }
            float mood;
            if (stats.TryGetValue((int)StatusType.Mood, out mood))
            {
                if (mood > 75f) parts.Add("心情愉悦放松");
                else if (mood < 30f) parts.Add("情绪有些低落烦闷");
            }
            float temp;
            if (stats.TryGetValue((int)StatusType.Temperature, out temp))
            {
                if (temp < 28f) parts.Add("觉得身上有点冷");
                else if (temp > 78f) parts.Add("觉得身上有些燥热");
            }
            if (girl.ChaControl != null && girl.ChaControl.fileGameInfo2 != null && girl.ChaControl.fileGameInfo2.Dirty > 65)
                parts.Add("身上出了汗想洗澡");

            return parts.Count > 0 ? string.Join("，", parts.ToArray()) : "身体舒适、状态自然";
        }

        internal static string DescribeActivity(AgentActor actor)
        {
            if (actor == null)
                return "空闲";
            PlayerActor player = IsMapReady() ? Map.Instance.Player : null;
            if ((player != null && player.Partner == actor) || actor.Mode == Desire.ActionType.Date)
                return "正与玩家结伴同行";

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
    }
}
