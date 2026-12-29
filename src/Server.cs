using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace LimitShareServer
{
    public class Program
    {
        private static string _pluginRoot;
        private static string _dataDir;
        private static string _brainDir;
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 64 };
        private static StreamWriter _stdout;
        private const string AppUri = "ui://limit-share/app.html";

        private static readonly object AgyLock = new object();
        private static readonly object SyncLock = new object();
        private static AgySnapshot _cachedAgy;
        private static DateTime _cachedAgyAtUtc = DateTime.MinValue;
        private static int _agyRefreshing = 0;
        private static Timer _bgSyncTimer;
        private const int AgyCacheTtlSeconds = 60;

        private class TranscriptStep
        {
            public DateTime TsUtc;
            public string Model;
            public string Pool;
            public double Weight;
            public double Units;
            public long InTok;
            public long CacheTok;
            public long OutTok;
        }
        private class CachedTranscriptFile
        {
            public long Length;
            public long LastWriteTicks;
            public List<TranscriptStep> Steps;
        }
        private static readonly Dictionary<string, CachedTranscriptFile> TranscriptCache = new Dictionary<string, CachedTranscriptFile>(StringComparer.OrdinalIgnoreCase);

        private static readonly Regex RxStepIndex = new Regex("\"step_index\"\\s*:\\s*(\\d+)", RegexOptions.Compiled);
        private static readonly Regex RxCreatedAt = new Regex("\"created_at\"\\s*:\\s*\"([^\"]+)\"", RegexOptions.Compiled);
        private static readonly Regex RxModel = new Regex("\"model\"\\s*:\\s*\"([^\"]+)\"", RegexOptions.Compiled);
        private static readonly Regex RxInTok = new Regex("\"input_tokens\"\\s*:\\s*(\\d+)", RegexOptions.Compiled);
        private static readonly Regex RxCacheTok = new Regex("\"cache_read_tokens\"\\s*:\\s*(\\d+)", RegexOptions.Compiled);
        private static readonly Regex RxOutTok = new Regex("\"output_tokens\"\\s*:\\s*(\\d+)", RegexOptions.Compiled);

        // In-memory Gist sync state (persisted to gist_cache.json for fast restarts & zero wasted API calls)
        private static DateTime _lastGistPollUtc = DateTime.MinValue;
        private static DateTime _lastGistPushUtc = DateTime.MinValue;
        private static string _lastPushedFingerprint = "";
        private static string _lastGistEtag = "";
        private static string _lastGistError = "";
        private static string _lastGistSyncStatus = "off";
        private static string _lastGistSyncMsg = "";
        private static Dictionary<string, Dictionary<string, object>> _cachedGistFiles;

        private static readonly string[] MemberPalette = new[]
        {
            "#38bdf8", // Me: Cyan
            "#a78bfa", // Member 2: Violet
            "#34d399", // Member 3: Emerald
            "#fbbf24", // Member 4: Amber
            "#fb7185", // Member 5: Rose
            "#818cf8", // Member 6: Indigo
            "#2dd4bf", // Member 7: Teal
            "#f97316"  // Member 8: Orange
        };

        public static void Main(string[] args)
        {
            // Enable TLS 1.2 on Windows .NET Framework 4.x for GitHub API
            try { ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | SecurityProtocolType.Tls12; } catch { }

            var utf8NoBom = new UTF8Encoding(false);
            _stdout = new StreamWriter(Console.OpenStandardOutput(), utf8NoBom) { AutoFlush = true, NewLine = "\n" };
            var stdin = new StreamReader(Console.OpenStandardInput(), utf8NoBom);

            string exeDir = Path.GetDirectoryName(typeof(Program).Assembly.Location) ?? ".";
            _pluginRoot = Path.GetFullPath(Path.Combine(exeDir, ".."));
            _dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity", "plugin_data", "limit-share");
            _brainDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity", "brain");
            bool selfTest = false;

            foreach (string arg in args)
            {
                if (arg.StartsWith("--plugin-root=", StringComparison.OrdinalIgnoreCase))
                    _pluginRoot = arg.Substring("--plugin-root=".Length).Trim('"');
                else if (arg.StartsWith("--data-dir=", StringComparison.OrdinalIgnoreCase))
                    _dataDir = arg.Substring("--data-dir=".Length).Trim('"');
                else if (arg.StartsWith("--brain-dir=", StringComparison.OrdinalIgnoreCase))
                    _brainDir = arg.Substring("--brain-dir=".Length).Trim('"');
                else if (arg.Equals("--self-test", StringComparison.OrdinalIgnoreCase))
                    selfTest = true;
            }

            try { Directory.CreateDirectory(_dataDir); } catch { }
            LoadGistCacheFromDisk();
            LoadAgyCacheFromDisk();

            if (selfTest)
            {
                var stats = BuildDashboardPayload(true, true);
                _stdout.WriteLine(Json.Serialize(stats));
                return;
            }

            // Background Gist/Folder push timer: keeps member_<id>.json fresh even when UI tab is closed!
            _bgSyncTimer = new Timer(_ => BackgroundSyncTick(), null, TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(3));

            string line;
            while ((line = stdin.ReadLine()) != null)
            {
                line = line.Trim().TrimStart('\uFEFF');
                if (line.Length == 0) continue;

                try
                {
                    var req = Json.DeserializeObject(line) as Dictionary<string, object>;
                    if (req == null) continue;
                    HandleRequest(req);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine("[limit-share] parse error: " + ex.Message);
                }
            }
        }

        private static void BackgroundSyncTick()
        {
            try
            {
                lock (SyncLock)
                {
                    var settings = LoadSettings();
                    string gistId = Convert.ToString(settings["gistId"]).Trim();
                    string gistToken = Convert.ToString(settings["gistToken"]).Trim();
                    string syncFolder = Convert.ToString(settings["syncFolderPath"]).Trim();
                    if ((string.IsNullOrEmpty(gistId) || string.IsNullOrEmpty(gistToken)) && string.IsNullOrEmpty(syncFolder))
                        return;

                    // Runs lightweight scan + dirty-checked push (0 API calls if nothing changed!)
                    BuildDashboardPayload(false, false);
                }
            }
            catch { }
        }

        private static void HandleRequest(Dictionary<string, object> req)
        {
            object id = req.ContainsKey("id") ? req["id"] : null;
            string method = req.ContainsKey("method") ? Convert.ToString(req["method"]) : "";
            var paramObj = req.ContainsKey("params") ? req["params"] as Dictionary<string, object> : null;
            if (paramObj == null) paramObj = new Dictionary<string, object>();

            if (id == null) return;

            try
            {
                object result = null;
                switch (method)
                {
                    case "initialize":
                        string clientVer = paramObj.ContainsKey("protocolVersion") ? Convert.ToString(paramObj["protocolVersion"]) : "2024-11-05";
                        result = new Dictionary<string, object>
                        {
                            { "protocolVersion", string.IsNullOrEmpty(clientVer) ? "2024-11-05" : clientVer },
                            { "capabilities", new Dictionary<string, object>
                                {
                                    { "tools", new Dictionary<string, object>() },
                                    { "resources", new Dictionary<string, object>() }
                                }
                            },
                            { "serverInfo", new Dictionary<string, object>
                                {
                                    { "name", "limit-share" },
                                    { "version", "2.0.0" }
                                }
                            }
                        };
                        break;

                    case "ping":
                        result = new Dictionary<string, object>();
                        break;

                    case "resources/list":
                        result = new Dictionary<string, object>
                        {
                            { "resources", new object[]
                                {
                                    new Dictionary<string, object>
                                    {
                                        { "uri", AppUri },
                                        { "name", "Limit Share Dashboard" },
                                        { "description", "Контроль семейного лимита Antigravity для 2–6+ участников с agy CLI и GitHub Gist синхронизацией" },
                                        { "mimeType", "text/html;profile=mcp-app" },
                                        { "_meta", new Dictionary<string, object>
                                            {
                                                { "ui", new Dictionary<string, object> { { "prefersBorder", false } } }
                                            }
                                        }
                                    }
                                }
                            }
                        };
                        break;

                    case "resources/read":
                        string uri = paramObj.ContainsKey("uri") ? Convert.ToString(paramObj["uri"]) : "";
                        if (!string.Equals(uri, AppUri, StringComparison.OrdinalIgnoreCase))
                        {
                            SendError(id, -32602, "Unknown resource URI: " + uri);
                            return;
                        }
                        string htmlPath = Path.Combine(_pluginRoot, "ui", "app.html");
                        if (!File.Exists(htmlPath))
                        {
                            SendError(id, -32603, "UI file not found: " + htmlPath);
                            return;
                        }
                        string html = File.ReadAllText(htmlPath, Encoding.UTF8);
                        result = new Dictionary<string, object>
                        {
                            { "contents", new object[]
                                {
                                    new Dictionary<string, object>
                                    {
                                        { "uri", AppUri },
                                        { "mimeType", "text/html;profile=mcp-app" },
                                        { "text", html },
                                        { "_meta", new Dictionary<string, object>
                                            {
                                                { "ui", new Dictionary<string, object> { { "prefersBorder", false } } }
                                            }
                                        }
                                    }
                                }
                            }
                        };
                        break;

                    case "tools/list":
                        result = new Dictionary<string, object>
                        {
                            { "tools", BuildToolDefinitions() }
                        };
                        break;

                    case "tools/call":
                        string toolName = paramObj.ContainsKey("name") ? Convert.ToString(paramObj["name"]) : "";
                        var toolArgs = paramObj.ContainsKey("arguments") ? paramObj["arguments"] as Dictionary<string, object> : null;
                        if (toolArgs == null) toolArgs = new Dictionary<string, object>();
                        result = HandleToolCall(toolName, toolArgs);
                        break;

                    default:
                        SendError(id, -32601, "Method not found: " + method);
                        return;
                }

                SendResult(id, result);
            }
            catch (Exception ex)
            {
                SendError(id, -32603, ex.Message);
            }
        }

        private static object[] BuildToolDefinitions()
        {
            var emptySchema = new Dictionary<string, object>
            {
                { "type", "object" },
                { "properties", new Dictionary<string, object>() }
            };

            var appOnly = new Dictionary<string, object>
            {
                { "ui", new Dictionary<string, object> { { "visibility", new[] { "app" } } } }
            };

            var openTool = new Dictionary<string, object>
            {
                { "name", "open_limit_share" },
                { "title", "Limit Share" },
                { "description", "Открывает панель контроля семейного лимита Antigravity для 2–6+ участников с точными данными agy CLI (Gemini + Claude/GPT) и синхронизацией через GitHub Gist." },
                { "inputSchema", emptySchema },
                { "_meta", new Dictionary<string, object>
                    {
                        { "ui", new Dictionary<string, object> { { "resourceUri", AppUri } } },
                        { "com.google.antigravity/ui", new Dictionary<string, object>
                            {
                                { "entrypoints", new object[]
                                    {
                                        new Dictionary<string, object> { { "type", "global" }, { "title", "Limit Share" } },
                                        new Dictionary<string, object> { { "type", "aux_pane" }, { "title", "Limit Share" } }
                                    }
                                }
                            }
                        }
                    }
                }
            };

            var getStatsTool = new Dictionary<string, object>
            {
                { "name", "app_get_stats" },
                { "title", "Refresh Quota Stats" },
                { "description", "App-only live refresh of agy quota, transcripts, and sync state." },
                { "inputSchema", new Dictionary<string, object>
                    {
                        { "type", "object" },
                        { "properties", new Dictionary<string, object>
                            {
                                { "forceAgy", new Dictionary<string, object> { { "type", "boolean" } } },
                                { "forceSync", new Dictionary<string, object> { { "type", "boolean" } } }
                            }
                        }
                    }
                },
                { "_meta", appOnly }
            };

            var saveSettingsTool = new Dictionary<string, object>
            {
                { "name", "app_save_settings" },
                { "title", "Save Family Quota Settings" },
                { "description", "App-only settings persistence." },
                { "inputSchema", new Dictionary<string, object>
                    {
                        { "type", "object" },
                        { "properties", new Dictionary<string, object>
                            {
                                { "memberName", new Dictionary<string, object> { { "type", "string" } } },
                                { "plannedMemberCount", new Dictionary<string, object> { { "type", "number" } } },
                                { "equalSplit", new Dictionary<string, object> { { "type", "boolean" } } },
                                { "mySharePercent", new Dictionary<string, object> { { "type", "number" } } },
                                { "weeklyBudgetUnits", new Dictionary<string, object> { { "type", "number" } } },
                                { "billingCycleDay", new Dictionary<string, object> { { "type", "number" } } },
                                { "warnThresholdPercent", new Dictionary<string, object> { { "type", "number" } } },
                                { "syncFolderPath", new Dictionary<string, object> { { "type", "string" } } },
                                { "gistId", new Dictionary<string, object> { { "type", "string" } } },
                                { "gistToken", new Dictionary<string, object> { { "type", "string" } } },
                                { "gistSyncIntervalMinutes", new Dictionary<string, object> { { "type", "number" } } },
                                { "agyPath", new Dictionary<string, object> { { "type", "string" } } },
                                { "proxyUrl", new Dictionary<string, object> { { "type", "string" } } },
                                { "language", new Dictionary<string, object> { { "type", "string" } } },
                                { "compactMode", new Dictionary<string, object> { { "type", "boolean" } } }
                            }
                        }
                    }
                },
                { "_meta", appOnly }
            };

            var calibrateTool = new Dictionary<string, object>
            {
                { "name", "app_calibrate_budget" },
                { "title", "Calibrate Budget" },
                { "description", "Calibrates weekly/monthly QU budget from live agy CLI or observed remaining % from Google." },
                { "inputSchema", new Dictionary<string, object>
                    {
                        { "type", "object" },
                        { "properties", new Dictionary<string, object>
                            {
                                { "mode", new Dictionary<string, object> { { "type", "string" } } },
                                { "remainingPercent", new Dictionary<string, object> { { "type", "number" } } },
                                { "scope", new Dictionary<string, object> { { "type", "string" } } }
                            }
                        }
                    }
                },
                { "_meta", appOnly }
            };

            var importCodeTool = new Dictionary<string, object>
            {
                { "name", "app_import_partner_code" },
                { "title", "Import Member Share Code" },
                { "description", "Imports any family member usage snapshot code (FQ3:/FQ2:/FQ1:)." },
                { "inputSchema", new Dictionary<string, object>
                    {
                        { "type", "object" },
                        { "properties", new Dictionary<string, object>
                            {
                                { "code", new Dictionary<string, object> { { "type", "string" } } }
                            }
                        }
                    }
                },
                { "_meta", appOnly }
            };

            var manageMemberTool = new Dictionary<string, object>
            {
                { "name", "app_manage_member" },
                { "title", "Add or Remove Family Member" },
                { "description", "Add a manual member or remove a manual/code/Gist member (also deletes member file from Gist)." },
                { "inputSchema", new Dictionary<string, object>
                    {
                        { "type", "object" },
                        { "properties", new Dictionary<string, object>
                            {
                                { "action", new Dictionary<string, object> { { "type", "string" } } },
                                { "memberId", new Dictionary<string, object> { { "type", "string" } } },
                                { "memberName", new Dictionary<string, object> { { "type", "string" } } },
                                { "fileName", new Dictionary<string, object> { { "type", "string" } } },
                                { "source", new Dictionary<string, object> { { "type", "string" } } }
                            }
                        }
                    }
                },
                { "_meta", appOnly }
            };

            var gistCreateTool = new Dictionary<string, object>
            {
                { "name", "app_gist_create" },
                { "title", "Create Private Family Gist" },
                { "description", "Creates a new private GitHub Gist for family sync using a gist-scoped GitHub token." },
                { "inputSchema", new Dictionary<string, object>
                    {
                        { "type", "object" },
                        { "properties", new Dictionary<string, object>
                            {
                                { "token", new Dictionary<string, object> { { "type", "string" } } },
                                { "memberName", new Dictionary<string, object> { { "type", "string" } } },
                                { "syncIntervalMinutes", new Dictionary<string, object> { { "type", "number" } } }
                            }
                        }
                    }
                },
                { "_meta", appOnly }
            };

            var joinFamilyTool = new Dictionary<string, object>
            {
                { "name", "app_join_family" },
                { "title", "Join Family via Invite Code" },
                { "description", "Configures GitHub Gist sync and family settings in 1 click from a JOIN:... invite code." },
                { "inputSchema", new Dictionary<string, object>
                    {
                        { "type", "object" },
                        { "properties", new Dictionary<string, object>
                            {
                                { "inviteCode", new Dictionary<string, object> { { "type", "string" } } },
                                { "memberName", new Dictionary<string, object> { { "type", "string" } } }
                            }
                        }
                    }
                },
                { "_meta", appOnly }
            };

            return new object[] { openTool, getStatsTool, saveSettingsTool, calibrateTool, importCodeTool, manageMemberTool, gistCreateTool, joinFamilyTool };
        }

        private static Dictionary<string, object> HandleToolCall(string name, Dictionary<string, object> args)
        {
            lock (SyncLock)
            {
                return HandleToolCallLocked(name, args);
            }
        }

        private static Dictionary<string, object> HandleToolCallLocked(string name, Dictionary<string, object> args)
        {
            switch (name)
            {
                case "open_limit_share":
                {
                    var payload = BuildDashboardPayload(false, false);
                    return WrapToolResult(FormatSummaryText(payload), payload);
                }

                case "app_get_stats":
                {
                    bool forceAgy = args.ContainsKey("forceAgy") && Convert.ToBoolean(args["forceAgy"]);
                    bool forceSync = args.ContainsKey("forceSync") && Convert.ToBoolean(args["forceSync"]);
                    var payload = BuildDashboardPayload(forceAgy, forceSync);
                    return WrapToolResult(FormatSummaryText(payload), payload);
                }

                case "app_save_settings":
                {
                    var settings = LoadSettings();
                    bool gistChanged = false;
                    bool agyConfigChanged = false;
                    if (args.ContainsKey("memberName") && args["memberName"] != null)
                        settings["memberName"] = Convert.ToString(args["memberName"]).Trim();
                    if (args.ContainsKey("plannedMemberCount") && args["plannedMemberCount"] != null)
                        settings["plannedMemberCount"] = (int)Clamp(Math.Round(ToDouble(args["plannedMemberCount"], 2)), 1, 10);
                    if (args.ContainsKey("equalSplit") && args["equalSplit"] != null)
                        settings["equalSplit"] = Convert.ToBoolean(args["equalSplit"]);
                    if (args.ContainsKey("mySharePercent") && args["mySharePercent"] != null)
                        settings["mySharePercent"] = Clamp(ToDouble(args["mySharePercent"], 50), 5, 100);
                    if (args.ContainsKey("weeklyBudgetUnits") && args["weeklyBudgetUnits"] != null)
                    {
                        settings["weeklyBudgetUnits"] = Math.Max(100, ToDouble(args["weeklyBudgetUnits"], 9500));
                        settings["budgetCalibrated"] = true;
                    }
                    if (args.ContainsKey("billingCycleDay") && args["billingCycleDay"] != null)
                        settings["billingCycleDay"] = (int)Clamp(Math.Round(ToDouble(args["billingCycleDay"], 1)), 1, 28);
                    if (args.ContainsKey("warnThresholdPercent") && args["warnThresholdPercent"] != null)
                        settings["warnThresholdPercent"] = Clamp(ToDouble(args["warnThresholdPercent"], 80), 50, 100);
                    if (args.ContainsKey("syncFolderPath") && args["syncFolderPath"] != null)
                        settings["syncFolderPath"] = Convert.ToString(args["syncFolderPath"]).Trim().Trim('"');
                    if (args.ContainsKey("gistId") && args["gistId"] != null)
                    {
                        string newId = ExtractGistId(Convert.ToString(args["gistId"]));
                        if (!string.Equals(newId, Convert.ToString(settings["gistId"]), StringComparison.Ordinal)) gistChanged = true;
                        settings["gistId"] = newId;
                    }
                    if (args.ContainsKey("gistToken") && args["gistToken"] != null)
                    {
                        string tok = Convert.ToString(args["gistToken"]).Trim();
                        if (tok != "••••••••")
                        {
                            if (!string.Equals(tok, Convert.ToString(settings["gistToken"]), StringComparison.Ordinal)) gistChanged = true;
                            settings["gistToken"] = tok;
                        }
                    }
                    if (args.ContainsKey("gistSyncIntervalMinutes") && args["gistSyncIntervalMinutes"] != null)
                        settings["gistSyncIntervalMinutes"] = (int)Clamp(Math.Round(ToDouble(args["gistSyncIntervalMinutes"], 5)), 1, 60);
                    if (args.ContainsKey("agyPath") && args["agyPath"] != null)
                    {
                        string newAgy = Convert.ToString(args["agyPath"]).Trim().Trim('"');
                        if (!string.Equals(newAgy, Convert.ToString(settings["agyPath"]), StringComparison.Ordinal)) agyConfigChanged = true;
                        settings["agyPath"] = newAgy;
                    }
                    if (args.ContainsKey("proxyUrl") && args["proxyUrl"] != null)
                    {
                        string newProxy = Convert.ToString(args["proxyUrl"]).Trim();
                        if (!string.Equals(newProxy, Convert.ToString(settings["proxyUrl"]), StringComparison.Ordinal)) agyConfigChanged = true;
                        settings["proxyUrl"] = newProxy;
                    }
                    if (args.ContainsKey("language") && args["language"] != null)
                    {
                        string lng = Convert.ToString(args["language"]).Trim().ToLowerInvariant();
                        if (lng == "en" || lng == "ru") settings["language"] = lng;
                    }
                    if (args.ContainsKey("compactMode") && args["compactMode"] != null)
                        settings["compactMode"] = Convert.ToBoolean(args["compactMode"]);

                    if (string.IsNullOrEmpty(Convert.ToString(settings["memberName"])))
                        settings["memberName"] = "Я";

                    if (gistChanged)
                    {
                        _lastGistEtag = "";
                        _lastPushedFingerprint = "";
                        _lastGistPollUtc = DateTime.MinValue;
                        _cachedGistFiles = null;
                        SaveGistCacheToDisk();
                    }

                    SaveSettings(settings);
                    // Only block on agy CLI subprocess if agyPath or proxyUrl actually changed!
                    var payload = BuildDashboardPayload(agyConfigChanged, gistChanged);
                    bool quietUpdate = (args.Count == 1 && (args.ContainsKey("language") || args.ContainsKey("compactMode")));
                    if (!quietUpdate)
                        payload["notice"] = gistChanged ? "Настройки GitHub Gist сохранены и проверены" : "Настройки сохранены";
                    return WrapToolResult("Настройки семейного лимита сохранены.", payload);
                }

                case "app_gist_create":
                {
                    string token = args.ContainsKey("token") ? Convert.ToString(args["token"]).Trim() : "";
                    string mName = args.ContainsKey("memberName") ? Convert.ToString(args["memberName"]).Trim() : "";
                    int interval = args.ContainsKey("syncIntervalMinutes") && args["syncIntervalMinutes"] != null
                        ? (int)Clamp(Math.Round(ToDouble(args["syncIntervalMinutes"], 5)), 1, 60)
                        : 5;

                    var settings = LoadSettings();
                    if (string.IsNullOrEmpty(token))
                    {
                        var errP = BuildDashboardPayload(false, false);
                        errP["notice"] = "Вставьте GitHub-токен (с галочкой gist)";
                        return WrapToolResult("Не указан GitHub-токен.", errP);
                    }
                    if (!string.IsNullOrEmpty(mName)) settings["memberName"] = mName;
                    settings["gistSyncIntervalMinutes"] = interval;
                    SaveSettings(settings);

                    // Build initial member snapshot
                    var pre = BuildDashboardPayload(false, false);
                    string myFileName = Convert.ToString(((Dictionary<string, object>)pre["sync"])["myFileName"]);
                    string initialContent = Convert.ToString(((Dictionary<string, object>)pre["sync"])["mySnapshotJson"]);

                    string errMsg;
                    string newGistId = CreatePrivateGist(token, myFileName, initialContent, Convert.ToString(settings["proxyUrl"]), out errMsg);
                    if (string.IsNullOrEmpty(newGistId))
                    {
                        pre["notice"] = "Ошибка создания Gist: " + errMsg;
                        return WrapToolResult("Не удалось создать Gist: " + errMsg, pre);
                    }

                    settings["gistId"] = newGistId;
                    settings["gistToken"] = token;
                    settings["isHost"] = true;
                    SaveSettings(settings);
                    _lastGistEtag = "";
                    _lastPushedFingerprint = "";
                    _lastGistPollUtc = DateTime.MinValue;
                    _cachedGistFiles = null;

                    var updated = BuildDashboardPayload(false, true);
                    updated["notice"] = "Приватный семейный Gist создан! Скопируйте код приглашения JOIN для других ПК.";
                    return WrapToolResult("Приватный семейный Gist создан: " + newGistId, updated);
                }

                case "app_join_family":
                {
                    string rawInvite = args.ContainsKey("inviteCode") ? Convert.ToString(args["inviteCode"]).Trim() : "";
                    string mName = args.ContainsKey("memberName") ? Convert.ToString(args["memberName"]).Trim() : "";
                    if (!rawInvite.StartsWith("JOIN:", StringComparison.OrdinalIgnoreCase))
                    {
                        var errP = BuildDashboardPayload(false, false);
                        errP["notice"] = "Вставьте приглашение формата JOIN:...";
                        return WrapToolResult("Ожидался код формата JOIN:...", errP);
                    }

                    try
                    {
                        string b64 = rawInvite.Substring(5).Trim();
                        string decoded = Encoding.UTF8.GetString(Convert.FromBase64String(b64));
                        var inv = Json.DeserializeObject(decoded) as Dictionary<string, object>;
                        if (inv == null || !inv.ContainsKey("gistId") || !inv.ContainsKey("gistToken"))
                            throw new Exception("Неполный код приглашения");

                        var settings = LoadSettings();
                        settings["gistId"] = ExtractGistId(Convert.ToString(inv["gistId"]));
                        settings["gistToken"] = Convert.ToString(inv["gistToken"]).Trim();
                        settings["isHost"] = false;
                        if (!string.IsNullOrEmpty(mName)) settings["memberName"] = mName;
                        if (inv.ContainsKey("plannedMemberCount"))
                            settings["plannedMemberCount"] = (int)Clamp(ToDouble(inv["plannedMemberCount"], 2), 1, 10);
                        if (inv.ContainsKey("billingCycleDay"))
                            settings["billingCycleDay"] = (int)Clamp(ToDouble(inv["billingCycleDay"], 1), 1, 28);
                        if (inv.ContainsKey("weeklyBudgetUnits") && ToDouble(inv["weeklyBudgetUnits"], 0) >= 500)
                            settings["weeklyBudgetUnits"] = ToDouble(inv["weeklyBudgetUnits"], 9500);
                        if (inv.ContainsKey("gistSyncIntervalMinutes"))
                            settings["gistSyncIntervalMinutes"] = (int)Clamp(ToDouble(inv["gistSyncIntervalMinutes"], 5), 1, 60);

                        SaveSettings(settings);
                        _lastGistEtag = "";
                        _lastPushedFingerprint = "";
                        _lastGistPollUtc = DateTime.MinValue;
                        _cachedGistFiles = null;

                        var updated = BuildDashboardPayload(true, true);
                        updated["notice"] = "Вы подключились к семейному Gist! Ваши данные синхронизированы.";
                        return WrapToolResult("Подключение к семейному Gist выполнено.", updated);
                    }
                    catch (Exception ex)
                    {
                        var errP = BuildDashboardPayload(false, false);
                        errP["notice"] = "Ошибка кода приглашения: " + ex.Message;
                        return WrapToolResult("Ошибка кода приглашения: " + ex.Message, errP);
                    }
                }

                case "app_calibrate_budget":
                {
                    string mode = args.ContainsKey("mode") ? Convert.ToString(args["mode"]) : "manual";
                    string scope = args.ContainsKey("scope") ? Convert.ToString(args["scope"]) : "combined";
                    var current = BuildDashboardPayload(true, false);
                    var settings = LoadSettings();

                    double usedPct = 0;
                    if (mode == "agy_auto")
                    {
                        var agyDict = current["agy"] as Dictionary<string, object>;
                        var gemW = agyDict != null ? agyDict["geminiWeekly"] as Dictionary<string, object> : null;
                        if (gemW == null || !Convert.ToBoolean(agyDict["available"]))
                        {
                            current["notice"] = "agy CLI недоступен — укажите «Осталось %» вручную";
                            return WrapToolResult("agy CLI недоступен.", current);
                        }
                        usedPct = ToDouble(gemW["usedPercent"], 0);
                    }
                    else
                    {
                        double remainingPct = ToDouble(args.ContainsKey("remainingPercent") ? args["remainingPercent"] : null, -1);
                        if (remainingPct < 0 || remainingPct >= 100)
                        {
                            current["notice"] = "Укажите «Осталось %» от 0 до 99 (например: 95)";
                            return WrapToolResult("Некорректный процент калибровки.", current);
                        }
                        usedPct = 100.0 - remainingPct;
                    }

                    if (usedPct < 0.2)
                    {
                        current["notice"] = "Потрачено меньше 0.2% — сделайте пару запросов и откалибруйте снова";
                        return WrapToolResult("Недостаточно расхода для калибровки.", current);
                    }

                    var members = current["members"] as IEnumerable;
                    double baseUnits = 0;
                    if (members != null)
                    {
                        foreach (object mObj in members)
                        {
                            var m = mObj as Dictionary<string, object>;
                            if (m == null) continue;
                            bool isMe = m.ContainsKey("isMe") && Convert.ToBoolean(m["isMe"]);
                            if (scope == "mine" && !isMe) continue;
                            baseUnits += ToDouble(m.ContainsKey("geminiWeekUnits") ? m["geminiWeekUnits"] : null, 0);
                        }
                    }

                    if (baseUnits <= 5.0)
                    {
                        current["notice"] = "Пока нет локального расхода Gemini за эту неделю";
                        return WrapToolResult("Нет локального расхода Gemini за неделю.", current);
                    }

                    double inferredWeekly = Math.Max(500, Math.Round(baseUnits / (usedPct / 100.0)));
                    settings["weeklyBudgetUnits"] = inferredWeekly;
                    settings["budgetCalibrated"] = true;
                    SaveSettings(settings);

                    var updated = BuildDashboardPayload(false, false);
                    updated["notice"] = string.Format(
                        CultureInfo.InvariantCulture,
                        "Откалибровано: 100% недели = {0:F0} QU (~{1:F0} QU/мес)",
                        inferredWeekly,
                        inferredWeekly * 4.33
                    );
                    return WrapToolResult("Бюджет откалиброван.", updated);
                }

                case "app_import_partner_code":
                {
                    string rawCode = args.ContainsKey("code") ? Convert.ToString(args["code"]).Trim() : "";
                    if (rawCode.StartsWith("FQ3:", StringComparison.OrdinalIgnoreCase) ||
                        rawCode.StartsWith("FQ2:", StringComparison.OrdinalIgnoreCase) ||
                        rawCode.StartsWith("FQ1:", StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            string b64 = rawCode.Substring(4).Trim();
                            string decoded = Encoding.UTF8.GetString(Convert.FromBase64String(b64));
                            var snap = Json.DeserializeObject(decoded) as Dictionary<string, object>;
                            if (snap != null)
                            {
                                string mId = snap.ContainsKey("memberId") ? SanitizeId(Convert.ToString(snap["memberId"])) : "";
                                if (string.IsNullOrEmpty(mId)) mId = "imported_" + DateTime.UtcNow.Ticks;
                                snap["memberId"] = mId;
                                snap["source"] = "code";

                                var imported = LoadImportedMembers();
                                imported[mId] = snap;
                                SaveImportedMembers(imported);

                                var settings = LoadSettings();
                                int planned = (int)ToDouble(settings["plannedMemberCount"], 2);
                                if (1 + imported.Count > planned)
                                {
                                    settings["plannedMemberCount"] = 1 + imported.Count;
                                    SaveSettings(settings);
                                }

                                string mName = snap.ContainsKey("memberName") ? Convert.ToString(snap["memberName"]) : mId;
                                var updated = BuildDashboardPayload(false, false);
                                updated["notice"] = "Участник «" + mName + "» добавлен / обновлён";
                                return WrapToolResult("Данные участника «" + mName + "» загружены.", updated);
                            }
                        }
                        catch (Exception ex)
                        {
                            var errPayload = BuildDashboardPayload(false, false);
                            errPayload["notice"] = "Ошибка кода: " + ex.Message;
                            return WrapToolResult("Не удалось прочитать код: " + ex.Message, errPayload);
                        }
                    }

                    var invalidPayload = BuildDashboardPayload(false, false);
                    invalidPayload["notice"] = "Вставьте код формата FQ3:...";
                    return WrapToolResult("Ожидался код формата FQ3:...", invalidPayload);
                }

                case "app_manage_member":
                {
                    string action = args.ContainsKey("action") ? Convert.ToString(args["action"]).ToLowerInvariant() : "";
                    var imported = LoadImportedMembers();
                    var settings = LoadSettings();
                    string notice = "";

                    if (action == "add")
                    {
                        string mName = args.ContainsKey("memberName") ? Convert.ToString(args["memberName"]).Trim() : "";
                        if (string.IsNullOrEmpty(mName)) mName = "Участник " + (imported.Count + 2);
                        string mId = "manual_" + SanitizeId(mName) + "_" + (Math.Abs(mName.GetHashCode()) % 1000);
                        if (imported.ContainsKey(mId)) mId += "_" + DateTime.UtcNow.Second;

                        imported[mId] = new Dictionary<string, object>
                        {
                            { "version", 3 }, { "memberId", mId }, { "memberName", mName }, { "source", "manual" },
                            { "cycleKey", "" }, { "updatedAtUtc", "" },
                            { "monthUnits", 0.0 }, { "geminiMonthUnits", 0.0 }, { "weekUnits", 0.0 }, { "geminiWeekUnits", 0.0 },
                            { "window5hUnits", 0.0 }, { "monthCalls", 0 }
                        };
                        SaveImportedMembers(imported);

                        int planned = (int)ToDouble(settings["plannedMemberCount"], 2);
                        if (1 + imported.Count > planned)
                        {
                            settings["plannedMemberCount"] = 1 + imported.Count;
                            SaveSettings(settings);
                        }
                        notice = "Добавлен участник «" + mName + "»";
                    }
                    else if (action == "remove")
                    {
                        string mId = args.ContainsKey("memberId") ? Convert.ToString(args["memberId"]).Trim() : "";
                        string src = args.ContainsKey("source") ? Convert.ToString(args["source"]).Trim().ToLowerInvariant() : "";
                        string fileName = args.ContainsKey("fileName") ? Convert.ToString(args["fileName"]).Trim() : "";

                        if (src == "gist")
                        {
                            string gistId = Convert.ToString(settings["gistId"]).Trim();
                            string gistToken = Convert.ToString(settings["gistToken"]).Trim();
                            if (string.IsNullOrEmpty(fileName) && !string.IsNullOrEmpty(mId)) fileName = "member_" + mId + ".json";
                            string errMsg;
                            if (!string.IsNullOrEmpty(gistId) && !string.IsNullOrEmpty(gistToken) && !string.IsNullOrEmpty(fileName))
                            {
                                if (DeleteGistFile(gistId, gistToken, fileName, Convert.ToString(settings["proxyUrl"]), out errMsg))
                                {
                                    if (_cachedGistFiles != null && _cachedGistFiles.ContainsKey(fileName)) _cachedGistFiles.Remove(fileName);
                                    _lastGistEtag = "";
                                    SaveGistCacheToDisk();
                                    notice = "Участник удалён из семейного Gist (" + fileName + ")";
                                }
                                else
                                {
                                    notice = "Не удалось удалить файл из Gist: " + errMsg;
                                }
                            }
                        }
                        else if (!string.IsNullOrEmpty(mId) && imported.ContainsKey(mId))
                        {
                            imported.Remove(mId);
                            SaveImportedMembers(imported);
                            notice = "Участник удалён из списка";
                        }
                        else
                        {
                            notice = "Участника из локальной общей папки удалите, удалив его файл member_*.json в папке";
                        }
                    }

                    var payload = BuildDashboardPayload(false, false);
                    if (!string.IsNullOrEmpty(notice)) payload["notice"] = notice;
                    return WrapToolResult(string.IsNullOrEmpty(notice) ? "Готово." : notice, payload);
                }

                default:
                    throw new Exception("Unknown tool: " + name);
            }
        }

        private static Dictionary<string, object> WrapToolResult(string text, Dictionary<string, object> structured)
        {
            return new Dictionary<string, object>
            {
                { "content", new object[] { new Dictionary<string, object> { { "type", "text" }, { "text", text } } } },
                { "structuredContent", structured }
            };
        }

        private static string FormatSummaryText(Dictionary<string, object> payload)
        {
            var summary = payload["summary"] as Dictionary<string, object>;
            var members = payload["members"] as IEnumerable;
            var agy = payload["agy"] as Dictionary<string, object>;

            var parts = new List<string>();
            if (members != null)
            {
                foreach (object mObj in members)
                {
                    var m = mObj as Dictionary<string, object>;
                    if (m == null) continue;
                    parts.Add(string.Format(
                        CultureInfo.InvariantCulture,
                        "{0}: мес {1:F2}% / нед {2:F2}% (лимит {3:F1}%)",
                        m["name"], m["monthPercentOfTotal"], m["weeklyPercent"], m["sharePercent"]
                    ));
                }
            }

            string agyPart = "";
            if (agy != null && Convert.ToBoolean(agy["available"]))
            {
                var gw = agy["geminiWeekly"] as Dictionary<string, object>;
                var g5 = agy["gemini5h"] as Dictionary<string, object>;
                var tw = agy["thirdPartyWeekly"] as Dictionary<string, object>;
                agyPart = string.Format(
                    CultureInfo.InvariantCulture,
                    " [agy: Gemini нед. ост. {0:F1}% / 5ч ост. {1:F1}%; Claude/GPT нед. ост. {2:F1}%]",
                    gw != null ? ToDouble(gw["remainingPercent"], 100) : 100,
                    g5 != null ? ToDouble(g5["remainingPercent"], 100) : 100,
                    tw != null ? ToDouble(tw["remainingPercent"], 100) : 100
                );
            }

            return string.Format(
                CultureInfo.InvariantCulture,
                "Семейный лимит ({0}, участн.: {1}): {2}. Итого за неделю: {3:F2}% (без дублирования).{4}",
                summary["cycleLabel"],
                summary["effectiveMemberCount"],
                string.Join("; ", parts.ToArray()),
                summary["combinedWeeklyPercent"],
                agyPart
            );
        }

        // =========================== GITHUB GIST SYNC ENGINE ===========================

        private static HttpWebRequest CreateGitHubRequest(string url, string method, string token, string customProxy)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = method;
            req.UserAgent = "Antigravity-Limit-Share/1.0";
            req.Accept = "application/vnd.github+json";
            req.Headers["X-GitHub-Api-Version"] = "2022-11-28";
            if (!string.IsNullOrEmpty(token)) req.Headers["Authorization"] = "Bearer " + token;
            req.Timeout = 12000;
            req.ReadWriteTimeout = 12000;

            string proxy = DetectWindowsSystemProxy(customProxy);
            if (!string.IsNullOrEmpty(proxy))
            {
                try { req.Proxy = new WebProxy(proxy); } catch { }
            }
            return req;
        }

        private static string CreatePrivateGist(string token, string myFileName, string initialContent, string customProxy, out string errorMsg)
        {
            errorMsg = "";
            try
            {
                var bodyObj = new Dictionary<string, object>
                {
                    { "description", "Antigravity Limit Share Sync (private)" },
                    { "public", false },
                    { "files", new Dictionary<string, object>
                        {
                            { myFileName, new Dictionary<string, object> { { "content", initialContent } } }
                        }
                    }
                };
                byte[] bytes = Encoding.UTF8.GetBytes(Json.Serialize(bodyObj));
                var req = CreateGitHubRequest("https://api.github.com/gists", "POST", token, customProxy);
                req.ContentType = "application/json; charset=utf-8";
                req.ContentLength = bytes.Length;
                using (var s = req.GetRequestStream()) s.Write(bytes, 0, bytes.Length);

                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                {
                    var d = Json.DeserializeObject(sr.ReadToEnd()) as Dictionary<string, object>;
                    if (d != null && d.ContainsKey("id")) return Convert.ToString(d["id"]);
                    errorMsg = "GitHub не вернул Gist ID";
                    return null;
                }
            }
            catch (WebException wex)
            {
                errorMsg = ReadWebException(wex);
                return null;
            }
            catch (Exception ex)
            {
                errorMsg = ex.Message;
                return null;
            }
        }

        private static bool DeleteGistFile(string gistId, string token, string fileName, string customProxy, out string errorMsg)
        {
            errorMsg = "";
            try
            {
                var bodyObj = new Dictionary<string, object>
                {
                    { "files", new Dictionary<string, object> { { fileName, null } } }
                };
                byte[] bytes = Encoding.UTF8.GetBytes(Json.Serialize(bodyObj));
                var req = CreateGitHubRequest("https://api.github.com/gists/" + Uri.EscapeDataString(gistId), "PATCH", token, customProxy);
                req.ContentType = "application/json; charset=utf-8";
                req.ContentLength = bytes.Length;
                using (var s = req.GetRequestStream()) s.Write(bytes, 0, bytes.Length);

                using (var resp = (HttpWebResponse)req.GetResponse())
                {
                    return (int)resp.StatusCode >= 200 && (int)resp.StatusCode < 300;
                }
            }
            catch (WebException wex)
            {
                errorMsg = ReadWebException(wex);
                return false;
            }
            catch (Exception ex)
            {
                errorMsg = ex.Message;
                return false;
            }
        }

        private static Dictionary<string, Dictionary<string, object>> SyncWithGitHubGist(
            string gistId, string token, int intervalMinutes, string customProxy,
            string myFileName, string mySnapshotJson, string fingerprint,
            bool forceSync, DateTime nowUtc)
        {
            if (string.IsNullOrEmpty(gistId) || string.IsNullOrEmpty(token))
            {
                _lastGistSyncStatus = "off";
                _lastGistSyncMsg = "";
                return null;
            }

            if (_cachedGistFiles == null) _cachedGistFiles = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);

            bool shouldPush = !string.Equals(fingerprint, _lastPushedFingerprint, StringComparison.Ordinal) &&
                              (forceSync || _lastGistPushUtc == DateTime.MinValue || (nowUtc - _lastGistPushUtc).TotalMinutes >= intervalMinutes);

            bool shouldPoll = forceSync || _lastGistPollUtc == DateTime.MinValue || (nowUtc - _lastGistPollUtc).TotalMinutes >= intervalMinutes;

            try
            {
                // 1. Push ONLY if our usage fingerprint actually changed and interval elapsed (or forced)
                if (shouldPush)
                {
                    var patchObj = new Dictionary<string, object>
                    {
                        { "files", new Dictionary<string, object>
                            {
                                { myFileName, new Dictionary<string, object> { { "content", mySnapshotJson } } }
                            }
                        }
                    };
                    byte[] bytes = Encoding.UTF8.GetBytes(Json.Serialize(patchObj));
                    var patchReq = CreateGitHubRequest("https://api.github.com/gists/" + Uri.EscapeDataString(gistId), "PATCH", token, customProxy);
                    patchReq.ContentType = "application/json; charset=utf-8";
                    patchReq.ContentLength = bytes.Length;
                    using (var s = patchReq.GetRequestStream()) s.Write(bytes, 0, bytes.Length);

                    using (var resp = (HttpWebResponse)patchReq.GetResponse())
                    using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    {
                        string respBody = sr.ReadToEnd();
                        ParseGistFilesIntoCache(respBody);
                        string etag = resp.Headers["ETag"];
                        if (!string.IsNullOrEmpty(etag)) _lastGistEtag = etag;
                        _lastPushedFingerprint = fingerprint;
                        _lastGistPushUtc = nowUtc;
                        _lastGistPollUtc = nowUtc;
                        _lastGistError = "";
                        SaveGistCacheToDisk();
                        shouldPoll = false; // PATCH response already contains full updated files!
                    }
                }

                // 2. Poll with ETag (If-None-Match -> 304 Not Modified costs 0 GitHub API quota!)
                if (shouldPoll)
                {
                    var getReq = CreateGitHubRequest("https://api.github.com/gists/" + Uri.EscapeDataString(gistId), "GET", token, customProxy);
                    if (!string.IsNullOrEmpty(_lastGistEtag) && !forceSync)
                    {
                        getReq.Headers["If-None-Match"] = _lastGistEtag;
                    }
                    try
                    {
                        using (var resp = (HttpWebResponse)getReq.GetResponse())
                        using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                        {
                            string respBody = sr.ReadToEnd();
                            ParseGistFilesIntoCache(respBody);
                            string etag = resp.Headers["ETag"];
                            if (!string.IsNullOrEmpty(etag)) _lastGistEtag = etag;
                            _lastGistPollUtc = nowUtc;
                            _lastGistError = "";
                            SaveGistCacheToDisk();
                        }
                    }
                    catch (WebException wex)
                    {
                        var httpResp = wex.Response as HttpWebResponse;
                        if (httpResp != null && httpResp.StatusCode == HttpStatusCode.NotModified)
                        {
                            // 304 Not Modified — 0 API quota consumed!
                            _lastGistPollUtc = nowUtc;
                            _lastGistError = "";
                        }
                        else
                        {
                            throw;
                        }
                    }
                }

                _lastGistSyncStatus = "connected";
                _lastGistSyncMsg = string.Format(
                    CultureInfo.InvariantCulture,
                    "GitHub Gist синхр. активна (интервал {0} мин · ETag) · обновлено в {1}",
                    intervalMinutes,
                    _lastGistPollUtc.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture)
                );
            }
            catch (WebException wex)
            {
                _lastGistError = ReadWebException(wex);
                _lastGistSyncStatus = "error";
                _lastGistSyncMsg = "Ошибка GitHub Gist: " + _lastGistError;
            }
            catch (Exception ex)
            {
                _lastGistError = ex.Message;
                _lastGistSyncStatus = "error";
                _lastGistSyncMsg = "Ошибка GitHub Gist: " + ex.Message;
            }

            return _cachedGistFiles;
        }

        private static void ParseGistFilesIntoCache(string gistJson)
        {
            var root = Json.DeserializeObject(gistJson) as Dictionary<string, object>;
            if (root == null || !root.ContainsKey("files")) return;
            var files = root["files"] as Dictionary<string, object>;
            if (files == null) return;

            var next = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in files)
            {
                string fname = kv.Key;
                if (!fname.StartsWith("member_", StringComparison.OrdinalIgnoreCase) || !fname.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                    continue;
                var fobj = kv.Value as Dictionary<string, object>;
                if (fobj == null || !fobj.ContainsKey("content")) continue;
                try
                {
                    var parsed = Json.DeserializeObject(Convert.ToString(fobj["content"])) as Dictionary<string, object>;
                    if (parsed != null)
                    {
                        parsed["_fileName"] = fname;
                        next[fname] = parsed;
                    }
                }
                catch { }
            }
            _cachedGistFiles = next;
        }

        private static void LoadGistCacheFromDisk()
        {
            string path = Path.Combine(_dataDir, "gist_cache.json");
            if (!File.Exists(path)) return;
            try
            {
                var d = Json.DeserializeObject(File.ReadAllText(path, Encoding.UTF8)) as Dictionary<string, object>;
                if (d == null) return;
                _lastGistEtag = d.ContainsKey("etag") ? Convert.ToString(d["etag"]) : "";
                _lastPushedFingerprint = d.ContainsKey("fingerprint") ? Convert.ToString(d["fingerprint"]) : "";
                DateTime dt;
                if (d.ContainsKey("lastPushUtc") && DateTime.TryParse(Convert.ToString(d["lastPushUtc"]), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out dt))
                    _lastGistPushUtc = dt;
                if (d.ContainsKey("lastPollUtc") && DateTime.TryParse(Convert.ToString(d["lastPollUtc"]), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out dt))
                    _lastGistPollUtc = dt;
                var files = d.ContainsKey("files") ? d["files"] as Dictionary<string, object> : null;
                if (files != null)
                {
                    _cachedGistFiles = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
                    foreach (var kv in files)
                    {
                        var val = kv.Value as Dictionary<string, object>;
                        if (val != null) _cachedGistFiles[kv.Key] = val;
                    }
                }
            }
            catch { }
        }

        private static void SaveGistCacheToDisk()
        {
            var plainFiles = new Dictionary<string, object>();
            if (_cachedGistFiles != null)
            {
                foreach (var kv in _cachedGistFiles) plainFiles[kv.Key] = kv.Value;
            }
            var d = new Dictionary<string, object>
            {
                { "etag", _lastGistEtag ?? "" },
                { "fingerprint", _lastPushedFingerprint ?? "" },
                { "lastPushUtc", _lastGistPushUtc > DateTime.MinValue ? _lastGistPushUtc.ToString("o") : "" },
                { "lastPollUtc", _lastGistPollUtc > DateTime.MinValue ? _lastGistPollUtc.ToString("o") : "" },
                { "files", plainFiles }
            };
            WriteJsonAtomic(Path.Combine(_dataDir, "gist_cache.json"), d);
        }

        private static string ExtractGistId(string input)
        {
            string s = (input ?? "").Trim();
            if (s.Contains("/"))
            {
                string[] parts = s.TrimEnd('/').Split('/');
                s = parts[parts.Length - 1];
            }
            return s;
        }

        private static string ReadWebException(WebException wex)
        {
            try
            {
                var resp = wex.Response as HttpWebResponse;
                if (resp != null)
                {
                    using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                    {
                        string body = sr.ReadToEnd();
                        var d = Json.DeserializeObject(body) as Dictionary<string, object>;
                        string msg = (d != null && d.ContainsKey("message")) ? Convert.ToString(d["message"]) : body;
                        return ((int)resp.StatusCode) + " " + msg;
                    }
                }
            }
            catch { }
            return wex.Message;
        }

        // =========================== AGY CLI INTEGRATION ===========================

        private class AgyBucket
        {
            public string Id;
            public string Name;
            public string Window;
            public string Description;
            public double RemainingFraction = 1.0;
            public DateTime? ResetTimeUtc;
            public bool Present;

            public double RemainingPercent { get { return Math.Round(Clamp(RemainingFraction, 0, 1) * 100.0, 2); } }
            public double UsedPercent { get { return Math.Round(Clamp(1.0 - RemainingFraction, 0, 1) * 100.0, 2); } }

            public Dictionary<string, object> ToDict(DateTime nowUtc)
            {
                string resetIn = "";
                if (ResetTimeUtc.HasValue && ResetTimeUtc.Value.Year > 2000)
                {
                    TimeSpan left = ResetTimeUtc.Value - nowUtc;
                    if (left.TotalMinutes > 0)
                    {
                        if (left.TotalDays >= 1)
                            resetIn = string.Format(CultureInfo.InvariantCulture, "{0}д {1}ч", (int)left.TotalDays, left.Hours);
                        else
                            resetIn = string.Format(CultureInfo.InvariantCulture, "{0}ч {1:00}м", (int)left.TotalHours, left.Minutes);
                    }
                }
                return new Dictionary<string, object>
                {
                    { "present", Present },
                    { "id", Id ?? "" },
                    { "name", Name ?? "" },
                    { "window", Window ?? "" },
                    { "remainingPercent", RemainingPercent },
                    { "usedPercent", UsedPercent },
                    { "resetTimeUtc", ResetTimeUtc.HasValue && ResetTimeUtc.Value.Year > 2000 ? ResetTimeUtc.Value.ToString("o") : "" },
                    { "resetIn", resetIn },
                    { "description", Description ?? "" }
                };
            }
        }

        private class AgySnapshot
        {
            public bool Available;
            public string BinaryPath = "";
            public string Error = "";
            public DateTime FetchedAtUtc = DateTime.UtcNow;
            public AgyBucket GeminiWeekly = new AgyBucket { Id = "gemini-weekly", Window = "weekly" };
            public AgyBucket Gemini5h = new AgyBucket { Id = "gemini-5h", Window = "5h" };
            public AgyBucket ThirdPartyWeekly = new AgyBucket { Id = "3p-weekly", Window = "weekly" };
            public AgyBucket ThirdParty5h = new AgyBucket { Id = "3p-5h", Window = "5h" };
        }

        private static string FindAgyExecutable(string customPath)
        {
            if (!string.IsNullOrEmpty(customPath) && File.Exists(customPath)) return customPath;

            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            string userProf = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string[] candidates = new[]
            {
                Path.Combine(localApp, "agy", "bin", "agy.exe"),
                Path.Combine(userProf, ".local", "bin", "agy.exe"),
                Path.Combine(localApp, "Programs", "antigravity-cli", "agy.exe")
            };
            foreach (string c in candidates) { if (File.Exists(c)) return c; }

            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (string dir in pathEnv.Split(';'))
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                try { string candidate = Path.Combine(dir.Trim(), "agy.exe"); if (File.Exists(candidate)) return candidate; }
                catch { }
            }
            return null;
        }

        private static string DetectWindowsSystemProxy(string customProxy)
        {
            if (!string.IsNullOrEmpty(customProxy)) return customProxy;
            string envHttps = Environment.GetEnvironmentVariable("HTTPS_PROXY") ?? Environment.GetEnvironmentVariable("https_proxy");
            if (!string.IsNullOrEmpty(envHttps)) return envHttps;

            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings"))
                {
                    if (key != null)
                    {
                        object enabled = key.GetValue("ProxyEnable");
                        if (enabled != null && Convert.ToInt32(enabled) == 1)
                        {
                            string server = Convert.ToString(key.GetValue("ProxyServer") ?? "").Trim();
                            if (!string.IsNullOrEmpty(server))
                            {
                                if (server.Contains("="))
                                {
                                    foreach (string part in server.Split(';'))
                                    {
                                        if (part.StartsWith("https=", StringComparison.OrdinalIgnoreCase)) { server = part.Substring(6).Trim(); break; }
                                        if (part.StartsWith("http=", StringComparison.OrdinalIgnoreCase)) { server = part.Substring(5).Trim(); }
                                    }
                                }
                                if (!server.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                                    !server.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
                                    !server.StartsWith("socks", StringComparison.OrdinalIgnoreCase))
                                {
                                    server = "http://" + server;
                                }
                                return server;
                            }
                        }
                    }
                }
            }
            catch { }
            return null;
        }

        private static void LoadAgyCacheFromDisk()
        {
            string path = Path.Combine(_dataDir, "agy_cache.json");
            if (!File.Exists(path)) return;
            try
            {
                var d = Json.DeserializeObject(File.ReadAllText(path, Encoding.UTF8)) as Dictionary<string, object>;
                if (d == null) return;
                var snap = new AgySnapshot
                {
                    Available = d.ContainsKey("available") && Convert.ToBoolean(d["available"]),
                    BinaryPath = d.ContainsKey("binaryPath") ? Convert.ToString(d["binaryPath"]) : "",
                    Error = d.ContainsKey("error") ? Convert.ToString(d["error"]) : ""
                };
                DateTime dt;
                if (d.ContainsKey("fetchedAtUtc") && DateTime.TryParse(Convert.ToString(d["fetchedAtUtc"]), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out dt))
                {
                    snap.FetchedAtUtc = dt;
                    _cachedAgyAtUtc = dt;
                }
                LoadBucketFromCache(snap.GeminiWeekly, d.ContainsKey("geminiWeekly") ? d["geminiWeekly"] as Dictionary<string, object> : null);
                LoadBucketFromCache(snap.Gemini5h, d.ContainsKey("gemini5h") ? d["gemini5h"] as Dictionary<string, object> : null);
                LoadBucketFromCache(snap.ThirdPartyWeekly, d.ContainsKey("thirdPartyWeekly") ? d["thirdPartyWeekly"] as Dictionary<string, object> : null);
                LoadBucketFromCache(snap.ThirdParty5h, d.ContainsKey("thirdParty5h") ? d["thirdParty5h"] as Dictionary<string, object> : null);
                if (snap.Available) _cachedAgy = snap;
            }
            catch { }
        }

        private static void LoadBucketFromCache(AgyBucket b, Dictionary<string, object> src)
        {
            if (src == null) return;
            b.Present = src.ContainsKey("present") && Convert.ToBoolean(src["present"]);
            b.RemainingFraction = src.ContainsKey("remainingFraction") ? ToDouble(src["remainingFraction"], 1.0) : 1.0;
            b.Name = src.ContainsKey("name") ? Convert.ToString(src["name"]) : "";
            DateTime dt;
            if (src.ContainsKey("resetTimeUtc") && DateTime.TryParse(Convert.ToString(src["resetTimeUtc"]), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out dt))
                b.ResetTimeUtc = dt;
        }

        private static void SaveAgyCacheToDisk(AgySnapshot snap)
        {
            if (snap == null || !snap.Available) return;
            var ser = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            var d = new Dictionary<string, object>
            {
                { "available", snap.Available },
                { "binaryPath", snap.BinaryPath ?? "" },
                { "error", snap.Error ?? "" },
                { "fetchedAtUtc", snap.FetchedAtUtc.ToString("o") },
                { "geminiWeekly", BucketToCacheDict(snap.GeminiWeekly) },
                { "gemini5h", BucketToCacheDict(snap.Gemini5h) },
                { "thirdPartyWeekly", BucketToCacheDict(snap.ThirdPartyWeekly) },
                { "thirdParty5h", BucketToCacheDict(snap.ThirdParty5h) }
            };
            try
            {
                Directory.CreateDirectory(_dataDir);
                string path = Path.Combine(_dataDir, "agy_cache.json");
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, ser.Serialize(d), new UTF8Encoding(false));
                if (File.Exists(path)) File.Delete(path);
                File.Move(tmp, path);
            }
            catch { }
        }

        private static Dictionary<string, object> BucketToCacheDict(AgyBucket b)
        {
            return new Dictionary<string, object>
            {
                { "present", b.Present },
                { "name", b.Name ?? "" },
                { "remainingFraction", b.RemainingFraction },
                { "resetTimeUtc", b.ResetTimeUtc.HasValue && b.ResetTimeUtc.Value.Year > 2000 ? b.ResetTimeUtc.Value.ToString("o") : "" }
            };
        }

        private static AgySnapshot FetchAgyUsage(Dictionary<string, object> settings, bool forceRefresh)
        {
            DateTime nowUtc = DateTime.UtcNow;
            AgySnapshot current;
            DateTime fetchedAt;
            lock (AgyLock)
            {
                current = _cachedAgy;
                fetchedAt = _cachedAgyAtUtc;
            }

            if (!forceRefresh && current != null && (nowUtc - fetchedAt).TotalSeconds < AgyCacheTtlSeconds)
                return current;

            // Stale-while-revalidate: return cached snapshot immediately (<1ms) and refresh in background!
            if (!forceRefresh && current != null && current.Available)
            {
                if (Interlocked.CompareExchange(ref _agyRefreshing, 1, 0) == 0)
                {
                    string agyPathCopy = Convert.ToString(settings.ContainsKey("agyPath") ? settings["agyPath"] : "");
                    string proxyCopy = Convert.ToString(settings.ContainsKey("proxyUrl") ? settings["proxyUrl"] : "");
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        try { RunAgySubprocess(agyPathCopy, proxyCopy); }
                        finally { Interlocked.Exchange(ref _agyRefreshing, 0); }
                    });
                }
                return current;
            }

            return RunAgySubprocess(
                Convert.ToString(settings.ContainsKey("agyPath") ? settings["agyPath"] : ""),
                Convert.ToString(settings.ContainsKey("proxyUrl") ? settings["proxyUrl"] : "")
            );
        }

        private static AgySnapshot RunAgySubprocess(string customAgyPath, string customProxyUrl)
        {
            DateTime nowUtc = DateTime.UtcNow;
            var snap = new AgySnapshot { FetchedAtUtc = nowUtc };
            string agyExe = FindAgyExecutable(customAgyPath);
            if (string.IsNullOrEmpty(agyExe))
            {
                snap.Error = "agy CLI не найден (работаем в автономном режиме по логам)";
                lock (AgyLock) { _cachedAgy = snap; _cachedAgyAtUtc = nowUtc; }
                return snap;
            }
            snap.BinaryPath = agyExe;

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = agyExe, Arguments = "usage --json",
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
                };

                string proxy = DetectWindowsSystemProxy(customProxyUrl);
                if (!string.IsNullOrEmpty(proxy))
                {
                    psi.EnvironmentVariables["HTTP_PROXY"] = proxy;
                    psi.EnvironmentVariables["HTTPS_PROXY"] = proxy;
                }

                using (var proc = new Process { StartInfo = psi })
                {
                    var outSb = new StringBuilder();
                    var errSb = new StringBuilder();
                    proc.OutputDataReceived += (s, e) => { if (e.Data != null) outSb.AppendLine(e.Data); };
                    proc.ErrorDataReceived += (s, e) => { if (e.Data != null) errSb.AppendLine(e.Data); };
                    proc.Start();
                    proc.BeginOutputReadLine();
                    proc.BeginErrorReadLine();

                    if (!proc.WaitForExit(12000))
                    {
                        try { proc.Kill(); } catch { }
                        snap.Error = "Таймаут опроса agy usage --json";
                        lock (AgyLock) { return _cachedAgy ?? snap; }
                    }
                    // Ensure async stdout/stderr event handlers finish flushing
                    proc.WaitForExit();
                    string outText = outSb.ToString();
                    string errText = errSb.ToString();
                    if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(outText))
                    {
                        string msg = string.IsNullOrWhiteSpace(errText) ? outText : errText;
                        snap.Error = "agy: " + (msg ?? "exit " + proc.ExitCode).Trim();
                        lock (AgyLock) { _cachedAgy = snap; _cachedAgyAtUtc = nowUtc; }
                        return snap;
                    }

                    int firstBrace = outText.IndexOf('{');
                    if (firstBrace > 0) outText = outText.Substring(firstBrace);
                    var localSer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
                    var root = localSer.DeserializeObject(outText) as Dictionary<string, object>;
                    if (root == null) { snap.Error = "Неверный JSON от agy"; return snap; }

                    var cmd = root.ContainsKey("command") ? root["command"] as Dictionary<string, object> : null;
                    var data = cmd != null && cmd.ContainsKey("data") ? cmd["data"] as Dictionary<string, object> : null;
                    var groups = data != null && data.ContainsKey("groups") ? data["groups"] as IEnumerable : null;

                    if (groups != null)
                    {
                        foreach (object gObj in groups)
                        {
                            var g = gObj as Dictionary<string, object>;
                            if (g == null || !g.ContainsKey("buckets")) continue;
                            var buckets = g["buckets"] as IEnumerable;
                            if (buckets == null) continue;
                            foreach (object bObj in buckets)
                            {
                                var b = bObj as Dictionary<string, object>;
                                if (b == null) continue;
                                string bid = Convert.ToString(b.ContainsKey("id") ? b["id"] : "").ToLowerInvariant();
                                double rem = b.ContainsKey("remaining_fraction") && b["remaining_fraction"] != null ? ToDouble(b["remaining_fraction"], 1.0) : 1.0;
                                DateTime? resetUtc = null;
                                if (b.ContainsKey("reset_time") && b["reset_time"] != null)
                                {
                                    DateTime dt;
                                    if (DateTime.TryParse(Convert.ToString(b["reset_time"]), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out dt))
                                        resetUtc = dt;
                                }

                                AgyBucket target = null;
                                if (bid == "gemini-weekly") target = snap.GeminiWeekly;
                                else if (bid == "gemini-5h") target = snap.Gemini5h;
                                else if (bid == "3p-weekly") target = snap.ThirdPartyWeekly;
                                else if (bid == "3p-5h") target = snap.ThirdParty5h;

                                if (target != null)
                                {
                                    target.Present = true; target.Id = bid;
                                    target.Name = Convert.ToString(b.ContainsKey("name") ? b["name"] : "");
                                    target.Window = Convert.ToString(b.ContainsKey("window") ? b["window"] : "");
                                    target.Description = Convert.ToString(b.ContainsKey("description") ? b["description"] : "");
                                    target.RemainingFraction = rem; target.ResetTimeUtc = resetUtc;
                                }
                            }
                        }
                    }

                    snap.Available = snap.GeminiWeekly.Present || snap.Gemini5h.Present || snap.ThirdPartyWeekly.Present;
                    if (!snap.Available) snap.Error = "agy вернул пустой список квот";
                }
            }
            catch (Exception ex) { snap.Error = "Ошибка запуска agy: " + ex.Message; }

            lock (AgyLock) { _cachedAgy = snap; _cachedAgyAtUtc = nowUtc; }
            SaveAgyCacheToDisk(snap);
            return snap;
        }

        // =========================== SETTINGS & PERSISTENCE ===========================

        private static Dictionary<string, object> LoadSettings()
        {
            string path = Path.Combine(_dataDir, "settings.json");
            Dictionary<string, object> data = null;
            if (File.Exists(path))
            {
                try { data = Json.DeserializeObject(File.ReadAllText(path, Encoding.UTF8)) as Dictionary<string, object>; }
                catch { }
            }
            if (data == null) data = new Dictionary<string, object>();

            string defaultId = SanitizeId(Environment.UserName + "_" + Environment.MachineName);
            if (string.IsNullOrEmpty(defaultId)) defaultId = "member1";

            SetDefault(data, "memberId", defaultId);
            SetDefault(data, "memberName", Environment.UserName);
            SetDefault(data, "plannedMemberCount", 2);
            SetDefault(data, "equalSplit", true);
            SetDefault(data, "mySharePercent", 50.0);
            SetDefault(data, "weeklyBudgetUnits", 9500.0);
            SetDefault(data, "thirdPartyWeeklyBudgetUnits", 5000.0);
            SetDefault(data, "budgetCalibrated", false);
            SetDefault(data, "tpBudgetCalibrated", false);
            SetDefault(data, "billingCycleDay", 1);
            SetDefault(data, "warnThresholdPercent", 80.0);
            SetDefault(data, "syncFolderPath", "");
            SetDefault(data, "gistId", "");
            SetDefault(data, "gistToken", "");
            SetDefault(data, "gistSyncIntervalMinutes", 5);
            SetDefault(data, "agyPath", "");
            SetDefault(data, "proxyUrl", "");
            SetDefault(data, "language", "ru");
            SetDefault(data, "compactMode", false);
            SetDefault(data, "isHost", true);

            return data;
        }

        private static void SaveSettings(Dictionary<string, object> settings)
        {
            WriteJsonAtomic(Path.Combine(_dataDir, "settings.json"), settings);
        }

        private static Dictionary<string, Dictionary<string, object>> LoadImportedMembers()
        {
            var res = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
            string multiPath = Path.Combine(_dataDir, "imported_members.json");
            if (File.Exists(multiPath))
            {
                try
                {
                    var raw = Json.DeserializeObject(File.ReadAllText(multiPath, Encoding.UTF8)) as Dictionary<string, object>;
                    if (raw != null)
                    {
                        foreach (var kv in raw)
                        {
                            var m = kv.Value as Dictionary<string, object>;
                            if (m != null) res[kv.Key] = m;
                        }
                    }
                }
                catch { }
            }
            return res;
        }

        private static void SaveImportedMembers(Dictionary<string, Dictionary<string, object>> members)
        {
            var plain = new Dictionary<string, object>();
            foreach (var kv in members) plain[kv.Key] = kv.Value;
            WriteJsonAtomic(Path.Combine(_dataDir, "imported_members.json"), plain);
        }

        private static Dictionary<string, object> LoadWeeklyLedger()
        {
            string path = Path.Combine(_dataDir, "weekly_ledger.json");
            if (File.Exists(path))
            {
                try
                {
                    var d = Json.DeserializeObject(File.ReadAllText(path, Encoding.UTF8)) as Dictionary<string, object>;
                    if (d != null) return d;
                }
                catch { }
            }
            return new Dictionary<string, object>();
        }

        private static void SaveWeeklyLedger(Dictionary<string, object> ledger)
        {
            WriteJsonAtomic(Path.Combine(_dataDir, "weekly_ledger.json"), ledger);
        }

        private static void WriteJsonAtomic(string path, object obj)
        {
            try
            {
                lock (SyncLock)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    var localSer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
                    File.WriteAllText(tmp, localSer.Serialize(obj), new UTF8Encoding(false));
                    if (File.Exists(path)) File.Delete(path);
                    File.Move(tmp, path);
                }
            }
            catch (Exception ex) { Console.Error.WriteLine("[limit-share] write error (" + path + "): " + ex.Message); }
        }

        // =========================== MULTI-MEMBER ENGINE ===========================

        private class MemberRecord
        {
            public string Id;
            public string Name;
            public bool IsMe;
            public string Source; // "local", "gist", "folder", "code", "manual"
            public string FileName = "";
            public string Color;
            public double MonthUnits;
            public double GeminiMonthUnits;
            public double ThirdPartyMonthUnits;
            public double WeekUnits;
            public double GeminiWeekUnits;
            public double ThirdPartyWeekUnits;
            public double Window5hUnits;
            public double Gemini5hUnits;
            public double ThirdParty5hUnits;
            public int MonthCalls;
            public string LastSyncUtc = "";
            public bool IsFresh;
            public Dictionary<string, double> Daily = new Dictionary<string, double>();

            public double SharePercent;
            public double WeeklyPercent;
            public double MonthPercentOfTotal;
            public double MonthPercentOfShare;
            public double WeeklyPercentOfShare;
            public double TpWeeklyPercent;
            public double TpMonthPercentOfTotal;
            public double TpMonthPercentOfShare;
            public double TpWeeklyPercentOfShare;
        }

        private static Dictionary<string, object> BuildDashboardPayload(bool forceAgy, bool forceSync)
        {
            var settings = LoadSettings();
            DateTime nowUtc = DateTime.UtcNow;
            DateTime nowLocal = DateTime.Now;

            int cycleDay = (int)Clamp(ToDouble(settings["billingCycleDay"], 1), 1, 28);
            DateTime cycleStartLocal = nowLocal.Day >= cycleDay
                ? new DateTime(nowLocal.Year, nowLocal.Month, cycleDay, 0, 0, 0, DateTimeKind.Local)
                : new DateTime(nowLocal.Year, nowLocal.Month, cycleDay, 0, 0, 0, DateTimeKind.Local).AddMonths(-1);
            DateTime cycleEndLocal = cycleStartLocal.AddMonths(1);
            DateTime cycleStartUtc = cycleStartLocal.ToUniversalTime();
            DateTime cycleEndUtc = cycleEndLocal.ToUniversalTime();
            string cycleKey = cycleStartLocal.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            double daysInCycle = Math.Max(1.0, (cycleEndLocal - cycleStartLocal).TotalDays);
            double daysElapsed = Math.Max(0.1, (nowLocal - cycleStartLocal).TotalDays);
            int daysRemaining = Math.Max(0, (int)Math.Ceiling((cycleEndLocal - nowLocal).TotalDays));

            lock (SyncLock)
            {
            // 1. Live official agy CLI quota
            var agy = FetchAgyUsage(settings, forceAgy);

            DateTime gemWeekEndUtc = (agy.Available && agy.GeminiWeekly.ResetTimeUtc.HasValue && agy.GeminiWeekly.ResetTimeUtc.Value.Year > 2000)
                ? agy.GeminiWeekly.ResetTimeUtc.Value : nowUtc.AddMinutes(5);
            DateTime gemWeekStartUtc = (agy.Available && agy.GeminiWeekly.ResetTimeUtc.HasValue && agy.GeminiWeekly.ResetTimeUtc.Value.Year > 2000)
                ? gemWeekEndUtc.AddDays(-7) : nowUtc.AddDays(-7);

            DateTime tpWeekEndUtc = (agy.Available && agy.ThirdPartyWeekly.ResetTimeUtc.HasValue && agy.ThirdPartyWeekly.ResetTimeUtc.Value.Year > 2000)
                ? agy.ThirdPartyWeekly.ResetTimeUtc.Value : gemWeekEndUtc;
            DateTime tpWeekStartUtc = (agy.Available && agy.ThirdPartyWeekly.ResetTimeUtc.HasValue && agy.ThirdPartyWeekly.ResetTimeUtc.Value.Year > 2000)
                ? tpWeekEndUtc.AddDays(-7) : gemWeekStartUtc;

            DateTime gem5hEndUtc = (agy.Available && agy.Gemini5h.ResetTimeUtc.HasValue && agy.Gemini5h.ResetTimeUtc.Value.Year > 2000)
                ? agy.Gemini5h.ResetTimeUtc.Value : nowUtc.AddMinutes(5);
            DateTime gem5hStartUtc = (agy.Available && agy.Gemini5h.ResetTimeUtc.HasValue && agy.Gemini5h.ResetTimeUtc.Value.Year > 2000)
                ? gem5hEndUtc.AddHours(-5) : nowUtc.AddHours(-5);

            string activeWeekKey = (agy.Available && agy.GeminiWeekly.ResetTimeUtc.HasValue && agy.GeminiWeekly.ResetTimeUtc.Value.Year > 2000)
                ? agy.GeminiWeekly.ResetTimeUtc.Value.ToString("yyyy-MM-ddTHH", CultureInfo.InvariantCulture)
                : "rolling_" + nowUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            string activeTpWeekKey = (agy.Available && agy.ThirdPartyWeekly.ResetTimeUtc.HasValue && agy.ThirdPartyWeekly.ResetTimeUtc.Value.Year > 2000)
                ? agy.ThirdPartyWeekly.ResetTimeUtc.Value.ToString("yyyy-MM-ddTHH", CultureInfo.InvariantCulture)
                : activeWeekKey;

            // 2. Local transcript scan (separate exact windows for Gemini vs Claude/GPT!)
            var localUsage = ScanLocalTranscripts(cycleStartUtc, cycleEndUtc, gemWeekStartUtc, gemWeekEndUtc, tpWeekStartUtc, tpWeekEndUtc, gem5hStartUtc, gem5hEndUtc, nowUtc);

            string myId = Convert.ToString(settings["memberId"]);
            string myName = Convert.ToString(settings["memberName"]);
            string myFileName = "member_" + myId + ".json";
            int plannedCount = (int)Clamp(ToDouble(settings["plannedMemberCount"], 2), 1, 10);
            bool equalSplit = Convert.ToBoolean(settings["equalSplit"]);
            double customMyShare = Clamp(ToDouble(settings["mySharePercent"], 50), 5, 100);
            double weeklyBudget = Math.Max(500.0, ToDouble(settings["weeklyBudgetUnits"], 9500));
            double tpWeeklyBudget = Math.Max(200.0, ToDouble(settings["thirdPartyWeeklyBudgetUnits"], 5000));
            bool budgetCalibrated = Convert.ToBoolean(settings["budgetCalibrated"]);
            bool tpBudgetCalibrated = Convert.ToBoolean(settings["tpBudgetCalibrated"]);
            double warnPct = Clamp(ToDouble(settings["warnThresholdPercent"], 80), 50, 100);
            string syncFolder = Convert.ToString(settings["syncFolderPath"]).Trim();
            string gistId = Convert.ToString(settings["gistId"]).Trim();
            string gistToken = Convert.ToString(settings["gistToken"]).Trim();
            int gistInterval = (int)Clamp(ToDouble(settings["gistSyncIntervalMinutes"], 5), 1, 60);

            var mySnapshot = new Dictionary<string, object>
            {
                { "version", 3 },
                { "memberId", myId },
                { "memberName", myName },
                { "cycleKey", cycleKey },
                { "activeWeekKey", activeWeekKey },
                { "activeTpWeekKey", activeTpWeekKey },
                { "updatedAtUtc", nowUtc.ToString("o") },
                { "monthUnits", Math.Round(localUsage.MonthUnits, 2) },
                { "geminiMonthUnits", Math.Round(localUsage.GeminiMonthUnits, 2) },
                { "thirdPartyMonthUnits", Math.Round(localUsage.ThirdPartyMonthUnits, 2) },
                { "weekUnits", Math.Round(localUsage.WeekUnits, 2) },
                { "geminiWeekUnits", Math.Round(localUsage.GeminiWeekUnits, 2) },
                { "thirdPartyWeekUnits", Math.Round(localUsage.ThirdPartyWeekUnits, 2) },
                { "window5hUnits", Math.Round(localUsage.Window5hUnits, 2) },
                { "gemini5hUnits", Math.Round(localUsage.Gemini5hUnits, 2) },
                { "thirdParty5hUnits", Math.Round(localUsage.ThirdParty5hUnits, 2) },
                { "monthCalls", localUsage.MonthCalls },
                { "daily", localUsage.DailyUnits }
            };
            string mySnapshotJson = Json.Serialize(mySnapshot);
            string shareCode = "FQ3:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(mySnapshotJson));

            string fingerprint = string.Format(
                CultureInfo.InvariantCulture,
                "{0}|{1}|{2}|{3:F1}|{4:F1}|{5}",
                cycleKey, activeWeekKey, myName, localUsage.MonthUnits, localUsage.WeekUnits, localUsage.MonthCalls
            );

            // Build 1-click JOIN invite code when Gist is configured
            string joinCode = "";
            if (!string.IsNullOrEmpty(gistId) && !string.IsNullOrEmpty(gistToken))
            {
                var inviteObj = new Dictionary<string, object>
                {
                    { "v", 1 },
                    { "gistId", gistId },
                    { "gistToken", gistToken },
                    { "plannedMemberCount", plannedCount },
                    { "billingCycleDay", cycleDay },
                    { "weeklyBudgetUnits", Math.Round(weeklyBudget, 0) },
                    { "gistSyncIntervalMinutes", gistInterval }
                };
                joinCode = "JOIN:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(Json.Serialize(inviteObj)));
            }

            // 3. Collect ALL members (Me -> GitHub Gist -> Shared Folder -> Imported Codes/Manual)
            var memberOrder = new List<MemberRecord>();
            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var meRec = new MemberRecord
            {
                Id = myId, Name = myName, IsMe = true, Source = "local", FileName = myFileName,
                MonthUnits = localUsage.MonthUnits, GeminiMonthUnits = localUsage.GeminiMonthUnits,
                ThirdPartyMonthUnits = localUsage.ThirdPartyMonthUnits, WeekUnits = localUsage.WeekUnits,
                GeminiWeekUnits = localUsage.GeminiWeekUnits, ThirdPartyWeekUnits = localUsage.ThirdPartyWeekUnits,
                Window5hUnits = localUsage.Window5hUnits, Gemini5hUnits = localUsage.Gemini5hUnits,
                ThirdParty5hUnits = localUsage.ThirdParty5hUnits, MonthCalls = localUsage.MonthCalls,
                LastSyncUtc = nowUtc.ToString("o"), IsFresh = true,
                Daily = new Dictionary<string, double>(localUsage.DailyUnits)
            };
            memberOrder.Add(meRec);
            seenIds.Add(myId);

            string syncStatus = "off";
            string syncMessage = "Автономный режим (подключите GitHub Gist на вкладке «Синхронизация» — без доп. программ)";
            int liveSyncedPeers = 0;
            bool allPeersFresh = true;

            // 3A. GitHub Gist sync (preferred, zero extra programs!)
            if (!string.IsNullOrEmpty(gistId) && !string.IsNullOrEmpty(gistToken))
            {
                var gistFiles = SyncWithGitHubGist(gistId, gistToken, gistInterval, Convert.ToString(settings["proxyUrl"]), myFileName, mySnapshotJson, fingerprint, forceSync, nowUtc);
                if (gistFiles != null)
                {
                    var sortedKeys = new List<string>(gistFiles.Keys);
                    sortedKeys.Sort(StringComparer.OrdinalIgnoreCase);
                    foreach (string fname in sortedKeys)
                    {
                        if (string.Equals(fname, myFileName, StringComparison.OrdinalIgnoreCase)) continue;
                        var other = gistFiles[fname];
                        if (other == null) continue;
                        string otherId = other.ContainsKey("memberId") ? SanitizeId(Convert.ToString(other["memberId"])) : Path.GetFileNameWithoutExtension(fname);
                        if (string.IsNullOrEmpty(otherId) || !seenIds.Add(otherId)) continue;

                        var rec = ParseExternalMember(otherId, other, "gist", fname, cycleKey, activeWeekKey, activeTpWeekKey, nowUtc);
                        memberOrder.Add(rec);
                        liveSyncedPeers++;
                        if (!rec.IsFresh) allPeersFresh = false;
                    }
                }

                if (_lastGistSyncStatus == "error")
                {
                    syncStatus = "error";
                    syncMessage = _lastGistSyncMsg;
                    allPeersFresh = false;
                }
                else if (liveSyncedPeers > 0)
                {
                    syncStatus = "connected";
                    syncMessage = _lastGistSyncMsg + " (" + (liveSyncedPeers + 1) + " ПК)";
                }
                else
                {
                    syncStatus = "waiting";
                    syncMessage = "GitHub Gist подключён! Отправьте код JOIN другим участникам — они появятся автоматически.";
                    allPeersFresh = false;
                }
            }
            // 3B. Optional Shared Folder sync (Google Drive / OneDrive / LAN SMB)
            else if (!string.IsNullOrEmpty(syncFolder))
            {
                if (Directory.Exists(syncFolder))
                {
                    try
                    {
                        string myFile = Path.Combine(syncFolder, myFileName);
                        WriteJsonAtomic(myFile, mySnapshot);
                        string[] files = Directory.GetFiles(syncFolder, "member_*.json");
                        Array.Sort(files, StringComparer.OrdinalIgnoreCase);
                        foreach (string f in files)
                        {
                            if (string.Equals(Path.GetFullPath(f), Path.GetFullPath(myFile), StringComparison.OrdinalIgnoreCase)) continue;
                            try
                            {
                                var other = Json.DeserializeObject(File.ReadAllText(f, Encoding.UTF8)) as Dictionary<string, object>;
                                if (other == null) continue;
                                string otherId = other.ContainsKey("memberId") ? SanitizeId(Convert.ToString(other["memberId"])) : Path.GetFileNameWithoutExtension(f);
                                if (string.IsNullOrEmpty(otherId) || !seenIds.Add(otherId)) continue;

                                var rec = ParseExternalMember(otherId, other, "folder", Path.GetFileName(f), cycleKey, activeWeekKey, activeTpWeekKey, nowUtc);
                                memberOrder.Add(rec);
                                liveSyncedPeers++;
                                if (!rec.IsFresh) allPeersFresh = false;
                            }
                            catch { }
                        }

                        if (liveSyncedPeers > 0)
                        {
                            syncStatus = "connected";
                            syncMessage = "Общая папка активна (" + (liveSyncedPeers + 1) + " ПК) · без дублирования";
                        }
                        else
                        {
                            syncStatus = "waiting";
                            syncMessage = "Ваш файл записан в папку. Ждём другие ПК…";
                            allPeersFresh = false;
                        }
                    }
                    catch (Exception ex) { syncStatus = "error"; syncMessage = "Ошибка папки: " + ex.Message; allPeersFresh = false; }
                }
                else { syncStatus = "error"; syncMessage = "Папка не найдена: " + syncFolder; allPeersFresh = false; }
            }
            else
            {
                allPeersFresh = false;
            }

            // 3C. Merge code-imported and manually-added members
            var importedDict = LoadImportedMembers();
            int importedCount = 0;
            foreach (var kv in importedDict)
            {
                if (!seenIds.Add(kv.Key)) continue;
                string src = kv.Value.ContainsKey("source") ? Convert.ToString(kv.Value["source"]) : "code";
                var rec = ParseExternalMember(kv.Key, kv.Value, src, "", cycleKey, activeWeekKey, activeTpWeekKey, nowUtc);
                memberOrder.Add(rec);
                if (src == "code") importedCount++;
            }
            if (syncStatus == "off" && importedCount > 0)
            {
                syncStatus = "imported";
                syncMessage = "Загружены данные по кодам FQ3 (" + importedCount + " участн.)";
            }

            for (int i = 0; i < memberOrder.Count; i++) memberOrder[i].Color = MemberPalette[i % MemberPalette.Length];

            int effectiveCount = Math.Max(plannedCount, memberOrder.Count);
            double equalSharePct = Math.Round(100.0 / effectiveCount, 1);

            foreach (var m in memberOrder)
            {
                if (equalSplit) m.SharePercent = equalSharePct;
                else if (m.IsMe) m.SharePercent = Math.Round(customMyShare, 1);
                else m.SharePercent = Math.Round(Math.Max(1.0, 100.0 - customMyShare) / Math.Max(1, effectiveCount - 1), 1);
            }

            // 4. N-MEMBER CONCURRENCY-SAFE ZERO-DOUBLE-COUNTING ATTRIBUTION
            double googleGeminiWeekUsedPct = agy.Available && agy.GeminiWeekly.Present ? agy.GeminiWeekly.UsedPercent : -1;
            double totalKnownGemWk = 0;
            foreach (var m in memberOrder) totalKnownGemWk += m.GeminiWeekUnits;

            if (googleGeminiWeekUsedPct >= 2.0 && totalKnownGemWk > 50.0)
            {
                bool allActiveKnown = (syncStatus == "connected" && allPeersFresh && memberOrder.Count >= plannedCount);
                if (allActiveKnown || (!budgetCalibrated && syncStatus != "connected"))
                {
                    double inferred = totalKnownGemWk / (googleGeminiWeekUsedPct / 100.0);
                    if (inferred >= 1000 && inferred <= 500000)
                    {
                        weeklyBudget = budgetCalibrated ? Math.Round((weeklyBudget * 0.7) + (inferred * 0.3)) : Math.Round(inferred);
                        settings["weeklyBudgetUnits"] = weeklyBudget;
                        settings["budgetCalibrated"] = true;
                        SaveSettings(settings);
                    }
                }
            }

            double monthlyBudget = Math.Round(weeklyBudget * 4.33);
            double tpMonthlyBudget = Math.Round(tpWeeklyBudget * 4.33);

            // Auto-calibrate Claude & GPT (3p) weekly budget ONLY when all peers are fresh & plausible
            double googleTpWeekUsedPct = agy.Available && agy.ThirdPartyWeekly.Present ? agy.ThirdPartyWeekly.UsedPercent : -1;
            double totalKnownTpWk = 0;
            foreach (var m in memberOrder) totalKnownTpWk += m.ThirdPartyWeekUnits;
            if (googleTpWeekUsedPct >= 2.0 && totalKnownTpWk > 100.0)
            {
                bool allActiveKnownTp = (syncStatus == "connected" && allPeersFresh && memberOrder.Count >= plannedCount);
                if (allActiveKnownTp || (!tpBudgetCalibrated && syncStatus != "connected" && plannedCount == 1))
                {
                    double inferredTp = totalKnownTpWk / (googleTpWeekUsedPct / 100.0);
                    if (inferredTp >= 500 && inferredTp <= 500000)
                    {
                        tpWeeklyBudget = tpBudgetCalibrated ? Math.Round((tpWeeklyBudget * 0.7) + (inferredTp * 0.3)) : Math.Round(inferredTp);
                        tpMonthlyBudget = Math.Round(tpWeeklyBudget * 4.33);
                        settings["thirdPartyWeeklyBudgetUnits"] = tpWeeklyBudget;
                        settings["tpBudgetCalibrated"] = true;
                        SaveSettings(settings);
                    }
                }
            }

            // Concurrency-safe zero-double-counting attribution for Claude & GPT (3p) pool:
            // CRITICAL GUARD: only stretch to 100% of Google's usage if ALL peers are fresh AND totalKnownTpWk is plausible!
            // Otherwise, cap each member to their own calibrated local QU and put the unexplained remainder in Residual!
            double tpResidualWeeklyPct = 0;
            double tpCombinedWeeklyPct = 0;
            if (googleTpWeekUsedPct >= 0)
            {
                tpCombinedWeeklyPct = googleTpWeekUsedPct;
                double expectedTpQu = (googleTpWeekUsedPct / 100.0) * tpWeeklyBudget;
                bool tpPlausible = totalKnownTpWk > 0.1 && (totalKnownTpWk >= expectedTpQu * 0.35);
                bool fullFamilySyncedTp = (syncStatus == "connected" && allPeersFresh && liveSyncedPeers + 1 >= plannedCount && tpPlausible);
                if (fullFamilySyncedTp)
                {
                    foreach (var m in memberOrder) m.TpWeeklyPercent = googleTpWeekUsedPct * (m.ThirdPartyWeekUnits / totalKnownTpWk);
                }
                else
                {
                    double estTpSum = 0;
                    foreach (var m in memberOrder) estTpSum += (m.ThirdPartyWeekUnits / tpWeeklyBudget) * 100.0;
                    double tpScale = (estTpSum > googleTpWeekUsedPct && estTpSum > 0.001) ? (googleTpWeekUsedPct / estTpSum) : 1.0;
                    double assignedTp = 0;
                    foreach (var m in memberOrder)
                    {
                        m.TpWeeklyPercent = ((m.ThirdPartyWeekUnits / tpWeeklyBudget) * 100.0) * tpScale;
                        assignedTp += m.TpWeeklyPercent;
                    }
                    tpResidualWeeklyPct = Math.Max(0.0, googleTpWeekUsedPct - assignedTp);
                }
            }
            else
            {
                foreach (var m in memberOrder) { m.TpWeeklyPercent = (m.ThirdPartyWeekUnits / tpWeeklyBudget) * 100.0; tpCombinedWeeklyPct += m.TpWeeklyPercent; }
            }

            double tpKnownMonthSum = 0;
            foreach (var m in memberOrder)
            {
                m.TpMonthPercentOfTotal = (m.ThirdPartyMonthUnits / tpMonthlyBudget) * 100.0;
                double minTpMo = m.TpWeeklyPercent / 4.33;
                if (m.TpMonthPercentOfTotal < minTpMo && daysElapsed <= 7.5) m.TpMonthPercentOfTotal = minTpMo;
                m.TpMonthPercentOfShare = m.SharePercent > 0 ? (m.TpMonthPercentOfTotal / m.SharePercent) * 100.0 : 0;
                m.TpWeeklyPercentOfShare = m.SharePercent > 0 ? (m.TpWeeklyPercent / m.SharePercent) * 100.0 : 0;
                tpKnownMonthSum += m.TpMonthPercentOfTotal;
            }
            double tpResidualMonthPct = tpResidualWeeklyPct / 4.33;
            double tpCombinedMonthPct = tpKnownMonthSum + tpResidualMonthPct;
            double tpOthersMonthPct = Math.Max(0, tpCombinedMonthPct - meRec.TpMonthPercentOfTotal);
            double tpOthersWeeklyPct = Math.Max(0, tpCombinedWeeklyPct - meRec.TpWeeklyPercent);
            double residualWeeklyPct = 0;
            double combinedWeeklyPct;
            string attributionMode;

            if (googleGeminiWeekUsedPct >= 0)
            {
                combinedWeeklyPct = googleGeminiWeekUsedPct;
                double expectedGemQu = (googleGeminiWeekUsedPct / 100.0) * weeklyBudget;
                bool gemPlausible = totalKnownGemWk > 0.1 && (totalKnownGemWk >= expectedGemQu * 0.35);
                bool fullFamilySynced = (syncStatus == "connected" && allPeersFresh && liveSyncedPeers + 1 >= plannedCount && gemPlausible);
                if (fullFamilySynced)
                {
                    foreach (var m in memberOrder) m.WeeklyPercent = googleGeminiWeekUsedPct * (m.GeminiWeekUnits / totalKnownGemWk);
                    residualWeeklyPct = 0;
                    attributionMode = "exact_synced_agy";
                }
                else
                {
                    double estSum = 0;
                    foreach (var m in memberOrder) estSum += (m.GeminiWeekUnits / weeklyBudget) * 100.0;
                    double capScale = (estSum > googleGeminiWeekUsedPct && estSum > 0.001) ? (googleGeminiWeekUsedPct / estSum) : 1.0;
                    double assignedSum = 0;
                    foreach (var m in memberOrder)
                    {
                        m.WeeklyPercent = ((m.GeminiWeekUnits / weeklyBudget) * 100.0) * capScale;
                        assignedSum += m.WeeklyPercent;
                    }
                    residualWeeklyPct = Math.Max(0.0, googleGeminiWeekUsedPct - assignedSum);
                    attributionMode = "hybrid_agy_residual";
                }
            }
            else
            {
                combinedWeeklyPct = 0;
                foreach (var m in memberOrder) { m.WeeklyPercent = (m.GeminiWeekUnits / weeklyBudget) * 100.0; combinedWeeklyPct += m.WeeklyPercent; }
                attributionMode = "local_logs_only";
            }

            var ledger = LoadWeeklyLedger();
            var cycleWeeks = ledger.ContainsKey(cycleKey) ? ledger[cycleKey] as Dictionary<string, object> : null;
            if (cycleWeeks == null) { cycleWeeks = new Dictionary<string, object>(); ledger[cycleKey] = cycleWeeks; }
            cycleWeeks[activeWeekKey] = new Dictionary<string, object>
            {
                { "updatedAtUtc", nowUtc.ToString("o") },
                { "residualWeeklyPct", Math.Round(residualWeeklyPct, 2) },
                { "combinedWeeklyPct", Math.Round(combinedWeeklyPct, 2) }
            };
            SaveWeeklyLedger(ledger);

            double knownMonthSumPct = 0;
            foreach (var m in memberOrder)
            {
                m.MonthPercentOfTotal = (m.GeminiMonthUnits / monthlyBudget) * 100.0;
                double minFromWeek = m.WeeklyPercent / 4.33;
                if (m.MonthPercentOfTotal < minFromWeek && daysElapsed <= 7.5) m.MonthPercentOfTotal = minFromWeek;
                m.MonthPercentOfShare = m.SharePercent > 0 ? (m.MonthPercentOfTotal / m.SharePercent) * 100.0 : 0;
                m.WeeklyPercentOfShare = m.SharePercent > 0 ? (m.WeeklyPercent / m.SharePercent) * 100.0 : 0;
                knownMonthSumPct += m.MonthPercentOfTotal;
            }

            double sumResidualWeeks = 0;
            foreach (var kv in cycleWeeks)
            {
                var wkEntry = kv.Value as Dictionary<string, object>;
                if (wkEntry != null) sumResidualWeeks += ToDouble(wkEntry.ContainsKey("residualWeeklyPct") ? wkEntry["residualWeeklyPct"] : null, 0);
            }
            double residualMonthPct = sumResidualWeeks / 4.33;
            double combinedMonthPct = knownMonthSumPct + residualMonthPct;
            double othersMonthPct = Math.Max(0, combinedMonthPct - meRec.MonthPercentOfTotal);
            double othersWeeklyPct = Math.Max(0, combinedWeeklyPct - meRec.WeeklyPercent);

            double myRemainingPctOfTotal = Math.Max(0, meRec.SharePercent - meRec.MonthPercentOfTotal);
            double myRemainingUnits = Math.Max(0, (myRemainingPctOfTotal / 100.0) * monthlyBudget);
            double projectedMyPctOfTotal = (meRec.MonthPercentOfTotal / Math.Max(1.0, daysElapsed)) * daysInCycle;

            string statusLevel = "ok";
            string statusText = "В пределах вашей доли " + meRec.SharePercent.ToString("F1", CultureInfo.InvariantCulture) + "% (1 из " + effectiveCount + ")";
            if (meRec.MonthPercentOfShare >= 100.0) { statusLevel = "danger"; statusText = "Месячная доля (" + meRec.SharePercent.ToString("F1", CultureInfo.InvariantCulture) + "%) исчерпана!"; }
            else if (meRec.WeeklyPercentOfShare >= 100.0) { statusLevel = "danger"; statusText = "Недельная доля (" + meRec.SharePercent.ToString("F1", CultureInfo.InvariantCulture) + "%) исчерпана!"; }
            else if (meRec.MonthPercentOfShare >= warnPct || meRec.WeeklyPercentOfShare >= warnPct) { statusLevel = "warning"; statusText = "Близко к границе вашей доли (" + meRec.SharePercent.ToString("F1", CultureInfo.InvariantCulture) + "%)"; }

            var membersOut = new List<Dictionary<string, object>>();
            foreach (var m in memberOrder)
            {
                membersOut.Add(new Dictionary<string, object>
                {
                    { "id", m.Id }, { "name", m.Name }, { "isMe", m.IsMe }, { "source", m.Source },
                    { "fileName", m.FileName }, { "color", m.Color },
                    { "sharePercent", Math.Round(m.SharePercent, 1) },
                    { "monthPercentOfTotal", Math.Round(m.MonthPercentOfTotal, 2) },
                    { "monthPercentOfShare", Math.Round(m.MonthPercentOfShare, 1) },
                    { "weeklyPercent", Math.Round(m.WeeklyPercent, 2) },
                    { "weeklyPercentOfShare", Math.Round(m.WeeklyPercentOfShare, 1) },
                    { "tpMonthPercentOfTotal", Math.Round(m.TpMonthPercentOfTotal, 2) },
                    { "tpMonthPercentOfShare", Math.Round(m.TpMonthPercentOfShare, 1) },
                    { "tpWeeklyPercent", Math.Round(m.TpWeeklyPercent, 2) },
                    { "tpWeeklyPercentOfShare", Math.Round(m.TpWeeklyPercentOfShare, 1) },
                    { "monthUnits", Math.Round(m.MonthUnits, 1) },
                    { "geminiMonthUnits", Math.Round(m.GeminiMonthUnits, 1) },
                    { "weekUnits", Math.Round(m.WeekUnits, 1) },
                    { "geminiWeekUnits", Math.Round(m.GeminiWeekUnits, 1) },
                    { "window5hUnits", Math.Round(m.Window5hUnits, 1) },
                    { "monthCalls", m.MonthCalls },
                    { "lastSyncUtc", m.LastSyncUtc },
                    { "isFresh", m.IsFresh },
                    { "canRemove", !m.IsMe && (m.Source == "code" || m.Source == "manual" || (m.Source == "gist" && Convert.ToBoolean(settings["isHost"]))) }
                });
            }

            var dailySeries = new List<Dictionary<string, object>>();
            DateTime chartStart = nowLocal.Date.AddDays(-13);
            if (chartStart < cycleStartLocal.Date) chartStart = cycleStartLocal.Date;
            for (DateTime d = chartStart; d <= nowLocal.Date; d = d.AddDays(1))
            {
                string key = d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                var segs = new List<Dictionary<string, object>>();
                double dayTotal = 0;
                foreach (var m in memberOrder)
                {
                    double val = m.Daily.ContainsKey(key) ? Math.Round(m.Daily[key], 1) : 0;
                    dayTotal += val;
                    segs.Add(new Dictionary<string, object> { { "id", m.Id }, { "name", m.Name }, { "color", m.Color }, { "units", val } });
                }
                dailySeries.Add(new Dictionary<string, object> { { "date", key }, { "label", d.ToString("dd.MM", CultureInfo.InvariantCulture) }, { "totalUnits", Math.Round(dayTotal, 1) }, { "segments", segs } });
            }

            // Compute exact 5-hour share attribution (Gemini + Claude/GPT) using live agy 5h remaining
            double gem5hBudget = Math.Max(300.0, Math.Round(weeklyBudget * 0.30));
            double tp5hBudget = Math.Max(150.0, Math.Round(tpWeeklyBudget * 0.30));
            double totalKnownGem5h = 0, totalKnownTp5h = 0;
            foreach (var m in memberOrder) { totalKnownGem5h += m.Gemini5hUnits; totalKnownTp5h += m.ThirdParty5hUnits; }

            double myGem5hPctOfTotal;
            double googleGem5hUsed = agy.Available && agy.Gemini5h.Present ? agy.Gemini5h.UsedPercent : -1;
            if (googleGem5hUsed >= 0)
            {
                bool fullSynced5h = (syncStatus == "connected" && allPeersFresh && liveSyncedPeers + 1 >= plannedCount && totalKnownGem5h > 0.1);
                if (fullSynced5h)
                {
                    myGem5hPctOfTotal = googleGem5hUsed * (meRec.Gemini5hUnits / totalKnownGem5h);
                }
                else if (plannedCount == 1 || (syncStatus != "connected" && meRec.Gemini5hUnits > 0.1 && memberOrder.Count == 1))
                {
                    // Solo user or only PC with activity: exact Google 5h % capped if calibrated estimate is smaller
                    myGem5hPctOfTotal = plannedCount == 1 ? googleGem5hUsed : Math.Min(googleGem5hUsed, (meRec.Gemini5hUnits / gem5hBudget) * 100.0);
                    if (plannedCount > 1 && meRec.Gemini5hUnits > 0.1 && myGem5hPctOfTotal < googleGem5hUsed * 0.5 && residualWeeklyPct < 0.2)
                        myGem5hPctOfTotal = googleGem5hUsed;
                }
                else
                {
                    myGem5hPctOfTotal = Math.Min(googleGem5hUsed, (meRec.Gemini5hUnits / gem5hBudget) * 100.0);
                }
            }
            else
            {
                myGem5hPctOfTotal = (meRec.Gemini5hUnits / gem5hBudget) * 100.0;
            }

            double myTp5hPctOfTotal;
            double googleTp5hUsed = agy.Available && agy.ThirdParty5h.Present ? agy.ThirdParty5h.UsedPercent : -1;
            if (googleTp5hUsed >= 0)
            {
                bool fullSyncedTp5h = (syncStatus == "connected" && allPeersFresh && liveSyncedPeers + 1 >= plannedCount && totalKnownTp5h > 0.1);
                if (fullSyncedTp5h)
                    myTp5hPctOfTotal = googleTp5hUsed * (meRec.ThirdParty5hUnits / totalKnownTp5h);
                else if (plannedCount == 1)
                    myTp5hPctOfTotal = googleTp5hUsed;
                else
                    myTp5hPctOfTotal = Math.Min(googleTp5hUsed, (meRec.ThirdParty5hUnits / tp5hBudget) * 100.0);
            }
            else
            {
                myTp5hPctOfTotal = (meRec.ThirdParty5hUnits / tp5hBudget) * 100.0;
            }

            double myGem5hPctOfShare = meRec.SharePercent > 0 ? (myGem5hPctOfTotal / meRec.SharePercent) * 100.0 : 0;
            double myTp5hPctOfShare = meRec.SharePercent > 0 ? (myTp5hPctOfTotal / meRec.SharePercent) * 100.0 : 0;

            var modelsByWindow = new Dictionary<string, object>
            {
                { "5h", BuildWindowModelsPayload(localUsage.Models5h, localUsage.Gemini5hUnits, localUsage.ThirdParty5hUnits, myGem5hPctOfShare, myTp5hPctOfShare, myGem5hPctOfTotal, myTp5hPctOfTotal) },
                { "week", BuildWindowModelsPayload(localUsage.ModelsWeek, localUsage.GeminiWeekUnits, localUsage.ThirdPartyWeekUnits, meRec.WeeklyPercentOfShare, meRec.TpWeeklyPercentOfShare, meRec.WeeklyPercent, meRec.TpWeeklyPercent) },
                { "month", BuildWindowModelsPayload(localUsage.Models, localUsage.GeminiMonthUnits, localUsage.ThirdPartyMonthUnits, meRec.MonthPercentOfShare, meRec.TpMonthPercentOfShare, meRec.MonthPercentOfTotal, meRec.TpMonthPercentOfTotal) }
            };

            var modelBreakdown = ((Dictionary<string, object>)modelsByWindow["month"])["items"];

            // Sanitize settings returned to UI (mask gistToken)
            var safeSettings = new Dictionary<string, object>(settings);
            safeSettings["hasGistToken"] = !string.IsNullOrEmpty(gistToken);
            safeSettings["gistToken"] = !string.IsNullOrEmpty(gistToken) ? "••••••••" : "";

            return new Dictionary<string, object>
            {
                { "generatedAtUtc", nowUtc.ToString("o") },
                { "generatedAtLocal", nowLocal.ToString("dd.MM.yyyy HH:mm:ss", CultureInfo.InvariantCulture) },
                { "agy", new Dictionary<string, object>
                    {
                        { "available", agy.Available }, { "binaryPath", agy.BinaryPath }, { "error", agy.Error },
                        { "fetchedAtLocal", agy.FetchedAtUtc.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture) },
                        { "geminiWeekly", agy.GeminiWeekly.ToDict(nowUtc) }, { "gemini5h", agy.Gemini5h.ToDict(nowUtc) },
                        { "thirdPartyWeekly", agy.ThirdPartyWeekly.ToDict(nowUtc) }, { "thirdParty5h", agy.ThirdParty5h.ToDict(nowUtc) }
                    }
                },
                { "summary", new Dictionary<string, object>
                    {
                        { "cycleKey", cycleKey },
                        { "cycleLabel", cycleStartLocal.ToString("dd.MM", CultureInfo.InvariantCulture) + " – " + cycleEndLocal.AddDays(-1).ToString("dd.MM.yyyy", CultureInfo.InvariantCulture) },
                        { "daysElapsed", Math.Round(daysElapsed, 1) }, { "daysInCycle", (int)Math.Round(daysInCycle) }, { "daysRemaining", daysRemaining },
                        { "plannedMemberCount", plannedCount }, { "effectiveMemberCount", effectiveCount }, { "equalSplit", equalSplit },
                        { "weeklyBudgetUnits", Math.Round(weeklyBudget, 0) }, { "monthlyBudgetUnits", Math.Round(monthlyBudget, 0) },
                        { "mySharePercent", Math.Round(meRec.SharePercent, 1) },
                        { "myPercentOfTotal", Math.Round(meRec.MonthPercentOfTotal, 2) },
                        { "myPercentOfShare", Math.Round(meRec.MonthPercentOfShare, 1) },
                        { "myWeeklyPercent", Math.Round(meRec.WeeklyPercent, 2) },
                        { "myWeeklyPctOfShare", Math.Round(meRec.WeeklyPercentOfShare, 1) },
                        { "othersMonthPercent", Math.Round(othersMonthPct, 2) },
                        { "othersWeeklyPercent", Math.Round(othersWeeklyPct, 2) },
                        { "residualMonthPercent", Math.Round(residualMonthPct, 2) },
                        { "residualWeeklyPercent", Math.Round(residualWeeklyPct, 2) },
                        { "combinedPercentOfTotal", Math.Round(combinedMonthPct, 2) },
                        { "combinedWeeklyPercent", Math.Round(combinedWeeklyPct, 2) },
                        { "tpMyMonthPercent", Math.Round(meRec.TpMonthPercentOfTotal, 2) },
                        { "tpMyWeeklyPercent", Math.Round(meRec.TpWeeklyPercent, 2) },
                        { "tpOthersMonthPercent", Math.Round(tpOthersMonthPct, 2) },
                        { "tpOthersWeeklyPercent", Math.Round(tpOthersWeeklyPct, 2) },
                        { "tpResidualMonthPercent", Math.Round(tpResidualMonthPct, 2) },
                        { "tpResidualWeeklyPercent", Math.Round(tpResidualWeeklyPct, 2) },
                        { "tpCombinedMonthPercent", Math.Round(tpCombinedMonthPct, 2) },
                        { "tpCombinedWeeklyPercent", Math.Round(tpCombinedWeeklyPct, 2) },
                        { "myRemainingUnits", Math.Round(myRemainingUnits, 0) },
                        { "myRemainingPctOfTotal", Math.Round(myRemainingPctOfTotal, 1) },
                        { "projectedMyPctOfTotal", Math.Round(projectedMyPctOfTotal, 1) },
                        { "attributionMode", attributionMode }, { "statusLevel", statusLevel }, { "statusText", statusText }
                    }
                },
                { "members", membersOut },
                { "meTokens", new Dictionary<string, object>
                    {
                        { "inputTokens", localUsage.MonthInputTokens },
                        { "cacheReadTokens", localUsage.MonthCacheReadTokens },
                        { "outputTokens", localUsage.MonthOutputTokens },
                        { "conversationsScanned", localUsage.ConversationsScanned }
                    }
                },
                { "sync", new Dictionary<string, object>
                    {
                        { "status", syncStatus },
                        { "mode", !string.IsNullOrEmpty(gistId) && !string.IsNullOrEmpty(gistToken) ? "gist" : (!string.IsNullOrEmpty(syncFolder) ? "folder" : "none") },
                        { "message", syncMessage },
                        { "folderPath", syncFolder },
                        { "gistId", gistId },
                        { "gistConfigured", !string.IsNullOrEmpty(gistId) && !string.IsNullOrEmpty(gistToken) },
                        { "gistIntervalMinutes", gistInterval },
                        { "shareCode", shareCode },
                        { "joinCode", joinCode },
                        { "myFileName", myFileName },
                        { "mySnapshotJson", mySnapshotJson }
                    }
                },
                { "dailySeries", dailySeries },
                { "models", modelBreakdown },
                { "modelsByWindow", modelsByWindow },
                { "settings", safeSettings }
            };
            } // end lock (SyncLock)
        }

        private static MemberRecord ParseExternalMember(string id, Dictionary<string, object> raw, string source, string fileName, string cycleKey, string activeWeekKey, string activeTpWeekKey, DateTime nowUtc)
        {
            string mName = raw.ContainsKey("memberName") ? Convert.ToString(raw["memberName"]) : id;
            if (string.IsNullOrEmpty(mName)) mName = id;
            string rCycle = raw.ContainsKey("cycleKey") ? Convert.ToString(raw["cycleKey"]) : "";
            string rWeek = raw.ContainsKey("activeWeekKey") ? Convert.ToString(raw["activeWeekKey"]) : "";
            string rTpWeek = raw.ContainsKey("activeTpWeekKey") ? Convert.ToString(raw["activeTpWeekKey"]) : rWeek;
            string rUpd = raw.ContainsKey("updatedAtUtc") ? Convert.ToString(raw["updatedAtUtc"]) : "";

            bool sameCycle = string.IsNullOrEmpty(rCycle) || string.Equals(rCycle, cycleKey, StringComparison.Ordinal);
            bool sameWeek = sameCycle && (string.IsNullOrEmpty(rWeek) || string.Equals(rWeek, activeWeekKey, StringComparison.Ordinal));
            bool sameTpWeek = sameCycle && (string.IsNullOrEmpty(rTpWeek) || string.Equals(rTpWeek, activeTpWeekKey, StringComparison.Ordinal));

            DateTime updDt;
            bool hasUpdDt = DateTime.TryParse(rUpd, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out updDt);
            bool within5h = !hasUpdDt || (nowUtc - updDt).TotalHours <= 5.0;

            var rec = new MemberRecord { Id = id, Name = mName, IsMe = false, Source = source, FileName = fileName, LastSyncUtc = rUpd };
            if (sameCycle)
            {
                rec.MonthUnits = ToDouble(raw.ContainsKey("monthUnits") ? raw["monthUnits"] : null, 0);
                rec.GeminiMonthUnits = raw.ContainsKey("geminiMonthUnits") ? ToDouble(raw["geminiMonthUnits"], rec.MonthUnits) : rec.MonthUnits;
                rec.ThirdPartyMonthUnits = ToDouble(raw.ContainsKey("thirdPartyMonthUnits") ? raw["thirdPartyMonthUnits"] : null, 0);
                rec.MonthCalls = (int)ToDouble(raw.ContainsKey("monthCalls") ? raw["monthCalls"] : null, 0);
                MergeDailyDict(rec.Daily, raw.ContainsKey("daily") ? raw["daily"] as Dictionary<string, object> : null);
            }
            if (sameWeek)
            {
                rec.WeekUnits = ToDouble(raw.ContainsKey("weekUnits") ? raw["weekUnits"] : null, 0);
                rec.GeminiWeekUnits = raw.ContainsKey("geminiWeekUnits") ? ToDouble(raw["geminiWeekUnits"], rec.WeekUnits) : rec.WeekUnits;
            }
            if (sameTpWeek)
            {
                rec.ThirdPartyWeekUnits = ToDouble(raw.ContainsKey("thirdPartyWeekUnits") ? raw["thirdPartyWeekUnits"] : null, 0);
            }
            if (sameWeek && within5h)
            {
                rec.Window5hUnits = ToDouble(raw.ContainsKey("window5hUnits") ? raw["window5hUnits"] : null, 0);
                rec.Gemini5hUnits = raw.ContainsKey("gemini5hUnits") ? ToDouble(raw["gemini5hUnits"], rec.Window5hUnits) : rec.Window5hUnits;
            }
            if (sameTpWeek && within5h)
            {
                rec.ThirdParty5hUnits = ToDouble(raw.ContainsKey("thirdParty5hUnits") ? raw["thirdParty5hUnits"] : null, 0);
            }

            if (hasUpdDt && (nowUtc - updDt).TotalMinutes <= 20)
            {
                rec.IsFresh = true;
            }
            return rec;
        }

        private static Dictionary<string, object> BuildWindowModelsPayload(
            Dictionary<string, ModelStat> modelMap,
            double gemTotalQu, double tpTotalQu,
            double gemPctOfShare, double tpPctOfShare,
            double gemPctOfTotal, double tpPctOfTotal)
        {
            double allQu = gemTotalQu + tpTotalQu;
            var items = new List<Dictionary<string, object>>();
            double sumPctOfShare = 0;
            double sumPctOfTotal = 0;
            int totalCalls = 0;

            foreach (var kv in modelMap)
            {
                bool isTp = kv.Value.Pool == "3p";
                double poolQu = isTp ? tpTotalQu : gemTotalQu;
                double fracInPool = poolQu > 0.001 ? (kv.Value.Units / poolQu) : 0;
                double pctOfShare = fracInPool * (isTp ? tpPctOfShare : gemPctOfShare);
                double pctOfTotal = fracInPool * (isTp ? tpPctOfTotal : gemPctOfTotal);
                sumPctOfShare += pctOfShare;
                sumPctOfTotal += pctOfTotal;
                totalCalls += kv.Value.Calls;

                items.Add(new Dictionary<string, object>
                {
                    { "model", kv.Key },
                    { "pool", kv.Value.Pool },
                    { "calls", kv.Value.Calls },
                    { "units", Math.Round(kv.Value.Units, 1) },
                    { "shareOfMyMonth", allQu > 0.01 ? Math.Round((kv.Value.Units / allQu) * 100.0, 1) : 0 },
                    { "pctOfMyShare", Math.Round(pctOfShare, 2) },
                    { "pctOfTotalLimit", Math.Round(pctOfTotal, 2) },
                    { "weight", kv.Value.Weight }
                });
            }
            items.Sort((a, b) => ToDouble(b["pctOfMyShare"], 0).CompareTo(ToDouble(a["pctOfMyShare"], 0)));

            return new Dictionary<string, object>
            {
                { "totalUnits", Math.Round(allQu, 1) },
                { "totalCalls", totalCalls },
                { "usedPctOfMyShare", Math.Round(sumPctOfShare, 1) },
                { "remainingPctOfMyShare", Math.Round(Math.Max(0, 100.0 - sumPctOfShare), 1) },
                { "usedPctOfTotalLimit", Math.Round(sumPctOfTotal, 1) },
                { "items", items }
            };
        }

        // =========================== TRANSCRIPT SCANNER ===========================

        private class ModelStat { public string Pool; public int Calls; public double Units; public double Weight; }

        private class UsageAccumulator
        {
            public double MonthUnits, GeminiMonthUnits, ThirdPartyMonthUnits, WeekUnits, GeminiWeekUnits, ThirdPartyWeekUnits, Window5hUnits, Gemini5hUnits, ThirdParty5hUnits;
            public int MonthCalls, WeekCalls, Window5hCalls, ConversationsScanned;
            public long MonthInputTokens, MonthCacheReadTokens, MonthOutputTokens;
            public Dictionary<string, double> DailyUnits = new Dictionary<string, double>();
            public Dictionary<string, ModelStat> Models = new Dictionary<string, ModelStat>();
            public Dictionary<string, ModelStat> ModelsWeek = new Dictionary<string, ModelStat>();
            public Dictionary<string, ModelStat> Models5h = new Dictionary<string, ModelStat>();
        }

        private static List<TranscriptStep> ReadTranscriptStepsCached(string convId, string logFile)
        {
            var fi = new FileInfo(logFile);
            long len = fi.Length;
            long mtime = fi.LastWriteTimeUtc.Ticks;

            CachedTranscriptFile cached;
            if (TranscriptCache.TryGetValue(logFile, out cached) && cached.Length == len && cached.LastWriteTicks == mtime)
            {
                return cached.Steps;
            }

            var steps = new List<TranscriptStep>();
            var seenSteps = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                using (var fs = new FileStream(logFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var sr = new StreamReader(fs, Encoding.UTF8))
                {
                    string line; int lineNo = 0;
                    while ((line = sr.ReadLine()) != null)
                    {
                        lineNo++;
                        if (line.IndexOf("\"PLANNER_RESPONSE\"", StringComparison.Ordinal) < 0) continue;

                        var mIn = RxInTok.Match(line);
                        var mCache = RxCacheTok.Match(line);
                        var mOut = RxOutTok.Match(line);
                        long inTok = mIn.Success ? ToLong(mIn.Groups[1].Value) : 0;
                        long cacheTok = mCache.Success ? ToLong(mCache.Groups[1].Value) : 0;
                        long outTok = mOut.Success ? ToLong(mOut.Groups[1].Value) : 0;
                        if (inTok == 0 && cacheTok == 0 && outTok == 0) continue;

                        var mStep = RxStepIndex.Match(line);
                        string stepKey = convId + ":" + (mStep.Success ? mStep.Groups[1].Value : lineNo.ToString(CultureInfo.InvariantCulture));
                        if (!seenSteps.Add(stepKey)) continue;

                        var mTs = RxCreatedAt.Match(line);
                        if (!mTs.Success) continue;
                        DateTime tsUtc;
                        if (!DateTime.TryParse(mTs.Groups[1].Value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out tsUtc))
                            continue;

                        var mMod = RxModel.Match(line);
                        string model = mMod.Success ? mMod.Groups[1].Value : "unknown";
                        string pool = IsThirdPartyModel(model) ? "3p" : "gemini";
                        double weight = GetModelWeight(model);
                        double effectiveTokens = inTok + (cacheTok * 0.15) + (outTok * 5.0);
                        double units = (effectiveTokens / 10000.0) * weight;

                        steps.Add(new TranscriptStep
                        {
                            TsUtc = tsUtc, Model = model, Pool = pool, Weight = weight, Units = units,
                            InTok = inTok, CacheTok = cacheTok, OutTok = outTok
                        });
                    }
                }
            }
            catch { }

            TranscriptCache[logFile] = new CachedTranscriptFile { Length = len, LastWriteTicks = mtime, Steps = steps };
            return steps;
        }

        private static UsageAccumulator ScanLocalTranscripts(DateTime cycleStartUtc, DateTime cycleEndUtc, DateTime weekStartUtc, DateTime weekEndUtc, DateTime tpWeekStartUtc, DateTime tpWeekEndUtc, DateTime win5hStartUtc, DateTime win5hEndUtc, DateTime nowUtc)
        {
            var acc = new UsageAccumulator();
            if (!Directory.Exists(_brainDir)) return acc;

            string[] convDirs;
            try { convDirs = Directory.GetDirectories(_brainDir); } catch { return acc; }

            foreach (string convDir in convDirs)
            {
                string convId = Path.GetFileName(convDir);
                string logFile = Path.Combine(convDir, ".system_generated", "logs", "transcript.jsonl");
                if (!File.Exists(logFile)) continue;

                acc.ConversationsScanned++;
                var steps = ReadTranscriptStepsCached(convId, logFile);
                for (int i = 0; i < steps.Count; i++)
                {
                    var st = steps[i];
                    if (st.TsUtc >= cycleStartUtc && st.TsUtc < cycleEndUtc)
                    {
                        acc.MonthUnits += st.Units;
                        if (st.Pool == "3p") acc.ThirdPartyMonthUnits += st.Units; else acc.GeminiMonthUnits += st.Units;
                        acc.MonthCalls++;
                        acc.MonthInputTokens += st.InTok; acc.MonthCacheReadTokens += st.CacheTok; acc.MonthOutputTokens += st.OutTok;

                        string dayKey = st.TsUtc.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                        if (!acc.DailyUnits.ContainsKey(dayKey)) acc.DailyUnits[dayKey] = 0;
                        acc.DailyUnits[dayKey] += st.Units;

                        ModelStat ms;
                        if (!acc.Models.TryGetValue(st.Model, out ms)) { ms = new ModelStat { Pool = st.Pool, Weight = st.Weight }; acc.Models[st.Model] = ms; }
                        ms.Calls++; ms.Units += st.Units;
                    }
                    bool inPoolWeek = (st.Pool == "3p")
                        ? (st.TsUtc >= tpWeekStartUtc && st.TsUtc <= tpWeekEndUtc)
                        : (st.TsUtc >= weekStartUtc && st.TsUtc <= weekEndUtc);
                    if (inPoolWeek)
                    {
                        acc.WeekUnits += st.Units;
                        if (st.Pool == "3p") acc.ThirdPartyWeekUnits += st.Units; else acc.GeminiWeekUnits += st.Units;
                        acc.WeekCalls++;
                        ModelStat msw;
                        if (!acc.ModelsWeek.TryGetValue(st.Model, out msw)) { msw = new ModelStat { Pool = st.Pool, Weight = st.Weight }; acc.ModelsWeek[st.Model] = msw; }
                        msw.Calls++; msw.Units += st.Units;
                    }
                    if (st.TsUtc >= win5hStartUtc && st.TsUtc <= win5hEndUtc)
                    {
                        acc.Window5hUnits += st.Units;
                        if (st.Pool == "3p") acc.ThirdParty5hUnits += st.Units; else acc.Gemini5hUnits += st.Units;
                        acc.Window5hCalls++;
                        ModelStat ms5;
                        if (!acc.Models5h.TryGetValue(st.Model, out ms5)) { ms5 = new ModelStat { Pool = st.Pool, Weight = st.Weight }; acc.Models5h[st.Model] = ms5; }
                        ms5.Calls++; ms5.Units += st.Units;
                    }
                }
            }

            var roundedDaily = new Dictionary<string, double>();
            foreach (var kv in acc.DailyUnits) roundedDaily[kv.Key] = Math.Round(kv.Value, 2);
            acc.DailyUnits = roundedDaily;
            return acc;
        }

        private static bool IsThirdPartyModel(string model)
        {
            string m = (model ?? "").ToLowerInvariant();
            return m.Contains("claude") || m.Contains("opus") || m.Contains("sonnet") || m.Contains("gpt") || m.Contains("o1") || m.Contains("o3");
        }

        private static double GetModelWeight(string model)
        {
            string m = (model ?? "").ToLowerInvariant();
            if (m.Contains("neon")) return (m.Contains("xhigh") || m.Contains("extra") || m.Contains("high")) ? 2.5 : 1.8;
            if (m.Contains("carbon")) return 1.6;
            if (m.Contains("claude") || m.Contains("opus") || m.Contains("sonnet") || m.Contains("gpt")) return 2.2;
            if (m.Contains("hydrogen") || m.Contains("helium") || m.Contains("flash") || m.Contains("lite")) return 0.5;
            return 1.0;
        }

        private static void MergeDailyDict(Dictionary<string, double> target, Dictionary<string, object> src)
        {
            if (src == null) return;
            foreach (var kv in src) { double v = ToDouble(kv.Value, 0); if (!target.ContainsKey(kv.Key)) target[kv.Key] = 0; target[kv.Key] += v; }
        }

        private static void SendResult(object id, object result)
        {
            _stdout.WriteLine(Json.Serialize(new Dictionary<string, object> { { "jsonrpc", "2.0" }, { "id", id }, { "result", result } }));
        }

        private static void SendError(object id, int code, string message)
        {
            _stdout.WriteLine(Json.Serialize(new Dictionary<string, object> { { "jsonrpc", "2.0" }, { "id", id }, { "error", new Dictionary<string, object> { { "code", code }, { "message", message } } } }));
        }

        private static void SetDefault(Dictionary<string, object> dict, string key, object val) { if (!dict.ContainsKey(key) || dict[key] == null) dict[key] = val; }
        private static string SanitizeId(string raw) { return Regex.Replace((raw ?? "").ToLowerInvariant(), "[^a-z0-9_-]", "_").Trim('_'); }
        private static double ToDouble(object v, double fallback) { if (v == null) return fallback; try { return Convert.ToDouble(v, CultureInfo.InvariantCulture); } catch { return fallback; } }
        private static long ToLong(object v) { if (v == null) return 0; try { return Convert.ToInt64(v, CultureInfo.InvariantCulture); } catch { return 0; } }
        private static double Clamp(double val, double min, double max) { return val < min ? min : (val > max ? max : val); }
    }
}
