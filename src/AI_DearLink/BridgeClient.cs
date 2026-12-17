using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using UnityEngine;

namespace DearLink.AI
{
    internal sealed class ChatReplyPayload
    {
        public bool Ok;
        public string Source;
        public string PersonaId;
        public bool IsMainSaya;
        public string SpeakerName;
        public string RecognizedText;
        public string ReplyText;
        public string Emotion;
        public float Blush;
        public string Action;
        public string AudioUrl;
        public List<string> Choices = new List<string>();
        public string Error;
    }

    internal sealed class DownwardCommand
    {
        public int ActorKey = -1;
        public string PersonaId;
        public string SpeakerName;
        public string SayText;
        public string Emotion = "neutral";
        public float Blush;
        public string Action = "none";
        public string AudioUrl;
        public string SwitchFocusTo;
        public string SwitchReason;
        public AudioClip DecodedClip;
    }

    internal sealed class BridgeStatusSnapshot
    {
        public bool BridgeOnline;
        public string BridgeVersion = "";
        public bool SparkOnline;
        public bool SubModelOnline;
        public bool AsrOnline;
        public bool TtsOnline;
        public bool TtsEnabled = true;
        public string PrivacyMode = "romantic_summary";
        public string MainSayaName = "Saya";
        public int OutboxPending;
        public string LastError = "";
    }

    internal static class MainThreadDispatcher
    {
        private static readonly Queue<Action> Queue = new Queue<Action>();

        internal static void Enqueue(Action work)
        {
            if (work == null)
                return;
            lock (Queue)
            {
                if (Queue.Count < 128)
                    Queue.Enqueue(work);
            }
        }

        internal static void Drain()
        {
            for (int i = 0; i < 16; i++)
            {
                Action next = null;
                lock (Queue)
                {
                    if (Queue.Count > 0)
                        next = Queue.Dequeue();
                }
                if (next == null)
                    break;
                try
                {
                    next();
                }
                catch (Exception ex)
                {
                    DearLinkPlugin.Log.LogWarning("[DearLink] MainThread dispatch error: " + ex.Message);
                }
            }
        }
    }

    internal static class BridgeClient
    {
        internal const string ExpectedBridgeVersion = "5.2.0";
        private static string dearLinkRootDir;
        private static string bridgeScriptPath;
        private static string outboxFallbackDir;
        internal static BridgeStatusSnapshot LatestStatus = new BridgeStatusSnapshot();
        private static float nextAutoStatusPollUnscaled;
        private static int autoSpawnLock;
        private static float nextAllowedAutoSpawnRealtime;
        private static int consecutiveAutoSpawnFailures;

        internal static void PollStatusPeriodically()
        {
            if (Time.unscaledTime < nextAutoStatusPollUnscaled)
                return;
            nextAutoStatusPollUnscaled = Time.unscaledTime + 15f;
            FetchStatusAsync(snap =>
            {
                bool autoOn = DearLinkPlugin.AutoStartLocalBridgeEntry == null || DearLinkPlugin.AutoStartLocalBridgeEntry.Value;
                if (autoOn && (!snap.BridgeOnline || (!string.IsNullOrEmpty(snap.BridgeVersion) && snap.BridgeVersion != ExpectedBridgeVersion)))
                {
                    EnsureBridgeOnlineAsync(false);
                }
            });
        }

        internal static string BaseUrl
        {
            get
            {
                string raw = DearLinkPlugin.BridgeUrlEntry != null
                    ? DearLinkPlugin.BridgeUrlEntry.Value
                    : "http://127.0.0.1:18765";
                return (raw ?? "http://127.0.0.1:18765").Trim().TrimEnd('/');
            }
        }

        internal static void InitializePaths()
        {
            try
            {
                // AI1116 -> AI-Syoujyo -> E:\Illusion -> E:\Illusion\DearLink
                string ai1116 = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
                string aiRoot = Directory.GetParent(ai1116).FullName;
                string illusionRoot = Directory.GetParent(aiRoot).FullName;
                dearLinkRootDir = Path.Combine(illusionRoot, "DearLink");
                bridgeScriptPath = Path.Combine(Path.Combine(dearLinkRootDir, "bridge"), "local_bridge.py");
                outboxFallbackDir = Path.Combine(Path.Combine(dearLinkRootDir, "data"), "outbox");
            }
            catch
            {
            }
        }

        private static string ResolveHeadlessPythonExecutable()
        {
            try
            {
                string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
                string[] dirs = pathEnv.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i < dirs.Length; i++)
                {
                    string d = dirs[i].Trim().Trim('"');
                    if (string.IsNullOrEmpty(d)) continue;
                    string pyw = Path.Combine(d, "pythonw.exe");
                    if (File.Exists(pyw)) return pyw;
                }
                for (int i = 0; i < dirs.Length; i++)
                {
                    string d = dirs[i].Trim().Trim('"');
                    if (string.IsNullOrEmpty(d)) continue;
                    string py = Path.Combine(d, "python.exe");
                    if (File.Exists(py)) return py;
                }
                string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (!string.IsNullOrEmpty(localApp))
                {
                    string pyRoot = Path.Combine(Path.Combine(localApp, "Programs"), "Python");
                    if (Directory.Exists(pyRoot))
                    {
                        string[] subs = Directory.GetDirectories(pyRoot, "Python*");
                        for (int i = subs.Length - 1; i >= 0; i--)
                        {
                            string pyw = Path.Combine(subs[i], "pythonw.exe");
                            if (File.Exists(pyw)) return pyw;
                            string py = Path.Combine(subs[i], "python.exe");
                            if (File.Exists(py)) return py;
                        }
                    }
                }
            }
            catch
            {
            }
            return "pythonw.exe";
        }

        private static bool TrySpawnOrUpgradeBridgeSync(bool forceReplace)
        {
            if (string.IsNullOrEmpty(bridgeScriptPath) || !File.Exists(bridgeScriptPath))
                return false;

            if (Interlocked.CompareExchange(ref autoSpawnLock, 1, 0) != 0)
                return false;

            try
            {
                if (!forceReplace)
                {
                    string cur = GetText(BaseUrl + "/status", 900);
                    BridgeStatusSnapshot curSnap = ParseStatus(cur);
                    if (curSnap.BridgeOnline && curSnap.BridgeVersion == ExpectedBridgeVersion)
                    {
                        consecutiveAutoSpawnFailures = 0;
                        return true;
                    }
                }

                string pyExe = ResolveHeadlessPythonExecutable();
                string args = "\"" + bridgeScriptPath + "\"" + (forceReplace ? " --replace" : "");
                ProcessStartInfo psi = new ProcessStartInfo
                {
                    FileName = pyExe,
                    Arguments = args,
                    WorkingDirectory = Path.GetDirectoryName(bridgeScriptPath),
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                psi.EnvironmentVariables["PYTHONUTF8"] = "1";
                psi.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";

                Process proc = Process.Start(psi);
                if (proc == null)
                    return false;

                for (int i = 0; i < 14; i++)
                {
                    Thread.Sleep(200);
                    string check = GetText(BaseUrl + "/status", 900);
                    BridgeStatusSnapshot snap = ParseStatus(check);
                    if (snap.BridgeOnline)
                    {
                        consecutiveAutoSpawnFailures = 0;
                        MainThreadDispatcher.Enqueue(() => { LatestStatus = snap; });
                        DearLinkPlugin.Log.LogInfo("[DearLink] Silent local bridge daemon online (v" + snap.BridgeVersion + ").");
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                DearLinkPlugin.Log.LogWarning("[DearLink] Auto-start local bridge warning: " + ex.Message);
            }
            finally
            {
                consecutiveAutoSpawnFailures = Mathf.Min(5, consecutiveAutoSpawnFailures + 1);
                Interlocked.Exchange(ref autoSpawnLock, 0);
            }
            return false;
        }

        internal static void EnsureBridgeOnlineAsync(bool forceReplace, Action<BridgeStatusSnapshot> onDone = null)
        {
            float nowRt = Time.realtimeSinceStartup;
            if (!forceReplace && nowRt < nextAllowedAutoSpawnRealtime)
                return;
            float cooldown = consecutiveAutoSpawnFailures <= 0 ? 8f : (consecutiveAutoSpawnFailures == 1 ? 22f : 55f);
            nextAllowedAutoSpawnRealtime = nowRt + cooldown;

            ThreadPool.QueueUserWorkItem(_ =>
            {
                TrySpawnOrUpgradeBridgeSync(forceReplace);
                string resp = GetText(BaseUrl + "/status", 2200);
                BridgeStatusSnapshot snap = ParseStatus(resp);
                MainThreadDispatcher.Enqueue(() =>
                {
                    LatestStatus = snap;
                    if (onDone != null)
                        onDone(snap);
                });
            });
        }

        internal static void FetchStatusAsync(Action<BridgeStatusSnapshot> onDone)
        {
            string url = BaseUrl + "/status";
            ThreadPool.QueueUserWorkItem(_ =>
            {
                string resp = GetText(url, 2200);
                BridgeStatusSnapshot snap = ParseStatus(resp);
                MainThreadDispatcher.Enqueue(() =>
                {
                    LatestStatus = snap;
                    if (onDone != null)
                        onDone(snap);
                });
            });
        }

        internal static void BindMainSayaAsync(string fullname, string dataId, string cardFile, Action<bool, string> onDone)
        {
            string url = BaseUrl + "/souls/bind_main";
            string json = "{"
                + "\"fullname\":\"" + JsonEscape(fullname) + "\","
                + "\"data_id\":\"" + JsonEscape(dataId) + "\","
                + "\"card_file\":\"" + JsonEscape(cardFile) + "\""
                + "}";
            ThreadPool.QueueUserWorkItem(_ =>
            {
                string resp = PostJson(url, json, 4000);
                bool ok = !string.IsNullOrEmpty(resp) && (resp.Contains("\"ok\": true") || resp.Contains("\"ok\":true"));
                string name = ExtractJsonString(resp ?? string.Empty, "main_saya_name");
                MainThreadDispatcher.Enqueue(() =>
                {
                    string resolved = string.IsNullOrEmpty(name) ? fullname : name;
                    if (ok && LatestStatus != null)
                        LatestStatus.MainSayaName = resolved;
                    if (onDone != null)
                        onDone(ok, resolved);
                });
            });
        }

        internal static void UpdateRuntimeConfigAsync(string jsonBody, Action<BridgeStatusSnapshot> onDone)
        {
            string url = BaseUrl + "/config/update";
            ThreadPool.QueueUserWorkItem(_ =>
            {
                string resp = PostJson(url, jsonBody, 4000);
                BridgeStatusSnapshot snap = ParseStatus(resp);
                MainThreadDispatcher.Enqueue(() =>
                {
                    LatestStatus = snap;
                    if (onDone != null)
                        onDone(snap);
                });
            });
        }

        internal static void PostEpisodeAsync(string episodeId, string episodeJson)
        {
            string url = BaseUrl + "/episodes";
            ThreadPool.QueueUserWorkItem(_ =>
            {
                if (PostJson(url, episodeJson, 4000) != null)
                    return;
                if (!string.IsNullOrEmpty(outboxFallbackDir))
                {
                    try
                    {
                        Directory.CreateDirectory(outboxFallbackDir);
                        string tmp = Path.Combine(outboxFallbackDir, episodeId + ".tmp");
                        string dst = Path.Combine(outboxFallbackDir, episodeId + ".json");
                        File.WriteAllText(tmp, episodeJson, new UTF8Encoding(false));
                        if (File.Exists(dst)) File.Delete(dst);
                        File.Move(tmp, dst);
                    }
                    catch
                    {
                    }
                }
            });
        }

        internal static void SendChatAsync(string payloadJson, Action<ChatReplyPayload> onComplete)
        {
            string url = BaseUrl + "/chat";
            bool allowAutoHeal = DearLinkPlugin.AutoStartLocalBridgeEntry == null || DearLinkPlugin.AutoStartLocalBridgeEntry.Value;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                string resp = PostJson(url, payloadJson, 38000);
                if (string.IsNullOrEmpty(resp) && allowAutoHeal && TrySpawnOrUpgradeBridgeSync(false))
                {
                    resp = PostJson(url, payloadJson, 38000);
                }
                ChatReplyPayload parsed = ParseChatReply(resp);
                float[] wavSamples = null;
                int wavSampleRate = 24000;
                if (parsed.Ok && !string.IsNullOrEmpty(parsed.AudioUrl))
                {
                    byte[] wavBytes = GetBytes(parsed.AudioUrl, 12000);
                    if (wavBytes != null)
                        TryDecodeWavPcm16(wavBytes, out wavSamples, out wavSampleRate);
                }
                MainThreadDispatcher.Enqueue(() =>
                {
                    AudioClip voiceClip = null;
                    if (wavSamples != null && wavSamples.Length > 0)
                    {
                        voiceClip = AudioClip.Create("DearVoice_" + Time.frameCount, wavSamples.Length, 1, wavSampleRate, false);
                        voiceClip.SetData(wavSamples, 0);
                    }
                    if (onComplete != null)
                        onComplete(AttachClip(parsed, voiceClip));
                });
            });
        }

        internal static void StartPushToTalkAsync(Action<bool, string> onResult)
        {
            string url = BaseUrl + "/ptt/start";
            bool allowAutoHeal = DearLinkPlugin.AutoStartLocalBridgeEntry == null || DearLinkPlugin.AutoStartLocalBridgeEntry.Value;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                string resp = PostJson(url, "{}", 3000);
                if (string.IsNullOrEmpty(resp) && allowAutoHeal && TrySpawnOrUpgradeBridgeSync(false))
                {
                    resp = PostJson(url, "{}", 3000);
                }
                bool ok = !string.IsNullOrEmpty(resp) && (resp.Contains("\"ok\": true") || resp.Contains("\"ok\":true"));
                string err = ok ? string.Empty : ExtractJsonString(resp ?? string.Empty, "error");
                MainThreadDispatcher.Enqueue(() =>
                {
                    if (onResult != null)
                        onResult(ok, string.IsNullOrEmpty(err) ? "bridge_unreachable" : err);
                });
            });
        }

        internal static void StopPushToTalkAndChatAsync(string payloadJson, Action<ChatReplyPayload> onComplete)
        {
            string url = BaseUrl + "/ptt/stop";
            ThreadPool.QueueUserWorkItem(_ =>
            {
                string resp = PostJson(url, payloadJson, 40000);
                ChatReplyPayload parsed = ParseChatReply(resp);
                float[] wavSamples = null;
                int wavSampleRate = 24000;
                if (parsed.Ok && !string.IsNullOrEmpty(parsed.AudioUrl))
                {
                    byte[] wavBytes = GetBytes(parsed.AudioUrl, 12000);
                    if (wavBytes != null)
                        TryDecodeWavPcm16(wavBytes, out wavSamples, out wavSampleRate);
                }
                MainThreadDispatcher.Enqueue(() =>
                {
                    AudioClip clip = null;
                    if (wavSamples != null && wavSamples.Length > 0)
                    {
                        clip = AudioClip.Create("DearVoice_" + Time.frameCount, wavSamples.Length, 1, wavSampleRate, false);
                        clip.SetData(wavSamples, 0);
                    }
                    if (onComplete != null)
                        onComplete(AttachClip(parsed, clip));
                });
            });
        }

        internal static void PushPerceptionAsync(string snapshotJson, Action<List<DownwardCommand>> onCommands)
        {
            string url = BaseUrl + "/perception";
            ThreadPool.QueueUserWorkItem(_ =>
            {
                string resp = PostJson(url, snapshotJson, 8000);
                if (string.IsNullOrEmpty(resp))
                    return;
                List<DownwardCommand> cmds = ParseCommands(resp);
                if (cmds.Count == 0 || onCommands == null)
                    return;

                List<float[]> pcmList = new List<float[]>(cmds.Count);
                List<int> rateList = new List<int>(cmds.Count);
                for (int i = 0; i < cmds.Count; i++)
                {
                    float[] samples = null;
                    int rate = 24000;
                    if (!string.IsNullOrEmpty(cmds[i].AudioUrl))
                    {
                        byte[] wav = GetBytes(cmds[i].AudioUrl, 12000);
                        if (wav != null)
                            TryDecodeWavPcm16(wav, out samples, out rate);
                    }
                    pcmList.Add(samples);
                    rateList.Add(rate);
                }

                MainThreadDispatcher.Enqueue(() =>
                {
                    for (int i = 0; i < cmds.Count; i++)
                    {
                        if (pcmList[i] != null && pcmList[i].Length > 0)
                        {
                            AudioClip c = AudioClip.Create("DearCmdVoice_" + Time.frameCount + "_" + i, pcmList[i].Length, 1, rateList[i], false);
                            c.SetData(pcmList[i], 0);
                            cmds[i].DecodedClip = c;
                        }
                    }
                    onCommands(cmds);
                });
            });
        }

        private static AudioClip lastDecodedClip;

        internal static AudioClip ConsumeAttachedClip()
        {
            AudioClip c = lastDecodedClip;
            lastDecodedClip = null;
            return c;
        }

        private static ChatReplyPayload AttachClip(ChatReplyPayload payload, AudioClip clip)
        {
            lastDecodedClip = clip;
            return payload;
        }

        private static BridgeStatusSnapshot ParseStatus(string json)
        {
            BridgeStatusSnapshot s = new BridgeStatusSnapshot();
            if (string.IsNullOrEmpty(json))
            {
                s.BridgeOnline = false;
                return s;
            }
            s.BridgeOnline = HasTrue(json, "bridge_online") || HasTrue(json, "ok");
            s.BridgeVersion = ExtractJsonString(json, "bridge_version");
            s.SparkOnline = HasTrue(json, "spark_online");
            s.SubModelOnline = HasTrue(json, "submodel_online");
            s.AsrOnline = HasTrue(json, "asr_online");
            s.TtsOnline = HasTrue(json, "tts_online");
            s.TtsEnabled = !json.Contains("\"tts_enabled\": false") && !json.Contains("\"tts_enabled\":false");
            string pm = ExtractJsonString(json, "privacy_mode");
            if (!string.IsNullOrEmpty(pm)) s.PrivacyMode = pm;
            string mn = ExtractJsonString(json, "main_saya_name");
            if (!string.IsNullOrEmpty(mn)) s.MainSayaName = mn;
            s.OutboxPending = (int)ExtractJsonFloat(json, "outbox_pending", 0f);
            s.LastError = ExtractJsonString(json, "spark_last_error");
            return s;
        }

        private static bool HasTrue(string json, string key)
        {
            return json.Contains("\"" + key + "\": true") || json.Contains("\"" + key + "\":true");
        }

        private static ChatReplyPayload ParseChatReply(string json)
        {
            ChatReplyPayload res = new ChatReplyPayload();
            if (string.IsNullOrEmpty(json))
            {
                res.Ok = false;
                res.Error = "bridge_offline";
                return res;
            }
            res.Ok = HasTrue(json, "ok");
            res.Source = ExtractJsonString(json, "source");
            res.PersonaId = ExtractJsonString(json, "persona_id");
            res.IsMainSaya = HasTrue(json, "is_main_saya");
            res.SpeakerName = ExtractJsonString(json, "speaker_name");
            res.RecognizedText = ExtractJsonString(json, "recognized_text");
            res.ReplyText = ExtractJsonString(json, "reply_text");
            res.Emotion = ExtractJsonString(json, "emotion");
            res.Action = ExtractJsonString(json, "action");
            res.AudioUrl = ExtractJsonString(json, "audio_url");
            res.Error = ExtractJsonString(json, "error");
            res.Blush = ExtractJsonFloat(json, "blush", 0f);

            Match choicesMatch = Regex.Match(json, "\"choices\"\\s*:\\s*\\[(.*?)\\]", RegexOptions.Singleline);
            if (choicesMatch.Success)
            {
                MatchCollection items = Regex.Matches(choicesMatch.Groups[1].Value, "\"((?:\\\\.|[^\"\\\\])*)\"");
                for (int i = 0; i < items.Count && i < 4; i++)
                    res.Choices.Add(JsonUnescape(items[i].Groups[1].Value));
            }
            return res;
        }

        private static List<DownwardCommand> ParseCommands(string json)
        {
            List<DownwardCommand> list = new List<DownwardCommand>();
            Match arr = Regex.Match(json, "\"commands\"\\s*:\\s*\\[(.*)\\]", RegexOptions.Singleline);
            if (!arr.Success)
                return list;
            MatchCollection objs = Regex.Matches(arr.Groups[1].Value, "\\{[^{}]*\\}");
            for (int i = 0; i < objs.Count; i++)
            {
                string item = objs[i].Value;
                DownwardCommand cmd = new DownwardCommand
                {
                    ActorKey = (int)ExtractJsonFloat(item, "actor_key", -1f),
                    PersonaId = ExtractJsonString(item, "persona_id"),
                    SpeakerName = ExtractJsonString(item, "speaker_name"),
                    SayText = ExtractJsonString(item, "say"),
                    Emotion = ExtractJsonString(item, "emotion"),
                    Blush = ExtractJsonFloat(item, "blush", 0f),
                    Action = ExtractJsonString(item, "action"),
                    AudioUrl = ExtractJsonString(item, "audio_url"),
                    SwitchFocusTo = ExtractJsonString(item, "switch_focus_to"),
                    SwitchReason = ExtractJsonString(item, "switch_reason")
                };
                list.Add(cmd);
            }
            return list;
        }

        private static bool TryDecodeWavPcm16(byte[] wav, out float[] samples, out int sampleRate)
        {
            samples = null;
            sampleRate = 24000;
            if (wav == null || wav.Length < 44)
                return false;
            try
            {
                if (wav[0] != 'R' || wav[1] != 'I' || wav[2] != 'F' || wav[3] != 'F')
                    return false;
                int pos = 12;
                int channels = 1;
                int bits = 16;
                while (pos + 8 <= wav.Length)
                {
                    string chunkId = Encoding.ASCII.GetString(wav, pos, 4);
                    int chunkSize = BitConverter.ToInt32(wav, pos + 4);
                    pos += 8;
                    if (chunkSize < 0 || pos + chunkSize > wav.Length)
                        break;
                    if (chunkId == "fmt " && chunkSize >= 16)
                    {
                        channels = BitConverter.ToInt16(wav, pos + 2);
                        sampleRate = BitConverter.ToInt32(wav, pos + 4);
                        bits = BitConverter.ToInt16(wav, pos + 14);
                    }
                    else if (chunkId == "data")
                    {
                        if (bits != 16 || channels < 1)
                            return false;
                        int frameBytes = 2 * channels;
                        int frameCount = chunkSize / frameBytes;
                        samples = new float[frameCount];
                        for (int i = 0; i < frameCount; i++)
                        {
                            short s = BitConverter.ToInt16(wav, pos + i * frameBytes);
                            samples[i] = s / 32768f;
                        }
                        return frameCount > 0;
                    }
                    pos += chunkSize + (chunkSize & 1);
                }
            }
            catch
            {
            }
            return false;
        }

        private static string GetText(string url, int timeoutMs)
        {
            try
            {
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = "GET";
                req.Proxy = null;
                req.Timeout = timeoutMs;
                req.ReadWriteTimeout = timeoutMs;
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (Stream rs = resp.GetResponseStream())
                using (StreamReader reader = new StreamReader(rs, Encoding.UTF8))
                {
                    return reader.ReadToEnd();
                }
            }
            catch
            {
                return null;
            }
        }

        private static string PostJson(string url, string jsonBody, int timeoutMs)
        {
            try
            {
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = "POST";
                req.Proxy = null;
                req.ContentType = "application/json; charset=utf-8";
                req.Timeout = timeoutMs;
                req.ReadWriteTimeout = timeoutMs;
                byte[] data = Encoding.UTF8.GetBytes(jsonBody);
                req.ContentLength = data.Length;
                using (Stream s = req.GetRequestStream())
                {
                    s.Write(data, 0, data.Length);
                }
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (Stream rs = resp.GetResponseStream())
                using (StreamReader reader = new StreamReader(rs, Encoding.UTF8))
                {
                    return reader.ReadToEnd();
                }
            }
            catch
            {
                return null;
            }
        }

        private static byte[] GetBytes(string url, int timeoutMs)
        {
            try
            {
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = "GET";
                req.Proxy = null;
                req.Timeout = timeoutMs;
                req.ReadWriteTimeout = timeoutMs;
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (Stream rs = resp.GetResponseStream())
                using (MemoryStream ms = new MemoryStream())
                {
                    byte[] buf = new byte[8192];
                    int read;
                    while ((read = rs.Read(buf, 0, buf.Length)) > 0)
                        ms.Write(buf, 0, read);
                    return ms.ToArray();
                }
            }
            catch
            {
                return null;
            }
        }

        internal static string JsonEscape(string s)
        {
            if (string.IsNullOrEmpty(s))
                return string.Empty;
            return s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", " ").Replace("\n", " ");
        }

        private static string JsonUnescape(string s)
        {
            if (string.IsNullOrEmpty(s))
                return string.Empty;
            return s.Replace("\\\"", "\"").Replace("\\n", "\n").Replace("\\\\", "\\");
        }

        private static string ExtractJsonString(string json, string key)
        {
            Match m = Regex.Match(json, "\"" + Regex.Escape(key) + "\"\\s*:\\s*\"((?:\\\\.|[^\"\\\\])*)\"");
            return m.Success ? JsonUnescape(m.Groups[1].Value) : string.Empty;
        }

        private static float ExtractJsonFloat(string json, string key, float fallback)
        {
            Match m = Regex.Match(json, "\"" + Regex.Escape(key) + "\"\\s*:\\s*(-?[0-9]+(?:\\.[0-9]+)?)");
            float val;
            if (m.Success && float.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out val))
                return val;
            return fallback;
        }
    }
}
