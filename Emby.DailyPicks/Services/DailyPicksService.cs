using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Emby.DailyPicks.Configuration;
using Emby.DailyPicks.Engine;
using MediaBrowser.Controller.Collections;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Activity;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Serialization;

namespace Emby.DailyPicks.Services
{
    public class RuleSyncResult
    {
        public string RuleId { get; set; } = string.Empty;
        public string RuleName { get; set; } = string.Empty;
        public string OutputType { get; set; } = "BoxSet";
        public string TargetId { get; set; } = string.Empty;
        public int EligibleCount { get; set; }
        public int FreshCount { get; set; }
        public int SelectedCount { get; set; }
        public int AddedCount { get; set; }
        public int RemovedCount { get; set; }
        public bool Rotated { get; set; }
        public bool Skipped { get; set; }
        public bool UsedLlm { get; set; }
        public string Theme { get; set; } = string.Empty;
        public string Editorial { get; set; } = string.Empty;
        public int PerUserCount { get; set; }
        public int PerUserLlmCount { get; set; }
        public string Message { get; set; } = string.Empty;
    }

    public class UserPicksLookupResult
    {
        public string RuleId { get; set; } = string.Empty;
        public string RuleName { get; set; } = string.Empty;
        public string UserId { get; set; } = string.Empty;
        public bool Personalized { get; set; }
        public bool UsedLlm { get; set; }
        public string Theme { get; set; } = string.Empty;
        public string LastDate { get; set; } = string.Empty;
        public List<string> ItemIds { get; set; } = new List<string>();
    }

    public class DailyPicksService
    {
        private static readonly SemaphoreSlim RunLock = new SemaphoreSlim(1, 1);

        private static readonly string[] DedupProviders = { "Tmdb", "Imdb", "Tvdb", "MetaTube" };

        private static readonly Regex LeadingBracketTagRe =
            new Regex(@"^\s*(?:\[[^\]]{1,20}\]\s*)+", RegexOptions.Compiled);

        private static readonly Regex CodePrefixRe =
            new Regex(@"^([A-Z]{2,8})[-_ ]?0*(\d{2,6})\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex ChineseWordTokenRe =
            new Regex(@"(?:^|[\s._\-\[\]()/])(?:chs|cht|zh-cn|zh-tw|zh-hk|zh-hans|zh-hant)(?:$|[\s._\-\[\]()/])", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly HashSet<string> ChineseIsoCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "chi", "zho", "cmn", "yue", "zh", "zh-cn", "zh-tw", "zh-hk", "zh-hans", "zh-hant", "chs", "cht",
        };

        private static readonly Regex WsCollapseRe =
            new Regex(@"\s+", RegexOptions.Compiled);

        private static readonly Regex ActivityPlaybackCnRe =
            new Regex(@"^(?<user>.+?) 在 .+? 上(?:开始|開始|停止|正在|已完成|已停止)播放 (?<title>.+)$", RegexOptions.Compiled);

        private static readonly Regex ActivityPlaybackHkRe =
            new Regex(@"^(?<user>.+?) (?:正在|已在) .+? 上(?:完成|停止)?播放 (?<title>.+)$", RegexOptions.Compiled);

        private static readonly Regex ActivityPlaybackTwRe =
            new Regex(@"^(?<user>.+?) (?:正在|已經在|已在) .+? (?:停止|完成)?播放 (?<title>.+)$", RegexOptions.Compiled);

        private static readonly Regex ActivityPlaybackEnRe =
            new Regex(@"^(?<user>.+?) (?:is playing|has started playing|has finished playing|has stopped playing) (?<title>.+) on .+$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex ActivityPlaybackCnRevStopRe =
            new Regex(@"^.+? 上 (?<user>.+?) 已(?:停止|完成)播放 (?<title>.+)$", RegexOptions.Compiled);

        internal static bool IsPlaybackActivityType(string entryType)
        {
            return string.Equals(entryType, "VideoPlayback", StringComparison.OrdinalIgnoreCase)
                || string.Equals(entryType, "VideoPlaybackStopped", StringComparison.OrdinalIgnoreCase)
                || string.Equals(entryType, "playback.start", StringComparison.OrdinalIgnoreCase)
                || string.Equals(entryType, "playback.stop", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsPlaybackStopType(string entryType)
        {
            return string.Equals(entryType, "VideoPlaybackStopped", StringComparison.OrdinalIgnoreCase)
                || string.Equals(entryType, "playback.stop", StringComparison.OrdinalIgnoreCase);
        }

        private static readonly Regex TitleNoiseRe =
            new Regex(@"[\s\p{P}\p{S}]+", RegexOptions.Compiled);

        internal sealed class ActivityPlaybackIndex
        {
            public DateTime WindowStartUtc { get; set; }
            public Dictionary<string, HashSet<string>> TitlesByUserId { get; } = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, HashSet<long>> ItemIdsByUserId { get; } = new Dictionary<string, HashSet<long>>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, DateTime> LatestActiveUtcByUserId { get; } = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

            public bool HasRealPlayback(string uidStr, long itemInternalId, string name, string originalTitle)
            {
                if (ItemIdsByUserId.TryGetValue(uidStr, out var ids) && ids.Contains(itemInternalId)) return true;
                if (!TitlesByUserId.TryGetValue(uidStr, out var titles) || titles.Count == 0) return false;
                var n1 = NormalizePlaybackTitle(name);
                if (!string.IsNullOrEmpty(n1) && titles.Contains(n1)) return true;
                var n2 = NormalizePlaybackTitle(originalTitle);
                if (!string.IsNullOrEmpty(n2) && titles.Contains(n2)) return true;
                return false;
            }

            public void RecordUserActive(string uidStr, DateTime utc)
            {
                if (string.IsNullOrEmpty(uidStr)) return;
                if (!LatestActiveUtcByUserId.TryGetValue(uidStr, out var prev) || utc > prev)
                {
                    LatestActiveUtcByUserId[uidStr] = utc;
                }
            }
        }

        private sealed class BatchRunCache
        {
            public HashSet<string> BirthdayPersonNames;
            public Dictionary<long, (string Key, string Name, int Order)> FranchiseByItemId;
            public Dictionary<long, int> SeriesEpisodeCountById = new Dictionary<long, int>();
            public bool ActivityPlaybackLoaded;
            public ActivityPlaybackIndex ActivityPlayback;
            public bool DoubanLoaded;
            public DoubanCacheDocument DoubanCache;
            public HashSet<string> DoubanSyncedKeysThisRun = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<long, int> SeriesMaxSeasonNumberById = new Dictionary<long, int>();
        }

        private readonly ILibraryManager _libraryManager;
        private readonly ICollectionManager _collectionManager;
        private readonly IPlaylistManager _playlistManager;
        private readonly IUserManager _userManager;
        private readonly IUserDataManager _userDataManager;
        private readonly IJsonSerializer _jsonSerializer;
        private readonly ILogger _logger;
        private readonly IActivityManager _activityManager;
        private readonly IProviderManager _providerManager;

        public DailyPicksService(
            ILibraryManager libraryManager,
            ICollectionManager collectionManager,
            IPlaylistManager playlistManager,
            IUserManager userManager,
            IUserDataManager userDataManager,
            IJsonSerializer jsonSerializer,
            ILogManager logManager,
            IActivityManager activityManager = null,
            IProviderManager providerManager = null)
        {
            _libraryManager = libraryManager;
            _collectionManager = collectionManager;
            _playlistManager = playlistManager;
            _userManager = userManager;
            _userDataManager = userDataManager;
            _jsonSerializer = jsonSerializer;
            _logger = logManager.GetLogger(nameof(DailyPicksService));
            _activityManager = activityManager;
            _providerManager = providerManager;
        }

        internal static string NormalizePlaybackTitle(string title)
        {
            if (string.IsNullOrWhiteSpace(title)) return string.Empty;
            return TitleNoiseRe.Replace(title.Trim(), string.Empty).ToLowerInvariant();
        }

        internal static bool TryParseActivityPlayback(string entryType, string entryName, out string userName, out string rawTitle)
        {
            userName = string.Empty;
            rawTitle = string.Empty;
            if (!IsPlaybackActivityType(entryType))
            {
                return false;
            }

            var text = WsCollapseRe.Replace((entryName ?? string.Empty).Trim(), " ");
            if (text.Length == 0) return false;
            var m = ActivityPlaybackCnRe.Match(text);
            if (!m.Success) m = ActivityPlaybackHkRe.Match(text);
            if (!m.Success) m = ActivityPlaybackTwRe.Match(text);
            if (!m.Success) m = ActivityPlaybackEnRe.Match(text);
            if (!m.Success && IsPlaybackStopType(entryType)) m = ActivityPlaybackCnRevStopRe.Match(text);
            if (!m.Success) return false;

            userName = m.Groups["user"].Value.Trim();
            rawTitle = m.Groups["title"].Value.Trim();
            return userName.Length > 0 && rawTitle.Length > 0;
        }

        private ActivityPlaybackIndex LoadRecentRealPlaybackIndex(User[] users, DateTime nowUtc, BatchRunCache batchCache)
        {
            if (batchCache != null && batchCache.ActivityPlaybackLoaded)
            {
                return batchCache.ActivityPlayback;
            }

            ActivityPlaybackIndex result = null;
            if (_activityManager != null && users != null && users.Length > 0)
            {
                try
                {
                    var uidByInternalId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    var uidByName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var u in users)
                    {
                        if (u == null) continue;
                        var uidStr = NormalizeUserId(u.Id.ToString("N"));
                        uidByInternalId[u.InternalId.ToString(CultureInfo.InvariantCulture)] = uidStr;
                        uidByInternalId[uidStr] = uidStr;
                        if (!string.IsNullOrWhiteSpace(u.Name))
                        {
                            uidByName[u.Name.Trim()] = uidStr;
                        }
                    }

                    var minDateUtc = nowUtc.AddDays(-120);
                    var minOffset = new DateTimeOffset(DateTime.SpecifyKind(minDateUtc, DateTimeKind.Utc));
                    var index = new ActivityPlaybackIndex();
                    var episodeSeriesCache = new Dictionary<long, long>();
                    var foundAnyPlayback = false;
                    DateTime? oldestSeenUtc = null;
                    const int pageSize = 500;
                    const int maxPages = 20;

                    for (var page = 0; page < maxPages; page++)
                    {
                        var query = _activityManager.GetActivityLogEntries(minOffset, true, page * pageSize, pageSize);
                        var batch = query?.Items;
                        if (batch == null || batch.Length == 0)
                        {
                            break;
                        }

                        foreach (var entry in batch)
                        {
                            if (entry == null) continue;
                            var entryUtc = entry.Date.UtcDateTime;
                            if (!oldestSeenUtc.HasValue || entryUtc < oldestSeenUtc.Value) oldestSeenUtc = entryUtc;

                            // Track user active timestamp (login/auth/playback) for gentle active-day impression decay
                            if (!string.IsNullOrWhiteSpace(entry.UserId))
                            {
                                var rawActiveUid = entry.UserId.Trim();
                                if (uidByInternalId.TryGetValue(rawActiveUid, out var activeUid) ||
                                    uidByInternalId.TryGetValue(NormalizeUserId(rawActiveUid), out activeUid))
                                {
                                    index.RecordUserActive(activeUid, entryUtc);
                                }
                            }

                            if (!IsPlaybackActivityType(entry.Type))
                            {
                                continue;
                            }

                            var parsedNameOk = TryParseActivityPlayback(entry.Type, entry.Name, out var parsedUser, out var rawTitle);

                            // 优先用结构化 UserId 定位用户，解析失败再回退日志文本用户名（不因非中英语言丢弃结构化字段）
                            string uidStr = null;
                            if (!string.IsNullOrWhiteSpace(entry.UserId))
                            {
                                var rawUid = entry.UserId.Trim();
                                if (!uidByInternalId.TryGetValue(rawUid, out uidStr))
                                {
                                    uidByInternalId.TryGetValue(NormalizeUserId(rawUid), out uidStr);
                                }
                            }
                            if (string.IsNullOrEmpty(uidStr) && parsedNameOk && !string.IsNullOrWhiteSpace(parsedUser))
                            {
                                uidByName.TryGetValue(parsedUser, out uidStr);
                            }
                            if (string.IsNullOrEmpty(uidStr)) continue;
                            index.RecordUserActive(uidStr, entryUtc);

                            if (!string.IsNullOrWhiteSpace(entry.ItemId) &&
                                long.TryParse(entry.ItemId.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedItemId) &&
                                parsedItemId > 0)
                            {
                                foundAnyPlayback = true;
                                if (!index.ItemIdsByUserId.TryGetValue(uidStr, out var idSet))
                                {
                                    idSet = new HashSet<long>();
                                    index.ItemIdsByUserId[uidStr] = idSet;
                                }
                                idSet.Add(parsedItemId);

                                // 剧集播放日志的 ItemId 往往是 Episode ID，反查并缓存其所属 SeriesId 以便精准命中 Series
                                if (!episodeSeriesCache.TryGetValue(parsedItemId, out var seriesId))
                                {
                                    seriesId = 0;
                                    try
                                    {
                                        if (_libraryManager.GetItemById(parsedItemId) is Episode ep && ep.SeriesId > 0)
                                        {
                                            seriesId = ep.SeriesId;
                                        }
                                    }
                                    catch
                                    {
                                        // ignore single item lookup error
                                    }
                                    episodeSeriesCache[parsedItemId] = seriesId;
                                }
                                if (seriesId > 0) idSet.Add(seriesId);
                            }

                            if (parsedNameOk && !string.IsNullOrEmpty(rawTitle))
                            {
                                foundAnyPlayback = true;
                                if (!index.TitlesByUserId.TryGetValue(uidStr, out var titleSet))
                                {
                                    titleSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                    index.TitlesByUserId[uidStr] = titleSet;
                                }
                                var normFull = NormalizePlaybackTitle(rawTitle);
                                if (!string.IsNullOrEmpty(normFull)) titleSet.Add(normFull);
                                // 记录全部 " - " 前缀，兼容含连字符的剧名（如「星际迷航 - 发现号 - 第1集」）
                                var searchStart = 0;
                                while (searchStart < rawTitle.Length)
                                {
                                    var dashIdx = rawTitle.IndexOf(" - ", searchStart, StringComparison.Ordinal);
                                    if (dashIdx <= 0) break;
                                    var normPrefix = NormalizePlaybackTitle(rawTitle.Substring(0, dashIdx));
                                    if (!string.IsNullOrEmpty(normPrefix)) titleSet.Add(normPrefix);
                                    searchStart = dashIdx + 3;
                                }
                            }
                        }

                        var fetched = page * pageSize + batch.Length;
                        if (batch.Length < pageSize || (query.TotalRecordCount > 0 && fetched >= query.TotalRecordCount))
                        {
                            break;
                        }
                    }

                    if (foundAnyPlayback)
                    {
                        // 无论是否翻完分页，窗口起点均不早于实际日志最早时间（防日志保留不足 120 天时误伤更早的真实观影）
                        index.WindowStartUtc = oldestSeenUtc.HasValue && oldestSeenUtc.Value > minDateUtc
                            ? oldestSeenUtc.Value
                            : minDateUtc;
                        result = index;
                    }
                }
                catch (Exception ex)
                {
                    _logger.Warn("[DailyPicks] Failed to load Emby ActivityLog for manual-mark distinction: {0}", ex.Message);
                }
            }

            if (batchCache != null)
            {
                batchCache.ActivityPlaybackLoaded = true;
                batchCache.ActivityPlayback = result;
            }
            return result;
        }

        private HistoryStore CreateHistoryStore()
        {
            var path = Plugin.Instance?.HistoryFilePath ?? "Emby.DailyPicks.history.json";
            return new HistoryStore(path, _jsonSerializer);
        }

        public DailyPicksHistoryDocument GetHistorySnapshot()
        {
            return CreateHistoryStore().Load(throwOnCorrupt: false);
        }

        public UserPicksLookupResult GetUserPicks(string ruleIdOrName, string userId, bool isAdmin = true)
        {
            var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
            var rules = (config.Rules ?? new List<PickRule>())
                .Where(r => r != null && !string.IsNullOrWhiteSpace(r.Name))
                .Where(r => isAdmin || r.Enabled)
                .ToList();

            PickRule matched = null;
            if (!string.IsNullOrWhiteSpace(ruleIdOrName))
            {
                matched = rules.FirstOrDefault(r =>
                    string.Equals(r.Id, ruleIdOrName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(r.Name, ruleIdOrName, StringComparison.OrdinalIgnoreCase));
                // Do NOT silently fall back to another rule if caller explicitly asked for a missing/disabled ruleId
                if (matched == null)
                {
                    return new UserPicksLookupResult { UserId = NormalizeUserId(userId) };
                }
            }
            else
            {
                matched = rules.FirstOrDefault(r => r.Enabled) ?? rules.FirstOrDefault();
            }

            var normUid = NormalizeUserId(userId);
            if (matched == null)
            {
                return new UserPicksLookupResult { UserId = normUid };
            }

            var ruleKey = string.IsNullOrWhiteSpace(matched.Id) ? matched.Name : matched.Id;
            var historyDoc = CreateHistoryStore().Load(throwOnCorrupt: false);
            if (!historyDoc.Rules.TryGetValue(ruleKey, out var hist) || hist == null)
            {
                return new UserPicksLookupResult
                {
                    RuleId = matched.Id,
                    RuleName = matched.Name,
                    UserId = normUid,
                };
            }

            var targetUser = !string.IsNullOrEmpty(normUid) ? ResolveUser(normUid) : null;

            List<string> FilterVisibleIds(IEnumerable<long> rawIds)
            {
                var outIds = new List<string>();
                if (rawIds == null) return outIds;
                // Fail-closed: non-admin callers MUST resolve to a concrete Emby user for visibility filtering
                if (!isAdmin && targetUser == null) return outIds;
                foreach (var id in rawIds)
                {
                    if (targetUser != null)
                    {
                        var item = _libraryManager.GetItemById(id);
                        if (item == null || !item.IsVisible(targetUser)) continue;
                    }

                    outIds.Add(id.ToString(CultureInfo.InvariantCulture));
                }

                return outIds;
            }

            if (!string.IsNullOrEmpty(normUid) &&
                hist.UserPicks != null &&
                hist.UserPicks.TryGetValue(normUid, out var slate) &&
                slate != null &&
                slate.ItemIds != null &&
                slate.ItemIds.Count > 0)
            {
                return new UserPicksLookupResult
                {
                    RuleId = matched.Id,
                    RuleName = matched.Name,
                    UserId = normUid,
                    Personalized = true,
                    UsedLlm = slate.UsedLlm,
                    Theme = slate.Theme ?? string.Empty,
                    LastDate = slate.LastDate ?? hist.LastDate ?? string.Empty,
                    ItemIds = FilterVisibleIds(slate.ItemIds),
                };
            }

            return new UserPicksLookupResult
            {
                RuleId = matched.Id,
                RuleName = matched.Name,
                UserId = normUid,
                Personalized = false,
                UsedLlm = !string.IsNullOrWhiteSpace(hist.LastTheme) || !string.IsNullOrWhiteSpace(hist.LastEditorial),
                Theme = hist.LastTheme ?? string.Empty,
                LastDate = hist.LastDate ?? string.Empty,
                ItemIds = FilterVisibleIds(hist.TodayItemIds),
            };
        }

        public static string NormalizeUserId(string userId)
        {
            if (string.IsNullOrWhiteSpace(userId)) return string.Empty;
            return userId.Trim().Replace("-", string.Empty).ToLowerInvariant();
        }

        public async Task<ExternalSignalsTestResult> TestExternalSignalsAsync(
            ExternalSignalsSettings overrideSettings,
            CancellationToken cancellationToken)
        {
            var settings = overrideSettings ?? Plugin.Instance?.Configuration?.External;
            return await ExternalSignalsClient.TestAsync(settings, cancellationToken).ConfigureAwait(false);
        }

        public async Task<DoubanVerifyResult> VerifyDoubanUserAsync(
            string rawDoubanId,
            CancellationToken cancellationToken)
        {
            return await DoubanSyncStore.VerifyUserAsync(rawDoubanId, cancellationToken).ConfigureAwait(false);
        }

        public async Task<LlmCallResult> TestLlmAsync(LlmSettings overrideSettings, CancellationToken cancellationToken)
        {
            var settings = overrideSettings ?? Plugin.Instance?.Configuration?.Llm;
            if (settings == null)
            {
                return new LlmCallResult { Success = false, Error = "未提供 LLM 配置" };
            }

            return await LlmClient.CompleteAsync(
                settings,
                "你是一个连通性测试助手。",
                "请仅回复：OK",
                cancellationToken).ConfigureAwait(false);
        }

        public async Task<List<RuleSyncResult>> RunRulesAsync(
            string onlyRuleId,
            bool forceRotate,
            CancellationToken cancellationToken,
            IProgress<double> progress = null,
            TimeSpan? lockTimeout = null)
        {
            bool acquired;
            if (lockTimeout.HasValue)
            {
                acquired = await RunLock.WaitAsync(lockTimeout.Value, cancellationToken).ConfigureAwait(false);
                if (!acquired)
                {
                    return new List<RuleSyncResult>
                    {
                        new RuleSyncResult
                        {
                            RuleId = onlyRuleId ?? string.Empty,
                            RuleName = "Daily Picks",
                            Skipped = true,
                            Message = "已有另一个每日精选同步任务正在运行，请稍后再试。",
                        },
                    };
                }
            }
            else
            {
                await RunLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                acquired = true;
            }

            try
            {
                var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
                var rules = (config.Rules ?? new List<PickRule>())
                    .Where(r => r != null && !string.IsNullOrWhiteSpace(r.Name))
                    .Where(r => string.IsNullOrWhiteSpace(onlyRuleId)
                        ? r.Enabled
                        : string.Equals(r.Id, onlyRuleId, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                var results = new List<RuleSyncResult>();
                if (rules.Count == 0)
                {
                    progress?.Report(100);
                    return results;
                }

                var store = CreateHistoryStore();
                // Refuse to silently wipe other rules' history if existing file fails to parse/load!
                var historyDoc = store.Load(throwOnCorrupt: true);
                var todayLocal = DateTime.Now.Date;
                var nowUtc = DateTime.UtcNow;
                var batchCache = new BatchRunCache();

                for (var i = 0; i < rules.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var rule = rules[i];
                    var ruleKey = string.IsNullOrWhiteSpace(rule.Id) ? rule.Name : rule.Id;

                    try
                    {
                        var res = await RunSingleRuleAsync(
                            rule, ruleKey, historyDoc, todayLocal, nowUtc, forceRotate, batchCache, cancellationToken)
                            .ConfigureAwait(false);
                        results.Add(res);
                        // Persist incrementally after each completed rule so partial progress/LLM tokens are never lost
                        store.Save(historyDoc);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.ErrorException("DailyPicks rule '{0}' failed.", ex, rule.Name);
                        results.Add(new RuleSyncResult
                        {
                            RuleId = rule.Id,
                            RuleName = rule.Name,
                            OutputType = rule.OutputType,
                            Message = "执行失败: " + ex.Message,
                        });
                    }

                    progress?.Report((i + 1) * 100.0 / rules.Count);
                }

                return results;
            }
            finally
            {
                if (acquired) RunLock.Release();
            }
        }

        private async Task<RuleSyncResult> RunSingleRuleAsync(
            PickRule rule,
            string ruleKey,
            DailyPicksHistoryDocument historyDoc,
            DateTime todayLocal,
            DateTime nowUtc,
            bool forceRotate,
            BatchRunCache batchCache,
            CancellationToken cancellationToken)
        {
            historyDoc.Rules.TryGetValue(ruleKey, out var prevHistory);
            var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
            var llmSettings = config.Llm;
            var wantLlm = rule.UseLlm && LlmClient.IsConfigured(llmSettings);
            var isSmart = string.Equals((rule.SelectionMode ?? "SmartTaste").Trim(), "SmartTaste", StringComparison.OrdinalIgnoreCase);

            var todayStr = todayLocal.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var isPlaylist = string.Equals(rule.OutputType, "Playlist", StringComparison.OrdinalIgnoreCase);
            var isVirtualOnly = string.Equals(rule.OutputType, "VirtualOnly", StringComparison.OrdinalIgnoreCase);
            var wantPerUser = rule.EnablePerUserPicks || isVirtualOnly;
            var wantPerUserLlm = wantPerUser && wantLlm && rule.EnablePerUserLlm;
            var targetCount = Math.Max(1, rule.Count > 0 ? rule.Count : 30);
            var fingerprint = SelectionEngine.ComputeRuleConfigFingerprint(rule);

            // Fast-path: respects ConfigFingerprint, Count, per-user date, and avoids endless rescans if 1 user LLM failed today
            var configUnchanged = prevHistory != null &&
                                  string.Equals(prevHistory.ConfigFingerprint, fingerprint, StringComparison.Ordinal);
            var hasPerUserIfNeeded = !wantPerUser || (
                prevHistory?.UserPicks != null
                && prevHistory.UserPicks.Count > 0
                && prevHistory.UserPicks.Values.All(s => s != null && string.Equals(s.LastDate, todayStr, StringComparison.Ordinal))
                && (!wantPerUserLlm || prevHistory.UserPicks.Values.All(s => s.UsedLlm || string.Equals(s.LlmAttemptedDate, todayStr, StringComparison.Ordinal)))
            );

            if (!forceRotate &&
                configUnchanged &&
                hasPerUserIfNeeded &&
                prevHistory != null &&
                string.Equals(prevHistory.LastDate, todayStr, StringComparison.Ordinal) &&
                prevHistory.TodayItemIds != null &&
                prevHistory.TodayItemIds.Count > 0 &&
                prevHistory.TodayItemIds.Count <= targetCount)
            {
                var aliveIds = prevHistory.TodayItemIds
                    .Where(id => _libraryManager.GetItemById(id) != null)
                    .ToArray();

                if (aliveIds.Length >= Math.Min(targetCount, Math.Max(1, prevHistory.TodayItemIds.Count / 2)))
                {
                    string fastTargetId = prevHistory.LastTargetId ?? string.Empty;
                    int fastAdded = 0;
                    int fastRemoved = 0;
                    if (isPlaylist)
                    {
                        (fastTargetId, fastAdded, fastRemoved) = await SyncPlaylistAsync(
                            rule, aliveIds, prevHistory.LastTargetId, alreadySyncedToday: true, cancellationToken).ConfigureAwait(false);
                    }
                    else if (!isVirtualOnly)
                    {
                        (fastTargetId, fastAdded, fastRemoved) = await SyncBoxSetAsync(
                            rule, aliveIds, prevHistory.LastTargetId, overviewText: null, clearStaleOverview: false).ConfigureAwait(false);
                    }

                    prevHistory.LastTargetId = fastTargetId ?? string.Empty;
                    if (!wantPerUser) prevHistory.UserPicks = new Dictionary<string, UserPickSlate>(StringComparer.OrdinalIgnoreCase);
                    historyDoc.Rules[ruleKey] = prevHistory;

                    var fastPerUser = prevHistory.UserPicks?.Count ?? 0;
                    var fastPerUserLlm = prevHistory.UserPicks?.Values.Count(s => s != null && s.UsedLlm) ?? 0;
                    var fastPerUserPart = fastPerUser > 0
                        ? (fastPerUserLlm > 0 ? $"，千人千面 {fastPerUser} 人(LLM {fastPerUserLlm})" : $"，千人千面 {fastPerUser} 人")
                        : string.Empty;
                    var fastText = $"今日已刷新，保持 {aliveIds.Length} 项（新增 {fastAdded}，移出 {fastRemoved}{fastPerUserPart}）";
                    _logger.Info("DailyPicks [{0}] -> {1} (id={2}): {3}", rule.Name, isVirtualOnly ? "VirtualOnly" : (isPlaylist ? "Playlist" : "BoxSet"), fastTargetId, fastText);

                    return new RuleSyncResult
                    {
                        RuleId = rule.Id,
                        RuleName = rule.Name,
                        OutputType = isVirtualOnly ? "VirtualOnly" : (isPlaylist ? "Playlist" : "BoxSet"),
                        TargetId = fastTargetId ?? string.Empty,
                        EligibleCount = aliveIds.Length,
                        FreshCount = aliveIds.Length,
                        SelectedCount = aliveIds.Length,
                        AddedCount = fastAdded,
                        RemovedCount = fastRemoved,
                        Rotated = false,
                        Skipped = fastAdded == 0 && fastRemoved == 0,
                        PerUserCount = fastPerUser,
                        PerUserLlmCount = fastPerUserLlm,
                        Message = fastText,
                    };
                }
            }

            var effectiveForceRotate = forceRotate || !configUnchanged;
            var needPeople = isSmart || wantLlm || wantPerUser || rule.MaxPerLeadPerson > 0 ||
                             string.Equals((rule.SelectionMode ?? "").Trim(), "Balanced", StringComparison.OrdinalIgnoreCase);
            var needVotes = isSmart || wantLlm || wantPerUser ||
                            string.Equals((rule.SelectionMode ?? "").Trim(), "TopRated", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals((rule.SelectionMode ?? "").Trim(), "Balanced", StringComparison.OrdinalIgnoreCase);
            var probeMediaStreams = rule.EnableRichDimensions && (isSmart || wantLlm || wantPerUser);

            var candidates = LoadCandidatesForRule(rule, todayLocal, needPeople, needVotes, probeMediaStreams);

            // Enrich with free weekly IMDb public ratings/votes dataset if enabled
            if (needVotes && (config.External?.EnableImdbDataset ?? true) && candidates.Count > 0)
            {
                await EnrichImdbRatingsAsync(candidates, cancellationToken).ConfigureAwait(false);
            }

            List<UserInteraction> interactions = null;
            List<CandidateItem> profileContext = null;
            Dictionary<string, Dictionary<long, (int PlayedCount, string Note)>> seriesCatchupByUser = null;
            ExternalContextInfo externalContext = null;
            TfIdfCorpus sharedCorpus = null;

            if (isSmart || wantLlm || wantPerUser)
            {
                (interactions, profileContext, seriesCatchupByUser) = LoadSmartInteractions(rule, candidates, todayLocal, nowUtc, wantPerUser, batchCache);
                PopulateGlobalPlayCounts(candidates, interactions);
            }

            var globalCandidates = candidates;
            if (rule.EnableRichDimensions && (isSmart || wantLlm || wantPerUser))
            {
                AnnotateBirthdayPeople(candidates, todayLocal, batchCache);
                AnnotateFranchises(profileContext ?? candidates, config, batchCache);
                externalContext = await ExternalSignalsClient.FetchDailyContextAsync(config.External, todayLocal, cancellationToken)
                    .ConfigureAwait(false);

                // Optional incremental /v1/embeddings semantic vectors + full-library CuratorPrompt recall
                if (llmSettings != null && llmSettings.Enabled && llmSettings.EnableEmbeddings)
                {
                    HashSet<long> prioritySeedIds = null;
                    if (interactions != null && interactions.Count > 0)
                    {
                        prioritySeedIds = new HashSet<long>(
                            interactions
                                .Where(x => x != null && (x.IsFavorite || x.Played || x.PlayCount > 0))
                                .Select(x => x.ItemInternalId));
                    }

                    var (itemEmbs, promptEmb) = await EmbeddingStore.LoadAndWarmAsync(
                        llmSettings,
                        Plugin.Instance?.EmbeddingsFilePath,
                        profileContext ?? candidates,
                        rule.CuratorPrompt,
                        cancellationToken,
                        prioritySeedIds: prioritySeedIds).ConfigureAwait(false);
                    if (externalContext == null) externalContext = new ExternalContextInfo();
                    externalContext.ItemEmbeddings = itemEmbs;
                    externalContext.CuratorPromptEmbedding = promptEmb;
                }
            }

            // Always forward configured external auto-discovery boost tag (e.g. "智能淘片")
            // regardless of whether rich web signals are enabled.
            var discoveryBoostTag = config.External?.DiscoveryBoostTag?.Trim();
            if (!string.IsNullOrEmpty(discoveryBoostTag))
            {
                if (externalContext == null) externalContext = new ExternalContextInfo();
                externalContext.DiscoveryBoostTag = discoveryBoostTag;
            }

            // Built-in optional Douban data source (1-5 star ratings, off-library taste, wishlist, watched dedup)
            HashSet<string> doubanMappedUserIds = null;
            if ((isSmart || wantLlm || wantPerUser) &&
                config.External != null &&
                config.External.DoubanEnabled &&
                config.External.DoubanUsers != null &&
                config.External.DoubanUsers.Count > 0)
            {
                if (externalContext == null) externalContext = new ExternalContextInfo();
                doubanMappedUserIds = await ApplyDoubanSignalsAsync(
                    config.External,
                    profileContext ?? candidates,
                    interactions,
                    externalContext,
                    nowUtc,
                    batchCache,
                    cancellationToken).ConfigureAwait(false);
            }

            // For global rules with ExcludePlayedForUserId set, also exclude Douban-watched items for that user (without mutating shared candidates!)
            if (!string.IsNullOrWhiteSpace(rule.ExcludePlayedForUserId) && interactions != null && interactions.Count > 0)
            {
                var exclUid = NormalizeUserId(rule.ExcludePlayedForUserId);
                var extWatchedForExcl = new HashSet<long>(
                    interactions
                        .Where(x => x != null && x.IsExternalWatched && string.Equals(NormalizeUserId(x.UserId), exclUid, StringComparison.OrdinalIgnoreCase))
                        .Select(x => x.ItemInternalId));
                if (extWatchedForExcl.Count > 0)
                {
                    globalCandidates = globalCandidates.Where(c => !extWatchedForExcl.Contains(c.InternalId)).ToList();
                }
            }

            // Update gentle active-day impression ledger for the shared/global slate (only counts if user(s) actually opened Emby!)
            var globalImpressions = UpdateActiveImpressions(
                prevHistory?.Impressions,
                prevHistory?.TodayItemIds,
                prevHistory?.LastDate,
                profileContext ?? candidates,
                interactions,
                batchCache?.ActivityPlayback,
                ResolveRuleScopedUserIds(rule),
                todayLocal);
            var globalImpCounts = BuildActiveImpressionCounts(globalImpressions, todayLocal);
            var globalExternalContext = externalContext != null
                ? externalContext.ShallowCloneForScope(globalImpCounts)
                : (globalImpCounts.Count > 0 ? new ExternalContextInfo { ActiveImpressionCounts = globalImpCounts } : null);

            if (rule.EnableRichDimensions && (isSmart || wantLlm || wantPerUser))
            {
                // Never mutate ProfileUserId catch-up annotations onto shared candidates (prevents cross-user leak into per-user slates!)
                var singleProfileUid = NormalizeUserId(rule.ProfileUserId);
                if (!string.IsNullOrEmpty(singleProfileUid) &&
                    seriesCatchupByUser != null &&
                    seriesCatchupByUser.TryGetValue(singleProfileUid, out var singleCatchups) &&
                    singleCatchups.Count > 0)
                {
                    globalCandidates = globalCandidates.Select(c =>
                    {
                        var clone = c.ShallowCloneForScoring();
                        if (singleCatchups.TryGetValue(c.InternalId, out var cu))
                        {
                            clone.IsSeriesCatchup = true;
                            clone.UserPlayedEpisodeCount = cu.PlayedCount;
                            clone.SeriesCatchupNote = cu.Note;
                        }

                        return clone;
                    }).ToList();
                }
            }

            // Precompute shared read-only TF-IDF corpus ONCE per rule (reused across global + all per-user slates!)
            if (isSmart || wantPerUser)
            {
                var archetype = SmartRecommender.ResolveArchetype(rule, candidates);
                var includeRegion = rule.EnableRichDimensions && !string.Equals(archetype, "AdultCollector", StringComparison.OrdinalIgnoreCase);
                sharedCorpus = SmartRecommender.BuildSharedCorpus(profileContext ?? candidates, includeRegion);
            }

            // Expand recall pool when LLM reranking is enabled
            var effectiveRule = rule;
            if (wantLlm)
            {
                var mult = Math.Max(2, Math.Min(4, llmSettings.RecallMultiplier > 0 ? llmSettings.RecallMultiplier : 3));
                var recallCount = Math.Min(90, Math.Max(Math.Min(60, Math.Max(targetCount, 40)), targetCount * mult));
                effectiveRule = CloneRuleWithCount(rule, recallCount);
            }

            var selection = SelectionEngine.SelectDailyItems(
                effectiveRule,
                globalCandidates,
                prevHistory,
                todayLocal,
                effectiveForceRotate,
                customSeed: null,
                profileContextItems: profileContext,
                interactions: interactions,
                externalContext: globalExternalContext,
                nowUtcOverride: nowUtc,
                sharedCorpus: sharedCorpus);

            var finalSelected = selection.Selected;
            var usedLlm = false;
            var theme = string.Empty;
            var editorial = string.Empty;
            string boxSetOverview = null;
            string llmNote = string.Empty;

            if (wantLlm && selection.Rotated && selection.Selected.Count > 0)
            {
                try
                {
                    var tasteSeeds = ExtractTasteSeeds(rule, profileContext, interactions);
                    var recentFinished = rule.EnableRichDimensions
                        ? ExtractRecentFinished(rule, profileContext, interactions, nowUtc)
                        : null;
                    var scopedUsers = ResolveRuleScopedUserIds(rule);
                    var scopedExtProfiles = ResolveScopedExternalProfiles(externalContext, scopedUsers);
                    var fallbackUserPrompt = LlmCurator.BuildUserPrompt(rule, selection.Selected, tasteSeeds, todayLocal, targetCount, recentFinished, externalContext, compactForTools: false, scopedUserIds: scopedUsers);

                    LlmLibraryToolSession toolSession = null;
                    LlmCallResult llmResp;
                    if (llmSettings.EnableTools)
                    {
                        var toolUserPrompt = LlmCurator.BuildUserPrompt(rule, selection.Selected, tasteSeeds, todayLocal, targetCount, recentFinished, externalContext, compactForTools: true, scopedUserIds: scopedUsers);
                        toolSession = new LlmLibraryToolSession(
                            selection.EligiblePool,
                            selection.Selected,
                            profileContext,
                            interactions,
                            scopedUsers,
                            prevHistory,
                            todayLocal,
                            nowUtc,
                            sharedCorpus: sharedCorpus,
                            itemEmbeddings: externalContext?.ItemEmbeddings,
                            discoveryBoostTag: externalContext?.DiscoveryBoostTag,
                            scopedExternalProfiles: scopedExtProfiles);
                        llmResp = await LlmClient.CompleteWithToolsAsync(
                            llmSettings,
                            LlmCurator.SystemPromptWithTools,
                            toolUserPrompt,
                            toolSession.GetToolDefinitions(),
                            toolSession.Execute,
                            cancellationToken,
                            fallbackSystemPrompt: LlmCurator.SystemPrompt,
                            fallbackUserPrompt: fallbackUserPrompt).ConfigureAwait(false);
                    }
                    else
                    {
                        llmResp = await LlmClient.CompleteAsync(llmSettings, LlmCurator.SystemPrompt, fallbackUserPrompt, cancellationToken)
                            .ConfigureAwait(false);
                    }

                    if (llmResp.Success)
                    {
                        var discoveredExtra = (toolSession != null && llmResp.UsedTools)
                            ? toolSession.GetDiscoveredCandidates()
                            : null;
                        var curated = LlmCurator.ParseAndValidate(
                            llmResp.Content,
                            rule,
                            selection.Selected,
                            targetCount,
                            extraEligibleCandidates: discoveredExtra);
                        if (curated != null && curated.Selected.Count > 0)
                        {
                            if (toolSession != null && llmResp.UsedTools)
                            {
                                var usage = toolSession.GetUsageSnapshot();
                                var parts = usage.Where(kv => kv.Value > 0).Select(kv => $"{kv.Key}={kv.Value}");
                                _logger.Info(
                                    "DailyPicks [{0}]: AI 库内工具深查完成（{1} 轮，{2}，额外检索到 {3} 部库内遗珠）",
                                    rule.Name,
                                    llmResp.ToolRounds,
                                    string.Join(", ", parts),
                                    toolSession.DiscoveredCount);
                            }

                            finalSelected = curated.Selected;
                            usedLlm = true;
                            theme = curated.Theme;
                            editorial = curated.Editorial;
                            if (!isPlaylist && !isVirtualOnly && rule.WriteBoxSetOverview)
                            {
                                boxSetOverview = LlmCurator.FormatBoxSetOverview(
                                    todayLocal, curated.Theme, curated.Editorial, curated.Selected, curated.ReasonsById);
                            }
                        }
                        else
                        {
                            llmNote = "（LLM 返回格式无效或幻觉比例过高，已自动回退 SmartTaste）";
                            _logger.Warn("DailyPicks [{0}]: LLM response failed validation; falling back to SmartTaste.", rule.Name);
                        }
                    }
                    else
                    {
                        llmNote = $"（LLM 调用失败已自动回退: {llmResp.Error}）";
                        _logger.Warn("DailyPicks [{0}]: LLM call failed ({1}); falling back to SmartTaste.", rule.Name, llmResp.Error);
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    llmNote = $"（LLM 异常已自动回退: {ex.Message}）";
                    _logger.Warn("DailyPicks [{0}]: LLM exception ({1}); falling back to SmartTaste.", rule.Name, ex.Message);
                }

                if (!usedLlm && finalSelected.Count > targetCount)
                {
                    finalSelected = finalSelected.Take(targetCount).ToList();
                }

                var finalHistory = RebuildHistoryForFinalSelection(prevHistory, finalSelected, todayLocal, nowUtc, rule.CooldownDays, fingerprint);
                finalHistory.Impressions = globalImpressions;
                finalHistory.LastTheme = theme;
                finalHistory.LastEditorial = editorial;
                finalHistory.ManagedOverviewWritten = !string.IsNullOrWhiteSpace(boxSetOverview);
                selection.UpdatedHistory = finalHistory;
            }
            else if (finalSelected.Count > targetCount)
            {
                finalSelected = finalSelected.Take(targetCount).ToList();
                selection.UpdatedHistory.TodayItemIds = finalSelected.Select(x => x.InternalId).ToList();
            }

            selection.UpdatedHistory.Impressions = globalImpressions;
            selection.UpdatedHistory.ConfigFingerprint = fingerprint;
            var selectedIds = finalSelected.Select(x => x.InternalId).ToArray();

            // Compute zero-pollution per-user personalized slates (reusing sharedCorpus!)
            var perUserCount = 0;
            var perUserLlmCount = 0;
            if (wantPerUser && ((interactions != null && interactions.Count > 0) || (doubanMappedUserIds != null && doubanMappedUserIds.Count > 0)))
            {
                var updatedUserPicks = await ComputePerUserSlatesAsync(
                    rule,
                    fingerprint,
                    candidates,
                    profileContext,
                    interactions ?? new List<UserInteraction>(),
                    seriesCatchupByUser,
                    externalContext,
                    doubanMappedUserIds,
                    batchCache?.ActivityPlayback,
                    sharedCorpus,
                    prevHistory?.UserPicks,
                    todayLocal,
                    nowUtc,
                    effectiveForceRotate,
                    wantPerUserLlm ? llmSettings : null,
                    cancellationToken).ConfigureAwait(false);
                selection.UpdatedHistory.UserPicks = updatedUserPicks;
                perUserCount = updatedUserPicks.Count;
                perUserLlmCount = updatedUserPicks.Values.Count(s => s != null && s.UsedLlm);
            }
            else
            {
                // Explicitly clear stale per-user picks when EnablePerUserPicks is disabled!
                selection.UpdatedHistory.UserPicks = new Dictionary<string, UserPickSlate>(StringComparer.OrdinalIgnoreCase);
            }

            string targetId = prevHistory?.LastTargetId ?? string.Empty;
            int added = 0;
            int removed = 0;
            var clearStaleOverview = selection.Rotated &&
                                     string.IsNullOrWhiteSpace(boxSetOverview) &&
                                     (prevHistory?.ManagedOverviewWritten ?? false);

            if (isPlaylist)
            {
                (targetId, added, removed) = await SyncPlaylistAsync(
                    rule, selectedIds, prevHistory?.LastTargetId, alreadySyncedToday: !selection.Rotated, cancellationToken).ConfigureAwait(false);
            }
            else if (!isVirtualOnly)
            {
                (targetId, added, removed) = await SyncBoxSetAsync(
                    rule, selectedIds, prevHistory?.LastTargetId, boxSetOverview, clearStaleOverview).ConfigureAwait(false);
                if (clearStaleOverview) selection.UpdatedHistory.ManagedOverviewWritten = false;
                else if (!string.IsNullOrWhiteSpace(boxSetOverview)) selection.UpdatedHistory.ManagedOverviewWritten = true;
            }

            selection.UpdatedHistory.LastTargetId = targetId ?? string.Empty;
            historyDoc.Rules[ruleKey] = selection.UpdatedHistory;

            var modeTag = usedLlm
                ? "SmartTaste+LLM"
                : (isSmart ? "SmartTaste" : (rule.SelectionMode ?? "Balanced"));
            var themePart = !string.IsNullOrWhiteSpace(theme) ? $"｜主题「{theme}」" : string.Empty;
            var perUserPart = perUserCount > 0
                ? (perUserLlmCount > 0 ? $"｜千人千面 {perUserCount} 人(LLM {perUserLlmCount})" : $"｜千人千面 {perUserCount} 人")
                : string.Empty;
            var outTypeLabel = isVirtualOnly ? "VirtualOnly" : (isPlaylist ? "Playlist" : "BoxSet");
            var statusText = selection.Rotated
                ? $"[{modeTag}] 已轮换精选 {selectedIds.Length} 项（候选池 {selection.EligiblePoolCount}，新增 {added}，移出 {removed}）{themePart}{perUserPart}{llmNote}"
                : $"[{modeTag}] 今日已刷新，保持 {selectedIds.Length} 项（新增 {added}，移出 {removed}）{perUserPart}";

            _logger.Info("DailyPicks [{0}] -> {1} (id={2}): {3}", rule.Name, outTypeLabel, targetId, statusText);

            return new RuleSyncResult
            {
                RuleId = rule.Id,
                RuleName = rule.Name,
                OutputType = outTypeLabel,
                TargetId = targetId ?? string.Empty,
                EligibleCount = selection.EligiblePoolCount,
                FreshCount = selection.FreshPoolCount,
                SelectedCount = selectedIds.Length,
                AddedCount = added,
                RemovedCount = removed,
                Rotated = selection.Rotated,
                Skipped = !selection.Rotated && added == 0 && removed == 0 && perUserCount == 0,
                UsedLlm = usedLlm,
                Theme = theme,
                Editorial = editorial,
                PerUserCount = perUserCount,
                PerUserLlmCount = perUserLlmCount,
                Message = statusText,
            };
        }

        private async Task EnrichImdbRatingsAsync(List<CandidateItem> candidates, CancellationToken cancellationToken)
        {
            var needed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in candidates)
            {
                if (!string.IsNullOrWhiteSpace(c.ImdbId)) needed.Add(c.ImdbId);
            }

            if (needed.Count == 0) return;

            var ratings = await ImdbDatasetStore.GetRatingsForLocalIdsAsync(
                Plugin.Instance?.ImdbCacheFilePath, needed, cancellationToken).ConfigureAwait(false);
            if (ratings == null || ratings.Count == 0) return;

            foreach (var c in candidates)
            {
                if (!string.IsNullOrWhiteSpace(c.ImdbId) && ratings.TryGetValue(c.ImdbId, out var entry))
                {
                    c.ImdbRating = entry.Rating;
                    c.ImdbVotes = entry.Votes;
                }
            }
        }

        private string[] GetIncludeTypesForRule(PickRule rule)
        {
            var mt = (rule.MediaTypes ?? "Movie").Trim();
            if (string.Equals(mt, "Series", StringComparison.OrdinalIgnoreCase)) return new[] { "Series" };
            if (string.Equals(mt, "Both", StringComparison.OrdinalIgnoreCase)) return new[] { "Movie", "Series" };
            return new[] { "Movie" };
        }

        private List<CandidateItem> LoadCandidatesForRule(PickRule rule, DateTime todayLocal, bool needPeople, bool needVotes, bool probeMediaStreams)
        {
            var query = new InternalItemsQuery
            {
                IncludeItemTypes = GetIncludeTypesForRule(rule),
                Recursive = true,
                IsVirtualItem = false,
            };

            if (rule.MinRating > 0) query.MinCommunityRating = rule.MinRating;

            var parentIds = ParseLibraryIds(rule.LibraryIds);
            if (parentIds.Length > 0) query.AncestorIds = parentIds;

            // Push ExcludePlayedForUserId directly into Emby SQLite query (avoids 20k N+1 GetUserData calls!)
            if (!string.IsNullOrWhiteSpace(rule.ExcludePlayedForUserId))
            {
                var playedUser = ResolveUser(rule.ExcludePlayedForUserId);
                if (playedUser != null)
                {
                    query.User = playedUser;
                    query.IsPlayed = false;
                }
            }

            var items = _libraryManager.GetItemList(query) ?? Array.Empty<BaseItem>();

            var includeGenres = SelectionEngine.ParseCsvSet(rule.IncludeGenres);
            var excludeGenres = SelectionEngine.ParseCsvSet(rule.ExcludeGenres);
            var includeTags = SelectionEngine.ParseCsvSet(rule.IncludeTags);
            var excludeTags = SelectionEngine.ParseCsvSet(rule.ExcludeTags);

            var candidates = new List<CandidateItem>(items.Length);
            var seenIds = new HashSet<long>();
            foreach (var item in items)
            {
                if (item == null || item.InternalId <= 0 || !seenIds.Add(item.InternalId)) continue;

                if (rule.MinYear > 0 && (!item.ProductionYear.HasValue || item.ProductionYear.Value < rule.MinYear)) continue;
                if (rule.MaxYear > 0 && (!item.ProductionYear.HasValue || item.ProductionYear.Value > rule.MaxYear)) continue;

                var genres = item.Genres != null
                    ? item.Genres.Where(g => !string.IsNullOrWhiteSpace(g)).Select(g => g.Trim()).ToList()
                    : new List<string>();
                if (includeGenres.Count > 0 && !genres.Any(g => includeGenres.Contains(g))) continue;
                if (excludeGenres.Count > 0 && genres.Any(g => excludeGenres.Contains(g))) continue;

                var tags = item.Tags != null
                    ? item.Tags.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).ToList()
                    : new List<string>();
                if (includeTags.Count > 0 && !tags.Any(t => includeTags.Contains(t))) continue;
                if (excludeTags.Count > 0 && tags.Any(t => excludeTags.Contains(t))) continue;

                candidates.Add(BuildCandidateItem(
                    item,
                    genres,
                    tags,
                    isPlayed: false,
                    todayLocal,
                    needPeople,
                    needLocalTmdbMeta: needVotes || rule.EnableRichDimensions,
                    probeNfo: needVotes,
                    probeMediaStreams: probeMediaStreams));
            }

            return candidates;
        }

        private (List<UserInteraction> Interactions, List<CandidateItem> ProfileContext, Dictionary<string, Dictionary<long, (int PlayedCount, string Note)>> SeriesCatchupByUser) LoadSmartInteractions(
            PickRule rule,
            List<CandidateItem> eligibleCandidates,
            DateTime todayLocal,
            DateTime nowUtc,
            bool wantPerUser,
            BatchRunCache batchCache)
        {
            var interactions = new List<UserInteraction>();
            var seriesCatchupByUser = new Dictionary<string, Dictionary<long, (int PlayedCount, string Note)>>(StringComparer.OrdinalIgnoreCase);
            var contextById = new Dictionary<long, CandidateItem>(eligibleCandidates.Count);
            foreach (var c in eligibleCandidates) contextById[c.InternalId] = c;

            var users = _userManager.GetUserList(new UserQuery()) ?? Array.Empty<User>();
            var playbackIndex = LoadRecentRealPlaybackIndex(users, nowUtc, batchCache);
            var includeTypes = GetIncludeTypesForRule(rule);
            var includesSeries = includeTypes.Any(t => string.Equals(t, "Series", StringComparison.OrdinalIgnoreCase)) &&
                                 eligibleCandidates.Any(c => string.Equals(c.MediaType, "Series", StringComparison.OrdinalIgnoreCase));
            var parentIds = ParseLibraryIds(rule.LibraryIds);
            var abandonedCutoffUtc = nowUtc.AddDays(-30);
            var latestEpisodeCreatedCache = new Dictionary<long, DateTime?>();
            var totalEpCountCache = batchCache?.SeriesEpisodeCountById ?? new Dictionary<long, int>();

            var singleProfileUid = NormalizeUserId(rule.ProfileUserId);
            var coupleUids = ParseNormalizedUserIds(rule.CoupleUserIds);
            var shouldScanEpisodesForUser = new Func<string, bool>(uid =>
                rule.EnableRichDimensions && includesSeries &&
                (wantPerUser ||
                 (string.IsNullOrEmpty(singleProfileUid) && coupleUids.Count == 0) ||
                 string.Equals(uid, singleProfileUid, StringComparison.OrdinalIgnoreCase) ||
                 coupleUids.Contains(uid)));

            foreach (var u in users)
            {
                if (u == null) continue;
                var uidStr = NormalizeUserId(u.Id.ToString("N"));
                var seenForUser = new HashSet<long>();
                var playedSeriesIds = new HashSet<long>();
                var multiEpSeriesForUser = new HashSet<long>();

                Dictionary<long, (int Count, DateTime? FirstPlayedUtc, DateTime? LastPlayedUtc)> epProgressBySeries = null;
                if (shouldScanEpisodesForUser(uidStr))
                {
                    epProgressBySeries = CollectUserEpisodeProgress(u, parentIds);
                    foreach (var kv in epProgressBySeries)
                    {
                        if (kv.Value.Count >= 3) multiEpSeriesForUser.Add(kv.Key);
                    }
                }

                void CollectFromQuery(int mode) // 0=fav, 1=played, 2=resumable(abandoned)
                {
                    var q = new InternalItemsQuery
                    {
                        User = u,
                        IncludeItemTypes = includeTypes,
                        Recursive = true,
                        IsVirtualItem = false,
                    };
                    if (mode == 0) q.IsFavorite = true;
                    else if (mode == 1) q.IsPlayed = true;
                    else q.IsResumable = true;
                    if (parentIds.Length > 0) q.AncestorIds = parentIds;

                    var matched = _libraryManager.GetItemList(q) ?? Array.Empty<BaseItem>();
                    foreach (var it in matched)
                    {
                        if (it == null || it.InternalId <= 0 || !seenForUser.Add(it.InternalId)) continue;
                        var ud = _userDataManager.GetUserData(u, it);
                        if (ud == null) continue;

                        var isSeriesItem = string.Equals(it.GetType().Name, "Series", StringComparison.OrdinalIgnoreCase);
                        if (isSeriesItem && ud.Played) playedSeriesIds.Add(it.InternalId);

                        var isPositive = ud.IsFavorite || ud.Played || ud.PlayCount > 0;
                        var isAbandoned = mode == 2
                            && !ud.IsFavorite
                            && !ud.Played
                            && !(isSeriesItem && multiEpSeriesForUser.Contains(it.InternalId))
                            && ud.PlaybackPositionTicks > 0
                            && ud.LastPlayedDate.HasValue
                            && ud.LastPlayedDate.Value.UtcDateTime <= abandonedCutoffUtc;

                        if (!isPositive && !isAbandoned) continue;

                        var lastPlayedUtc = ud.LastPlayedDate?.UtcDateTime;
                        var isManualMarked = ud.Played
                            && lastPlayedUtc.HasValue
                            && playbackIndex != null
                            && lastPlayedUtc.Value >= playbackIndex.WindowStartUtc
                            && !playbackIndex.HasRealPlayback(uidStr, it.InternalId, it.Name, it.OriginalTitle);

                        var bingeMult = 1.0;
                        if (isSeriesItem && !isManualMarked && epProgressBySeries != null &&
                            epProgressBySeries.TryGetValue(it.InternalId, out var epStat) &&
                            epStat.Count >= 4 && epStat.FirstPlayedUtc.HasValue && epStat.LastPlayedUtc.HasValue)
                        {
                            var spanMinutes = (epStat.LastPlayedUtc.Value - epStat.FirstPlayedUtc.Value).TotalMinutes;
                            if (spanMinutes >= 30.0)
                            {
                                var spanDays = Math.Max(1.0, spanMinutes / 1440.0);
                                var epsPerDay = epStat.Count / spanDays;
                                var isEndedSeries = it is Series serObj && serObj.Status == SeriesStatus.Ended;
                                if (epsPerDay >= 2.0) bingeMult = 1.35;
                                else if (isEndedSeries && spanDays >= 90.0 && epsPerDay < 0.12) bingeMult = 0.80;
                            }
                        }

                        interactions.Add(new UserInteraction
                        {
                            UserId = uidStr,
                            ItemInternalId = it.InternalId,
                            IsFavorite = ud.IsFavorite,
                            Played = ud.Played,
                            PlayCount = ud.PlayCount,
                            IsAbandoned = isAbandoned,
                            IsManualMarked = isManualMarked,
                            BingeSpeedMultiplier = bingeMult,
                            LastPlayedDateUtc = lastPlayedUtc,
                        });

                        if (!contextById.ContainsKey(it.InternalId))
                        {
                            var genres = it.Genres != null ? it.Genres.Where(g => !string.IsNullOrWhiteSpace(g)).Select(g => g.Trim()).ToList() : new List<string>();
                            var tags = it.Tags != null ? it.Tags.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).ToList() : new List<string>();
                            contextById[it.InternalId] = BuildCandidateItem(
                                it,
                                genres,
                                tags,
                                ud.Played,
                                todayLocal,
                                needPeople: true,
                                needLocalTmdbMeta: rule.EnableRichDimensions,
                                probeNfo: false,
                                probeMediaStreams: false);
                        }
                    }
                }

                CollectFromQuery(0);
                CollectFromQuery(1);
                if (rule.EnableRichDimensions) CollectFromQuery(2);

                if (epProgressBySeries != null && epProgressBySeries.Count > 0)
                {
                    var catchups = new Dictionary<long, (int PlayedCount, string Note)>();
                    foreach (var kv in epProgressBySeries)
                    {
                        var sid = kv.Key;
                        var (epCount, _, lastEpUtc) = kv.Value;
                        if (epCount < 3 || playedSeriesIds.Contains(sid) || !contextById.TryGetValue(sid, out var seriesCand)) continue;
                        if (!lastEpUtc.HasValue) continue;

                        var totalEps = GetSeriesEpisodeCount(sid, totalEpCountCache);
                        if (totalEps > 0) seriesCand.TotalEpisodeCount = totalEps;

                        var latestAdded = GetLatestEpisodeCreatedUtc(sid, latestEpisodeCreatedCache);
                        if (latestAdded.HasValue && latestAdded.Value > lastEpUtc.Value.AddDays(3))
                        {
                            catchups[sid] = (epCount, $"已追 {epCount} 集，剧集有新集/新季更新");
                        }
                        else
                        {
                            var pausedDays = (nowUtc - lastEpUtc.Value).TotalDays;
                            if (pausedDays >= 15 && pausedDays <= 120)
                            {
                                catchups[sid] = (epCount, $"已追 {epCount} 集，停追 {(int)pausedDays} 天适合回血续追");
                            }
                            else if (totalEps >= 4 && epCount < totalEps && ((double)epCount / totalEps) >= 0.72)
                            {
                                catchups[sid] = (epCount, $"已追 {epCount}/{totalEps} 集，临门一脚收官");
                            }
                        }
                    }

                    if (catchups.Count > 0) seriesCatchupByUser[uidStr] = catchups;
                }
            }

            // Populate TotalEpisodeCount for Ended series candidates so Weekend Bingeable Miniseries works
            if (rule.EnableRichDimensions && includesSeries)
            {
                foreach (var c in eligibleCandidates)
                {
                    if (string.Equals(c.MediaType, "Series", StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(c.SeriesStatus, "Ended", StringComparison.OrdinalIgnoreCase) &&
                        c.TotalEpisodeCount == 0)
                    {
                        c.TotalEpisodeCount = GetSeriesEpisodeCount(c.InternalId, totalEpCountCache);
                    }
                }
            }

            return (interactions, contextById.Values.ToList(), seriesCatchupByUser);
        }

        private Dictionary<long, (int Count, DateTime? FirstPlayedUtc, DateTime? LastPlayedUtc)> CollectUserEpisodeProgress(User user, long[] parentIds)
        {
            var progress = new Dictionary<long, (int Count, DateTime? FirstPlayedUtc, DateTime? LastPlayedUtc)>();
            try
            {
                var q = new InternalItemsQuery
                {
                    User = user,
                    IncludeItemTypes = new[] { "Episode" },
                    IsPlayed = true,
                    Recursive = true,
                    IsVirtualItem = false,
                };
                if (parentIds != null && parentIds.Length > 0) q.AncestorIds = parentIds;

                var episodes = _libraryManager.GetItemList(q) ?? Array.Empty<BaseItem>();
                foreach (var ep in episodes)
                {
                    if (ep == null || ep.SeriesId <= 0) continue;
                    var ud = _userDataManager.GetUserData(user, ep);
                    var lp = ud?.LastPlayedDate?.UtcDateTime;
                    if (progress.TryGetValue(ep.SeriesId, out var prev))
                    {
                        var first = prev.FirstPlayedUtc;
                        var latest = prev.LastPlayedUtc;
                        if (lp.HasValue)
                        {
                            if (!first.HasValue || lp.Value < first.Value) first = lp;
                            if (!latest.HasValue || lp.Value > latest.Value) latest = lp;
                        }

                        progress[ep.SeriesId] = (prev.Count + 1, first, latest);
                    }
                    else
                    {
                        progress[ep.SeriesId] = (1, lp, lp);
                    }
                }
            }
            catch
            {
                // Best-effort episode scan
            }

            return progress;
        }

        private DateTime? GetLatestEpisodeCreatedUtc(long seriesId, Dictionary<long, DateTime?> cache)
        {
            if (cache.TryGetValue(seriesId, out var cached)) return cached;

            DateTime? latest = null;
            try
            {
                // Push ORDER BY DateCreated DESC LIMIT 1 directly into Emby SQLite query!
                var eps = _libraryManager.GetItemList(new InternalItemsQuery
                {
                    AncestorIds = new[] { seriesId },
                    IncludeItemTypes = new[] { "Episode" },
                    Recursive = true,
                    IsVirtualItem = false,
                    OrderBy = new[] { (ItemSortBy.DateCreated, SortOrder.Descending) },
                    Limit = 1,
                }) ?? Array.Empty<BaseItem>();

                if (eps.Length > 0 && eps[0] != null && eps[0].DateCreated != default)
                {
                    latest = eps[0].DateCreated.UtcDateTime;
                }
            }
            catch
            {
                latest = null;
            }

            cache[seriesId] = latest;
            return latest;
        }

        private int GetSeriesEpisodeCount(long seriesId, Dictionary<long, int> cache)
        {
            if (cache.TryGetValue(seriesId, out var cached)) return cached;
            var count = 0;
            try
            {
                var qr = _libraryManager.GetItemsResult(new InternalItemsQuery
                {
                    AncestorIds = new[] { seriesId },
                    IncludeItemTypes = new[] { "Episode" },
                    Recursive = true,
                    IsVirtualItem = false,
                    Limit = 0,
                });
                count = qr?.TotalRecordCount ?? 0;
            }
            catch
            {
                count = 0;
            }

            cache[seriesId] = count;
            return count;
        }

        private void AnnotateFranchises(List<CandidateItem> items, PluginConfiguration config, BatchRunCache batchCache)
        {
            if (items == null || items.Count == 0) return;
            try
            {
                if (batchCache.FranchiseByItemId == null)
                {
                    var map = new Dictionary<long, (string Key, string Name, int Order)>();
                    var ownRuleNames = new HashSet<string>(
                        (config?.Rules ?? new List<PickRule>())
                            .Where(r => r != null && !string.IsNullOrWhiteSpace(r.Name))
                            .Select(r => r.Name.Trim()),
                        StringComparer.OrdinalIgnoreCase);

                    var boxSets = _libraryManager.GetItemList(new InternalItemsQuery
                    {
                        IncludeItemTypes = new[] { "BoxSet" },
                        Recursive = true,
                    }) ?? Array.Empty<BaseItem>();

                    foreach (var bs in boxSets)
                    {
                        if (bs == null || bs.InternalId <= 0 || string.IsNullOrWhiteSpace(bs.Name)) continue;
                        if (ownRuleNames.Contains(bs.Name.Trim())) continue;

                        var members = _libraryManager.GetItemList(new InternalItemsQuery
                        {
                            CollectionIds = new[] { bs.InternalId },
                            IncludeItemTypes = new[] { "Movie" },
                            Recursive = true,
                            IsVirtualItem = false,
                        }) ?? Array.Empty<BaseItem>();

                        if (members.Length < 2 || members.Length > 12) continue;

                        var ordered = members
                            .Where(m => m != null && m.InternalId > 0)
                            .OrderBy(m => m.PremiereDate?.UtcDateTime ?? (m.ProductionYear.HasValue ? new DateTime(m.ProductionYear.Value, 1, 1) : DateTime.MaxValue))
                            .ThenBy(m => m.Name ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                            .ToList();

                        var fKey = "bs:" + bs.InternalId.ToString(CultureInfo.InvariantCulture);
                        var fName = bs.Name.Trim();

                        // Assign identical FranchiseOrder to duplicate versions of the same work!
                        var orderByDedupKey = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                        var nextOrder = 1;
                        foreach (var m in ordered)
                        {
                            var dk = BuildDedupKey(m);
                            if (!orderByDedupKey.TryGetValue(dk, out var ord))
                            {
                                ord = nextOrder++;
                                orderByDedupKey[dk] = ord;
                            }

                            if (!map.ContainsKey(m.InternalId))
                            {
                                map[m.InternalId] = (fKey, fName, ord);
                            }
                        }
                    }

                    batchCache.FranchiseByItemId = map;
                }

                // Apply Emby BoxSet franchises unconditionally so BoxSets never split against tcol:
                foreach (var c in items)
                {
                    if (c == null) continue;
                    if (batchCache.FranchiseByItemId.TryGetValue(c.InternalId, out var f))
                    {
                        c.FranchiseKey = f.Key;
                        c.FranchiseName = f.Name;
                        c.FranchiseOrder = f.Order;
                    }
                }

                // Fallback: group movies sharing a TMDB belongs_to_collection (works even without Emby Auto BoxSets!)
                var byTmdbCol = items
                    .Where(c => c != null && !string.IsNullOrEmpty(c.FranchiseKey) && c.FranchiseKey.StartsWith("tcol:", StringComparison.Ordinal))
                    .GroupBy(c => c.FranchiseKey, StringComparer.OrdinalIgnoreCase);

                foreach (var grp in byTmdbCol)
                {
                    var ordered = grp
                        .OrderBy(c => c.PremiereDateUtc ?? (c.ProductionYear.HasValue ? new DateTime(c.ProductionYear.Value, 1, 1) : DateTime.MaxValue))
                        .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    var orderByDk = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    var nextOrd = 1;
                    foreach (var c in ordered)
                    {
                        var dk = !string.IsNullOrEmpty(c.DedupKey) ? c.DedupKey : ("id:" + c.InternalId);
                        if (!orderByDk.TryGetValue(dk, out var ord))
                        {
                            ord = nextOrd++;
                            orderByDk[dk] = ord;
                        }

                        c.FranchiseOrder = ord;
                    }
                }
            }
            catch
            {
                // Best-effort franchise detection
            }
        }

        private CandidateItem BuildCandidateItem(
            BaseItem item,
            List<string> genres,
            List<string> tags,
            bool isPlayed,
            DateTime todayLocal,
            bool needPeople,
            bool needLocalTmdbMeta,
            bool probeNfo,
            bool probeMediaStreams)
        {
            var people = needPeople ? ExtractKeyPeople(item) : new List<string>();
            var studios = item.Studios != null
                ? item.Studios.Where(s => !string.IsNullOrWhiteSpace(s)).Take(3).ToList()
                : new List<string>();
            var locations = item.ProductionLocations != null
                ? item.ProductionLocations.Where(l => !string.IsNullOrWhiteSpace(l)).ToList()
                : new List<string>();
            var premiereUtc = item.PremiereDate.HasValue ? (DateTime?)item.PremiereDate.Value.UtcDateTime : null;
            int? runtimeMin = (item.RunTimeTicks.HasValue && item.RunTimeTicks.Value > 0)
                ? (int?)Math.Max(1, (int)Math.Round(item.RunTimeTicks.Value / 600_000_000.0))
                : null;

            var (specScore, specBadge, hasChineseSub, isForeignLang, hasChineseAudio, hasStyledSub, origLang) =
                DetectMediaStreamSpec(item, tags, locations, probeMediaStreams);

            var mediaType = item.GetType().Name;
            var tmdbIdVal = string.Empty;
            var tmdbKey = string.Empty;
            var imdbIdVal = string.Empty;
            if (item.ProviderIds != null)
            {
                if (item.ProviderIds.TryGetValue("Tmdb", out var tmdbId) && !string.IsNullOrWhiteSpace(tmdbId))
                {
                    tmdbIdVal = tmdbId.Trim();
                    tmdbKey = $"{mediaType}:{tmdbIdVal}";
                }

                if (item.ProviderIds.TryGetValue("Imdb", out var imdbId) && !string.IsNullOrWhiteSpace(imdbId))
                {
                    imdbIdVal = imdbId.Trim();
                }
            }

            LocalTmdbMetadata localMeta = null;
            if (needLocalTmdbMeta)
            {
                localMeta = VoteCountResolver.ResolveMetadata(Plugin.Instance?.EmbyCachePath, mediaType, tmdbIdVal, item.Path, probeNfo: probeNfo);
            }

            var seriesStatus = string.Empty;
            if (item is Series ser && ser.Status.HasValue)
            {
                seriesStatus = ser.Status.Value.ToString();
            }

            var officialRating = (item.OfficialRating ?? string.Empty).Trim();
            var keywords = localMeta?.Keywords ?? new List<string>();
            var isEpisodic = string.Equals(mediaType, "Series", StringComparison.OrdinalIgnoreCase) &&
                             DetectEpisodicSeries(genres, tags, keywords, runtimeMin);

            return new CandidateItem
            {
                InternalId = item.InternalId,
                Name = item.Name ?? string.Empty,
                MediaType = mediaType,
                TmdbKey = tmdbKey,
                ImdbId = imdbIdVal,
                CommunityRating = item.CommunityRating.HasValue ? (double?)item.CommunityRating.Value : null,
                CriticRating = item.CriticRating.HasValue ? (double?)item.CriticRating.Value : null,
                VoteCount = localMeta?.VoteCount,
                HasReviewCorroboration = DetectReviewCorroboration(item, tags),
                ProductionYear = item.ProductionYear,
                PremiereDateUtc = premiereUtc,
                DateCreatedUtc = item.DateCreated != default ? (DateTime?)item.DateCreated.UtcDateTime : null,
                RuntimeMinutes = runtimeMin,
                SeriesStatus = seriesStatus,
                Genres = genres,
                Tags = tags,
                Studios = studios,
                People = people,
                TmdbKeywords = keywords,
                FranchiseKey = !string.IsNullOrEmpty(localMeta?.CollectionId) ? ("tcol:" + localMeta.CollectionId) : string.Empty,
                FranchiseName = localMeta?.CollectionName ?? string.Empty,
                ProductionLocations = locations,
                Region = CalendarContext.NormalizeRegion(locations),
                LeadPerson = people.Count > 0 ? people[0] : string.Empty,
                DedupKey = BuildDedupKey(item),
                OverviewSnippet = BuildCleanOverviewSnippet(item.Overview),
                OverviewLength = item.Overview?.Length ?? 0,
                QualitySpecScore = specScore,
                QualityBadge = specBadge,
                HasChineseSubtitle = hasChineseSub,
                HasBilingualOrStyledSub = hasStyledSub,
                HasChineseAudio = hasChineseAudio,
                OriginalLanguage = origLang,
                OfficialRating = officialRating,
                IsMatureRating = IsMatureOfficialRating(officialRating),
                IsEpisodicSeries = isEpisodic,
                IsForeignLanguage = isForeignLang,
                AnniversaryNote = CalendarContext.ComputeAnniversaryNote(premiereUtc, item.ProductionYear, todayLocal),
                IsPlayed = isPlayed,
            };
        }

        private static bool DetectReviewCorroboration(BaseItem item, List<string> tags)
        {
            if (item == null) return false;
            if (item.CriticRating.HasValue && item.CriticRating.Value > 0) return true;

            if (tags != null && tags.Count > 0)
            {
                foreach (var t in tags)
                {
                    if (string.IsNullOrWhiteSpace(t)) continue;
                    var lower = t.Trim().ToLowerInvariant();
                    if (lower.Contains("top250") || lower.Contains("top 250") ||
                        lower.Contains("豆瓣top") || lower.Contains("imdb top"))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        /// <summary>
        /// Reads real Emby MediaStreams (DOVI/HDR10+/HDR10, AV1/HEVC, TrueHD/Atmos, Chinese audio/subtitles,
        /// bilingual/ASS styled subtitles, and primary audio language) with safe fallback to path/tag heuristics.
        /// </summary>
        private static (double Score, string Badge, bool HasChineseSub, bool IsForeignLang, bool HasChineseAudio, bool HasStyledSub, string OriginalLang) DetectMediaStreamSpec(
            BaseItem item,
            List<string> tags,
            List<string> locations,
            bool probeMediaStreams)
        {
            var path = (item.Path ?? string.Empty).ToLowerInvariant();
            var tagSet = new HashSet<string>(tags ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
            var badges = new List<string>();
            var score = 0.0;
            var has4K = false;
            var hasDovi = false;
            var hasHdr = false;
            var hasAtmos = false;
            var hasChineseSub = false;
            var hasStyledSub = false;
            var hasChineseAudio = false;
            var hasAnyAudio = false;
            var origLang = string.Empty;

            if (probeMediaStreams && !(item is Series))
            {
                try
                {
                    var streams = item.GetMediaStreams();
                    if (streams != null && streams.Count > 0)
                    {
                        foreach (var s in streams)
                        {
                            if (s == null) continue;
                            if (s.Type == MediaStreamType.Video)
                            {
                                if ((s.Width.HasValue && s.Width.Value >= 3800) || item.Width >= 3800) has4K = true;
                                if (s.ExtendedVideoType == ExtendedVideoTypes.DolbyVision ||
                                    (!string.IsNullOrEmpty(s.VideoRange) && s.VideoRange.IndexOf("Dolby", StringComparison.OrdinalIgnoreCase) >= 0))
                                {
                                    hasDovi = true;
                                }
                                else if (s.ExtendedVideoType == ExtendedVideoTypes.Hdr10 ||
                                         s.ExtendedVideoType == ExtendedVideoTypes.Hdr10Plus ||
                                         s.ExtendedVideoType == ExtendedVideoTypes.HyperLogGamma ||
                                         (!string.IsNullOrEmpty(s.VideoRange) && s.VideoRange.IndexOf("HDR", StringComparison.OrdinalIgnoreCase) >= 0))
                                {
                                    hasHdr = true;
                                }
                            }
                            else if (s.Type == MediaStreamType.Audio)
                            {
                                hasAnyAudio = true;
                                var title = (s.DisplayTitle ?? s.Title ?? string.Empty).ToLowerInvariant();
                                var codec = (s.Codec ?? string.Empty).ToLowerInvariant();
                                if (title.Contains("atmos") || title.Contains("dts:x") ||
                                    ((codec == "truehd" || codec == "dts") && (s.Channels ?? 0) >= 6))
                                {
                                    hasAtmos = true;
                                }

                                if (IsChineseLanguage(s.Language, s.DisplayLanguage, s.Title)) hasChineseAudio = true;
                                if (string.IsNullOrEmpty(origLang))
                                {
                                    origLang = NormalizeAudioLanguage(s.Language, s.DisplayLanguage, s.Title);
                                }
                            }
                            else if (s.Type == MediaStreamType.Subtitle)
                            {
                                if (IsChineseLanguage(s.Language, s.DisplayLanguage, s.Title))
                                {
                                    hasChineseSub = true;
                                    var subCodec = (s.Codec ?? string.Empty).ToLowerInvariant();
                                    var subTitle = (s.DisplayTitle ?? s.Title ?? string.Empty).ToLowerInvariant();
                                    if (subCodec == "ass" || subCodec == "ssa" ||
                                        subTitle.Contains("双语") || subTitle.Contains("中英") || subTitle.Contains("特效"))
                                    {
                                        hasStyledSub = true;
                                    }
                                }
                            }
                        }
                    }
                }
                catch
                {
                    // Fall back cleanly to path/tag heuristics
                }
            }

            if (has4K || item.Width >= 3800 || path.Contains("2160p") || path.Contains("4k") || tagSet.Contains("4K"))
            {
                score += 0.45;
                badges.Add("4K");
            }

            if (hasDovi || path.Contains("dovi") || path.Contains("dv.") || path.Contains("dolby") || tagSet.Contains("杜比视界"))
            {
                score += 0.30;
                badges.Add("杜比视界");
            }
            else if (hasHdr || path.Contains("hdr") || tagSet.Contains("HDR"))
            {
                score += 0.20;
                badges.Add("HDR");
            }

            if (hasAtmos || path.Contains("atmos") || tagSet.Contains("全景声"))
            {
                score += 0.15;
                badges.Add("全景声");
            }

            if (tagSet.Contains("LTX-中字") || tagSet.Contains("精修字幕"))
            {
                score += 0.25;
                hasChineseSub = true;
                hasStyledSub = true;
                badges.Add(tagSet.Contains("LTX-中字") ? "LTX-中字" : "精修字幕");
            }
            else if (path.Contains("-c.") || path.Contains("中字") || ChineseWordTokenRe.IsMatch(path))
            {
                hasChineseSub = true;
            }

            var reg = CalendarContext.NormalizeRegion(locations);
            var isChineseOrigin = string.Equals(reg, "华语", StringComparison.Ordinal);
            if (isChineseOrigin && !hasAnyAudio) hasChineseAudio = true;
            if (string.IsNullOrEmpty(origLang))
            {
                origLang = InferLanguageFromRegion(reg, locations);
            }

            var isForeignLang = hasAnyAudio && !hasChineseAudio && !isChineseOrigin;

            return (Math.Min(1.0, score), string.Join("/", badges), hasChineseSub || hasChineseAudio || isChineseOrigin, isForeignLang, hasChineseAudio, hasStyledSub, origLang);
        }

        internal static bool IsMatureOfficialRating(string officialRating)
        {
            if (string.IsNullOrWhiteSpace(officialRating)) return false;
            var r = officialRating.Trim().ToUpperInvariant();
            return r == "R" || r == "NC-17" || r == "TV-MA" || r == "X" || r == "XXX" ||
                   r == "18+" || r == "CAT III" || r == "III" || r == "三级" || r == "R18" || r == "R-18";
        }

        internal static bool DetectEpisodicSeries(List<string> genres, List<string> tags, List<string> keywords, int? episodeRuntimeMin)
        {
            var episodicMarkers = new[]
            {
                "情景喜剧", "单元剧", "脱口秀", "综艺", "真人秀", "纪录", "纪录片",
                "sitcom", "anthology", "episodic", "talk show", "reality", "sketch", "documentary", "stand-up",
            };
            bool HasAnyMarker(IEnumerable<string> list)
            {
                if (list == null) return false;
                foreach (var s in list)
                {
                    if (string.IsNullOrWhiteSpace(s)) continue;
                    foreach (var m in episodicMarkers)
                    {
                        if (s.IndexOf(m, StringComparison.OrdinalIgnoreCase) >= 0) return true;
                    }
                }

                return false;
            }

            if (HasAnyMarker(genres) || HasAnyMarker(tags) || HasAnyMarker(keywords)) return true;

            // Short-episode comedy/animation (<= 32 min per episode) is typically light/episodic weekday fare
            if (episodeRuntimeMin.HasValue && episodeRuntimeMin.Value <= 32 && genres != null)
            {
                if (genres.Any(g => !string.IsNullOrWhiteSpace(g) &&
                    (g.IndexOf("喜剧", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     g.IndexOf("Comedy", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     g.IndexOf("动画", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     g.IndexOf("Animation", StringComparison.OrdinalIgnoreCase) >= 0)))
                {
                    return true;
                }
            }

            return false;
        }

        private static string NormalizeAudioLanguage(string lang, string displayLang, string title)
        {
            var meta = $"{lang} {displayLang} {title}".ToLowerInvariant();
            if (meta.Contains("cantonese") || meta.Contains("粤语") || meta.Contains("yue")) return "yue";
            var l = (lang ?? string.Empty).Trim().ToLowerInvariant();
            if (l == "zh" || l == "chi" || l == "zho" || l == "cmn" || meta.Contains("国语") || meta.Contains("中文")) return "zh";
            if (l == "ja" || l == "jpn" || meta.Contains("japanese") || meta.Contains("日语")) return "ja";
            if (l == "ko" || l == "kor" || meta.Contains("korean") || meta.Contains("韩语")) return "ko";
            if (l == "en" || l == "eng" || meta.Contains("english")) return "en";
            if (l == "fr" || l == "fre" || l == "fra") return "fr";
            if (l == "es" || l == "spa") return "es";
            if (l == "de" || l == "ger" || l == "deu") return "de";
            if (l == "it" || l == "ita") return "it";
            if (l == "ru" || l == "rus") return "ru";
            if (l == "hi" || l == "hin") return "hi";
            if (l == "th" || l == "tha") return "th";
            if (l == "sv" || l == "swe" || l == "da" || l == "dan" || l == "no" || l == "nor") return "nordic";
            return string.Empty;
        }

        private static string InferLanguageFromRegion(string region, List<string> locations)
        {
            if (locations != null && locations.Any(loc => loc != null && (loc.IndexOf("Hong Kong", StringComparison.OrdinalIgnoreCase) >= 0 || loc.Contains("香港"))))
            {
                return "yue";
            }

            switch (region)
            {
                case "华语": return "zh";
                case "日本": return "ja";
                case "韩国": return "ko";
                case "欧美": return "en";
                case "印度": return "hi";
                default: return string.Empty;
            }
        }

        private static bool IsChineseLanguage(string lang, string displayLang, string title)
        {
            if (!string.IsNullOrWhiteSpace(lang))
            {
                var l = lang.Trim().ToLowerInvariant();
                if (ChineseIsoCodes.Contains(l)) return true;
            }

            var meta = $"{displayLang} {title}".ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(meta)) return false;
            return meta.Contains("chinese") || meta.Contains("中文") || meta.Contains("简体") ||
                   meta.Contains("繁体") || meta.Contains("中字") || meta.Contains("中英") ||
                   meta.Contains("国语") || meta.Contains("粤语") || meta.Contains("双语") ||
                   ChineseWordTokenRe.IsMatch(meta);
        }

        private void AnnotateBirthdayPeople(List<CandidateItem> candidates, DateTime todayLocal, BatchRunCache batchCache)
        {
            if (candidates == null || candidates.Count == 0) return;
            try
            {
                if (batchCache.BirthdayPersonNames == null)
                {
                    var persons = _libraryManager.GetItemList(new InternalItemsQuery
                    {
                        IncludeItemTypes = new[] { "Person" },
                        Recursive = true,
                    }) ?? Array.Empty<BaseItem>();

                    var bNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var p in persons)
                    {
                        if (p == null || string.IsNullOrWhiteSpace(p.Name) || !p.PremiereDate.HasValue) continue;
                        if (CalendarContext.IsBirthdayNear(p.PremiereDate.Value.DateTime, todayLocal, windowDays: 3))
                        {
                            bNames.Add(p.Name.Trim());
                        }
                    }

                    batchCache.BirthdayPersonNames = bNames;
                }

                if (batchCache.BirthdayPersonNames.Count == 0) return;

                foreach (var c in candidates)
                {
                    if (c.People == null) continue;
                    var hit = c.People.Take(4).FirstOrDefault(p => !string.IsNullOrWhiteSpace(p) && batchCache.BirthdayPersonNames.Contains(p.Trim()));
                    if (!string.IsNullOrEmpty(hit))
                    {
                        c.BirthdayPersonNote = $"🎂 主创本周生日({hit})";
                    }
                }
            }
            catch
            {
                // Best-effort easter egg
            }
        }

        private static HashSet<string> ParseNormalizedUserIds(string csv)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in SelectionEngine.ParseCsvSet(csv))
            {
                var norm = NormalizeUserId(raw);
                if (!string.IsNullOrEmpty(norm)) set.Add(norm);
            }

            return set;
        }

        private static List<CandidateItem> ExtractRecentFinished(
            PickRule rule,
            List<CandidateItem> profileContext,
            List<UserInteraction> interactions,
            DateTime nowUtc)
        {
            var coupleUids = ParseNormalizedUserIds(rule?.CoupleUserIds);
            if (coupleUids.Count >= 2)
            {
                return ExtractRecentFinishedForUsers(coupleUids, profileContext, interactions, nowUtc);
            }

            return ExtractRecentFinished(rule?.ProfileUserId, profileContext, interactions, nowUtc);
        }

        private static List<CandidateItem> ExtractRecentFinished(
            string profileUserId,
            List<CandidateItem> profileContext,
            List<UserInteraction> interactions,
            DateTime nowUtc)
        {
            var normProfile = NormalizeUserId(profileUserId);
            var targetSet = !string.IsNullOrEmpty(normProfile)
                ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) { normProfile }
                : null;
            return ExtractRecentFinishedForUsers(targetSet, profileContext, interactions, nowUtc);
        }

        private static List<CandidateItem> ExtractRecentFinishedForUsers(
            HashSet<string> targetUserIds,
            List<CandidateItem> profileContext,
            List<UserInteraction> interactions,
            DateTime nowUtc)
        {
            if (profileContext == null || interactions == null || interactions.Count == 0)
            {
                return new List<CandidateItem>();
            }

            var byId = BuildSafeDict(profileContext);
            var cutoff = nowUtc.AddDays(-14);
            var filterUsers = targetUserIds != null && targetUserIds.Count > 0;

            return interactions
                .Where(x => x != null
                            && x.Played
                            && !x.IsManualMarked
                            && !(x.ExternalRating >= 1 && x.ExternalRating <= 2 && !x.IsFavorite)
                            && x.LastPlayedDateUtc.HasValue
                            && x.LastPlayedDateUtc.Value >= cutoff
                            && byId.ContainsKey(x.ItemInternalId)
                            && (!filterUsers || targetUserIds.Contains(NormalizeUserId(x.UserId))))
                .OrderByDescending(x => x.LastPlayedDateUtc.Value)
                .Select(x => x.ItemInternalId)
                .Distinct()
                .Take(4)
                .Select(id => byId[id])
                .ToList();
        }

        private static string BuildCleanOverviewSnippet(string rawOverview)
        {
            if (string.IsNullOrWhiteSpace(rawOverview)) return string.Empty;

            var s = rawOverview.Trim();
            const string sep = "\n──────────\n";
            if (s.StartsWith("【AI影评】", StringComparison.Ordinal))
            {
                var idx = s.IndexOf(sep, StringComparison.Ordinal);
                if (idx >= 0) s = s.Substring(idx + sep.Length).Trim();
            }

            return LlmCurator.TrimSnippet(s, 160);
        }

        private static void PopulateGlobalPlayCounts(List<CandidateItem> candidates, List<UserInteraction> interactions)
        {
            if (candidates == null || interactions == null || interactions.Count == 0) return;

            var counts = new Dictionary<long, int>();
            foreach (var x in interactions)
            {
                if (x != null && (x.Played || x.PlayCount > 0 || x.IsFavorite))
                {
                    counts[x.ItemInternalId] = counts.TryGetValue(x.ItemInternalId, out var c) ? c + 1 : 1;
                }
            }

            foreach (var c in candidates)
            {
                if (counts.TryGetValue(c.InternalId, out var gp)) c.GlobalPlayUsers = gp;
            }
        }

        private static List<CandidateItem> ExtractTasteSeeds(
            PickRule rule,
            List<CandidateItem> profileContext,
            List<UserInteraction> interactions)
        {
            if (profileContext == null || interactions == null || interactions.Count == 0)
            {
                return new List<CandidateItem>();
            }

            var byId = BuildSafeDict(profileContext);
            var coupleUids = ParseNormalizedUserIds(rule?.CoupleUserIds);
            var normProfile = NormalizeUserId(rule?.ProfileUserId);
            var filterCouple = coupleUids.Count >= 2;
            var singleUser = !filterCouple && !string.IsNullOrEmpty(normProfile);
            var itemWeight = new Dictionary<long, double>();

            foreach (var x in interactions)
            {
                if (x == null || !byId.ContainsKey(x.ItemInternalId)) continue;
                if (x.ExternalRating >= 1 && x.ExternalRating <= 2 && !x.IsFavorite) continue;
                var xUid = NormalizeUserId(x.UserId);
                if (filterCouple && !coupleUids.Contains(xUid)) continue;
                if (singleUser && !string.Equals(xUid, normProfile, StringComparison.OrdinalIgnoreCase)) continue;
                var isExternalOnly = x.IsExternalWatched && !x.Played && x.PlayCount == 0;
                double watchW;
                if (x.IsManualMarked || isExternalOnly)
                {
                    if (x.ExternalRating == 5) watchW = 4.0;
                    else if (x.ExternalRating == 4) watchW = 2.4;
                    else watchW = (x.Played || x.PlayCount > 0 || x.IsExternalWatched) ? 0.45 : 0.0;
                }
                else
                {
                    watchW = x.PlayCount >= 2 ? 3.0 : (x.Played ? 1.5 : 0.0);
                    if (x.ExternalRating == 5) watchW += 1.5;
                    else if (x.ExternalRating == 4) watchW += 0.8;
                }

                var w = (x.IsFavorite ? 5.0 : 0.0) + watchW;
                if (w > 0)
                {
                    itemWeight[x.ItemInternalId] = itemWeight.TryGetValue(x.ItemInternalId, out var cur) ? cur + w : w;
                }
            }

            return itemWeight
                .OrderByDescending(kv => kv.Value)
                .Take(12)
                .Select(kv => byId[kv.Key])
                .ToList();
        }

        private async Task<Dictionary<string, UserPickSlate>> ComputePerUserSlatesAsync(
            PickRule rule,
            string fingerprint,
            List<CandidateItem> candidates,
            List<CandidateItem> profileContext,
            List<UserInteraction> interactions,
            Dictionary<string, Dictionary<long, (int PlayedCount, string Note)>> seriesCatchupByUser,
            ExternalContextInfo externalContext,
            HashSet<string> doubanMappedUserIds,
            ActivityPlaybackIndex activityIndex,
            TfIdfCorpus sharedCorpus,
            Dictionary<string, UserPickSlate> prevUserPicks,
            DateTime todayLocal,
            DateTime nowUtc,
            bool forceRotate,
            LlmSettings llmSettings,
            CancellationToken cancellationToken)
        {
            var result = new Dictionary<string, UserPickSlate>(StringComparer.OrdinalIgnoreCase);
            if (candidates == null || candidates.Count == 0 || ((interactions == null || interactions.Count == 0) && (doubanMappedUserIds == null || doubanMappedUserIds.Count == 0)))
            {
                return result;
            }

            var candidateById = BuildSafeDict(candidates);
            var playedByUser = new Dictionary<string, HashSet<long>>(StringComparer.OrdinalIgnoreCase);
            var nostalgiaByUser = new Dictionary<string, HashSet<long>>(StringComparer.OrdinalIgnoreCase);
            var upgradeRewatchByUser = new Dictionary<string, HashSet<long>>(StringComparer.OrdinalIgnoreCase);
            var activeUsers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var rewatchCutoffUtc = nowUtc.AddDays(-365);

            if (doubanMappedUserIds != null)
            {
                foreach (var du in doubanMappedUserIds)
                {
                    if (!string.IsNullOrWhiteSpace(du)) activeUsers.Add(NormalizeUserId(du));
                }
            }

            foreach (var x in interactions)
            {
                if (x == null || string.IsNullOrWhiteSpace(x.UserId)) continue;
                var uid = NormalizeUserId(x.UserId);
                if (x.IsFavorite || x.Played || x.PlayCount > 0 || x.IsExternalWatched) activeUsers.Add(uid);

                if (x.Played || x.IsExternalWatched)
                {
                    if (!playedByUser.TryGetValue(uid, out var set))
                    {
                        set = new HashSet<long>();
                        playedByUser[uid] = set;
                    }

                    set.Add(x.ItemInternalId);

                    if (rule.EnableRichDimensions && rule.AllowNostalgiaRewatch && x.IsFavorite && x.LastPlayedDateUtc.HasValue)
                    {
                        if (candidateById.TryGetValue(x.ItemInternalId, out var cand) &&
                            cand.QualitySpecScore >= 0.45 &&
                            cand.DateCreatedUtc.HasValue &&
                            cand.DateCreatedUtc.Value > x.LastPlayedDateUtc.Value.AddDays(7))
                        {
                            if (!upgradeRewatchByUser.TryGetValue(uid, out var uset))
                            {
                                uset = new HashSet<long>();
                                upgradeRewatchByUser[uid] = uset;
                            }

                            uset.Add(x.ItemInternalId);
                        }
                        else if (x.LastPlayedDateUtc.Value <= rewatchCutoffUtc)
                        {
                            if (!nostalgiaByUser.TryGetValue(uid, out var rset))
                            {
                                rset = new HashSet<long>();
                                nostalgiaByUser[uid] = rset;
                            }

                            rset.Add(x.ItemInternalId);
                        }
                    }
                }
            }

            var targetCount = Math.Max(1, rule.Count > 0 ? rule.Count : 30);
            var todayStr = todayLocal.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var useUserLlm = llmSettings != null && LlmClient.IsConfigured(llmSettings);
            var recallCount = useUserLlm
                ? Math.Min(75, Math.Max(Math.Min(55, Math.Max(targetCount, 40)), targetCount * 2))
                : targetCount;

            var dictLock = new object();
            var consecutiveHardLlmErrors = 0;
            // Pre-resolve BaseItem once per candidate so per-user Emby visibility checks (IsVisible) run in O(1) memory with zero extra DB queries
            var baseItemById = new Dictionary<long, BaseItem>(candidates.Count);
            foreach (var c in candidates)
            {
                if (c != null && c.InternalId > 0 && !baseItemById.ContainsKey(c.InternalId))
                {
                    baseItemById[c.InternalId] = _libraryManager.GetItemById(c.InternalId);
                }
            }

            using (var sem = new SemaphoreSlim(useUserLlm ? 3 : 6))
            {
                var tasks = new List<Task>(activeUsers.Count);
                foreach (var uid in activeUsers)
                {
                    var capturedUid = uid;
                    tasks.Add(Task.Run(async () =>
                    {
                        await sem.WaitAsync(cancellationToken).ConfigureAwait(false);
                        try
                        {
                            UserPickSlate prevSlate = null;
                            prevUserPicks?.TryGetValue(capturedUid, out prevSlate);

                            var slateConfigOk = prevSlate != null &&
                                                (string.IsNullOrEmpty(prevSlate.ConfigFingerprint) ||
                                                 string.Equals(prevSlate.ConfigFingerprint, fingerprint, StringComparison.Ordinal));
                            var slateLlmOk = !useUserLlm ||
                                             (prevSlate != null && (prevSlate.UsedLlm || string.Equals(prevSlate.LlmAttemptedDate, todayStr, StringComparison.Ordinal)));

                            if (!forceRotate &&
                                slateConfigOk &&
                                slateLlmOk &&
                                prevSlate != null &&
                                string.Equals(prevSlate.LastDate, todayStr, StringComparison.Ordinal) &&
                                prevSlate.ItemIds != null &&
                                prevSlate.ItemIds.Count >= Math.Min(targetCount, 10))
                            {
                                lock (dictLock) result[capturedUid] = prevSlate;
                                return;
                            }

                            var targetUser = ResolveUser(capturedUid);
                            if (targetUser == null)
                            {
                                return;
                            }

                            var visibleCandidates = candidates
                                .Where(c => c != null && baseItemById.TryGetValue(c.InternalId, out var bi) && bi != null && bi.IsVisible(targetUser))
                                .ToList();
                            if (visibleCandidates.Count == 0)
                            {
                                return;
                            }

                            var playedSet = playedByUser.TryGetValue(capturedUid, out var ps) ? ps : null;
                            var nostalgiaSet = nostalgiaByUser.TryGetValue(capturedUid, out var ns) ? ns : null;
                            var upgradeSet = upgradeRewatchByUser.TryGetValue(capturedUid, out var us) ? us : null;
                            var userCatchups = (seriesCatchupByUser != null && seriesCatchupByUser.TryGetValue(capturedUid, out var cu)) ? cu : null;

                            var basePool = (playedSet != null && playedSet.Count > 0)
                                ? visibleCandidates.Where(c =>
                                    !playedSet.Contains(c.InternalId)
                                    || (userCatchups != null && userCatchups.ContainsKey(c.InternalId))
                                    || (nostalgiaSet != null && nostalgiaSet.Contains(c.InternalId))
                                    || (upgradeSet != null && upgradeSet.Contains(c.InternalId))).ToList()
                                : visibleCandidates;
                            var sourcePool = basePool.Count >= Math.Min(targetCount, 10) ? basePool : visibleCandidates;

                            var userPool = sourcePool.Select(c =>
                            {
                                var clone = c.ShallowCloneForScoring();
                                clone.IsNostalgiaRewatch = nostalgiaSet != null && nostalgiaSet.Contains(c.InternalId);
                                clone.IsUpgradeRewatch = upgradeSet != null && upgradeSet.Contains(c.InternalId);
                                if (userCatchups != null && userCatchups.TryGetValue(c.InternalId, out var cInfo))
                                {
                                    clone.IsSeriesCatchup = true;
                                    clone.UserPlayedEpisodeCount = cInfo.PlayedCount;
                                    clone.SeriesCatchupNote = cInfo.Note;
                                }

                                return clone;
                            }).ToList();

                            var userRule = CloneRuleWithCount(rule, recallCount);
                            userRule.Id = $"{rule.Id}:u:{capturedUid}";
                            userRule.SelectionMode = "SmartTaste";
                            userRule.ProfileUserId = capturedUid;
                            userRule.CoupleUserIds = string.Empty;
                            userRule.ExcludePlayedForUserId = string.Empty;
                            userRule.UseLlm = false;

                            var prevHist = prevSlate != null
                                ? new RuleHistory
                                {
                                    LastDate = prevSlate.LastDate ?? string.Empty,
                                    ConfigFingerprint = prevSlate.ConfigFingerprint ?? string.Empty,
                                    LastTheme = prevSlate.Theme ?? string.Empty,
                                    TodayItemIds = prevSlate.ItemIds ?? new List<long>(),
                                    RecentKeys = prevSlate.RecentKeys ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                                }
                                : null;

                            var userImpressions = UpdateActiveImpressions(
                                prevSlate?.Impressions,
                                prevSlate?.ItemIds,
                                prevSlate?.LastDate,
                                visibleCandidates,
                                interactions,
                                activityIndex,
                                new[] { capturedUid },
                                todayLocal);
                            var userImpCounts = BuildActiveImpressionCounts(userImpressions, todayLocal);
                            var userExternalContext = externalContext != null
                                ? externalContext.ShallowCloneForScope(userImpCounts)
                                : (userImpCounts.Count > 0 ? new ExternalContextInfo { ActiveImpressionCounts = userImpCounts } : null);

                            var needUpgradeToLlm = useUserLlm && (prevSlate == null || !prevSlate.UsedLlm);
                            var sel = SelectionEngine.SelectDailyItems(
                                userRule,
                                userPool,
                                prevHist,
                                todayLocal,
                                forceRotate || needUpgradeToLlm || !slateConfigOk,
                                customSeed: null,
                                profileContextItems: profileContext,
                                interactions: interactions,
                                externalContext: userExternalContext,
                                nowUtcOverride: nowUtc,
                                sharedCorpus: sharedCorpus);

                            var finalItems = sel.Selected;
                            var usedLlm = false;
                            var llmAttemptedDate = string.Empty;
                            var userTheme = string.Empty;

                            if (useUserLlm && sel.Rotated && finalItems.Count > 0 && Volatile.Read(ref consecutiveHardLlmErrors) < 2)
                            {
                                llmAttemptedDate = todayStr;
                                try
                                {
                                    var userSeeds = ExtractTasteSeeds(userRule, profileContext, interactions);
                                    var userRecent = rule.EnableRichDimensions
                                        ? ExtractRecentFinished(capturedUid, profileContext, interactions, nowUtc)
                                        : null;
                                    var singleScope = new[] { capturedUid };
                                    var userExtProfiles = ResolveScopedExternalProfiles(externalContext, singleScope);
                                    var fallbackPrompt = LlmCurator.BuildUserPrompt(rule, finalItems, userSeeds, todayLocal, targetCount, userRecent, externalContext, compactForTools: false, scopedUserIds: singleScope);

                                    LlmLibraryToolSession userToolSession = null;
                                    LlmCallResult llmResp;
                                    if (llmSettings.EnableTools)
                                    {
                                        var toolPrompt = LlmCurator.BuildUserPrompt(rule, finalItems, userSeeds, todayLocal, targetCount, userRecent, externalContext, compactForTools: true, scopedUserIds: singleScope);
                                        userToolSession = new LlmLibraryToolSession(
                                            sel.EligiblePool,
                                            finalItems,
                                            profileContext,
                                            interactions,
                                            singleScope,
                                            prevHist,
                                            todayLocal,
                                            nowUtc,
                                            sharedCorpus: sharedCorpus,
                                            itemEmbeddings: externalContext?.ItemEmbeddings,
                                            discoveryBoostTag: externalContext?.DiscoveryBoostTag,
                                            scopedExternalProfiles: userExtProfiles);
                                        llmResp = await LlmClient.CompleteWithToolsAsync(
                                            llmSettings,
                                            LlmCurator.SystemPromptWithTools,
                                            toolPrompt,
                                            userToolSession.GetToolDefinitions(),
                                            userToolSession.Execute,
                                            cancellationToken,
                                            fallbackSystemPrompt: LlmCurator.SystemPrompt,
                                            fallbackUserPrompt: fallbackPrompt).ConfigureAwait(false);
                                    }
                                    else
                                    {
                                        llmResp = await LlmClient.CompleteAsync(llmSettings, LlmCurator.SystemPrompt, fallbackPrompt, cancellationToken)
                                            .ConfigureAwait(false);
                                    }

                                    if (llmResp.Success)
                                    {
                                        Interlocked.Exchange(ref consecutiveHardLlmErrors, 0);
                                        var discoveredExtra = (userToolSession != null && llmResp.UsedTools)
                                            ? userToolSession.GetDiscoveredCandidates()
                                            : null;
                                        var curated = LlmCurator.ParseAndValidate(
                                            llmResp.Content,
                                            rule,
                                            finalItems,
                                            targetCount,
                                            extraEligibleCandidates: discoveredExtra);
                                        if (curated != null && curated.Selected.Count > 0)
                                        {
                                            if (userToolSession != null && llmResp.UsedTools)
                                            {
                                                var usage = userToolSession.GetUsageSnapshot();
                                                var parts = usage.Where(kv => kv.Value > 0).Select(kv => $"{kv.Key}={kv.Value}");
                                                _logger.Info(
                                                    "DailyPicks [{0}] user {1}: AI 库内工具深查完成（{2} 轮，{3}，额外检索到 {4} 部遗珠）",
                                                    rule.Name,
                                                    capturedUid,
                                                    llmResp.ToolRounds,
                                                    string.Join(", ", parts),
                                                    userToolSession.DiscoveredCount);
                                            }

                                            finalItems = curated.Selected;
                                            usedLlm = true;
                                            userTheme = curated.Theme ?? string.Empty;
                                        }
                                    }
                                    else if (llmResp.StatusCode == 401 || llmResp.StatusCode == 403 ||
                                             (!string.IsNullOrEmpty(llmResp.Error) &&
                                              (llmResp.Error.Contains("连接失败") || llmResp.Error.Contains("超时"))))
                                    {
                                        Interlocked.Increment(ref consecutiveHardLlmErrors);
                                    }
                                }
                                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                                {
                                    throw;
                                }
                                catch (Exception ex)
                                {
                                    _logger.Warn("DailyPicks [{0}] per-user LLM failed for {1}: {2}", rule.Name, capturedUid, ex.Message);
                                }
                            }

                            if (finalItems.Count > targetCount) finalItems = finalItems.Take(targetCount).ToList();

                            var updatedHist = RebuildHistoryForFinalSelection(prevHist, finalItems, todayLocal, nowUtc, rule.CooldownDays, fingerprint);
                            lock (dictLock)
                            {
                                result[capturedUid] = new UserPickSlate
                                {
                                    LastDate = todayStr,
                                    ConfigFingerprint = fingerprint,
                                    UsedLlm = usedLlm,
                                    LlmAttemptedDate = llmAttemptedDate,
                                    Theme = userTheme,
                                    ItemIds = finalItems.Select(s => s.InternalId).ToList(),
                                    RecentKeys = updatedHist.RecentKeys,
                                    Impressions = userImpressions,
                                };
                            }
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            // Isolate per-user failure so other users' LLM slates are never discarded!
                            _logger.Warn("DailyPicks [{0}] per-user slate failed for {1}: {2}", rule.Name, capturedUid, ex.Message);
                        }
                        finally
                        {
                            sem.Release();
                        }
                    }, cancellationToken));
                }

                await Task.WhenAll(tasks).ConfigureAwait(false);
            }

            return result;
        }

        private static Dictionary<long, CandidateItem> BuildSafeDict(IEnumerable<CandidateItem> items)
        {
            var dict = new Dictionary<long, CandidateItem>();
            if (items == null) return dict;
            foreach (var it in items)
            {
                if (it != null && it.InternalId > 0) dict[it.InternalId] = it;
            }

            return dict;
        }

        private static PickRule CloneRuleWithCount(PickRule src, int newCount)
        {
            return new PickRule
            {
                Id = src.Id,
                Enabled = src.Enabled,
                Name = src.Name,
                OutputType = src.OutputType,
                PlaylistUserId = src.PlaylistUserId,
                MediaTypes = src.MediaTypes,
                LibraryIds = src.LibraryIds,
                LibraryArchetype = src.LibraryArchetype,
                MinRating = src.MinRating,
                MinYear = src.MinYear,
                MaxYear = src.MaxYear,
                IncludeGenres = src.IncludeGenres,
                ExcludeGenres = src.ExcludeGenres,
                IncludeTags = src.IncludeTags,
                ExcludeTags = src.ExcludeTags,
                BoostTags = src.BoostTags,
                ExcludePlayedForUserId = src.ExcludePlayedForUserId,
                Count = newCount,
                CooldownDays = src.CooldownDays,
                MaxPerLeadPerson = src.MaxPerLeadPerson,
                SelectionMode = src.SelectionMode,
                ProfileUserId = src.ProfileUserId,
                CoupleUserIds = src.CoupleUserIds,
                MovieRatioPercent = src.MovieRatioPercent,
                DiversityStrength = src.DiversityStrength,
                ExplorationPercent = src.ExplorationPercent,
                UseLlm = src.UseLlm,
                CuratorPrompt = src.CuratorPrompt,
                WriteBoxSetOverview = src.WriteBoxSetOverview,
                EnablePerUserPicks = src.EnablePerUserPicks,
                EnablePerUserLlm = src.EnablePerUserLlm,
                EnableRichDimensions = src.EnableRichDimensions,
                AllowNostalgiaRewatch = src.AllowNostalgiaRewatch,
                DedupByWork = src.DedupByWork,
                PreferChineseAudio = src.PreferChineseAudio,
            };
        }

        private async Task<HashSet<string>> ApplyDoubanSignalsAsync(
            ExternalSignalsSettings externalSettings,
            List<CandidateItem> libraryItems,
            List<UserInteraction> interactions,
            ExternalContextInfo externalContext,
            DateTime nowUtc,
            BatchRunCache batchCache,
            CancellationToken cancellationToken)
        {
            var mappedEmbyUids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            DoubanCacheDocument doubanDoc;
            if (batchCache != null && batchCache.DoubanLoaded)
            {
                doubanDoc = batchCache.DoubanCache;
            }
            else
            {
                doubanDoc = await DoubanSyncStore.SyncAndLoadAsync(
                    externalSettings,
                    Plugin.Instance?.DoubanCacheFilePath,
                    _jsonSerializer,
                    _logger,
                    nowUtc,
                    forceRefresh: false,
                    cancellationToken).ConfigureAwait(false);
                if (batchCache != null)
                {
                    batchCache.DoubanLoaded = true;
                    batchCache.DoubanCache = doubanDoc;
                }
            }

            if (doubanDoc == null || doubanDoc.Users == null || doubanDoc.Users.Count == 0)
            {
                return mappedEmbyUids;
            }

            var interactionIndex = new Dictionary<string, UserInteraction>(StringComparer.OrdinalIgnoreCase);
            if (interactions != null)
            {
                foreach (var x in interactions)
                {
                    if (x == null || string.IsNullOrWhiteSpace(x.UserId) || x.ItemInternalId <= 0) continue;
                    interactionIndex[$"{NormalizeUserId(x.UserId)}:{x.ItemInternalId}"] = x;
                }
            }

            var shouldWriteBack = externalSettings.DoubanSyncWatchedToEmby;
            var syncedKeys = batchCache?.DoubanSyncedKeysThisRun ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var maxSeasonCache = batchCache?.SeriesMaxSeasonNumberById ?? new Dictionary<long, int>();
            var totalWriteBack = 0;

            foreach (var mapping in externalSettings.DoubanUsers)
            {
                if (mapping == null) continue;
                var embyUid = NormalizeUserId(mapping.EmbyUserId);
                var doubanId = DoubanSyncStore.NormalizeDoubanId(mapping.DoubanId);
                if (string.IsNullOrEmpty(embyUid) || string.IsNullOrEmpty(doubanId)) continue;
                if (!doubanDoc.Users.TryGetValue(doubanId, out var ucache) || ucache == null) continue;

                mappedEmbyUids.Add(embyUid);
                var (matched, offLibProfile) = DoubanSyncStore.MatchAndBuildProfile(ucache, libraryItems);

                if (offLibProfile != null &&
                    (offLibProfile.PositiveSampleCount > 0 ||
                     offLibProfile.NegativeSampleCount > 0 ||
                     offLibProfile.LovedExamples.Count > 0 ||
                     offLibProfile.DislikedExamples.Count > 0 ||
                     offLibProfile.WishExamples.Count > 0))
                {
                    externalContext.ExternalUserProfiles[embyUid] = offLibProfile;
                }

                User embyUserForWriteBack = shouldWriteBack ? ResolveUser(embyUid) : null;

                // Pre-compute highest watched Douban season per Emby Series so watching S1 doesn't hide unwatched S2..N!
                var maxDoubanSeasonBySeries = new Dictionary<long, int>();
                foreach (var rec in matched)
                {
                    if (rec.Interest != null &&
                        string.Equals(rec.Interest.Status, "done", StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(rec.CandidateMediaType, "Series", StringComparison.OrdinalIgnoreCase) &&
                        rec.TargetSeasonNumber.HasValue)
                    {
                        if (!maxDoubanSeasonBySeries.TryGetValue(rec.CandidateInternalId, out var prevMax) ||
                            rec.TargetSeasonNumber.Value > prevMax)
                        {
                            maxDoubanSeasonBySeries[rec.CandidateInternalId] = rec.TargetSeasonNumber.Value;
                        }
                    }
                }

                foreach (var rec in matched)
                {
                    var it = rec.Interest;
                    if (it == null) continue;
                    var key = $"{embyUid}:{rec.CandidateInternalId}";

                    if (string.Equals(it.Status, "wish", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!externalContext.UserWishItemIds.TryGetValue(embyUid, out var wset))
                        {
                            wset = new HashSet<long>();
                            externalContext.UserWishItemIds[embyUid] = wset;
                        }

                        wset.Add(rec.CandidateInternalId);
                    }
                    else if (string.Equals(it.Status, "done", StringComparison.OrdinalIgnoreCase))
                    {
                        // For multi-season Series, only mark the entire Series as IsExternalWatched if Douban covers the latest local season
                        var coversFullWork = true;
                        if (string.Equals(rec.CandidateMediaType, "Series", StringComparison.OrdinalIgnoreCase))
                        {
                            var localMaxSeason = GetSeriesMaxSeasonNumber(rec.CandidateInternalId, maxSeasonCache);
                            var doubanMaxSeason = maxDoubanSeasonBySeries.TryGetValue(rec.CandidateInternalId, out var dm) ? dm : 1;
                            coversFullWork = localMaxSeason <= 1 || doubanMaxSeason >= localMaxSeason;
                        }

                        if (interactionIndex.TryGetValue(key, out var existing))
                        {
                            // Preserve newest-first Douban rating (DoneItems is sorted newest-first)
                            if (existing.ExternalRating == 0 && it.Rating > 0) existing.ExternalRating = it.Rating;
                            // NEVER set IsExternalWatched on items already genuinely played in Emby (preserves recency/binge/buzz!)
                            if (coversFullWork && !existing.Played && existing.PlayCount == 0)
                            {
                                existing.IsExternalWatched = true;
                            }
                        }
                        else if (interactions != null)
                        {
                            var added = new UserInteraction
                            {
                                UserId = embyUid,
                                ItemInternalId = rec.CandidateInternalId,
                                Played = false,
                                IsExternalWatched = coversFullWork,
                                IsManualMarked = true,
                                ExternalRating = it.Rating,
                                LastPlayedDateUtc = DoubanSyncStore.ParseDoubanCreateTimeUtc(it.CreateTime),
                            };
                            interactions.Add(added);
                            interactionIndex[key] = added;
                        }

                        if (embyUserForWriteBack != null)
                        {
                            var syncDedupKey = $"{embyUid}:{rec.CandidateInternalId}:{rec.TargetSeasonNumber?.ToString(CultureInfo.InvariantCulture) ?? "m"}";
                            if (syncedKeys.Add(syncDedupKey))
                            {
                                totalWriteBack += TrySafeMarkPlayedInEmby(embyUserForWriteBack, rec);
                            }
                        }
                    }
                }
            }

            if (shouldWriteBack && totalWriteBack > 0)
            {
                _logger.Info("[DailyPicks] Douban watched sync safely marked {0} unwatched item(s) in Emby.", totalWriteBack);
            }

            return mappedEmbyUids;
        }

        private static List<ExternalUserProfileData> ResolveScopedExternalProfiles(
            ExternalContextInfo externalContext,
            IReadOnlyCollection<string> scopedUserIds)
        {
            var list = new List<ExternalUserProfileData>();
            // Collective BoxSet (scopedUserIds == null) does NOT pull individual personal external profiles
            if (scopedUserIds == null) return list;
            var map = externalContext?.ExternalUserProfiles;
            if (map == null || map.Count == 0) return list;

            var seenUids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var uid in scopedUserIds)
            {
                var norm = NormalizeUserId(uid);
                if (!string.IsNullOrEmpty(norm) && seenUids.Add(norm) && map.TryGetValue(norm, out var p) && p != null)
                {
                    list.Add(p);
                }
            }

            return list;
        }

        private int GetSeriesMaxSeasonNumber(long seriesId, Dictionary<long, int> cache)
        {
            if (seriesId <= 0) return 1;
            if (cache.TryGetValue(seriesId, out var cached)) return cached;
            var maxSeason = 1;
            try
            {
                var seasons = _libraryManager.GetItemList(new InternalItemsQuery
                {
                    AncestorIds = new[] { seriesId },
                    IncludeItemTypes = new[] { "Season" },
                    Recursive = true,
                    IsVirtualItem = false,
                }) ?? Array.Empty<BaseItem>();
                foreach (var s in seasons)
                {
                    if (s != null && s.IndexNumber.HasValue && s.IndexNumber.Value > maxSeason)
                    {
                        maxSeason = s.IndexNumber.Value;
                    }
                }
            }
            catch
            {
                maxSeason = 1;
            }

            cache[seriesId] = maxSeason;
            return maxSeason;
        }

        private int TrySafeMarkPlayedInEmby(User embyUser, DoubanMatchedRecord rec)
        {
            if (embyUser == null || rec == null || rec.CandidateInternalId <= 0) return 0;
            try
            {
                var baseItem = _libraryManager.GetItemById(rec.CandidateInternalId);
                if (baseItem == null) return 0;
                var playedDateUtc = DoubanSyncStore.ParseDoubanCreateTimeUtc(rec.Interest?.CreateTime) ?? DateTime.UtcNow;

                if (!string.Equals(rec.CandidateMediaType, "Series", StringComparison.OrdinalIgnoreCase))
                {
                    var ud = _userDataManager.GetUserData(embyUser, baseItem);
                    if (ud == null || ud.Played || ud.PlaybackPositionTicks > 0) return 0;
                    ud.Played = true;
                    ud.LastPlayedDate = new DateTimeOffset(playedDateUtc, TimeSpan.Zero);
                    _userDataManager.SaveUserData(embyUser, baseItem, ud, UserDataSaveReason.TogglePlayed, CancellationToken.None);
                    return 1;
                }

                // For Series: strictly match the exact Season number (never fall back to S2/S3 when S1 is absent!)
                if (!rec.TargetSeasonNumber.HasValue || rec.TargetSeasonNumber.Value <= 0) return 0;
                var seasons = _libraryManager.GetItemList(new InternalItemsQuery
                {
                    Parent = baseItem,
                    IncludeItemTypes = new[] { "Season" },
                    IsVirtualItem = false,
                }) ?? Array.Empty<BaseItem>();

                var targetSeason = seasons.FirstOrDefault(s => s != null && s.IndexNumber == rec.TargetSeasonNumber.Value);
                if (targetSeason == null) return 0;

                var episodes = _libraryManager.GetItemList(new InternalItemsQuery
                {
                    Parent = targetSeason,
                    IncludeItemTypes = new[] { "Episode" },
                    IsVirtualItem = false,
                }) ?? Array.Empty<BaseItem>();
                if (episodes.Length == 0) return 0;

                // Protect in-progress / partially watched seasons: only mark if ALL episodes are unplayed & non-resumable
                var epDatas = new List<(BaseItem Ep, UserItemData Ud)>(episodes.Length);
                foreach (var ep in episodes)
                {
                    if (ep == null) continue;
                    var ud = _userDataManager.GetUserData(embyUser, ep);
                    if (ud == null || ud.Played || ud.PlaybackPositionTicks > 0) return 0;
                    epDatas.Add((ep, ud));
                }

                foreach (var (ep, ud) in epDatas)
                {
                    ud.Played = true;
                    ud.LastPlayedDate = new DateTimeOffset(playedDateUtc, TimeSpan.Zero);
                    _userDataManager.SaveUserData(embyUser, ep, ud, UserDataSaveReason.TogglePlayed, CancellationToken.None);
                }

                return 1;
            }
            catch
            {
                return 0;
            }
        }

        internal static Dictionary<string, ImpressionRecord> UpdateActiveImpressions(
            Dictionary<string, ImpressionRecord> prevImpressions,
            List<long> prevItemIds,
            string prevSlateDateStr,
            IReadOnlyList<CandidateItem> candidates,
            IReadOnlyList<UserInteraction> interactions,
            ActivityPlaybackIndex activityIndex,
            IReadOnlyCollection<string> scopedUserIds,
            DateTime todayLocal)
        {
            var todayStr = todayLocal.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var expiryCutoffStr = todayLocal.AddDays(-60).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            // 1. Copy non-expired previous impressions (auto-reset after 60 days)
            var next = new Dictionary<string, ImpressionRecord>(StringComparer.OrdinalIgnoreCase);
            if (prevImpressions != null)
            {
                foreach (var kv in prevImpressions)
                {
                    if (string.IsNullOrWhiteSpace(kv.Key) || kv.Value == null) continue;
                    if (!string.IsNullOrEmpty(kv.Value.LastSeenDate) &&
                        string.Compare(kv.Value.LastSeenDate, expiryCutoffStr, StringComparison.Ordinal) <= 0)
                    {
                        continue;
                    }

                    next[kv.Key] = new ImpressionRecord
                    {
                        ActiveCount = kv.Value.ActiveCount,
                        LastSeenDate = kv.Value.LastSeenDate ?? string.Empty,
                        LastCountedSlateDate = kv.Value.LastCountedSlateDate ?? string.Empty,
                    };
                }
            }

            if (prevItemIds == null || prevItemIds.Count == 0 || string.IsNullOrWhiteSpace(prevSlateDateStr) || activityIndex == null)
            {
                return next;
            }

            if (!DateTime.TryParseExact(prevSlateDateStr.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var prevSlateLocalDate))
            {
                return next;
            }

            // 2. Check whether the scoped user(s) actually had Emby activity AFTER the previous slate went live!
            // If user didn't open Emby (busy), do NOT increment any impression count!
            var prevSlateUtc = new DateTime(prevSlateLocalDate.Year, prevSlateLocalDate.Month, prevSlateLocalDate.Day, 0, 0, 0, DateTimeKind.Local).ToUniversalTime();
            var hadRealActivity = false;
            if (scopedUserIds != null && scopedUserIds.Count > 0)
            {
                foreach (var uid in scopedUserIds)
                {
                    if (activityIndex.LatestActiveUtcByUserId.TryGetValue(NormalizeUserId(uid), out var activeUtc) && activeUtc >= prevSlateUtc)
                    {
                        hadRealActivity = true;
                        break;
                    }
                }
            }
            else
            {
                foreach (var activeUtc in activityIndex.LatestActiveUtcByUserId.Values)
                {
                    if (activeUtc >= prevSlateUtc)
                    {
                        hadRealActivity = true;
                        break;
                    }
                }
            }

            if (!hadRealActivity) return next;

            var candById = BuildSafeDict(candidates);
            var playedIds = new HashSet<long>();
            if (interactions != null)
            {
                var scopedSet = scopedUserIds != null && scopedUserIds.Count > 0
                    ? new HashSet<string>(scopedUserIds.Select(NormalizeUserId), StringComparer.OrdinalIgnoreCase)
                    : null;
                foreach (var x in interactions)
                {
                    if (x == null || !(x.Played || x.PlayCount > 0 || x.IsFavorite || x.IsExternalWatched)) continue;
                    if (scopedSet != null && !scopedSet.Contains(NormalizeUserId(x.UserId))) continue;
                    playedIds.Add(x.ItemInternalId);
                }
            }

            foreach (var id in prevItemIds)
            {
                if (!candById.TryGetValue(id, out var c)) continue;
                var key = !string.IsNullOrWhiteSpace(c.DedupKey) ? c.DedupKey : ("id:" + c.InternalId);
                if (playedIds.Contains(id))
                {
                    next.Remove(key);
                    continue;
                }

                if (!next.TryGetValue(key, out var rec))
                {
                    rec = new ImpressionRecord();
                    next[key] = rec;
                }

                // Count each slate date at most ONCE (idempotent across same-day re-runs)
                if (!string.Equals(rec.LastCountedSlateDate, prevSlateDateStr, StringComparison.Ordinal))
                {
                    rec.ActiveCount++;
                    rec.LastCountedSlateDate = prevSlateDateStr;
                    rec.LastSeenDate = todayStr;
                }
            }

            return next;
        }

        internal static Dictionary<string, int> BuildActiveImpressionCounts(
            Dictionary<string, ImpressionRecord> impressions,
            DateTime todayLocal)
        {
            var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            if (impressions == null || impressions.Count == 0) return counts;
            var expiryCutoffStr = todayLocal.AddDays(-60).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            foreach (var kv in impressions)
            {
                if (kv.Value == null || kv.Value.ActiveCount < 3) continue;
                if (!string.IsNullOrEmpty(kv.Value.LastSeenDate) &&
                    string.Compare(kv.Value.LastSeenDate, expiryCutoffStr, StringComparison.Ordinal) <= 0)
                {
                    continue;
                }

                counts[kv.Key] = kv.Value.ActiveCount;
            }

            return counts;
        }

        private static RuleHistory RebuildHistoryForFinalSelection(
            RuleHistory prevHistory,
            List<CandidateItem> finalSelected,
            DateTime todayLocal,
            DateTime nowUtc,
            int cooldownDays,
            string fingerprint)
        {
            var todayStr = todayLocal.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var cutoffStr = cooldownDays > 0
                ? todayLocal.AddDays(-cooldownDays).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : string.Empty;

            var recent = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (cooldownDays > 0 && prevHistory?.RecentKeys != null)
            {
                foreach (var kv in prevHistory.RecentKeys)
                {
                    if (!string.IsNullOrEmpty(kv.Key) &&
                        !string.IsNullOrEmpty(kv.Value) &&
                        string.Compare(kv.Value, cutoffStr, StringComparison.Ordinal) > 0)
                    {
                        recent[kv.Key] = kv.Value;
                    }
                }
            }

            if (cooldownDays > 0 && finalSelected != null)
            {
                foreach (var it in finalSelected)
                {
                    var key = !string.IsNullOrWhiteSpace(it.DedupKey) ? it.DedupKey : $"id:{it.InternalId}";
                    recent[key] = todayStr;
                }
            }

            return new RuleHistory
            {
                LastDate = todayStr,
                LastUpdatedUtc = nowUtc.ToString("o", CultureInfo.InvariantCulture),
                LastTargetId = prevHistory?.LastTargetId ?? string.Empty,
                ConfigFingerprint = fingerprint,
                TodayItemIds = finalSelected?.Select(x => x.InternalId).ToList() ?? new List<long>(),
                RecentKeys = recent,
            };
        }

        private List<string> ExtractKeyPeople(BaseItem item)
        {
            var result = new List<string>();
            try
            {
                var people = _libraryManager.GetItemPeople(item);
                if (people == null || people.Count == 0) return result;

                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                // Top 4 Actors (index 0 becomes LeadPerson)
                foreach (var p in people)
                {
                    if (p == null || string.IsNullOrWhiteSpace(p.Name) || p.Type != PersonType.Actor) continue;
                    var name = p.Name.Trim();
                    if (seen.Add(name))
                    {
                        result.Add(name);
                        if (result.Count >= 4) break;
                    }
                }

                // Behind-the-scenes soul creators: Director, Composer, Writer (powers Bridge Film & Auteur/Anime profiles!)
                foreach (var role in new[] { PersonType.Director, PersonType.Composer, PersonType.Writer })
                {
                    var match = people.FirstOrDefault(p => p != null && !string.IsNullOrWhiteSpace(p.Name) && p.Type == role);
                    if (match != null && seen.Add(match.Name.Trim()))
                    {
                        result.Add(match.Name.Trim());
                    }
                }

                if (result.Count == 0)
                {
                    var any = people.FirstOrDefault(p => p != null && !string.IsNullOrWhiteSpace(p.Name));
                    if (any != null) result.Add(any.Name.Trim());
                }
            }
            catch
            {
                // Ignore transient metadata read errors
            }

            return result;
        }

        private static string BuildDedupKey(BaseItem item)
        {
            var mediaType = item.GetType().Name;
            if (item.ProviderIds != null && item.ProviderIds.Count > 0)
            {
                foreach (var prov in DedupProviders)
                {
                    if (item.ProviderIds.TryGetValue(prov, out var val) && !string.IsNullOrWhiteSpace(val))
                    {
                        return $"{mediaType}:{prov}:{val.Trim()}";
                    }
                }
            }

            var cleanName = LeadingBracketTagRe.Replace(item.Name ?? string.Empty, string.Empty).Trim();
            var m = CodePrefixRe.Match(cleanName);
            if (m.Success)
            {
                var num = m.Groups[2].Value.PadLeft(3, '0');
                return $"{mediaType}:CODE:{m.Groups[1].Value.ToUpperInvariant()}-{num}";
            }

            if (!string.IsNullOrWhiteSpace(cleanName))
            {
                var yr = item.ProductionYear.HasValue ? item.ProductionYear.Value.ToString(CultureInfo.InvariantCulture) : "";
                return $"{mediaType}:NAME:{cleanName.ToLowerInvariant()}:{yr}";
            }

            return $"id:{item.InternalId}";
        }

        private async Task<(string TargetId, int Added, int Removed)> SyncBoxSetAsync(
            PickRule rule,
            long[] wantIds,
            string prevTargetId,
            string overviewText,
            bool clearStaleOverview)
        {
            BoxSet existing = null;
            if (!string.IsNullOrWhiteSpace(prevTargetId) &&
                long.TryParse(prevTargetId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var prevId) &&
                prevId > 0)
            {
                existing = _libraryManager.GetItemById(prevId) as BoxSet;
            }

            if (existing == null) existing = FindBoxSetByName(rule.Name);

            var targetOverview = !string.IsNullOrWhiteSpace(overviewText)
                ? overviewText
                : (clearStaleOverview ? string.Empty : null);

            if (existing == null)
            {
                if (wantIds.Length == 0) return (string.Empty, 0, 0);

                var created = await _collectionManager.CreateCollection(new CollectionCreationOptions
                {
                    Name = rule.Name,
                    ItemIdList = wantIds,
                    IsLocked = false,
                }).ConfigureAwait(false);

                if (created == null) return (string.Empty, 0, 0);
                if (targetOverview != null)
                {
                    await UpdateBoxSetOverviewSafeAsync(created.InternalId, targetOverview, forceSaveNfo: true).ConfigureAwait(false);
                }
                return (created.InternalId.ToString(CultureInfo.InvariantCulture), wantIds.Length, 0);
            }

            // Persist the new Overview to both Emby DB and collection.nfo BEFORE mutating collection members.
            // AddToCollection / RemoveFromCollection trigger Emby 4.8's async BoxSet metadata refresh which
            // re-reads collection.nfo from disk; writing NFO first prevents yesterday's stale <plot> from
            // overwriting today's curated theme.
            if (targetOverview != null)
            {
                await UpdateBoxSetOverviewSafeAsync(existing.InternalId, targetOverview, forceSaveNfo: true).ConfigureAwait(false);
            }

            var currentChildren = _libraryManager.GetItemList(new InternalItemsQuery
            {
                CollectionIds = new[] { existing.InternalId },
                Recursive = true,
            }) ?? Array.Empty<BaseItem>();

            var currentSet = new HashSet<long>(currentChildren.Select(c => c.InternalId));
            var wantSet = new HashSet<long>(wantIds);

            var toAdd = wantIds.Where(id => !currentSet.Contains(id)).ToArray();
            var toRemove = currentSet.Where(id => !wantSet.Contains(id)).ToArray();

            // Add new items BEFORE removing old items so a transient failure never leaves the BoxSet empty!
            if (toAdd.Length > 0)
            {
                await _collectionManager.AddToCollection(existing.InternalId, toAdd).ConfigureAwait(false);
            }

            if (toRemove.Length > 0)
            {
                var freshForRemove = _libraryManager.GetItemById(existing.InternalId) as BoxSet ?? existing;
                _collectionManager.RemoveFromCollection(freshForRemove, toRemove);
            }

            if (targetOverview != null)
            {
                await UpdateBoxSetOverviewSafeAsync(existing.InternalId, targetOverview, forceSaveNfo: false).ConfigureAwait(false);
            }

            return (existing.InternalId.ToString(CultureInfo.InvariantCulture), toAdd.Length, toRemove.Length);
        }

        private async Task UpdateBoxSetOverviewSafeAsync(long boxSetId, string overviewText, bool forceSaveNfo)
        {
            if (boxSetId <= 0 || overviewText == null) return;
            try
            {
                var boxSet = _libraryManager.GetItemById(boxSetId) as BoxSet;
                if (boxSet == null) return;

                var changed = !string.Equals(boxSet.Overview ?? string.Empty, overviewText, StringComparison.Ordinal);
                if (changed)
                {
                    boxSet.Overview = overviewText;
                    _libraryManager.UpdateItem(boxSet, boxSet.GetParent(), ItemUpdateType.MetadataEdit);
                }

                if (_providerManager != null && (changed || forceSaveNfo))
                {
                    await _providerManager.SaveMetadata(boxSet, ItemUpdateType.MetadataEdit).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                _logger.Warn("DailyPicks: failed to update BoxSet overview (id={0}): {1}", boxSetId, ex.Message);
            }
        }

        private async Task<(string TargetId, int Added, int Removed)> SyncPlaylistAsync(
            PickRule rule,
            long[] wantIds,
            string prevTargetId,
            bool alreadySyncedToday,
            CancellationToken cancellationToken)
        {
            var owner = ResolveUser(rule.PlaylistUserId) ?? ResolveFirstAdminUser();
            if (owner == null)
            {
                throw new InvalidOperationException("未找到可用的 Emby 用户以创建或同步播放列表。");
            }

            Playlist existing = null;
            if (!string.IsNullOrWhiteSpace(prevTargetId) &&
                long.TryParse(prevTargetId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var prevId) &&
                prevId > 0)
            {
                existing = _libraryManager.GetItemById(prevId) as Playlist;
            }

            if (existing == null) existing = FindPlaylistByName(rule.Name, owner);

            if (existing == null)
            {
                if (wantIds.Length == 0) return (string.Empty, 0, 0);

                var created = await _playlistManager.CreatePlaylist(new PlaylistCreationRequest
                {
                    Name = rule.Name,
                    ItemIdList = wantIds,
                    User = owner,
                    MediaType = MediaType.Video,
                    IsPublic = string.IsNullOrWhiteSpace(rule.PlaylistUserId),
                }).ConfigureAwait(false);

                return (created?.Id ?? string.Empty, wantIds.Length, 0);
            }

            var currentItems = existing.GetItemList(new InternalItemsQuery()) ?? Array.Empty<BaseItem>();

            // Prevent infinite delete/re-add churn when Playlist contains expanded Series -> Episodes on same-day fast-path!
            if (alreadySyncedToday && currentItems.Length > 0)
            {
                return (existing.InternalId.ToString(CultureInfo.InvariantCulture), 0, 0);
            }

            // On rotation, rebuild playlist entries cleanly in exact ranked order so LLM/SmartTaste ranking is preserved
            var allEntryIds = currentItems
                .Where(x => x != null && x.ListItemEntryId > 0)
                .Select(x => x.ListItemEntryId)
                .ToArray();

            if (allEntryIds.Length > 0)
            {
                await _playlistManager.RemoveFromPlaylist(existing, allEntryIds).ConfigureAwait(false);
            }

            if (wantIds.Length > 0)
            {
                await _playlistManager.AddToPlaylist(existing, wantIds, skipDuplicates: true, owner, cancellationToken)
                    .ConfigureAwait(false);
            }

            return (existing.InternalId.ToString(CultureInfo.InvariantCulture), wantIds.Length, allEntryIds.Length);
        }

        private BoxSet FindBoxSetByName(string name)
        {
            var boxSets = _libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { "BoxSet" },
                Recursive = true,
            }) ?? Array.Empty<BaseItem>();

            return boxSets
                .OfType<BoxSet>()
                .FirstOrDefault(b => string.Equals(b.Name, name, StringComparison.OrdinalIgnoreCase));
        }

        private Playlist FindPlaylistByName(string name, User owner)
        {
            var playlists = _libraryManager.GetItemList(new InternalItemsQuery
            {
                User = owner,
                IncludeItemTypes = new[] { "Playlist" },
                Recursive = true,
            }) ?? Array.Empty<BaseItem>();

            return playlists
                .OfType<Playlist>()
                .FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        }

        private long[] ParseLibraryIds(string csv)
        {
            var ids = new List<long>();
            foreach (var raw in SelectionEngine.ParseCsvSet(csv))
            {
                if (long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
                {
                    ids.Add(parsed);
                }
            }

            return ids.ToArray();
        }

        private User ResolveUser(string userId)
        {
            if (string.IsNullOrWhiteSpace(userId)) return null;
            try
            {
                return _userManager.GetUserById(userId);
            }
            catch
            {
                return null;
            }
        }

        internal static IReadOnlyCollection<string> ResolveRuleScopedUserIds(PickRule rule)
        {
            if (rule == null) return null;

            // Mirror SmartRecommender / ExtractTasteSeeds precedence:
            // Couple Mode (>= 2 valid users) uses ONLY CoupleUserIds (ignoring stale ProfileUserId);
            // otherwise use ProfileUserId if configured; otherwise collective/server-wide (null).
            if (!string.IsNullOrWhiteSpace(rule.CoupleUserIds))
            {
                var couple = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var u in SelectionEngine.ParseCsvSet(rule.CoupleUserIds))
                {
                    var norm = NormalizeUserId(u);
                    if (!string.IsNullOrEmpty(norm)) couple.Add(norm);
                }

                if (couple.Count >= 2)
                {
                    return couple;
                }
            }

            if (!string.IsNullOrWhiteSpace(rule.ProfileUserId))
            {
                var normProfile = NormalizeUserId(rule.ProfileUserId);
                if (!string.IsNullOrEmpty(normProfile))
                {
                    return new[] { normProfile };
                }
            }

            return null;
        }

        private User ResolveFirstAdminUser()
        {
            try
            {
                var users = _userManager.GetUserList(new UserQuery()) ?? Array.Empty<User>();
                return users.FirstOrDefault(u => u?.Policy?.IsAdministrator == true) ?? users.FirstOrDefault();
            }
            catch
            {
                return null;
            }
        }
    }
}
