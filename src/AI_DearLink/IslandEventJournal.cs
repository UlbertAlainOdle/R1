using System;
using System.Collections.Generic;
using System.Text;
using AIProject;
using AIProject.Definitions;
using AIProject.SaveData;
using AIProject.UI;
using HarmonyLib;
using Manager;
using UnityEngine;
using GameResources = Manager.Resources;
using Map = Manager.Map;

namespace DearLink.AI
{
    internal sealed class IslandEventRecord
    {
        public float UnscaledTime;
        public string GameTimeLabel;
        public string SubjectGirl;
        public string Description;
        public bool IsGlobal;
        public HashSet<string> Witnesses;
    }

    /// <summary>
    /// Tracks real-time interactions and life events occurring during the AI-Syoujyo session
    /// with a 20m sensory witness circle so each girl remembers everything she personally
    /// experienced or witnessed in-game up to the current moment.
    /// </summary>
    internal static class IslandEventJournal
    {
        private const int MaxEntries = 60;
        private const float WitnessRadiusMeters = 22f;

        private static readonly List<IslandEventRecord> Entries = new List<IslandEventRecord>();
        private static readonly Dictionary<int, State.Type> LastAgentState = new Dictionary<int, State.Type>();
        private static readonly Dictionary<string, float> DedupWindow = new Dictionary<string, float>();
        private static Weather lastWeather = (Weather)(-1);

        internal static void ClearOnMapUnload()
        {
            LastAgentState.Clear();
            lastWeather = (Weather)(-1);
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
                        RecordGlobalEvent("岛上天气转为" + DescribeWeatherShort(sim.Weather));
                    }
                    lastWeather = sim.Weather;
                }

                foreach (KeyValuePair<int, AgentActor> kv in Map.Instance.AgentTable)
                {
                    AgentActor actor = kv.Value;
                    if (actor == null)
                        continue;

                    State.Type cur = actor.StateType;
                    State.Type prev;
                    if (LastAgentState.TryGetValue(kv.Key, out prev) && prev != cur)
                    {
                        if (cur == State.Type.Cook)
                            RecordActorEvent(actor, "在料理台开始做饭", 45f);
                        else if (cur == State.Type.Bath)
                            RecordActorEvent(actor, "去沐浴洗漱了", 60f);
                        else if (cur == State.Type.Sleep)
                            RecordActorEvent(actor, "躺下休息睡觉了", 60f);
                        else if (prev == State.Type.Sleep && cur != State.Type.Sleep)
                            RecordActorEvent(actor, "睡醒起身了", 60f);
                    }
                    LastAgentState[kv.Key] = cur;
                }
            }
            catch
            {
            }
        }

        internal static void RecordGlobalEvent(string description)
        {
            if (string.IsNullOrEmpty(description))
                return;
            if (IsDuplicate("global:" + description, 30f))
                return;

            PushEntry(new IslandEventRecord
            {
                UnscaledTime = Time.unscaledTime,
                GameTimeLabel = GetClockLabel(),
                SubjectGirl = string.Empty,
                Description = description,
                IsGlobal = true,
                Witnesses = null
            });
        }

        internal static void RecordSharedPlayerEvent(string girlName, string description)
        {
            if (string.IsNullOrEmpty(girlName) || string.IsNullOrEmpty(description))
                return;
            if (IsDuplicate(girlName + ":" + description, 8f))
                return;

            HashSet<string> witnesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            witnesses.Add(girlName);
            if (PerceptionAndArbiter.IsMapReady() && Map.Instance.Player != null)
                CollectWitnessesAround(Map.Instance.Player.Position, witnesses);

            PushEntry(new IslandEventRecord
            {
                UnscaledTime = Time.unscaledTime,
                GameTimeLabel = GetClockLabel(),
                SubjectGirl = girlName,
                Description = "「" + girlName + "」" + description,
                IsGlobal = false,
                Witnesses = witnesses
            });
        }

        internal static void RecordActorEvent(AgentActor actor, string actionPhrase, float dedupSeconds)
        {
            if (actor == null || string.IsNullOrEmpty(actor.CharaName) || string.IsNullOrEmpty(actionPhrase))
                return;
            string name = actor.CharaName;
            if (IsDuplicate(name + ":" + actionPhrase, dedupSeconds))
                return;

            HashSet<string> witnesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            witnesses.Add(name);
            CollectWitnessesAround(actor.Position, witnesses);

            PushEntry(new IslandEventRecord
            {
                UnscaledTime = Time.unscaledTime,
                GameTimeLabel = GetClockLabel(),
                SubjectGirl = name,
                Description = "「" + name + "」" + actionPhrase,
                IsGlobal = false,
                Witnesses = witnesses
            });
        }

        internal static void RecordDialogueExchange(AgentActor girl, string speakerName, string userText, string replyText, string action)
        {
            string name = !string.IsNullOrEmpty(speakerName)
                ? speakerName
                : (girl != null ? girl.CharaName : "她");

            string uShort = Clip(userText, 36);
            string rShort = Clip(replyText, 44);
            string actLabel = DescribeIntentChinese(action);

            StringBuilder desc = new StringBuilder(160);
            if (!string.IsNullOrEmpty(uShort))
                desc.Append("玩家对「").Append(name).Append("」说：“").Append(uShort).Append("”，");
            desc.Append("「").Append(name).Append("」回应：“").Append(rShort).Append("”");
            if (!string.IsNullOrEmpty(actLabel))
                desc.Append("（随后决定：").Append(actLabel).Append("）");

            HashSet<string> witnesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            witnesses.Add(name);
            if (girl != null)
                CollectWitnessesAround(girl.Position, witnesses);
            else if (PerceptionAndArbiter.IsMapReady() && Map.Instance.Player != null)
                CollectWitnessesAround(Map.Instance.Player.Position, witnesses);

            PushEntry(new IslandEventRecord
            {
                UnscaledTime = Time.unscaledTime,
                GameTimeLabel = GetClockLabel(),
                SubjectGirl = name,
                Description = desc.ToString(),
                IsGlobal = false,
                Witnesses = witnesses
            });
        }

        internal static List<string> GetWitnessedTimelineForGirl(string girlName, int maxItems)
        {
            List<string> list = new List<string>();
            if (Entries.Count == 0 || maxItems <= 0)
                return list;

            for (int i = Entries.Count - 1; i >= 0 && list.Count < maxItems; i--)
            {
                IslandEventRecord rec = Entries[i];
                bool include = rec.IsGlobal
                    || string.IsNullOrEmpty(girlName)
                    || string.Equals(rec.SubjectGirl, girlName, StringComparison.OrdinalIgnoreCase)
                    || (rec.Witnesses != null && rec.Witnesses.Contains(girlName));

                if (!include)
                    continue;

                string line = "[" + rec.GameTimeLabel + "] " + rec.Description;
                list.Add(line);
            }
            list.Reverse();
            return list;
        }

        internal static string DescribeIntentChinese(string intent)
        {
            switch (intent ?? string.Empty)
            {
                case "follow_player": return "跟随在玩家身边同行";
                case "date_pair_walk": return "与玩家牵手约会散步";
                case "stop_follow":
                case "release_to_native": return "结束跟随、恢复自由活动";
                case "approach_talk": return "主动走向玩家搭话";
                case "search_cook": return "去料理台做饭";
                case "search_eat": return "去找东西吃";
                case "search_drink": return "去找水或饮料喝";
                case "search_bath": return "去沐浴洗漱";
                case "search_sleep": return "去床铺睡觉休息";
                case "search_break": return "找地方坐下小憩";
                case "wash_face": return "去洗脸洗手清爽一下";
                case "pet_animal": return "去逗弄附近的小动物";
                case "check_storage": return "去翻看整理储物箱";
                case "gather_items": return "在岛上采集素材";
                case "invite_eat": return "邀请玩家一起吃饭";
                case "invite_break": return "邀请玩家一起坐下休息";
                case "invite_sleep": return "邀请玩家一起回房休息";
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

        private static void CollectWitnessesAround(Vector3 center, HashSet<string> targetSet)
        {
            if (!PerceptionAndArbiter.IsMapReady())
                return;
            foreach (KeyValuePair<int, AgentActor> kv in Map.Instance.AgentTable)
            {
                AgentActor a = kv.Value;
                if (a != null && !string.IsNullOrEmpty(a.CharaName) && Vector3.Distance(center, a.Position) <= WitnessRadiusMeters)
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
            if (DedupWindow.Count > 200)
                DedupWindow.Clear();
            return false;
        }

        private static void PushEntry(IslandEventRecord rec)
        {
            Entries.Add(rec);
            if (Entries.Count > MaxEntries)
                Entries.RemoveAt(0);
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
            switch (asset ?? string.Empty)
            {
                case "1": kind = "受到了玩家的夸奖称赞"; break;
                case "3": kind = "向玩家倾诉了近况想法"; break;
                case "4":
                case "6": kind = "与玩家进行了亲近互动交流"; break;
                default: kind = "与玩家进行了日常寒暄交谈"; break;
            }
            IslandEventJournal.RecordActorEvent(__instance, kind, 10f);
        }
    }

    [HarmonyPatch(typeof(AgentActor), "PresentADV")]
    internal static class JournalPresentHook
    {
        private static void Postfix(AgentActor __instance)
        {
            if (DearLinkPlugin.EnabledEntry == null || !DearLinkPlugin.EnabledEntry.Value || __instance == null)
                return;
            IslandEventJournal.RecordActorEvent(__instance, "收到了玩家赠送的礼物", 8f);
        }
    }

    [HarmonyPatch(typeof(AgentActor), "StartScroungeEvent")]
    internal static class JournalScroungeHook
    {
        private static void Postfix(AgentActor __instance)
        {
            if (DearLinkPlugin.EnabledEntry == null || !DearLinkPlugin.EnabledEntry.Value || __instance == null)
                return;
            IslandEventJournal.RecordActorEvent(__instance, "收到了玩家递交的心愿物品", 8f);
        }
    }

    [HarmonyPatch(typeof(AgentActor), "ActivatePairing", new Type[] { typeof(int), typeof(bool) })]
    internal static class JournalPairStartHook
    {
        private static void Postfix(AgentActor __instance, bool isDate)
        {
            if (DearLinkPlugin.EnabledEntry == null || !DearLinkPlugin.EnabledEntry.Value || __instance == null)
                return;
            IslandEventJournal.RecordActorEvent(__instance, isDate ? "开始与玩家约会同行" : "开始跟随在玩家身边同行", 12f);
        }
    }

    [HarmonyPatch(typeof(AgentActor), "DeactivatePairing", new Type[] { typeof(int) })]
    internal static class JournalPairEndHook
    {
        private static void Postfix(AgentActor __instance)
        {
            if (DearLinkPlugin.EnabledEntry == null || !DearLinkPlugin.EnabledEntry.Value || __instance == null)
                return;
            IslandEventJournal.RecordActorEvent(__instance, "结束了与玩家的结伴同行", 12f);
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
            IslandEventJournal.RecordActorEvent(__instance, "享用了「" + food + "」", 20f);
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
            IslandEventJournal.RecordActorEvent(__instance, "喝了「" + drink + "」", 20f);
        }
    }
}
