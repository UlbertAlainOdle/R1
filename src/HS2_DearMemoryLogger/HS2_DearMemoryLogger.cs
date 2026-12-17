using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using AIChara;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using Manager;
using UnityEngine;

namespace DearLink.HS2
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    [BepInProcess("HoneySelect2.exe")]
    [BepInProcess("HoneySelect2VR.exe")]
    public sealed class HS2DearMemoryLogger : BaseUnityPlugin
    {
        public const string PluginGuid = "local.dear.hs2memorylogger";
        public const string PluginName = "HS2 Dear Memory Logger";
        public const string PluginVersion = "0.3.0";

        internal static ManualLogSource Log;
        internal static bool IsIsolatedSessionActive;
        internal static ConfigEntry<bool> EnabledEntry;
        internal static ConfigEntry<bool> AutoStartBridgeEntry;
        internal static ConfigEntry<string> BridgeUrlEntry;
        internal static ConfigEntry<int> MinDurationSecondsEntry;

        private Harmony harmony;

        private void Awake()
        {
            Log = Logger;
            string sessionFlag = Environment.GetEnvironmentVariable("DEARLINK_SESSION");
            if (!string.Equals(sessionFlag, "1", StringComparison.Ordinal))
            {
                IsIsolatedSessionActive = false;
                Log.LogInfo(PluginName + " " + PluginVersion + ": Vanilla launch detected (DEARLINK_SESSION!=1); staying 100% dormant.");
                this.enabled = false;
                Destroy(this);
                return;
            }

            IsIsolatedSessionActive = true;
            EnabledEntry = Config.Bind("General", "Enabled", true,
                "自动识别与 AI-Syoujyo 互通的绑定角色卡，并在结束互动时将场景与氛围记忆写入 Dear 离线信箱/桥接器。");
            AutoStartBridgeEntry = Config.Bind("General", "AutoStartLocalBridge", true,
                "进入 HS2 互动时若本机桥接未运行，自动在后台无窗静默拉起 local_bridge.py 即时同步记忆。");
            BridgeUrlEntry = Config.Bind("General", "BridgeUrl", "http://127.0.0.1:18765",
                "本机 DearLink Local Bridge 地址（仅限 127.0.0.1 回环；未启动时自动直写本地离线信箱）。");
            MinDurationSecondsEntry = Config.Bind("General", "MinDurationSeconds", 20,
                new ConfigDescription("最短记录时长（秒），低于此时长的误触进退不记入记忆。",
                    new AcceptableValueRange<int>(5, 600)));

            SessionTracker.InitializePaths();
            harmony = new Harmony(PluginGuid);
            try
            {
                harmony.PatchAll(typeof(HS2DearMemoryLogger));
                Log.LogInfo(PluginName + " " + PluginVersion + " loaded (read-only card & episode logger).");
            }
            catch (Exception ex)
            {
                harmony.UnpatchSelf();
                Log.LogError("Failed to apply Harmony patches; cleanly unpatched: " + ex);
            }
        }

        private void OnDestroy()
        {
            if (!IsIsolatedSessionActive)
                return;
            SessionTracker.FlushActiveIfNeeded("plugin_unload");
            if (harmony != null)
                harmony.UnpatchSelf();
        }

        private void OnApplicationQuit()
        {
            if (!IsIsolatedSessionActive)
                return;
            SessionTracker.FlushActiveIfNeeded("app_quit");
        }

        [HarmonyPatch(typeof(HScene), "SetStartAnimationInfo")]
        [HarmonyPostfix]
        private static void OnHSceneStart(HScene __instance)
        {
            if (EnabledEntry != null && EnabledEntry.Value)
                SessionTracker.BeginSession(__instance);
        }

        [HarmonyPatch(typeof(HScene), "ChangeAnimation")]
        [HarmonyPostfix]
        private static void OnChangeAnimation(HScene __instance, HScene.AnimationListInfo _info)
        {
            if (EnabledEntry != null && EnabledEntry.Value)
                SessionTracker.RecordPose(__instance, _info);
        }

        [HarmonyPatch(typeof(HSceneFlagCtrl), "AddOrgasm")]
        [HarmonyPostfix]
        private static void OnAddOrgasm()
        {
            if (EnabledEntry != null && EnabledEntry.Value)
                SessionTracker.RecordOrgasm();
        }

        [HarmonyPatch(typeof(HSceneManager), "EndHScene")]
        [HarmonyPrefix]
        private static void OnEndHScene()
        {
            if (EnabledEntry != null && EnabledEntry.Value)
                SessionTracker.FlushActiveIfNeeded("end_hscene");
        }
    }

    internal sealed class ParticipantRecord
    {
        public string FullName;
        public string DataId;
        public string CardFile;
        public int Personality;
        public int BirthMonth;
        public int BirthDay;
        public string FemaleState;
        public string PersonaId;
        public bool IsMainSaya;
    }

    internal static class SessionTracker
    {
        private static readonly object SyncRoot = new object();
        private static bool active;
        private static string sessionId;
        private static float startedRealtime;
        private static int mapId;
        private static string mapName;
        private static int orgasmCount;
        private static int poseCount;
        private static int femaleInitiativeCount;
        private static readonly List<string> poseNames = new List<string>();
        private static readonly List<ParticipantRecord> participants = new List<ParticipantRecord>();

        private static string dearLinkRoot;
        private static string bridgeScriptPath;
        private static string outboxDir;
        private static string soulsConfigPath;
        private static string discoveredSoulsPath;

        internal static void InitializePaths()
        {
            try
            {
                // Game root is E:\Illusion\HoneySelect 2 -> parent is E:\Illusion -> E:\Illusion\DearLink
                string gameRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
                string illusionRoot = Directory.GetParent(gameRoot).FullName;
                dearLinkRoot = Path.Combine(illusionRoot, "DearLink");
                bridgeScriptPath = Path.Combine(Path.Combine(dearLinkRoot, "bridge"), "local_bridge.py");
                outboxDir = Path.Combine(Path.Combine(dearLinkRoot, "data"), "outbox");
                soulsConfigPath = Path.Combine(Path.Combine(dearLinkRoot, "config"), "souls.json");
                discoveredSoulsPath = Path.Combine(Path.Combine(dearLinkRoot, "data"), "discovered_souls.json");
            }
            catch (Exception ex)
            {
                HS2DearMemoryLogger.Log.LogWarning("Path init warning: " + ex.Message);
            }
        }

        private static void EnsureSilentBridgeDaemonAsync()
        {
            if (HS2DearMemoryLogger.AutoStartBridgeEntry != null && !HS2DearMemoryLogger.AutoStartBridgeEntry.Value)
                return;
            if (string.IsNullOrEmpty(bridgeScriptPath) || !File.Exists(bridgeScriptPath))
                return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    HttpWebRequest probe = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:18765/status");
                    probe.Method = "GET";
                    probe.Proxy = null;
                    probe.Timeout = 900;
                    using (HttpWebResponse r = (HttpWebResponse)probe.GetResponse())
                    {
                        if (r.StatusCode == HttpStatusCode.OK)
                            return;
                    }
                }
                catch
                {
                }
                try
                {
                    string pyExe = "pythonw.exe";
                    string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
                    string[] dirs = pathEnv.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
                    for (int i = 0; i < dirs.Length; i++)
                    {
                        string cand = Path.Combine(dirs[i].Trim().Trim('"'), "pythonw.exe");
                        if (File.Exists(cand)) { pyExe = cand; break; }
                    }
                    ProcessStartInfo psi = new ProcessStartInfo
                    {
                        FileName = pyExe,
                        Arguments = "\"" + bridgeScriptPath + "\"",
                        WorkingDirectory = Path.GetDirectoryName(bridgeScriptPath),
                        CreateNoWindow = true,
                        UseShellExecute = false,
                        WindowStyle = ProcessWindowStyle.Hidden
                    };
                    Process.Start(psi);
                }
                catch
                {
                }
            });
        }

        internal static void BeginSession(HScene scene)
        {
            if (scene == null)
                return;

            lock (SyncRoot)
            {
                active = true;
                sessionId = "hs2_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                startedRealtime = Time.realtimeSinceStartup;
                orgasmCount = 0;
                poseCount = 0;
                femaleInitiativeCount = 0;
                poseNames.Clear();
                participants.Clear();

                ResolveMapInfo(out mapId, out mapName);
                CaptureParticipants(scene);
                if (scene.ctrlFlag != null && scene.ctrlFlag.selectAnimationListInfo != null)
                    RecordPoseInternal(scene.ctrlFlag.selectAnimationListInfo);

                HS2DearMemoryLogger.Log.LogInfo(
                    string.Format("[DearMemory] Session started at '{0}' (map #{1}) with {2} character(s).",
                        mapName, mapId, participants.Count));
                EnsureSilentBridgeDaemonAsync();
            }
        }

        internal static void RecordPose(HScene scene, HScene.AnimationListInfo info)
        {
            lock (SyncRoot)
            {
                if (!active && scene != null)
                    BeginSession(scene);
                if (!active || info == null)
                    return;
                // Refresh participants in case HS2_HCharaSwitcher swapped characters mid-scene
                if (scene != null)
                    CaptureParticipants(scene);
                RecordPoseInternal(info);
            }
        }

        private static void RecordPoseInternal(HScene.AnimationListInfo info)
        {
            if (info == null)
                return;
            poseCount++;
            if (info.nInitiativeFemale > 0)
                femaleInitiativeCount++;
            if (!string.IsNullOrEmpty(info.nameAnimation) && !poseNames.Contains(info.nameAnimation) && poseNames.Count < 8)
                poseNames.Add(info.nameAnimation);
        }

        internal static void RecordOrgasm()
        {
            lock (SyncRoot)
            {
                if (active)
                    orgasmCount++;
            }
        }

        internal static void FlushActiveIfNeeded(string trigger)
        {
            string epId;
            int durationSec;
            int mId;
            string mName;
            int orgasms;
            int poses;
            int femInit;
            List<ParticipantRecord> snapshotChars;

            lock (SyncRoot)
            {
                if (!active)
                    return;
                active = false;

                durationSec = Mathf.Max(1, Mathf.RoundToInt(Time.realtimeSinceStartup - startedRealtime));
                int minSec = HS2DearMemoryLogger.MinDurationSecondsEntry != null
                    ? HS2DearMemoryLogger.MinDurationSecondsEntry.Value
                    : 20;
                if (durationSec < minSec)
                {
                    HS2DearMemoryLogger.Log.LogInfo("[DearMemory] Session shorter than MinDurationSeconds (" + durationSec + "s); skipped.");
                    return;
                }

                epId = sessionId;
                mId = mapId;
                mName = mapName;
                orgasms = orgasmCount;
                poses = poseCount;
                femInit = femaleInitiativeCount;
                snapshotChars = new List<ParticipantRecord>(participants);
            }

            string bridgeBase = HS2DearMemoryLogger.BridgeUrlEntry != null
                ? HS2DearMemoryLogger.BridgeUrlEntry.Value.Trim().TrimEnd('/')
                : "http://127.0.0.1:18765";

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    ExportEpisodeAsync(epId, trigger, durationSec, mId, mName, orgasms, poses, femInit, snapshotChars, bridgeBase);
                }
                catch (Exception ex)
                {
                    HS2DearMemoryLogger.Log.LogWarning("[DearMemory] Export failed: " + ex.Message);
                }
            });
        }

        private static void ResolveMapInfo(out int id, out string name)
        {
            id = -1;
            name = "特别约会场所";
            try
            {
                if (Singleton<HSceneManager>.IsInstance())
                    id = Singleton<HSceneManager>.Instance.mapID;
                if (Singleton<BaseMap>.IsInstance())
                {
                    if (id < 0)
                        id = BaseMap.no;
                    string converted = BaseMap.ConvertMapName(id);
                    if (!string.IsNullOrEmpty(converted))
                        name = converted;
                }
            }
            catch
            {
            }
        }

        private static void CaptureParticipants(HScene scene)
        {
            ChaControl[] females = scene.GetFemales();
            if (females == null)
                return;

            HSceneManager mgr = Singleton<HSceneManager>.IsInstance() ? Singleton<HSceneManager>.Instance : null;
            for (int i = 0; i < females.Length; i++)
            {
                ChaControl cha = females[i];
                if (cha == null || cha.fileParam == null)
                    continue;

                string fullName = (cha.fileParam.fullname ?? string.Empty).Trim();
                if (string.IsNullOrEmpty(fullName))
                    continue;

                string dataId = cha.chaFile != null ? (cha.chaFile.dataID ?? string.Empty) : string.Empty;
                bool exists = false;
                for (int k = 0; k < participants.Count; k++)
                {
                    if (participants[k].FullName == fullName && participants[k].DataId == dataId)
                    {
                        exists = true;
                        break;
                    }
                }
                if (exists)
                    continue;

                string stateName = "好意";
                if (mgr != null && mgr.FemaleState != null && i < mgr.FemaleState.Length)
                    stateName = TranslateFemaleState(mgr.FemaleState[i].ToString());

                string cardFile = cha.chaFile != null ? (cha.chaFile.charaFileName ?? string.Empty) : string.Empty;
                if (string.IsNullOrEmpty(cardFile) && mgr != null && mgr.pngFemales != null && i < mgr.pngFemales.Length)
                    cardFile = Path.GetFileName(mgr.pngFemales[i] ?? string.Empty);

                participants.Add(new ParticipantRecord
                {
                    FullName = fullName,
                    DataId = dataId,
                    CardFile = cardFile,
                    Personality = cha.fileParam.personality,
                    BirthMonth = cha.fileParam.birthMonth,
                    BirthDay = cha.fileParam.birthDay,
                    FemaleState = stateName
                });
            }
        }

        private static string TranslateFemaleState(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "自然";
            switch (raw)
            {
                case "Favor": return "倾心好意";
                case "Lewd": return "热情投入";
                case "Aversion": return "羞怯抗拒";
                case "Slavery": return "温顺依恋";
                case "Broken": return "恍惚失神";
                case "Ordinary": return "矜持青涩";
                default: return raw;
            }
        }

        private static void ExportEpisodeAsync(
            string epId,
            string trigger,
            int durationSec,
            int mId,
            string mName,
            int orgasms,
            int poses,
            int femInit,
            List<ParticipantRecord> chars,
            string bridgeBase)
        {
            List<ParticipantRecord> matched = new List<ParticipantRecord>();
            bool includeSaya = false;

            for (int i = 0; i < chars.Count; i++)
            {
                ParticipantRecord rec = chars[i];
                if (TryResolveSoul(rec, bridgeBase))
                {
                    matched.Add(rec);
                    if (rec.IsMainSaya || rec.PersonaId == "saya")
                        includeSaya = true;
                }
            }

            if (matched.Count == 0)
            {
                HS2DearMemoryLogger.Log.LogInfo("[DearMemory] No bound Dear/AI-Syoujyo soul among HS2 participants; skipped cleanly.");
                return;
            }

            List<string> names = new List<string>();
            List<string> personaIds = new List<string>();
            for (int i = 0; i < matched.Count; i++)
            {
                names.Add(matched[i].FullName + "（" + matched[i].FemaleState + "）");
                personaIds.Add(matched[i].PersonaId);
            }

            string paceDesc;
            if (orgasms >= 3)
                paceDesc = "气氛热烈深入，高潮迭起（共绝顶 " + orgasms + " 次）";
            else if (orgasms >= 1)
                paceDesc = "温柔而亲密地交融（绝顶 " + orgasms + " 次）";
            else
                paceDesc = "以轻柔爱抚与耳鬓厮磨为主";

            if (femInit > 0 && femInit * 2 >= Mathf.Max(1, poses))
                paceDesc += "，期间她相当主动";

            int minutes = Mathf.Max(1, Mathf.RoundToInt(durationSec / 60f));
            string stamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
            string namesPlain = string.Join("、", names.ToArray());
            string summary = string.Format(
                "{0} 特别外出记忆：博士带 {1} 去了「{2}」共度了约 {3} 分钟的私密时光，{4}。",
                stamp, namesPlain, mName, minutes, paceDesc);

            string romanticSummary = string.Format(
                "{0} 和博士离开小岛去了「{1}」单独约会，度过了非常亲昵温柔的一段时光。",
                stamp, mName);

            string payloadJson = BuildEpisodeJson(
                epId, trigger, mId, mName, durationSec, orgasms, poses, femInit,
                includeSaya, personaIds, matched, summary, romanticSummary);

            if (TryPostJson(bridgeBase + "/episodes", payloadJson, 4000) != null)
            {
                HS2DearMemoryLogger.Log.LogInfo("[DearMemory] Episode synced via Local Bridge: " + epId);
                return;
            }

            // Fallback: write directly into offline outbox folder so zero memories are lost even when Bridge is off
            if (!string.IsNullOrEmpty(outboxDir))
            {
                Directory.CreateDirectory(outboxDir);
                string tmpFile = Path.Combine(outboxDir, epId + ".tmp");
                string finalFile = Path.Combine(outboxDir, epId + ".json");
                File.WriteAllText(tmpFile, payloadJson, new UTF8Encoding(false));
                if (File.Exists(finalFile))
                    File.Delete(finalFile);
                File.Move(tmpFile, finalFile);
                HS2DearMemoryLogger.Log.LogInfo("[DearMemory] Local Bridge offline; saved episode to outbox: " + finalFile);
            }
        }

        private static bool TryResolveSoul(ParticipantRecord rec, string bridgeBase)
        {
            string reqJson = "{"
                + "\"fullname\":\"" + JsonEscape(rec.FullName) + "\","
                + "\"data_id\":\"" + JsonEscape(rec.DataId) + "\","
                + "\"card_file\":\"" + JsonEscape(rec.CardFile) + "\","
                + "\"personality\":" + rec.Personality + ","
                + "\"birth_month\":" + rec.BirthMonth + ","
                + "\"birth_day\":" + rec.BirthDay + ","
                + "\"allow_auto_register\":false"
                + "}";

            string resp = TryPostJson(bridgeBase + "/souls/resolve", reqJson, 2000);
            if (!string.IsNullOrEmpty(resp) && resp.Contains("\"matched\": true") || (!string.IsNullOrEmpty(resp) && resp.Contains("\"matched\":true")))
            {
                rec.PersonaId = ExtractJsonString(resp, "persona_id");
                rec.IsMainSaya = resp.Contains("\"is_main_saya\": true") || resp.Contains("\"is_main_saya\":true");
                return !string.IsNullOrEmpty(rec.PersonaId);
            }

            // Offline local file fallback against souls.json & discovered_souls.json
            return TryResolveSoulFromLocalFiles(rec);
        }

        private static bool TryResolveSoulFromLocalFiles(ParticipantRecord rec)
        {
            try
            {
                if (!string.IsNullOrEmpty(soulsConfigPath) && File.Exists(soulsConfigPath))
                {
                    string cfgText = File.ReadAllText(soulsConfigPath, Encoding.UTF8);
                    if (ContainsCaseInsensitiveToken(cfgText, rec.FullName))
                    {
                        rec.PersonaId = "saya";
                        rec.IsMainSaya = true;
                        return true;
                    }
                }
                if (!string.IsNullOrEmpty(discoveredSoulsPath) && File.Exists(discoveredSoulsPath))
                {
                    string discText = File.ReadAllText(discoveredSoulsPath, Encoding.UTF8);
                    string pattern = "\"persona_id\"\\s*:\\s*\"([^\"]+)\"[\\s\\S]{0,260}?\"display_name\"\\s*:\\s*\"" + Regex.Escape(rec.FullName) + "\"";
                    Match m = Regex.Match(discText, pattern, RegexOptions.IgnoreCase);
                    if (m.Success)
                    {
                        rec.PersonaId = m.Groups[1].Value;
                        rec.IsMainSaya = rec.PersonaId == "saya";
                        return true;
                    }
                }
            }
            catch
            {
            }
            return false;
        }

        private static bool ContainsCaseInsensitiveToken(string json, string token)
        {
            if (string.IsNullOrEmpty(json) || string.IsNullOrEmpty(token))
                return false;
            return json.IndexOf("\"" + token + "\"", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string ExtractJsonString(string json, string key)
        {
            Match m = Regex.Match(json, "\"" + Regex.Escape(key) + "\"\\s*:\\s*\"([^\"]*)\"");
            return m.Success ? m.Groups[1].Value : string.Empty;
        }

        private static string TryPostJson(string url, string jsonBody, int timeoutMs)
        {
            try
            {
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = "POST";
                req.Proxy = null;
                req.ContentType = "application/json; charset=utf-8";
                req.Timeout = timeoutMs;
                req.ReadWriteTimeout = timeoutMs;
                byte[] bytes = Encoding.UTF8.GetBytes(jsonBody);
                req.ContentLength = bytes.Length;
                using (Stream reqStream = req.GetRequestStream())
                {
                    reqStream.Write(bytes, 0, bytes.Length);
                }
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (Stream respStream = resp.GetResponseStream())
                using (StreamReader reader = new StreamReader(respStream, Encoding.UTF8))
                {
                    return reader.ReadToEnd();
                }
            }
            catch
            {
                return null;
            }
        }

        private static string BuildEpisodeJson(
            string epId,
            string trigger,
            int mId,
            string mName,
            int durationSec,
            int orgasms,
            int poses,
            int femInit,
            bool includeSaya,
            List<string> personaIds,
            List<ParticipantRecord> matched,
            string summary,
            string romanticSummary)
        {
            StringBuilder sb = new StringBuilder(1024);
            sb.Append("{\n");
            sb.Append("  \"episode_id\": \"").Append(JsonEscape(epId)).Append("\",\n");
            sb.Append("  \"game\": \"HoneySelect2\",\n");
            sb.Append("  \"trigger\": \"").Append(JsonEscape(trigger)).Append("\",\n");
            sb.Append("  \"recorded_at\": \"").Append(DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss")).Append("\",\n");
            sb.Append("  \"map_id\": ").Append(mId).Append(",\n");
            sb.Append("  \"map_name\": \"").Append(JsonEscape(mName)).Append("\",\n");
            sb.Append("  \"duration_seconds\": ").Append(durationSec).Append(",\n");
            sb.Append("  \"orgasm_count\": ").Append(orgasms).Append(",\n");
            sb.Append("  \"pose_count\": ").Append(poses).Append(",\n");
            sb.Append("  \"female_initiative_poses\": ").Append(femInit).Append(",\n");
            sb.Append("  \"include_saya\": ").Append(includeSaya ? "true" : "false").Append(",\n");
            sb.Append("  \"persona_ids\": [");
            for (int i = 0; i < personaIds.Count; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append("\"").Append(JsonEscape(personaIds[i])).Append("\"");
            }
            sb.Append("],\n");
            sb.Append("  \"participants\": [\n");
            for (int i = 0; i < matched.Count; i++)
            {
                ParticipantRecord p = matched[i];
                sb.Append("    {\"persona_id\": \"").Append(JsonEscape(p.PersonaId))
                  .Append("\", \"display_name\": \"").Append(JsonEscape(p.FullName))
                  .Append("\", \"female_state\": \"").Append(JsonEscape(p.FemaleState))
                  .Append("\", \"data_id\": \"").Append(JsonEscape(p.DataId)).Append("\"}");
                if (i + 1 < matched.Count) sb.Append(",");
                sb.Append("\n");
            }
            sb.Append("  ],\n");
            sb.Append("  \"summary\": \"").Append(JsonEscape(summary)).Append("\",\n");
            sb.Append("  \"romantic_summary\": \"").Append(JsonEscape(romanticSummary)).Append("\"\n");
            sb.Append("}\n");
            return sb.ToString();
        }

        private static string JsonEscape(string value)
        {
            if (string.IsNullOrEmpty(value))
                return string.Empty;
            return value
                .Replace("\\", "\\\\")
                .Replace("\"", "\\\"")
                .Replace("\r", " ")
                .Replace("\n", " ");
        }
    }
}
