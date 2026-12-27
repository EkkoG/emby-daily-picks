using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Emby.DailyPicks.Configuration;
using Emby.DailyPicks.Engine;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Activity;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Serialization;

namespace Emby.DailyPicks.Services
{
    public class RuleSyncResult
    {
        public string RuleId { get; set; } = string.Empty;
        public string RuleName { get; set; } = string.Empty;
        public int EligibleCount { get; set; }
        public int FreshCount { get; set; }
        public int FallbackCount { get; set; }
        public int PerUserCount { get; set; }
        public int PerUserLlmCount { get; set; }
        public bool Rotated { get; set; }
        public bool Skipped { get; set; }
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

    /// <summary>
    /// Orchestrates per-user daily recommendation runs across enabled rules,
    /// delegating catalog loading, user activity aggregation, and per-user curation
    /// to dedicated focused services. Zero Emby BoxSet/Playlist mutations.
    /// </summary>
    public class DailyPicksService
    {
        private static readonly SemaphoreSlim RunLock = new SemaphoreSlim(1, 1);

        private readonly ILibraryManager _libraryManager;
        private readonly IJsonSerializer _jsonSerializer;
        private readonly ILogger _logger;
        private readonly CandidateCatalogLoader _catalogLoader;
        private readonly UserActivityAggregator _activityAggregator;
        private readonly PerUserCurator _perUserCurator;

        public DailyPicksService(
            ILibraryManager libraryManager,
            IUserManager userManager,
            IUserDataManager userDataManager,
            IJsonSerializer jsonSerializer,
            ILogManager logManager,
            IActivityManager activityManager = null)
        {
            _libraryManager = libraryManager;
            _jsonSerializer = jsonSerializer;
            _logger = logManager.GetLogger(nameof(DailyPicksService));
            _catalogLoader = new CandidateCatalogLoader(libraryManager);
            _activityAggregator = new UserActivityAggregator(
                libraryManager,
                userManager,
                userDataManager,
                jsonSerializer,
                _logger,
                activityManager,
                _catalogLoader);
            _perUserCurator = new PerUserCurator(_catalogLoader, _activityAggregator, _logger);
        }

        public static string NormalizeUserId(string userId) => UserActivityAggregator.NormalizeUserId(userId);

        internal static bool IsPlaybackActivityType(string entryType) => UserActivityAggregator.IsPlaybackActivityType(entryType);

        internal static string NormalizePlaybackTitle(string title) => UserActivityAggregator.NormalizePlaybackTitle(title);

        internal static bool TryParseActivityPlayback(string entryType, string entryName, out string userName, out string rawTitle) =>
            UserActivityAggregator.TryParseActivityPlayback(entryType, entryName, out userName, out rawTitle);

        internal static bool IsMatureOfficialRating(string officialRating) => CandidateCatalogLoader.IsMatureOfficialRating(officialRating);

        internal static bool DetectEpisodicSeries(List<string> genres, List<string> tags, List<string> keywords, int? episodeRuntimeMin) =>
            CandidateCatalogLoader.DetectEpisodicSeries(genres, tags, keywords, episodeRuntimeMin);

        internal static Dictionary<string, ImpressionRecord> UpdateActiveImpressions(
            Dictionary<string, ImpressionRecord> prevImpressions,
            List<long> prevItemIds,
            string prevSlateDateStr,
            IReadOnlyList<CandidateItem> candidates,
            IReadOnlyList<UserInteraction> interactions,
            ActivityPlaybackIndex activityIndex,
            IReadOnlyCollection<string> scopedUserIds,
            DateTime todayLocal) =>
            UserActivityAggregator.UpdateActiveImpressions(
                prevImpressions, prevItemIds, prevSlateDateStr, candidates, interactions, activityIndex, scopedUserIds, todayLocal);

        internal static Dictionary<string, int> BuildActiveImpressionCounts(
            Dictionary<string, ImpressionRecord> impressions,
            DateTime todayLocal) =>
            UserActivityAggregator.BuildActiveImpressionCounts(impressions, todayLocal);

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

            var targetUser = !string.IsNullOrEmpty(normUid) ? _activityAggregator.ResolveUser(normUid) : null;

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
                UsedLlm = false,
                Theme = string.Empty,
                LastDate = hist.LastDate ?? string.Empty,
                ItemIds = FilterVisibleIds(hist.TodayItemIds),
            };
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
                return new LlmCallResult { Success = false, Error = "未提供 AI 接口配置" };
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
                            Message = "已有另一个每日推荐刷新任务正在运行，请稍后再试。",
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
                // Refuse to silently wipe other rules' history if existing file fails to parse/load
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
                        // Persist incrementally after each completed rule that actually mutated history
                        if (!res.Skipped)
                        {
                            store.Save(historyDoc);
                        }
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
            var targetCount = Math.Max(1, rule.Count > 0 ? rule.Count : 30);
            var fingerprint = SelectionEngine.ComputeRuleConfigFingerprint(rule);

            // Fast-path: skip full scan if config unchanged, fallback healthy, and all per-user slates are fresh for today
            var configUnchanged = prevHistory != null &&
                                  string.Equals(prevHistory.ConfigFingerprint, fingerprint, StringComparison.Ordinal);
            var perUserReady = prevHistory?.UserPicks != null
                               && prevHistory.UserPicks.Count > 0
                               && prevHistory.UserPicks.Values.All(s => s != null && string.Equals(s.LastDate, todayStr, StringComparison.Ordinal))
                               && (!wantLlm || prevHistory.UserPicks.Values.All(s => s.UsedLlm || string.Equals(s.LlmAttemptedDate, todayStr, StringComparison.Ordinal)));

            if (!forceRotate &&
                configUnchanged &&
                perUserReady &&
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
                    var fastPerUser = prevHistory.UserPicks?.Count ?? 0;
                    var fastPerUserLlm = prevHistory.UserPicks?.Values.Count(s => s != null && s.UsedLlm) ?? 0;
                    var fastLlmPart = fastPerUserLlm > 0 ? $"（其中 AI 选片 {fastPerUserLlm} 人）" : string.Empty;
                    var fastText = $"今日已刷新，保持 {fastPerUser} 位成员专属推荐{fastLlmPart}，兜底片单 {aliveIds.Length} 部";
                    _logger.Info("DailyPicks [{0}]: {1}", rule.Name, fastText);

                    return new RuleSyncResult
                    {
                        RuleId = rule.Id,
                        RuleName = rule.Name,
                        EligibleCount = aliveIds.Length,
                        FreshCount = aliveIds.Length,
                        FallbackCount = aliveIds.Length,
                        PerUserCount = fastPerUser,
                        PerUserLlmCount = fastPerUserLlm,
                        Rotated = false,
                        Skipped = true,
                        Message = fastText,
                    };
                }
            }

            var effectiveForceRotate = forceRotate || !configUnchanged;
            var needPeople = isSmart || wantLlm || rule.MaxPerLeadPerson > 0 ||
                             string.Equals((rule.SelectionMode ?? "").Trim(), "Balanced", StringComparison.OrdinalIgnoreCase);
            var needVotes = isSmart || wantLlm ||
                            string.Equals((rule.SelectionMode ?? "").Trim(), "TopRated", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals((rule.SelectionMode ?? "").Trim(), "Balanced", StringComparison.OrdinalIgnoreCase);
            var probeMediaStreams = rule.EnableRichDimensions && (isSmart || wantLlm);

            // 1. Load & enrich candidate catalog
            var candidates = _catalogLoader.LoadCandidatesForRule(rule, todayLocal, needPeople, needVotes, probeMediaStreams);
            if (needVotes && (config.External?.EnableImdbDataset ?? true) && candidates.Count > 0)
            {
                await _catalogLoader.EnrichImdbRatingsAsync(candidates, cancellationToken).ConfigureAwait(false);
            }

            // 2. Load per-user interactions, episode catch-up, and real ActivityLog playback
            var (interactions, profileContext, seriesCatchupByUser) = _activityAggregator.LoadSmartInteractions(
                rule, candidates, todayLocal, nowUtc, batchCache);
            UserActivityAggregator.PopulateGlobalPlayCounts(candidates, interactions);

            // 3. Optional rich context (birthdays, franchises, weather/TMDB/RSS, embeddings)
            ExternalContextInfo externalContext = null;
            if (rule.EnableRichDimensions && (isSmart || wantLlm))
            {
                _catalogLoader.AnnotateBirthdayPeople(candidates, todayLocal, batchCache);
                _catalogLoader.AnnotateFranchises(profileContext ?? candidates, config, batchCache);
                externalContext = await ExternalSignalsClient.FetchDailyContextAsync(config.External, todayLocal, cancellationToken)
                    .ConfigureAwait(false);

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

            var discoveryBoostTag = config.External?.DiscoveryBoostTag?.Trim();
            if (!string.IsNullOrEmpty(discoveryBoostTag))
            {
                if (externalContext == null) externalContext = new ExternalContextInfo();
                externalContext.DiscoveryBoostTag = discoveryBoostTag;
            }

            // 4. Optional Douban data source (per-user ratings, wishlist, watched dedup)
            HashSet<string> doubanMappedUserIds = null;
            if (config.External != null &&
                config.External.DoubanEnabled &&
                config.External.DoubanUsers != null &&
                config.External.DoubanUsers.Count > 0)
            {
                if (externalContext == null) externalContext = new ExternalContextInfo();
                doubanMappedUserIds = await _activityAggregator.ApplyDoubanSignalsAsync(
                    config.External,
                    profileContext ?? candidates,
                    interactions,
                    externalContext,
                    nowUtc,
                    batchCache,
                    cancellationToken).ConfigureAwait(false);
            }

            // 5. Precompute shared read-only TF-IDF corpus ONCE per rule
            TfIdfCorpus sharedCorpus = null;
            if (isSmart)
            {
                var archetype = SmartRecommender.ResolveArchetype(rule, candidates);
                var includeRegion = rule.EnableRichDimensions && !string.Equals(archetype, "AdultCollector", StringComparison.OrdinalIgnoreCase);
                sharedCorpus = SmartRecommender.BuildSharedCorpus(profileContext ?? candidates, includeRegion);
            }

            // 6. Lightweight zero-LLM cold-start fallback slate (for brand-new accounts with zero history)
            var fallbackSelection = _perUserCurator.ComputeFallbackSlate(
                rule,
                fingerprint,
                candidates,
                profileContext,
                interactions,
                externalContext,
                batchCache?.ActivityPlayback,
                sharedCorpus,
                prevHistory,
                todayLocal,
                nowUtc,
                effectiveForceRotate);

            // 7. Compute per-user personalized slates (with optional per-user LLM + read-only library tools)
            var updatedUserPicks = await _perUserCurator.ComputePerUserSlatesAsync(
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
                wantLlm ? llmSettings : null,
                cancellationToken).ConfigureAwait(false);

            fallbackSelection.UpdatedHistory.UserPicks = updatedUserPicks;
            historyDoc.Rules[ruleKey] = fallbackSelection.UpdatedHistory;

            var perUserCount = updatedUserPicks.Count;
            var perUserLlmCount = updatedUserPicks.Values.Count(s => s != null && s.UsedLlm);
            var fallbackCount = fallbackSelection.Selected.Count;
            var modeTag = perUserLlmCount > 0
                ? $"{(isSmart ? "智能口味" : rule.SelectionMode)}+AI"
                : (isSmart ? "智能口味" : (rule.SelectionMode ?? "Balanced"));
            var llmPart = perUserLlmCount > 0 ? $"（其中 AI 选片 {perUserLlmCount} 人）" : string.Empty;
            var rotated = fallbackSelection.Rotated || effectiveForceRotate || perUserCount > 0;
            var skipped = !rotated && perUserCount == 0;
            var statusText = skipped
                ? $"[{modeTag}] 今日已刷新，暂无活跃成员，保持兜底片单 {fallbackCount} 部"
                : $"[{modeTag}] 已为 {perUserCount} 位成员生成专属推荐{llmPart}，新用户兜底 {fallbackCount} 部（候选池 {fallbackSelection.EligiblePoolCount}）";

            _logger.Info("DailyPicks [{0}]: {1}", rule.Name, statusText);

            return new RuleSyncResult
            {
                RuleId = rule.Id,
                RuleName = rule.Name,
                EligibleCount = fallbackSelection.EligiblePoolCount,
                FreshCount = fallbackSelection.FreshPoolCount,
                FallbackCount = fallbackCount,
                PerUserCount = perUserCount,
                PerUserLlmCount = perUserLlmCount,
                Rotated = rotated,
                Skipped = skipped,
                Message = statusText,
            };
        }
    }
}
