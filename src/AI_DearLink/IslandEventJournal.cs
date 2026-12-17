using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using AIProject;
using AIProject.Definitions;
using AIProject.SaveData;
using HarmonyLib;
using Manager;
using UnityEngine;
using GameResources = Manager.Resources;
using Map = Manager.Map;

namespace DearLink.AI
{
    internal enum IslandEventCategory
    {
        SelfAction = 0,
        ObservedPlayer = 1,
        WitnessedOthers = 2,
        SharedWithPlayer = 3,
        AmbientGlobal = 4
    }

    internal sealed class IslandEventRecord
    {
        public string EventId;
        public IslandEventCategory Category;
        public float UnscaledTime;
        public long UnixSeconds;
        public int GameDay;
        public string GameTimeLabel;
        public string SubjectGirl;
        public string OtherActor;
        public string Description;
        public float BaseImportance;
        public float HalfLifeMinutes;
        public int MentionCount;
        public float LastMentionedUnscaled;
        public string[] Keywords;
        public bool IsGlobal;
        public HashSet<string> Witnesses;
    }

    internal sealed class SpecialTopicHook
    {
        public string TargetGirl;
        public string TriggerKind;
        public string PromptHint;
        public string RelatedEventId;
        public float CreatedUnscaled;
        public float ExpiresUnscaled;
        public float Priority;
    }

    /// <summary>
    /// Four-Category Timestamped Event Memory &amp; Dynamic Salience Engine (v4.0):
    /// Explicitly distinguishes for any observer girl:
    ///   1. [你自己做的事] (SelfAction)
    ///   2. [你看到博士做的事] (ObservedPlayer)
    ///   3. [你看到他人/博士与他人的互动] (WitnessedOthers)
    ///   4. [与博士共同经历] (SharedWithPlayer)
    /// Attaches in-game day/clock + relative elapsed time stamps, computes dynamic salience
    /// (importance * recency_decay * anti_repetition_factor + query_relevance), and queues
    /// native-inspired special proactive dialogue hooks (e.g. witnessing Doctor with another girl,
    /// finishing cooking/bathing, or post-intimacy afterglow).
    /// </summary>
    internal static class IslandEventJournal
    {
        private const int MaxEntries = 96;
        private const float WitnessRadiusMeters = 24f;

        private static readonly List<IslandEventRecord> Entries = new List<IslandEventRecord>();
        private static readonly List<SpecialTopicHook> PendingHooks = new List<SpecialTopicHook>();
        private static readonly Dictionary<int, State.Type> LastAgentState = new Dictionary<int, State.Type>();
        private static readonly Dictionary<int, int> LastAgentSickId = new Dictionary<int, int>();
        private static readonly Dictionary<string, string> PendingPromisesByGirl = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, float> PendingPromiseExpiryByGirl = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, float> DedupWindow = new Dictionary<string, float>();
        private static Weather lastWeather = (Weather)(-1);
        private static string lastPlayerStateName = string.Empty;
        private static int nextSeq = 1;

        internal static string LastCompletedPlayerAction = string.Empty;
        internal static float LastCompletedPlayerActionUnscaled = -999f;
        internal static Weather LastWeatherChange = (Weather)(-1);
        internal static float LastWeatherChangeUnscaled = -999f;

        internal static void ClearOnMapUnload()
        {
            LastAgentState.Clear();
            LastAgentSickId.Clear();
            PendingPromisesByGirl.Clear();
            PendingPromiseExpiryByGirl.Clear();
            PendingHooks.Clear();
            lastWeather = (Weather)(-1);
            lastPlayerStateName = string.Empty;
            LastCompletedPlayerAction = string.Empty;
        }

        internal static string TryConsumePendingPromiseForGirl(string girlName)
        {
            if (string.IsNullOrEmpty(girlName))
                return string.Empty;
            string summary;
            if (!PendingPromisesByGirl.TryGetValue(girlName, out summary) || string.IsNullOrEmpty(summary))
                return string.Empty;
            float exp;
            if (PendingPromiseExpiryByGirl.TryGetValue(girlName, out exp) && Time.unscaledTime > exp)
            {
                PendingPromisesByGirl.Remove(girlName);
                PendingPromiseExpiryByGirl.Remove(girlName);
                return string.Empty;
            }
            PendingPromisesByGirl.Remove(girlName);
            PendingPromiseExpiryByGirl.Remove(girlName);
            return summary;
        }

        internal static void Tick()
        {
            if (!PerceptionAndArbiter.IsMapReady())
                return;

            try
            {
                EnvironmentSimulator sim = Map.Instance.Simulator;
                if (sim != null)
                {
                    if ((int)lastWeather >= 0 && sim.Weather != lastWeather)
                    {
                        LastWeatherChange = sim.Weather;
                        LastWeatherChangeUnscaled = Time.unscaledTime;
                        RecordGlobalEvent("岛上天气转为" + DescribeWeatherShort(sim.Weather), 0.24f, 6f);
                    }
                    lastWeather = sim.Weather;
                }

                PlayerActor player = Map.Instance.Player;
                if (player != null && player.PlayerController != null && player.PlayerController.State != null)
                {
                    string stName = player.PlayerController.State.GetType().Name;
                    if (stName != lastPlayerStateName)
                    {
                        string prevLabel = DescribeNotablePlayerState(lastPlayerStateName);
                        if (!string.IsNullOrEmpty(prevLabel) && stName == "Normal")
                        {
                            LastCompletedPlayerAction = prevLabel;
                            LastCompletedPlayerActionUnscaled = Time.unscaledTime;
                            RecordPlayerObservation(player, "刚刚结束了" + prevLabel, 14f, 0.68f, 24f);
                        }

                        string curLabel = DescribeNotablePlayerState(stName);
                        if (!string.IsNullOrEmpty(curLabel))
                        {
                            RecordPlayerObservation(player, "正在" + curLabel, 24f, 0.52f, 14f);
                        }
                        lastPlayerStateName = stName;
                    }
                }

                int activeKey;
                AgentActor activeGirl = PerceptionAndArbiter.GetActiveControlledGirl(out activeKey);
                string activeName = activeGirl != null ? activeGirl.CharaName : string.Empty;

                foreach (KeyValuePair<int, AgentActor> kv in Map.Instance.AgentTable)
                {
                    AgentActor actor = kv.Value;
                    if (actor == null)
                        continue;

                    State.Type cur = actor.StateType;
                    State.Type prev;
                    if (LastAgentState.TryGetValue(kv.Key, out prev) && prev != cur)
                    {
                        bool isActiveFocus = !string.IsNullOrEmpty(activeName)
                            && string.Equals(actor.CharaName, activeName, StringComparison.OrdinalIgnoreCase);

                        if (cur == State.Type.Cook)
                        {
                            RecordActorEvent(actor, "在料理台开始下厨做饭", 45f, 0.62f, 25f);
                        }
                        else if (prev == State.Type.Cook && cur != State.Type.Cook)
                        {
                            string evId = RecordActorEvent(actor, "刚刚在料理台做完了料理", 45f, 0.72f, 35f);
                            if (isActiveFocus)
                            {
                                QueueSpecialTopicHook(
                                    actor.CharaName,
                                    "self_finished_cooking",
                                    "你刚刚在厨房做完了料理，见到博士时可以自然分享刚做了吃的、问问他要不要一起尝尝",
                                    evId,
                                    0.78f,
                                    420f);
                            }
                        }
                        else if (cur == State.Type.Bath)
                        {
                            RecordActorEvent(actor, "去浴池沐浴洗漱了", 60f, 0.58f, 25f);
                        }
                        else if (prev == State.Type.Bath && cur != State.Type.Bath)
                        {
                            string evId = RecordActorEvent(actor, "刚刚洗完澡出来，身上清爽干净", 60f, 0.68f, 30f);
                            if (isActiveFocus)
                            {
                                QueueSpecialTopicHook(
                                    actor.CharaName,
                                    "self_finished_bath",
                                    "你刚刚泡完澡/洗完澡出来，见到博士可以自然提一句刚洗完澡很清爽舒服",
                                    evId,
                                    0.74f,
                                    360f);
                            }
                        }
                        else if (cur == State.Type.Sleep)
                        {
                            RecordActorEvent(actor, "躺下睡觉休息了", 60f, 0.55f, 30f);
                        }
                        else if (prev == State.Type.Sleep && cur != State.Type.Sleep)
                        {
                            string evId = RecordActorEvent(actor, "刚刚睡醒起身", 60f, 0.64f, 25f);
                            if (isActiveFocus)
                            {
                                QueueSpecialTopicHook(
                                    actor.CharaName,
                                    "self_woke_up",
                                    "你刚刚睡醒起身，看到附近的博士可以带着刚睡醒的柔和语气打个招呼",
                                    evId,
                                    0.72f,
                                    300f);
                            }
                        }
                        else if (cur == State.Type.Collapse)
                        {
                            RecordActorEvent(actor, "体力不支晕倒了", 60f, 0.85f, 60f);
                        }
                    }
                    LastAgentState[kv.Key] = cur;

                    // Track sickness onset & recovery (e.g. when Doctor gives medicine / cares for her!)
                    int curSick = (actor.AgentData != null && actor.AgentData.SickState != null) ? actor.AgentData.SickState.ID : -1;
                    int prevSick;
                    if (LastAgentSickId.TryGetValue(kv.Key, out prevSick) && prevSick != curSick)
                    {
                        if (curSick > -1)
                        {
                            RecordActorEvent(actor, "身体有些不舒服生病了", 90f, 0.82f, 90f);
                        }
                        else if (prevSick > -1 && curSick <= -1)
                        {
                            bool nearDoc = player != null && Vector3.Distance(actor.Position, player.Position) <= 10f;
                            if (nearDoc)
                            {
                                string evId = RecordSharedPlayerEvent(actor.CharaName, "在博士的照顾与喂药下身体恢复了健康", 0.92f, 150f);
                                QueueSpecialTopicHook(
                                    actor.CharaName,
                                    "self_recovered_thanks",
                                    "刚才多亏博士给你喂药照顾，你生病的身体已经好多了，见到博士请温柔感激地表达谢意",
                                    evId,
                                    0.90f,
                                    600f);
                            }
                            else
                            {
                                RecordActorEvent(actor, "身体终于恢复健康了", 90f, 0.72f, 60f);
                            }
                        }
                    }
                    LastAgentSickId[kv.Key] = curSick;
                }
            }
            catch
            {
            }
        }

        internal static bool IsPlayerInOngoingCoEvent(PlayerActor player)
        {
            if (player == null)
                return false;
            if (PerceptionAndArbiter.IsHSceneActive())
                return true;
            if (player.PlayerController != null && player.PlayerController.State != null)
            {
                string st = player.PlayerController.State.GetType().Name;
                switch (st)
                {
                    case "Follow":
                    case "DateEat":
                    case "DateBreak":
                    case "DateSleep":
                    case "DateSearch":
                    case "DateOpenHarbordoor":
                    case "ExitEatEvent":
                    case "SpecialH":
                    case "Sex":
                    case "Onbu":
                    case "Break":
                    case "Sleep":
                    case "Lie":
                    case "RequestEvent":
                        return true;
                }
            }
            return false;
        }

        internal static bool IsPlayerBusyWithFocusedTask(PlayerActor player)
        {
            if (player == null)
                return false;
            if (IsPlayerInOngoingCoEvent(player))
                return true;
            if (player.CommCompanion != null)
                return true;
            if (player.PlayerController != null && player.PlayerController.State != null)
            {
                string st = player.PlayerController.State.GetType().Name;
                switch (st)
                {
                    case "Fishing":
                    case "Cook":
                    case "Kitchen":
                    case "Craft":
                    case "Housing":
                    case "Harvest":
                    case "ChickenCoopMenu":
                    case "ItemBox":
                    case "Pantry":
                    case "Photo":
                    case "DressRoom":
                    case "ClothChange":
                    case "WMap":
                    case "Warp":
                    case "Menu":
                    case "BaseMenu":
                    case "DeviceMenu":
                    case "ShipMenu":
                    case "EditChara":
                    case "EditPlayer":
                    case "CharaChange":
                    case "OpeningWakeUp":
                        return true;
                }
            }
            return false;
        }

        internal static string DescribeNotablePlayerState(string stateClassName)
        {
            switch (stateClassName ?? string.Empty)
            {
                case "Fishing": return "在水边钓鱼";
                case "Cook":
                case "Kitchen": return "在料理台下厨做饭";
                case "Craft": return "在工作台合成制作物品";
                case "Housing": return "建造布置房屋与家具";
                case "Harvest":
                case "ChickenCoopMenu": return "收获农作物与照料养殖";
                case "Search": return "在附近翻找采集岛屿素材";
                case "CatchAnimal": return "捕捉岛上的小动物";
                case "ItemBox":
                case "Pantry": return "翻看整理储物箱";
                case "Photo": return "举起相机拍照";
                case "DressRoom":
                case "ClothChange": return "整理更换服装";
                case "Sleep":
                case "DateSleep": return "躺在床上休息";
                case "Lie":
                case "Break":
                case "DateBreak": return "坐下或躺着小憩";
                case "DateEat": return "与同伴一起进餐";
                case "Onbu": return "背着少女走动";
                default: return string.Empty;
            }
        }

        internal static string DescribeLivePlayerActivity(PlayerActor player)
        {
            if (player == null)
                return "未知";
            AgentActor comm = player.CommCompanion as AgentActor;
            if (comm != null)
                return "正与「" + comm.CharaName + "」面对面交谈";
            AgentActor partner = player.Partner as AgentActor;
            if (partner != null)
                return "正与「" + partner.CharaName + "」结伴同行";
            if (player.PlayerController != null && player.PlayerController.State != null)
            {
                string st = player.PlayerController.State.GetType().Name;
                string notable = DescribeNotablePlayerState(st);
                if (!string.IsNullOrEmpty(notable))
                    return "正在" + notable;
                if (st == "WMap")
                    return "正在查看海岛地图";
                if (st == "Menu")
                    return "正在整理随身背包";
            }
            return "正在海岛上自由活动";
        }

        internal static void QueueSpecialTopicHook(
            string targetGirl,
            string triggerKind,
            string promptHint,
            string relatedEventId,
            float priority,
            float ttlSeconds)
        {
            if (string.IsNullOrEmpty(targetGirl) || string.IsNullOrEmpty(promptHint))
                return;

            float now = Time.unscaledTime;
            for (int i = PendingHooks.Count - 1; i >= 0; i--)
            {
                if (now >= PendingHooks[i].ExpiresUnscaled
                    || (string.Equals(PendingHooks[i].TargetGirl, targetGirl, StringComparison.OrdinalIgnoreCase)
                        && PendingHooks[i].TriggerKind == triggerKind))
                {
                    PendingHooks.RemoveAt(i);
                }
            }

            PendingHooks.Add(new SpecialTopicHook
            {
                TargetGirl = targetGirl,
                TriggerKind = triggerKind,
                PromptHint = promptHint,
                RelatedEventId = relatedEventId ?? string.Empty,
                CreatedUnscaled = now,
                ExpiresUnscaled = now + Mathf.Max(60f, ttlSeconds),
                Priority = priority
            });

            if (PendingHooks.Count > 16)
                PendingHooks.RemoveAt(0);
        }

        internal static SpecialTopicHook PeekTopSpecialTopicForGirl(string girlName)
        {
            if (string.IsNullOrEmpty(girlName) || PendingHooks.Count == 0)
                return null;

            float now = Time.unscaledTime;
            SpecialTopicHook best = null;
            for (int i = PendingHooks.Count - 1; i >= 0; i--)
            {
                SpecialTopicHook h = PendingHooks[i];
                if (now >= h.ExpiresUnscaled)
                {
                    PendingHooks.RemoveAt(i);
                    continue;
                }
                if (!string.Equals(h.TargetGirl, girlName, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (best == null || h.Priority > best.Priority)
                    best = h;
            }
            return best;
        }

        internal static SpecialTopicHook TryConsumeSpecialProactiveTopic(string girlName)
        {
            SpecialTopicHook best = PeekTopSpecialTopicForGirl(girlName);
            if (best == null)
                return null;

            PendingHooks.Remove(best);
            if (!string.IsNullOrEmpty(best.RelatedEventId))
                MarkEventMentionedById(best.RelatedEventId);
            return best;
        }

        internal static void RecordPlayerObservation(
            PlayerActor player,
            string phrase,
            float dedupSeconds,
            float baseImportance = 0.66f,
            float halfLifeMinutes = 22f)
        {
            if (player == null || string.IsNullOrEmpty(phrase))
                return;
            if (IsDuplicate("player:" + phrase, dedupSeconds))
                return;

            HashSet<string> witnesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            CollectWitnessesAround(player.Position, WitnessRadiusMeters, witnesses);
            if (witnesses.Count == 0)
                return;

            PushEntry(new IslandEventRecord
            {
                EventId = NextEventId(),
                Category = IslandEventCategory.ObservedPlayer,
                UnscaledTime = Time.unscaledTime,
                UnixSeconds = NowUnixSeconds(),
                GameDay = GetGameDay(),
                GameTimeLabel = GetClockLabel(),
                SubjectGirl = string.Empty,
                OtherActor = "Doctor",
                Description = "博士" + phrase,
                BaseImportance = baseImportance,
                HalfLifeMinutes = halfLifeMinutes,
                Keywords = ExtractKeywords(phrase, string.Empty),
                IsGlobal = false,
                Witnesses = witnesses
            });
        }

        internal static void RecordGlobalEvent(string description, float baseImportance = 0.22f, float halfLifeMinutes = 6f)
        {
            if (string.IsNullOrEmpty(description))
                return;
            if (IsDuplicate("global:" + description, 30f))
                return;

            PushEntry(new IslandEventRecord
            {
                EventId = NextEventId(),
                Category = IslandEventCategory.AmbientGlobal,
                UnscaledTime = Time.unscaledTime,
                UnixSeconds = NowUnixSeconds(),
                GameDay = GetGameDay(),
                GameTimeLabel = GetClockLabel(),
                SubjectGirl = string.Empty,
                OtherActor = string.Empty,
                Description = description,
                BaseImportance = baseImportance,
                HalfLifeMinutes = halfLifeMinutes,
                Keywords = ExtractKeywords(description, string.Empty),
                IsGlobal = true,
                Witnesses = null
            });
        }

        /// <summary>
        /// Records an interaction between Doctor (Player) and `girlName` (e.g. H-scene, gift, praise,
        /// hand-holding, meal together). For `girlName` herself this is `SharedWithPlayer`; for any
        /// other girl within witness range (like Saya watching Doctor with Marie!), this automatically
        /// resolves as `WitnessedOthers` AND triggers a native-inspired special witnessed topic hook!
        /// </summary>
        internal static string RecordSharedPlayerEvent(
            string girlName,
            string description,
            float baseImportance = 0.90f,
            float halfLifeMinutes = 140f,
            string witnessedTriggerKind = "",
            float witnessRadius = WitnessRadiusMeters)
        {
            if (string.IsNullOrEmpty(girlName) || string.IsNullOrEmpty(description))
                return string.Empty;
            if (IsDuplicate("shared:" + girlName + ":" + description, 8f))
                return string.Empty;

            HashSet<string> witnesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            witnesses.Add(girlName);
            if (PerceptionAndArbiter.IsMapReady() && Map.Instance.Player != null)
                CollectWitnessesAround(Map.Instance.Player.Position, witnessRadius, witnesses);

            string evId = NextEventId();
            PushEntry(new IslandEventRecord
            {
                EventId = evId,
                Category = IslandEventCategory.SharedWithPlayer,
                UnscaledTime = Time.unscaledTime,
                UnixSeconds = NowUnixSeconds(),
                GameDay = GetGameDay(),
                GameTimeLabel = GetClockLabel(),
                SubjectGirl = girlName,
                OtherActor = "Doctor",
                Description = "「" + girlName + "」" + description,
                BaseImportance = baseImportance,
                HalfLifeMinutes = halfLifeMinutes,
                Keywords = ExtractKeywords(description, girlName),
                IsGlobal = false,
                Witnesses = witnesses
            });

            // Check if the active controlled girl (e.g. Saya) either experienced a high-salience shared milestone
            // OR witnessed Doctor doing something intimate/sweet with ANOTHER girl!
            int activeKey;
            AgentActor activeGirl = PerceptionAndArbiter.GetActiveControlledGirl(out activeKey);
            if (activeGirl != null && !string.IsNullOrEmpty(activeGirl.CharaName))
            {
                string activeName = activeGirl.CharaName;
                bool activeIsParticipant = string.Equals(activeName, girlName, StringComparison.OrdinalIgnoreCase);
                if (activeIsParticipant && baseImportance >= 0.92f)
                {
                    QueueSpecialTopicHook(
                        activeName,
                        "shared_afterglow",
                        "你们不久前才刚刚经历过（" + description + "），和博士开口时自然流露那份亲昵与余韵，不要像没事发生一样只聊天气",
                        evId,
                        0.92f,
                        900f);
                }
                else if (!activeIsParticipant && witnesses.Contains(activeName) && baseImportance >= 0.80f)
                {
                    string kind = string.IsNullOrEmpty(witnessedTriggerKind) ? "witnessed_doctor_with_other" : witnessedTriggerKind;
                    QueueSpecialTopicHook(
                        activeName,
                        kind,
                        "你刚才在附近亲眼看见博士和「" + girlName + "」的互动（「" + girlName + "」" + description + "），下次和博士说话时请自然提起这件事（可以带一点点微妙的在意、吃醋或促狭调侃，就像游戏里的目睹特殊事件对话一样）",
                        evId,
                        0.94f,
                        720f);
                }
            }
            return evId;
        }

        internal static string RecordActorEvent(
            AgentActor actor,
            string actionPhrase,
            float dedupSeconds,
            float baseImportance = 0.62f,
            float halfLifeMinutes = 25f)
        {
            if (actor == null || string.IsNullOrEmpty(actor.CharaName) || string.IsNullOrEmpty(actionPhrase))
                return string.Empty;
            string name = actor.CharaName;
            if (IsDuplicate(name + ":" + actionPhrase, dedupSeconds))
                return string.Empty;

            HashSet<string> witnesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            witnesses.Add(name);
            CollectWitnessesAround(actor.Position, WitnessRadiusMeters, witnesses);

            string evId = NextEventId();
            PushEntry(new IslandEventRecord
            {
                EventId = evId,
                Category = IslandEventCategory.SelfAction,
                UnscaledTime = Time.unscaledTime,
                UnixSeconds = NowUnixSeconds(),
                GameDay = GetGameDay(),
                GameTimeLabel = GetClockLabel(),
                SubjectGirl = name,
                OtherActor = string.Empty,
                Description = "「" + name + "」" + actionPhrase,
                BaseImportance = baseImportance,
                HalfLifeMinutes = halfLifeMinutes,
                Keywords = ExtractKeywords(actionPhrase, name),
                IsGlobal = false,
                Witnesses = witnesses
            });
            return evId;
        }

        internal static void RecordNpcPairEvent(AgentActor a, AgentActor b, string phrase, float dedupSeconds)
        {
            if (a == null || b == null || string.IsNullOrEmpty(phrase))
                return;
            string key = a.CharaName + "_" + b.CharaName + ":" + phrase;
            if (IsDuplicate(key, dedupSeconds))
                return;

            HashSet<string> witnesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            witnesses.Add(a.CharaName);
            witnesses.Add(b.CharaName);
            CollectWitnessesAround(a.Position, WitnessRadiusMeters, witnesses);

            PushEntry(new IslandEventRecord
            {
                EventId = NextEventId(),
                Category = IslandEventCategory.WitnessedOthers,
                UnscaledTime = Time.unscaledTime,
                UnixSeconds = NowUnixSeconds(),
                GameDay = GetGameDay(),
                GameTimeLabel = GetClockLabel(),
                SubjectGirl = a.CharaName,
                OtherActor = b.CharaName,
                Description = "「" + a.CharaName + "」与「" + b.CharaName + "」" + phrase,
                BaseImportance = 0.50f,
                HalfLifeMinutes = 20f,
                Keywords = ExtractKeywords(phrase, b.CharaName),
                IsGlobal = false,
                Witnesses = witnesses
            });
        }

        internal static void RecordDialogueExchange(AgentActor girl, string speakerName, string userText, string replyText, string action)
        {
            string name = !string.IsNullOrEmpty(speakerName)
                ? speakerName
                : (girl != null ? girl.CharaName : "她");

            // Track which existing events or bodily feelings she just talked about to prevent repetitive parroting!
            if (!string.IsNullOrEmpty(replyText))
            {
                MarkEventsMentionedInReply(name, replyText);
                PerceptionAndArbiter.NotifyTopicMentionedInSpeech(replyText);
            }

            string uShort = Clip(userText, 38);
            string rShort = Clip(replyText, 44);
            string actLabel = DescribeIntentChinese(action);

            bool hasDeferredPromise = !string.IsNullOrEmpty(userText)
                && !userText.StartsWith("[PROACTIVE")
                && ContainsAny(userText, new[] { "等我忙完", "忙完后", "忙完之后", "钓完鱼", "做完饭", "待会一起", "一会儿一起", "晚点一起" })
                && !ContainsAny(replyText ?? string.Empty, new[] { "不想", "不要", "改天", "拒绝" });
            if (hasDeferredPromise && !string.IsNullOrEmpty(name))
            {
                PendingPromisesByGirl[name] = uShort;
                PendingPromiseExpiryByGirl[name] = Time.unscaledTime + 2100f;
            }
            else if (!string.IsNullOrEmpty(action) && action != "none" && !string.IsNullOrEmpty(name))
            {
                PendingPromisesByGirl.Remove(name);
                PendingPromiseExpiryByGirl.Remove(name);
            }

            bool hasPromiseOrPlan = hasDeferredPromise
                || (!string.IsNullOrEmpty(userText) && ContainsAny(userText, new[] { "约定", "答应", "一会", "晚上", "明天", "喜欢", "爱你", "一起" }))
                || (!string.IsNullOrEmpty(replyText) && ContainsAny(replyText, new[] { "一言为定", "答应你", "说好了", "陪你", "一起去" }));

            float importance = hasPromiseOrPlan ? 0.82f : (!string.IsNullOrEmpty(actLabel) ? 0.70f : 0.46f);
            float halfLife = hasPromiseOrPlan ? 95f : (!string.IsNullOrEmpty(actLabel) ? 35f : 12f);

            StringBuilder desc = new StringBuilder(168);
            if (!string.IsNullOrEmpty(uShort) && !uShort.StartsWith("[PROACTIVE"))
                desc.Append("博士对「").Append(name).Append("」说：“").Append(uShort).Append("”，");
            desc.Append("「").Append(name).Append("」回应：“").Append(rShort).Append("”");
            if (!string.IsNullOrEmpty(actLabel))
                desc.Append("（随后行动：").Append(actLabel).Append("）");

            HashSet<string> witnesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            witnesses.Add(name);
            if (girl != null)
                CollectWitnessesAround(girl.Position, WitnessRadiusMeters, witnesses);
            else if (PerceptionAndArbiter.IsMapReady() && Map.Instance.Player != null)
                CollectWitnessesAround(Map.Instance.Player.Position, WitnessRadiusMeters, witnesses);

            PushEntry(new IslandEventRecord
            {
                EventId = NextEventId(),
                Category = IslandEventCategory.SharedWithPlayer,
                UnscaledTime = Time.unscaledTime,
                UnixSeconds = NowUnixSeconds(),
                GameDay = GetGameDay(),
                GameTimeLabel = GetClockLabel(),
                SubjectGirl = name,
                OtherActor = "Doctor",
                Description = desc.ToString(),
                BaseImportance = importance,
                HalfLifeMinutes = halfLife,
                MentionCount = 1, // Already just spoken in this very turn!
                LastMentionedUnscaled = Time.unscaledTime,
                Keywords = ExtractKeywords(uShort + " " + rShort, name),
                IsGlobal = false,
                Witnesses = witnesses
            });
        }

        private static void MarkEventMentionedById(string eventId)
        {
            for (int i = Entries.Count - 1; i >= 0; i--)
            {
                if (Entries[i].EventId == eventId)
                {
                    Entries[i].MentionCount++;
                    Entries[i].LastMentionedUnscaled = Time.unscaledTime;
                    break;
                }
            }
        }

        private static void MarkEventsMentionedInReply(string speakerGirl, string replyText)
        {
            if (string.IsNullOrEmpty(replyText) || Entries.Count == 0)
                return;

            float now = Time.unscaledTime;
            for (int i = Entries.Count - 1; i >= 0; i--)
            {
                IslandEventRecord rec = Entries[i];
                if ((now - rec.UnscaledTime) < 3f)
                    continue;
                if (rec.Keywords == null || rec.Keywords.Length == 0)
                    continue;

                bool hit = false;
                for (int k = 0; k < rec.Keywords.Length; k++)
                {
                    string kw = rec.Keywords[k];
                    if (!string.IsNullOrEmpty(kw) && kw.Length >= 2 && replyText.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        hit = true;
                        break;
                    }
                }
                if (hit)
                {
                    rec.MentionCount++;
                    rec.LastMentionedUnscaled = now;
                }
            }

            // Also consume any matching pending hook if she organically brought it up in user-initiated chat!
            for (int i = PendingHooks.Count - 1; i >= 0; i--)
            {
                SpecialTopicHook h = PendingHooks[i];
                if (!string.Equals(h.TargetGirl, speakerGirl, StringComparison.OrdinalIgnoreCase))
                    continue;
                if ((h.TriggerKind.Contains("cook") && ContainsAny(replyText, new[] { "做饭", "料理", "尝尝", "下厨" }))
                    || (h.TriggerKind.Contains("bath") && ContainsAny(replyText, new[] { "洗澡", "沐浴", "泡澡" }))
                    || (h.TriggerKind.Contains("witnessed") && ContainsAny(replyText, new[] { "看见", "看到", "礼物", "牵手", "刚才" }))
                    || (h.TriggerKind.Contains("afterglow") && ContainsAny(replyText, new[] { "刚才", "亲近", "害羞", "心跳", "温柔" })))
                {
                    PendingHooks.RemoveAt(i);
                }
            }
        }

        internal static IslandEventCategory ResolvePerspectiveCategory(IslandEventRecord rec, string observerGirl)
        {
            if (rec.IsGlobal || rec.Category == IslandEventCategory.AmbientGlobal)
                return IslandEventCategory.AmbientGlobal;

            if (rec.Category == IslandEventCategory.ObservedPlayer)
                return IslandEventCategory.ObservedPlayer;

            bool isSubject = !string.IsNullOrEmpty(observerGirl)
                && string.Equals(rec.SubjectGirl, observerGirl, StringComparison.OrdinalIgnoreCase);
            bool isOther = !string.IsNullOrEmpty(observerGirl)
                && !string.IsNullOrEmpty(rec.OtherActor)
                && string.Equals(rec.OtherActor, observerGirl, StringComparison.OrdinalIgnoreCase);

            if (rec.Category == IslandEventCategory.SharedWithPlayer)
            {
                // If Doctor had an event with `SubjectGirl`:
                // - For `SubjectGirl` herself -> SharedWithPlayer (`【与博士共同经历】`)
                // - For another girl who witnessed it -> WitnessedOthers (`【你看到博士与他人的互动】`)!
                return isSubject ? IslandEventCategory.SharedWithPlayer : IslandEventCategory.WitnessedOthers;
            }

            if (rec.Category == IslandEventCategory.SelfAction)
            {
                return isSubject ? IslandEventCategory.SelfAction : IslandEventCategory.WitnessedOthers;
            }

            if (isSubject || isOther)
                return IslandEventCategory.SelfAction;

            return IslandEventCategory.WitnessedOthers;
        }

        internal static float ComputeDynamicSalience(IslandEventRecord rec, string observerGirl, string queryHint)
        {
            float elapsedMin = Mathf.Max(0f, (Time.unscaledTime - rec.UnscaledTime) / 60f);
            float halfLife = Mathf.Max(2f, rec.HalfLifeMinutes);
            float recencyDecay = Mathf.Pow(0.5f, elapsedMin / halfLife);

            IslandEventCategory perspective = ResolvePerspectiveCategory(rec, observerGirl);
            float catWeight = perspective == IslandEventCategory.SharedWithPlayer ? 1.12f
                : perspective == IslandEventCategory.WitnessedOthers ? 1.05f
                : perspective == IslandEventCategory.ObservedPlayer ? 0.95f
                : perspective == IslandEventCategory.SelfAction ? 0.92f
                : 0.60f;

            float mentionFactor = rec.MentionCount <= 0 ? 1.15f
                : rec.MentionCount == 1 ? 0.45f
                : 0.25f;

            float queryBoost = 0f;
            if (!string.IsNullOrEmpty(queryHint) && rec.Keywords != null)
            {
                for (int i = 0; i < rec.Keywords.Length; i++)
                {
                    string kw = rec.Keywords[i];
                    if (!string.IsNullOrEmpty(kw) && queryHint.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        queryBoost += 0.30f;
                        break;
                    }
                }
                if (perspective == IslandEventCategory.SharedWithPlayer
                    && ContainsAny(queryHint, new[] { "之前", "刚才", "上次", "记得", "我们", "亲密", "喜欢", "做了什么" }))
                {
                    queryBoost += 0.28f;
                }
            }

            return Mathf.Clamp(rec.BaseImportance * catWeight * recencyDecay * mentionFactor + queryBoost, 0.02f, 1.50f);
        }

        /// <summary>
        /// Builds a dynamic-salience-prioritized, 4-category explicitly attributed timeline so both
        /// the existing Spark v3.0 server (`session_events`) and upgraded Spark v4.0 immediately receive
        /// clear actor attribution, dual timestamps, and anti-repetition topic guidance!
        /// </summary>
        internal static List<string> GetWitnessedTimelineForGirl(string girlName, int maxItems, string queryHint = "")
        {
            List<string> list = new List<string>();
            if (Entries.Count == 0 || maxItems <= 0)
                return list;

            List<KeyValuePair<IslandEventRecord, float>> candidates = new List<KeyValuePair<IslandEventRecord, float>>();
            for (int i = 0; i < Entries.Count; i++)
            {
                IslandEventRecord rec = Entries[i];
                bool isSelf = !string.IsNullOrEmpty(girlName)
                    && (string.Equals(rec.SubjectGirl, girlName, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(rec.OtherActor, girlName, StringComparison.OrdinalIgnoreCase));
                bool isWitness = rec.Witnesses != null && !string.IsNullOrEmpty(girlName) && rec.Witnesses.Contains(girlName);
                bool include = rec.IsGlobal || string.IsNullOrEmpty(girlName) || isSelf || isWitness;
                if (!include)
                    continue;

                float score = ComputeDynamicSalience(rec, girlName, queryHint);
                candidates.Add(new KeyValuePair<IslandEventRecord, float>(rec, score));
            }

            if (candidates.Count == 0)
                return list;

            // Reserve slots for top dynamic-salience events across all session history + most recent 3 chronological events
            HashSet<string> pickedIds = new HashSet<string>();
            List<KeyValuePair<IslandEventRecord, float>> sortedBySalience = new List<KeyValuePair<IslandEventRecord, float>>(candidates);
            sortedBySalience.Sort((a, b) => b.Value.CompareTo(a.Value));

            int salienceBudget = Mathf.Max(2, maxItems - 4);
            List<KeyValuePair<IslandEventRecord, float>> selected = new List<KeyValuePair<IslandEventRecord, float>>();

            for (int i = 0; i < sortedBySalience.Count && selected.Count < salienceBudget; i++)
            {
                if (sortedBySalience[i].Value < 0.14f && selected.Count >= 3)
                    continue;
                selected.Add(sortedBySalience[i]);
                pickedIds.Add(sortedBySalience[i].Key.EventId);
            }

            // Add up to 3 most recent unpicked events for immediate situational continuity
            int recentAdded = 0;
            for (int i = candidates.Count - 1; i >= 0 && selected.Count < maxItems && recentAdded < 3; i--)
            {
                if (!pickedIds.Contains(candidates[i].Key.EventId))
                {
                    selected.Add(candidates[i]);
                    pickedIds.Add(candidates[i].Key.EventId);
                    recentAdded++;
                }
            }

            // Sort selected items chronologically so narrative order is crystal clear, while annotating dynamic salience!
            selected.Sort((a, b) => a.Key.UnscaledTime.CompareTo(b.Key.UnscaledTime));

            for (int i = 0; i < selected.Count; i++)
            {
                IslandEventRecord rec = selected[i].Key;
                float salience = selected[i].Value;
                list.Add(FormatCategorizedEventLine(rec, girlName, salience));
            }

            // Append a concise 1-line dynamic topic focus directive if there is an unmentioned high-salience topic!
            SpecialTopicHook topHook = PeekTopSpecialTopicForGirl(girlName);
            if (topHook != null && list.Count < maxItems + 1)
            {
                list.Add("【★当前高优待聊契机】" + topHook.PromptHint + "（注意：结合共同经历与事件自然交流，不要反复复读当前天气或肚子饿）");
            }

            return list;
        }

        internal static string BuildStructuredEventsJsonForGirl(string girlName, int maxItems)
        {
            StringBuilder sb = new StringBuilder(1536);
            sb.Append("[");
            if (Entries.Count > 0 && maxItems > 0)
            {
                List<KeyValuePair<IslandEventRecord, float>> scored = new List<KeyValuePair<IslandEventRecord, float>>();
                for (int i = 0; i < Entries.Count; i++)
                {
                    IslandEventRecord rec = Entries[i];
                    bool isSelf = !string.IsNullOrEmpty(girlName)
                        && (string.Equals(rec.SubjectGirl, girlName, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(rec.OtherActor, girlName, StringComparison.OrdinalIgnoreCase));
                    bool isWitness = rec.Witnesses != null && !string.IsNullOrEmpty(girlName) && rec.Witnesses.Contains(girlName);
                    if (!rec.IsGlobal && !string.IsNullOrEmpty(girlName) && !isSelf && !isWitness)
                        continue;
                    scored.Add(new KeyValuePair<IslandEventRecord, float>(rec, ComputeDynamicSalience(rec, girlName, string.Empty)));
                }
                scored.Sort((a, b) => b.Value.CompareTo(a.Value));
                int take = Mathf.Min(maxItems, scored.Count);
                for (int i = 0; i < take; i++)
                {
                    IslandEventRecord r = scored[i].Key;
                    float sal = scored[i].Value;
                    IslandEventCategory cat = ResolvePerspectiveCategory(r, girlName);
                    if (i > 0) sb.Append(",");
                    sb.Append("{")
                      .Append("\"id\":\"").Append(BridgeClient.JsonEscape(r.EventId)).Append("\",")
                      .Append("\"category\":\"").Append(CategoryCode(cat)).Append("\",")
                      .Append("\"unix_ts\":").Append(r.UnixSeconds).Append(",")
                      .Append("\"game_time\":\"第").Append(r.GameDay).Append("天 ").Append(BridgeClient.JsonEscape(r.GameTimeLabel)).Append("\",")
                      .Append("\"age_min\":").Append(Mathf.RoundToInt(Mathf.Max(0f, (Time.unscaledTime - r.UnscaledTime) / 60f))).Append(",")
                      .Append("\"salience\":").Append(sal.ToString("0.00", CultureInfo.InvariantCulture)).Append(",")
                      .Append("\"mentioned\":").Append(r.MentionCount).Append(",")
                      .Append("\"text\":\"").Append(BridgeClient.JsonEscape(PersonalizeDescription(r, girlName, cat))).Append("\"")
                      .Append("}");
                }
            }
            sb.Append("]");
            return sb.ToString();
        }

        private static string FormatCategorizedEventLine(IslandEventRecord rec, string observerGirl, float salience)
        {
            IslandEventCategory cat = ResolvePerspectiveCategory(rec, observerGirl);
            string catTag;
            switch (cat)
            {
                case IslandEventCategory.SharedWithPlayer: catTag = "与博士共同经历"; break;
                case IslandEventCategory.SelfAction: catTag = "你自己做的事"; break;
                case IslandEventCategory.ObservedPlayer: catTag = "看到博士做的事"; break;
                case IslandEventCategory.WitnessedOthers: catTag = "看到他人互动"; break;
                default: catTag = "海岛环境"; break;
            }

            float elapsedSec = Mathf.Max(0f, Time.unscaledTime - rec.UnscaledTime);
            string relTime = elapsedSec < 50f ? "刚刚"
                : elapsedSec < 3600f ? (Mathf.Max(1, Mathf.RoundToInt(elapsedSec / 60f)) + "分钟前")
                : (Mathf.RoundToInt(elapsedSec / 3600f) + "小时前");

            string salLabel = (salience >= 0.85f && rec.MentionCount == 0) ? "｜★高重要度·未提及"
                : (salience >= 0.65f && rec.MentionCount == 0) ? "｜重点记忆"
                : (rec.MentionCount > 0 && rec.BaseImportance >= 0.85f) ? "｜重要共同回忆(已聊过勿重复刷屏)"
                : string.Empty;

            string body = PersonalizeDescription(rec, observerGirl, cat);
            return string.Format("[{0}｜第{1}天 {2}·{3}{4}] {5}",
                catTag, rec.GameDay, rec.GameTimeLabel, relTime, salLabel, body);
        }

        private static string PersonalizeDescription(IslandEventRecord rec, string observerGirl, IslandEventCategory cat)
        {
            string desc = rec.Description ?? string.Empty;
            if (!string.IsNullOrEmpty(observerGirl))
            {
                string token = "「" + observerGirl + "」";
                if (cat == IslandEventCategory.SelfAction || cat == IslandEventCategory.SharedWithPlayer)
                    desc = desc.Replace(token, "你");
                else if (cat == IslandEventCategory.WitnessedOthers)
                    desc = "你在近处亲眼看到：" + desc;
            }
            return desc;
        }

        private static string CategoryCode(IslandEventCategory cat)
        {
            switch (cat)
            {
                case IslandEventCategory.SharedWithPlayer: return "SHARED";
                case IslandEventCategory.SelfAction: return "SELF";
                case IslandEventCategory.ObservedPlayer: return "PLAYER";
                case IslandEventCategory.WitnessedOthers: return "OTHERS";
                default: return "GLOBAL";
            }
        }

        internal static string DescribeIntentChinese(string intent)
        {
            switch (intent ?? string.Empty)
            {
                case "follow_player": return "跟随在博士身边同行";
                case "date_pair_walk": return "与博士牵手约会散步";
                case "stop_follow":
                case "release_to_native": return "结束跟随、恢复自由活动";
                case "approach_talk": return "主动走向博士搭话";
                case "search_cook": return "去料理台下厨做饭";
                case "search_eat": return "去找东西吃";
                case "search_drink": return "去找水或饮料喝";
                case "search_bath": return "去沐浴洗漱";
                case "search_sleep": return "去床铺睡觉休息";
                case "search_break": return "找地方坐下小憩";
                case "wash_face": return "去洗脸洗手清爽一下";
                case "pet_animal": return "去逗弄附近的小动物";
                case "check_storage": return "去翻看整理储物箱";
                case "gather_items": return "在岛上采集素材";
                case "invite_eat": return "邀请博士一起去吃饭";
                case "invite_break": return "邀请博士一起坐下休息";
                case "invite_sleep": return "邀请博士一起回房休息";
                case "invite_h": return "带着羞意走近博士准备亲密接触";
                default: return string.Empty;
            }
        }

        internal static string ResolveStuffItemName(StuffItem item)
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
            return "食物或物品";
        }

        private static string[] ExtractKeywords(string text, string actorName)
        {
            List<string> kws = new List<string>(5);
            if (!string.IsNullOrEmpty(actorName) && actorName != "Doctor")
                kws.Add(actorName);
            string[] candidates = new[]
            {
                "亲密", "缠绵", "高潮", "礼物", "心愿", "牵手", "约会", "夸奖",
                "钓鱼", "做饭", "料理", "合成", "建造", "拍照", "洗澡", "沐浴", "小动物", "猫"
            };
            if (!string.IsNullOrEmpty(text))
            {
                for (int i = 0; i < candidates.Length; i++)
                {
                    if (text.IndexOf(candidates[i], StringComparison.OrdinalIgnoreCase) >= 0)
                        kws.Add(candidates[i]);
                }
            }
            return kws.ToArray();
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

        private static void CollectWitnessesAround(Vector3 center, float radius, HashSet<string> targetSet)
        {
            if (!PerceptionAndArbiter.IsMapReady())
                return;
            foreach (KeyValuePair<int, AgentActor> kv in Map.Instance.AgentTable)
            {
                AgentActor a = kv.Value;
                if (a != null && !string.IsNullOrEmpty(a.CharaName) && PerceptionAndArbiter.HasRealisticSightAwareness(a, center, radius))
                    targetSet.Add(a.CharaName);
            }
        }

        private static bool IsDuplicate(string key, float windowSeconds)
        {
            float now = Time.unscaledTime;
            float prev;
            if (DedupWindow.TryGetValue(key, out prev) && (now - prev) < windowSeconds)
                return true;
            DedupWindow[key] = now;
            if (DedupWindow.Count > 260)
                DedupWindow.Clear();
            return false;
        }

        private static void PushEntry(IslandEventRecord rec)
        {
            Entries.Add(rec);
            if (Entries.Count > MaxEntries)
            {
                // Drop the lowest-salience old entry rather than blindly evicting high-importance shared H/gift memories!
                int dropIdx = 0;
                float lowest = float.MaxValue;
                int scanLimit = Mathf.Min(24, Entries.Count - 1);
                for (int i = 0; i < scanLimit; i++)
                {
                    float s = Entries[i].BaseImportance;
                    if (s < lowest)
                    {
                        lowest = s;
                        dropIdx = i;
                    }
                }
                Entries.RemoveAt(dropIdx);
            }
        }

        private static string NextEventId()
        {
            nextSeq++;
            return "ev_" + NowUnixSeconds() + "_" + nextSeq;
        }

        private static long NowUnixSeconds()
        {
            return (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
        }

        private static int GetGameDay()
        {
            try
            {
                if (PerceptionAndArbiter.IsMapReady() && Map.Instance.Simulator != null)
                    return Mathf.Max(1, Map.Instance.Simulator.Now.DayOfYear);
            }
            catch
            {
            }
            return 1;
        }

        private static string GetClockLabel()
        {
            try
            {
                if (PerceptionAndArbiter.IsMapReady() && Map.Instance.Simulator != null)
                    return Map.Instance.Simulator.Now.ToString("HH:mm");
            }
            catch
            {
            }
            return DateTime.Now.ToString("HH:mm");
        }

        private static string DescribeWeatherShort(Weather w)
        {
            switch (w)
            {
                case Weather.Clear: return "晴朗";
                case Weather.Cloud1:
                case Weather.Cloud2: return "多云";
                case Weather.Cloud3:
                case Weather.Cloud4: return "阴天";
                case Weather.Fog: return "薄雾";
                case Weather.Rain: return "降雨";
                case Weather.Storm: return "暴风雨";
                default: return w.ToString();
            }
        }

        private static string Clip(string s, int maxLen)
        {
            if (string.IsNullOrEmpty(s))
                return string.Empty;
            string clean = s.Replace("\r", " ").Replace("\n", " ").Trim();
            return clean.Length <= maxLen ? clean : (clean.Substring(0, maxLen) + "…");
        }
    }

    [HarmonyPatch(typeof(AgentActor), "StartTalk", new Type[] { typeof(string), typeof(string) })]
    internal static class JournalStartTalkHook
    {
        private static void Postfix(AgentActor __instance, string asset)
        {
            if (DearLinkPlugin.EnabledEntry == null || !DearLinkPlugin.EnabledEntry.Value || __instance == null)
                return;
            string kind;
            float imp;
            string trig = "";
            switch (asset ?? string.Empty)
            {
                case "1":
                    kind = "受到了博士的夸奖称赞";
                    imp = 0.82f;
                    trig = "witnessed_praise_other";
                    break;
                case "3":
                    kind = "向博士倾诉了心事近况";
                    imp = 0.72f;
                    break;
                case "4":
                case "6":
                    kind = "与博士进行了亲昵肢体/亲近接触";
                    imp = 0.86f;
                    trig = "witnessed_intimate_touch_other";
                    break;
                default:
                    kind = "与博士进行了日常交谈";
                    imp = 0.56f;
                    break;
            }
            IslandEventJournal.RecordSharedPlayerEvent(__instance.CharaName, kind, imp, 80f, trig);
        }
    }

    [HarmonyPatch(typeof(AgentActor), "PresentADV")]
    internal static class JournalPresentHook
    {
        private static void Postfix(AgentActor __instance)
        {
            if (DearLinkPlugin.EnabledEntry == null || !DearLinkPlugin.EnabledEntry.Value || __instance == null)
                return;
            IslandEventJournal.RecordSharedPlayerEvent(
                __instance.CharaName,
                "收到了博士亲手赠送的礼物",
                0.93f,
                160f,
                "witnessed_gift_other");
        }
    }

    [HarmonyPatch(typeof(AgentActor), "StartScroungeEvent")]
    internal static class JournalScroungeHook
    {
        private static void Postfix(AgentActor __instance)
        {
            if (DearLinkPlugin.EnabledEntry == null || !DearLinkPlugin.EnabledEntry.Value || __instance == null)
                return;
            IslandEventJournal.RecordSharedPlayerEvent(
                __instance.CharaName,
                "收到了博士特意找来的心愿物品",
                0.92f,
                160f,
                "witnessed_wish_gift_other");
        }
    }

    [HarmonyPatch(typeof(AgentActor), "ActivatePairing", new Type[] { typeof(int), typeof(bool) })]
    internal static class JournalPairStartHook
    {
        private static void Postfix(AgentActor __instance, bool isDate)
        {
            if (DearLinkPlugin.EnabledEntry == null || !DearLinkPlugin.EnabledEntry.Value || __instance == null)
                return;
            IslandEventJournal.RecordSharedPlayerEvent(
                __instance.CharaName,
                isDate ? "与博士十指相扣牵手约会散步" : "开始与博士并肩同行",
                isDate ? 0.90f : 0.78f,
                isDate ? 140f : 70f,
                isDate ? "witnessed_date_other" : "witnessed_pair_other");
        }
    }

    [HarmonyPatch(typeof(AgentActor), "DeactivatePairing", new Type[] { typeof(int) })]
    internal static class JournalPairEndHook
    {
        private static void Postfix(AgentActor __instance)
        {
            if (DearLinkPlugin.EnabledEntry == null || !DearLinkPlugin.EnabledEntry.Value || __instance == null)
                return;
            IslandEventJournal.RecordSharedPlayerEvent(__instance.CharaName, "结束了与博士的结伴同行", 0.52f, 30f);
        }
    }

    [HarmonyPatch(typeof(AgentActor), "ApplyFoodParameter", new Type[] { typeof(StuffItem) })]
    internal static class JournalFoodHook
    {
        private static void Postfix(AgentActor __instance, StuffItem item)
        {
            if (DearLinkPlugin.EnabledEntry == null || !DearLinkPlugin.EnabledEntry.Value || __instance == null)
                return;
            string food = IslandEventJournal.ResolveStuffItemName(item);
            bool withPlayer = PerceptionAndArbiter.IsMapReady()
                && Map.Instance.Player != null
                && Vector3.Distance(__instance.Position, Map.Instance.Player.Position) <= 5.5f;
            if (withPlayer)
                IslandEventJournal.RecordSharedPlayerEvent(__instance.CharaName, "在博士身旁一起享用了「" + food + "」", 0.78f, 65f);
            else
                IslandEventJournal.RecordActorEvent(__instance, "自己享用了「" + food + "」", 20f, 0.64f, 30f);
        }
    }

    [HarmonyPatch(typeof(AgentActor), "ApplyDrinkParameter", new Type[] { typeof(StuffItem) })]
    internal static class JournalDrinkHook
    {
        private static void Postfix(AgentActor __instance, StuffItem item)
        {
            if (DearLinkPlugin.EnabledEntry == null || !DearLinkPlugin.EnabledEntry.Value || __instance == null)
                return;
            string drink = IslandEventJournal.ResolveStuffItemName(item);
            IslandEventJournal.RecordActorEvent(__instance, "喝了「" + drink + "」解渴", 20f, 0.54f, 22f);
        }
    }
}
