using System;
using System.Collections.Generic;
using System.Text;
using AIChara;
using AIProject;
using AIProject.Definitions;
using AIProject.SaveData;
using AIProject.Scene;
using Manager;
using UnityEngine;
using GameResources = Manager.Resources;
using Map = Manager.Map;
using Path = System.IO.Path;
using StatusType = AIProject.Definitions.Status.Type;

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

    internal static class PerceptionAndArbiter
    {
        private const float SensoryRadiusMeters = 20f;
        private const float TeleportJumpThresholdMeters = 4.5f;
        private const float LeaseDurationSeconds = 45f;
        private const float StallWindowScaledSeconds = 8f;
        private const float StallMinMoveMeters = 0.35f;
        private const float PerceptionSyncIntervalUnscaled = 6f;

        private static readonly Dictionary<int, Vector3> LastPositions = new Dictionary<int, Vector3>();
        private static readonly Dictionary<int, ActionLease> ActiveLeases = new Dictionary<int, ActionLease>();
        private static readonly Dictionary<int, string> PendingScroungeItemByActor = new Dictionary<int, string>();
        private static readonly Dictionary<string, float> PairEncounterCooldown = new Dictionary<string, float>();
        private static readonly List<string> PendingEventJsons = new List<string>();

        private static Vector3 lastPlayerPos;
        private static bool hasLastPlayerPos;
        private static int lastSimDay = -1;
        private static float nextPerceptionPushUnscaled;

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
                hasLastPlayerPos = false;
                lastSimDay = -1;
                return;
            }

            if (IsHSceneActive())
            {
                if (ActiveLeases.Count > 0)
                    ReleaseAllLeases(false);
                return;
            }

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

        private static void DetectDiscreteIslandEvents()
        {
            // 1. Day transition -> triggers Spark 27B World Director
            try
            {
                EnvironmentSimulator sim = Map.Instance.Simulator;
                if (sim != null)
                {
                    int day = sim.Now.DayOfYear;
                    if (lastSimDay >= 0 && day != lastSimDay)
                        EnqueueEvent("{\"type\":\"day_transition\"}");
                    lastSimDay = day;
                }
            }
            catch
            {
            }

            // 2. Item request delivery (synergy with AI1116_AgentWelfare AutoItemRequests & native ScroungeUI!)
            // 3. Girl-to-girl encounters on the island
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
                        PendingScroungeItemByActor[key] = ResolveStuffItemName(scrounge.ItemList[0]);
                }
                else if (PendingScroungeItemByActor.ContainsKey(key))
                {
                    string deliveredItem = PendingScroungeItemByActor[key];
                    PendingScroungeItemByActor.Remove(key);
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

            // Detect close girl-to-girl social encounters (throttled every 8 min per pair)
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
                    if (PairEncounterCooldown.TryGetValue(pairId, out prevTs) && (Time.unscaledTime - prevTs) < 480f)
                        continue;
                    PairEncounterCooldown[pairId] = Time.unscaledTime;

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

        private static string ResolveStuffItemName(StuffItem item)
        {
            try
            {
                if (item != null && GameResources.IsInstance() && GameResources.Instance.GameInfo != null)
                {
                    StuffItemInfo info = GameResources.Instance.GameInfo.GetItem(item.CategoryID, item.ID);
                    if (info != null && !string.IsNullOrEmpty(info.Name))
                        return info.Name;
                }
            }
            catch
            {
            }
            return "心仪的物品";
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

            StringBuilder sb = new StringBuilder(1024);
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

            string weatherDesc = DescribeEnvironment();
            string selfFeeling = focusGirl != null ? DescribeBodyFeeling(focusGirl) : "状态平稳";

            StringBuilder sb = new StringBuilder(896);
            sb.Append("{");
            sb.Append("\"weather_desc\":\"").Append(BridgeClient.JsonEscape(weatherDesc)).Append("\",");
            sb.Append("\"self_feeling\":\"").Append(BridgeClient.JsonEscape(selfFeeling)).Append("\",");
            sb.Append("\"in_comm\":").Append(player.CommCompanion != null ? "true" : "false").Append(",");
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

            if (drainEvents && PendingEventJsons.Count > 0)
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
            sb.Append("}");
            return sb.ToString();
        }

        internal static bool TryExecuteIntent(AgentActor girl, int actorKey, string intent)
        {
            if (girl == null || string.IsNullOrEmpty(intent) || intent == "none")
                return false;

            if (DearLinkPlugin.AutonomousBehaviorEntry != null && !DearLinkPlugin.AutonomousBehaviorEntry.Value)
                return false;

            if (intent == "release_to_native")
            {
                ReleaseLease(actorKey, girl, true);
                return true;
            }

            if (IsHSceneActive())
                return false;

            if (ViolatesPhysiologicalRedline(girl, intent))
            {
                DearLinkPlugin.Log.LogInfo("[DearLink] Yielded intent '" + intent + "' for " + girl.CharaName + " due to physiological/state redline.");
                return false;
            }

            Desire.ActionType targetMode;
            Desire.Type desireBoost = Desire.Type.None;
            switch (intent)
            {
                case "follow_player":
                    targetMode = Desire.ActionType.ChaseToPairWalk;
                    break;
                case "approach_talk":
                    targetMode = Desire.ActionType.SearchPlayerToTalk;
                    desireBoost = Desire.Type.Lonely;
                    break;
                case "search_eat":
                    targetMode = Desire.ActionType.SearchEat;
                    desireBoost = Desire.Type.Eat;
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
                default:
                    return false;
            }

            try
            {
                if (Map.Instance.Player != null && Map.Instance.Player.CommCompanion == girl)
                {
                    if (desireBoost != Desire.Type.None)
                    {
                        int dKey = Desire.GetDesireKey(desireBoost);
                        if (dKey >= 0) girl.SetDesire(dKey, 95f);
                    }
                    return true;
                }

                if (girl.AgentData != null && girl.AgentData.LockTalk)
                {
                    girl.AgentData.LockTalk = false;
                    girl.AgentData.TalkElapsedTime = 0f;
                }

                girl.ClearAnimalRoutePoints();
                girl.ClearWalkPath();
                Desire.Type mappedDesire;
                if (Desire.ModeTable != null && Desire.ModeTable.TryGetValue(targetMode, out mappedDesire))
                {
                    int ndesireKey = Desire.GetDesireKey(mappedDesire);
                    if (ndesireKey >= 0)
                        girl.SetDesire(ndesireKey, desireBoost != Desire.Type.None ? 95f : 0f);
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

                if (!string.IsNullOrEmpty(cmd.SayText) && Vector3.Distance(target.Position, Map.Instance.Player.Position) <= SensoryRadiusMeters)
                    NativeDialogueUI.PresentReply(target, target.CharaName, cmd.SayText, cmd.Emotion, cmd.Blush, null, null);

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
            if (stats.TryGetValue((int)StatusType.Hunger, out hunger) && hunger < 25f && intent != "search_eat" && intent != "search_cook")
                return true;

            float physical;
            if (stats.TryGetValue((int)StatusType.Physical, out physical) && physical < 20f && intent != "search_sleep" && intent != "search_break")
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
                return season + period + "，" + w + "（气温约 " + Mathf.RoundToInt(sim.TemperatureValue) + "℃）";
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
                if (hunger < 25f) parts.Add("肚子有点饿了");
                else if (hunger > 80f) parts.Add("吃得很饱");
            }
            float stamina;
            if (stats.TryGetValue((int)StatusType.Physical, out stamina))
            {
                if (stamina < 25f) parts.Add("身体有些疲倦");
                else if (stamina > 75f) parts.Add("精力充沛");
            }
            float mood;
            if (stats.TryGetValue((int)StatusType.Mood, out mood))
            {
                if (mood > 75f) parts.Add("心情愉悦");
                else if (mood < 30f) parts.Add("情绪有些低落");
            }
            return parts.Count > 0 ? string.Join("，", parts.ToArray()) : "状态平静自然";
        }

        internal static string DescribeActivity(AgentActor actor)
        {
            switch (actor.StateType)
            {
                case State.Type.Sleep: return "正在睡觉";
                case State.Type.Cook: return "正在料理";
                case State.Type.Bath: return "正在沐浴";
                case State.Type.Commun: return "正在交谈";
                default:
                    string mode = actor.Mode.ToString();
                    if (mode.Contains("Eat")) return "正在进食";
                    if (mode.Contains("Walk") || mode.Contains("Chase")) return "正在走动";
                    if (mode.Contains("Break")) return "正在休息";
                    return "在附近活动";
            }
        }
    }
}
