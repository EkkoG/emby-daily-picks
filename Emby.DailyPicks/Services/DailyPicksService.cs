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
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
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

        // Matches optional leading version/prefix tags like "[LTX中字] " before code extraction
        private static readonly Regex LeadingBracketTagRe =
            new Regex(@"^\s*(?:\[[^\]]{1,20}\]\s*)+", RegexOptions.Compiled);

        private static readonly Regex CodePrefixRe =
            new Regex(@"^([A-Z]{2,8})[-_ ]?0*(\d{2,6})\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private readonly ILibraryManager _libraryManager;
        private readonly ICollectionManager _collectionManager;
        private readonly IPlaylistManager _playlistManager;
        private readonly IUserManager _userManager;
        private readonly IUserDataManager _userDataManager;
        private readonly IJsonSerializer _jsonSerializer;
        private readonly ILogger _logger;

        public DailyPicksService(
            ILibraryManager libraryManager,
            ICollectionManager collectionManager,
            IPlaylistManager playlistManager,
            IUserManager userManager,
            IUserDataManager userDataManager,
            IJsonSerializer jsonSerializer,
            ILogManager logManager)
        {
            _libraryManager = libraryManager;
            _collectionManager = collectionManager;
            _playlistManager = playlistManager;
            _userManager = userManager;
            _userDataManager = userDataManager;
            _jsonSerializer = jsonSerializer;
            _logger = logManager.GetLogger(nameof(DailyPicksService));
        }

        private HistoryStore CreateHistoryStore()
        {
            var path = Plugin.Instance?.HistoryFilePath ?? "Emby.DailyPicks.history.json";
            return new HistoryStore(path, _jsonSerializer);
        }

        public DailyPicksHistoryDocument GetHistorySnapshot()
        {
            return CreateHistoryStore().Load();
        }

        public UserPicksLookupResult GetUserPicks(string ruleIdOrName, string userId)
        {
            var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
            var rules = (config.Rules ?? new List<PickRule>())
                .Where(r => r != null && !string.IsNullOrWhiteSpace(r.Name))
                .ToList();

            PickRule matched = null;
            if (!string.IsNullOrWhiteSpace(ruleIdOrName))
            {
                matched = rules.FirstOrDefault(r =>
                    string.Equals(r.Id, ruleIdOrName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(r.Name, ruleIdOrName, StringComparison.OrdinalIgnoreCase));
            }

            if (matched == null)
            {
                matched = rules.FirstOrDefault(r => r.Enabled) ?? rules.FirstOrDefault();
            }

            var normUid = NormalizeUserId(userId);
            if (matched == null)
            {
                return new UserPicksLookupResult { UserId = normUid };
            }

            var ruleKey = string.IsNullOrWhiteSpace(matched.Id) ? matched.Name : matched.Id;
            var historyDoc = CreateHistoryStore().Load();
            if (!historyDoc.Rules.TryGetValue(ruleKey, out var hist) || hist == null)
            {
                return new UserPicksLookupResult
                {
                    RuleId = matched.Id,
                    RuleName = matched.Name,
                    UserId = normUid,
                };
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
                    ItemIds = slate.ItemIds.Select(id => id.ToString(CultureInfo.InvariantCulture)).ToList(),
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
                ItemIds = (hist.TodayItemIds ?? new List<long>())
                    .Select(id => id.ToString(CultureInfo.InvariantCulture))
                    .ToList(),
            };
        }

        private static string NormalizeUserId(string userId)
        {
            if (string.IsNullOrWhiteSpace(userId))
            {
                return string.Empty;
            }

            return userId.Trim().Replace("-", string.Empty).ToLowerInvariant();
        }

        public async Task<ExternalSignalsTestResult> TestExternalSignalsAsync(
            ExternalSignalsSettings overrideSettings,
            CancellationToken cancellationToken)
        {
            var settings = overrideSettings ?? Plugin.Instance?.Configuration?.External;
            return await ExternalSignalsClient.TestAsync(settings, cancellationToken).ConfigureAwait(false);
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
            IProgress<double> progress = null)
        {
            await RunLock.WaitAsync(cancellationToken).ConfigureAwait(false);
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
                var historyDoc = store.Load();
                var todayLocal = DateTime.Now.Date;

                for (var i = 0; i < rules.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var rule = rules[i];
                    var ruleKey = string.IsNullOrWhiteSpace(rule.Id) ? rule.Name : rule.Id;

                    try
                    {
                        var res = await RunSingleRuleAsync(rule, ruleKey, historyDoc, todayLocal, forceRotate, cancellationToken)
                            .ConfigureAwait(false);
                        results.Add(res);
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

                store.Save(historyDoc);
                return results;
            }
            finally
            {
                RunLock.Release();
            }
        }

        private async Task<RuleSyncResult> RunSingleRuleAsync(
            PickRule rule,
            string ruleKey,
            DailyPicksHistoryDocument historyDoc,
            DateTime todayLocal,
            bool forceRotate,
            CancellationToken cancellationToken)
        {
            historyDoc.Rules.TryGetValue(ruleKey, out var prevHistory);
            var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
            var llmSettings = config.Llm;
            var wantLlm = rule.UseLlm && LlmClient.IsConfigured(llmSettings);
            var isSmart = string.Equals(rule.SelectionMode, "SmartTaste", StringComparison.OrdinalIgnoreCase);

            var todayStr = todayLocal.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var isPlaylist = string.Equals(rule.OutputType, "Playlist", StringComparison.OrdinalIgnoreCase);
            var isVirtualOnly = string.Equals(rule.OutputType, "VirtualOnly", StringComparison.OrdinalIgnoreCase);
            var wantPerUser = rule.EnablePerUserPicks || isVirtualOnly;
            var wantPerUserLlm = wantPerUser && wantLlm && rule.EnablePerUserLlm;
            var targetCount = Math.Max(1, rule.Count > 0 ? rule.Count : 30);

            // Fast-path: if already refreshed today and not forceRotate (and per-user picks / per-user LLM already satisfied)
            var hasPerUserIfNeeded = !wantPerUser || (
                prevHistory?.UserPicks != null
                && prevHistory.UserPicks.Count > 0
                && (!wantPerUserLlm || prevHistory.UserPicks.Values.All(s => s != null && s.UsedLlm))
            );
            if (!forceRotate &&
                hasPerUserIfNeeded &&
                prevHistory != null &&
                string.Equals(prevHistory.LastDate, todayStr, StringComparison.Ordinal) &&
                prevHistory.TodayItemIds != null &&
                prevHistory.TodayItemIds.Count > 0)
            {
                var aliveIds = prevHistory.TodayItemIds
                    .Where(id => _libraryManager.GetItemById(id) != null)
                    .ToArray();

                if (aliveIds.Length >= Math.Min(targetCount, Math.Max(1, prevHistory.TodayItemIds.Count / 2)))
                {
                    string fastTargetId = string.Empty;
                    int fastAdded = 0;
                    int fastRemoved = 0;
                    if (isPlaylist)
                    {
                        (fastTargetId, fastAdded, fastRemoved) = await SyncPlaylistAsync(rule, aliveIds, cancellationToken).ConfigureAwait(false);
                    }
                    else if (!isVirtualOnly)
                    {
                        (fastTargetId, fastAdded, fastRemoved) = await SyncBoxSetAsync(rule, aliveIds).ConfigureAwait(false);
                    }

                    prevHistory.LastTargetId = fastTargetId ?? string.Empty;
                    historyDoc.Rules[ruleKey] = prevHistory;

                    var fastPerUser = prevHistory.UserPicks?.Count ?? 0;
                    var fastPerUserLlm = prevHistory.UserPicks?.Values.Count(s => s != null && s.UsedLlm) ?? 0;
                    var fastPerUserPart = fastPerUser > 0
                        ? (fastPerUserLlm > 0 ? $"，千人千面 {fastPerUser} 人(LLM {fastPerUserLlm})" : $"，千人千面 {fastPerUser} 人")
                        : string.Empty;
                    var fastText = $"今日已刷新，保持 {aliveIds.Length} 项（新增 {fastAdded}，移出 {fastRemoved}{fastPerUserPart}）";
                    _logger.Info(
                        "DailyPicks [{0}] -> {1} (id={2}): {3}",
                        rule.Name,
                        isVirtualOnly ? "VirtualOnly" : (isPlaylist ? "Playlist" : "BoxSet"),
                        fastTargetId,
                        fastText);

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

            var candidates = LoadCandidatesForRule(rule, todayLocal);

            List<UserInteraction> interactions = null;
            List<CandidateItem> profileContext = null;
            Dictionary<string, Dictionary<long, string>> seriesCatchupByUser = null;
            ExternalContextInfo externalContext = null;

            if (isSmart || wantLlm || wantPerUser)
            {
                (interactions, profileContext, seriesCatchupByUser) = LoadSmartInteractions(rule, candidates, todayLocal);
                PopulateGlobalPlayCounts(candidates, interactions);
            }

            if (rule.EnableRichDimensions && (isSmart || wantLlm || wantPerUser))
            {
                AnnotateBirthdayPeople(candidates, todayLocal);
                AnnotateFranchises(profileContext ?? candidates, config);
                externalContext = await ExternalSignalsClient.FetchDailyContextAsync(config.External, todayLocal, cancellationToken)
                    .ConfigureAwait(false);

                // If rule targets a single ProfileUserId, attach their series catch-up notes directly
                var singleProfileUid = NormalizeUserId(rule.ProfileUserId);
                if (!string.IsNullOrEmpty(singleProfileUid) &&
                    seriesCatchupByUser != null &&
                    seriesCatchupByUser.TryGetValue(singleProfileUid, out var singleCatchups))
                {
                    foreach (var c in candidates)
                    {
                        if (singleCatchups.TryGetValue(c.InternalId, out var note))
                        {
                            c.IsSeriesCatchup = true;
                            c.SeriesCatchupNote = note;
                        }
                    }
                }
            }

            // When LLM reranking is enabled, recall an expanded SmartTaste pool (60-90 items) first
            var effectiveRule = rule;
            if (wantLlm)
            {
                var mult = Math.Max(2, Math.Min(4, llmSettings.RecallMultiplier > 0 ? llmSettings.RecallMultiplier : 3));
                var recallCount = Math.Min(90, Math.Max(Math.Min(60, Math.Max(targetCount, 40)), targetCount * mult));
                effectiveRule = CloneRuleWithCount(rule, recallCount);
            }

            var selection = SelectionEngine.SelectDailyItems(
                effectiveRule,
                candidates,
                prevHistory,
                todayLocal,
                forceRotate,
                customSeed: null,
                profileContextItems: profileContext,
                interactions: interactions,
                externalContext: externalContext);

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
                        ? ExtractRecentFinished(rule.ProfileUserId, profileContext, interactions, DateTime.UtcNow)
                        : null;
                    var userPrompt = LlmCurator.BuildUserPrompt(rule, selection.Selected, tasteSeeds, todayLocal, targetCount, recentFinished, externalContext);
                    var llmResp = await LlmClient.CompleteAsync(llmSettings, LlmCurator.SystemPrompt, userPrompt, cancellationToken)
                        .ConfigureAwait(false);

                    if (llmResp.Success)
                    {
                        var curated = LlmCurator.ParseAndValidate(llmResp.Content, rule, selection.Selected, targetCount);
                        if (curated != null && curated.Selected.Count > 0)
                        {
                            finalSelected = curated.Selected;
                            usedLlm = true;
                            theme = curated.Theme;
                            editorial = curated.Editorial;
                            if (!isPlaylist && rule.WriteBoxSetOverview)
                            {
                                boxSetOverview = LlmCurator.FormatBoxSetOverview(
                                    todayLocal,
                                    curated.Theme,
                                    curated.Editorial,
                                    curated.Selected,
                                    curated.ReasonsById);
                            }
                        }
                        else
                        {
                            llmNote = "（LLM 返回格式无效，已自动回退 SmartTaste）";
                            _logger.Warn("DailyPicks [{0}]: LLM response could not be parsed; falling back to SmartTaste.", rule.Name);
                        }
                    }
                    else
                    {
                        llmNote = $"（LLM 调用失败已自动回退: {llmResp.Error}）";
                        _logger.Warn("DailyPicks [{0}]: LLM call failed ({1}); falling back to SmartTaste.", rule.Name, llmResp.Error);
                    }
                }
                catch (Exception ex)
                {
                    llmNote = $"（LLM 异常已自动回退: {ex.Message}）";
                    _logger.Warn("DailyPicks [{0}]: LLM exception ({1}); falling back to SmartTaste.", rule.Name, ex.Message);
                }

                // If LLM failed, trim expanded recall pool back down to exact targetCount
                if (!usedLlm && finalSelected.Count > targetCount)
                {
                    finalSelected = finalSelected.Take(targetCount).ToList();
                }

                // Rebuild updated history strictly for the final chosen items
                var finalHistory = RebuildHistoryForFinalSelection(prevHistory, finalSelected, todayLocal, rule.CooldownDays);
                finalHistory.LastTheme = theme;
                finalHistory.LastEditorial = editorial;
                selection.UpdatedHistory = finalHistory;
            }
            else if (finalSelected.Count > targetCount)
            {
                finalSelected = finalSelected.Take(targetCount).ToList();
            }

            var selectedIds = finalSelected.Select(x => x.InternalId).ToArray();

            // Compute zero-pollution per-user personalized SmartTaste (+ optional LLM) slates in memory
            var perUserCount = 0;
            var perUserLlmCount = 0;
            if (wantPerUser && interactions != null && interactions.Count > 0)
            {
                var updatedUserPicks = await ComputePerUserSlatesAsync(
                    rule,
                    candidates,
                    profileContext,
                    interactions,
                    seriesCatchupByUser,
                    externalContext,
                    prevHistory?.UserPicks,
                    todayLocal,
                    forceRotate,
                    wantPerUserLlm ? llmSettings : null,
                    cancellationToken).ConfigureAwait(false);
                selection.UpdatedHistory.UserPicks = updatedUserPicks;
                perUserCount = updatedUserPicks.Count;
                perUserLlmCount = updatedUserPicks.Values.Count(s => s != null && s.UsedLlm);
            }
            else if (prevHistory?.UserPicks != null)
            {
                selection.UpdatedHistory.UserPicks = prevHistory.UserPicks;
                perUserCount = prevHistory.UserPicks.Count;
                perUserLlmCount = prevHistory.UserPicks.Values.Count(s => s != null && s.UsedLlm);
            }

            string targetId = string.Empty;
            int added = 0;
            int removed = 0;

            if (isPlaylist)
            {
                (targetId, added, removed) = await SyncPlaylistAsync(rule, selectedIds, cancellationToken).ConfigureAwait(false);
            }
            else if (!isVirtualOnly)
            {
                (targetId, added, removed) = await SyncBoxSetAsync(rule, selectedIds, boxSetOverview).ConfigureAwait(false);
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

            _logger.Info(
                "DailyPicks [{0}] -> {1} (id={2}): {3}",
                rule.Name,
                outTypeLabel,
                targetId,
                statusText);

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

        private string[] GetIncludeTypesForRule(PickRule rule)
        {
            if (string.Equals(rule.MediaTypes, "Series", StringComparison.OrdinalIgnoreCase))
            {
                return new[] { "Series" };
            }

            if (string.Equals(rule.MediaTypes, "Both", StringComparison.OrdinalIgnoreCase))
            {
                return new[] { "Movie", "Series" };
            }

            return new[] { "Movie" };
        }

        private List<CandidateItem> LoadCandidatesForRule(PickRule rule, DateTime todayLocal)
        {
            var query = new InternalItemsQuery
            {
                IncludeItemTypes = GetIncludeTypesForRule(rule),
                Recursive = true,
                IsVirtualItem = false,
            };

            if (rule.MinRating > 0)
            {
                query.MinCommunityRating = rule.MinRating;
            }

            var parentIds = ParseLibraryIds(rule.LibraryIds);
            if (parentIds.Length > 0)
            {
                query.AncestorIds = parentIds;
            }

            var items = _libraryManager.GetItemList(query) ?? Array.Empty<BaseItem>();

            var includeGenres = SelectionEngine.ParseCsvSet(rule.IncludeGenres);
            var excludeGenres = SelectionEngine.ParseCsvSet(rule.ExcludeGenres);
            var includeTags = SelectionEngine.ParseCsvSet(rule.IncludeTags);
            var excludeTags = SelectionEngine.ParseCsvSet(rule.ExcludeTags);

            User playedUser = null;
            if (!string.IsNullOrWhiteSpace(rule.ExcludePlayedForUserId))
            {
                playedUser = ResolveUser(rule.ExcludePlayedForUserId);
            }

            var candidates = new List<CandidateItem>(items.Length);
            foreach (var item in items)
            {
                if (item == null || item.InternalId <= 0)
                {
                    continue;
                }

                // Pre-filter cheap metadata fields BEFORE loading People / UserData
                if (rule.MinYear > 0 && (!item.ProductionYear.HasValue || item.ProductionYear.Value < rule.MinYear))
                {
                    continue;
                }

                if (rule.MaxYear > 0 && (!item.ProductionYear.HasValue || item.ProductionYear.Value > rule.MaxYear))
                {
                    continue;
                }

                var genres = item.Genres != null
                    ? item.Genres.Where(g => !string.IsNullOrWhiteSpace(g)).ToList()
                    : new List<string>();
                if (includeGenres.Count > 0 && !genres.Any(g => includeGenres.Contains(g)))
                {
                    continue;
                }

                if (excludeGenres.Count > 0 && genres.Any(g => excludeGenres.Contains(g)))
                {
                    continue;
                }

                var tags = item.Tags != null
                    ? item.Tags.Where(t => !string.IsNullOrWhiteSpace(t)).ToList()
                    : new List<string>();
                if (includeTags.Count > 0 && !tags.Any(t => includeTags.Contains(t)))
                {
                    continue;
                }

                if (excludeTags.Count > 0 && tags.Any(t => excludeTags.Contains(t)))
                {
                    continue;
                }

                var isPlayed = false;
                if (playedUser != null)
                {
                    var ud = _userDataManager.GetUserData(playedUser, item);
                    isPlayed = ud != null && ud.Played;
                    if (isPlayed)
                    {
                        continue;
                    }
                }

                candidates.Add(BuildCandidateItem(item, genres, tags, isPlayed, todayLocal));
            }

            return candidates;
        }

        private (List<UserInteraction> Interactions, List<CandidateItem> ProfileContext, Dictionary<string, Dictionary<long, string>> SeriesCatchupByUser) LoadSmartInteractions(
            PickRule rule,
            List<CandidateItem> eligibleCandidates,
            DateTime todayLocal)
        {
            var interactions = new List<UserInteraction>();
            var seriesCatchupByUser = new Dictionary<string, Dictionary<long, string>>(StringComparer.OrdinalIgnoreCase);
            var contextById = new Dictionary<long, CandidateItem>(eligibleCandidates.Count);
            foreach (var c in eligibleCandidates)
            {
                contextById[c.InternalId] = c;
            }

            var users = _userManager.GetUserList(new UserQuery()) ?? Array.Empty<User>();
            var includeTypes = GetIncludeTypesForRule(rule);
            var includesSeries = includeTypes.Any(t => string.Equals(t, "Series", StringComparison.OrdinalIgnoreCase));
            var parentIds = ParseLibraryIds(rule.LibraryIds);
            var nowUtc = DateTime.UtcNow;
            var abandonedCutoffUtc = nowUtc.AddDays(-30);
            var latestEpisodeCreatedCache = new Dictionary<long, DateTime?>();

            foreach (var u in users)
            {
                if (u == null)
                {
                    continue;
                }

                var uidStr = NormalizeUserId(u.Id.ToString("N"));
                var seenForUser = new HashSet<long>();
                var playedSeriesIds = new HashSet<long>();
                var multiEpSeriesForUser = new HashSet<long>();

                // v5.0 Dim 7: Pre-scan played Episodes for this user to detect Series Catch-up (>= 3 episodes watched)
                Dictionary<long, (int Count, DateTime? LastPlayedUtc)> epProgressBySeries = null;
                if (rule.EnableRichDimensions && includesSeries)
                {
                    epProgressBySeries = CollectUserEpisodeProgress(u, parentIds);
                    foreach (var kv in epProgressBySeries)
                    {
                        if (kv.Value.Count >= 3)
                        {
                            multiEpSeriesForUser.Add(kv.Key);
                        }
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

                    if (parentIds.Length > 0)
                    {
                        q.AncestorIds = parentIds;
                    }

                    var matched = _libraryManager.GetItemList(q) ?? Array.Empty<BaseItem>();
                    foreach (var it in matched)
                    {
                        if (it == null || it.InternalId <= 0 || !seenForUser.Add(it.InternalId))
                        {
                            continue;
                        }

                        var ud = _userDataManager.GetUserData(u, it);
                        if (ud == null)
                        {
                            continue;
                        }

                        var isSeriesItem = string.Equals(it.GetType().Name, "Series", StringComparison.OrdinalIgnoreCase);
                        if (isSeriesItem && ud.Played)
                        {
                            playedSeriesIds.Add(it.InternalId);
                        }

                        var isPositive = ud.IsFavorite || ud.Played || ud.PlayCount > 0;
                        // Exclude multi-episode binged series (>= 3 episodes watched) from negative abandoned penalty
                        var isAbandoned = mode == 2
                            && !ud.IsFavorite
                            && !ud.Played
                            && !(isSeriesItem && multiEpSeriesForUser.Contains(it.InternalId))
                            && ud.PlaybackPositionTicks > 0
                            && ud.LastPlayedDate.HasValue
                            && ud.LastPlayedDate.Value.UtcDateTime <= abandonedCutoffUtc;

                        if (!isPositive && !isAbandoned)
                        {
                            continue;
                        }

                        interactions.Add(new UserInteraction
                        {
                            UserId = uidStr,
                            ItemInternalId = it.InternalId,
                            IsFavorite = ud.IsFavorite,
                            Played = ud.Played,
                            PlayCount = ud.PlayCount,
                            IsAbandoned = isAbandoned,
                            LastPlayedDateUtc = ud.LastPlayedDate?.UtcDateTime,
                        });

                        if (!contextById.ContainsKey(it.InternalId))
                        {
                            var genres = it.Genres != null
                                ? it.Genres.Where(g => !string.IsNullOrWhiteSpace(g)).ToList()
                                : new List<string>();
                            var tags = it.Tags != null
                                ? it.Tags.Where(t => !string.IsNullOrWhiteSpace(t)).ToList()
                                : new List<string>();
                            contextById[it.InternalId] = BuildCandidateItem(it, genres, tags, ud.Played, todayLocal);
                        }
                    }
                }

                CollectFromQuery(0);
                CollectFromQuery(1);
                if (rule.EnableRichDimensions)
                {
                    CollectFromQuery(2);
                }

                // Compute Series Catch-up candidates for this user
                if (epProgressBySeries != null && epProgressBySeries.Count > 0)
                {
                    var catchups = new Dictionary<long, string>();
                    foreach (var kv in epProgressBySeries)
                    {
                        var sid = kv.Key;
                        var (epCount, lastEpUtc) = kv.Value;
                        if (epCount < 3 || playedSeriesIds.Contains(sid) || !contextById.ContainsKey(sid))
                        {
                            continue;
                        }

                        if (!lastEpUtc.HasValue)
                        {
                            continue;
                        }

                        var latestAdded = GetLatestEpisodeCreatedUtc(sid, latestEpisodeCreatedCache);
                        if (latestAdded.HasValue && latestAdded.Value > lastEpUtc.Value.AddDays(3))
                        {
                            catchups[sid] = $"已追 {epCount} 集，剧集有新集/新季更新";
                        }
                        else
                        {
                            var pausedDays = (nowUtc - lastEpUtc.Value).TotalDays;
                            if (pausedDays >= 15 && pausedDays <= 120)
                            {
                                catchups[sid] = $"已追 {epCount} 集，停追 {(int)pausedDays} 天适合回血续追";
                            }
                        }
                    }

                    if (catchups.Count > 0)
                    {
                        seriesCatchupByUser[uidStr] = catchups;
                    }
                }
            }

            return (interactions, contextById.Values.ToList(), seriesCatchupByUser);
        }

        private Dictionary<long, (int Count, DateTime? LastPlayedUtc)> CollectUserEpisodeProgress(User user, long[] parentIds)
        {
            var progress = new Dictionary<long, (int Count, DateTime? LastPlayedUtc)>();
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
                if (parentIds != null && parentIds.Length > 0)
                {
                    q.AncestorIds = parentIds;
                }

                var episodes = _libraryManager.GetItemList(q) ?? Array.Empty<BaseItem>();
                foreach (var ep in episodes)
                {
                    if (ep == null || ep.SeriesId <= 0) continue;
                    var ud = _userDataManager.GetUserData(user, ep);
                    var lp = ud?.LastPlayedDate?.UtcDateTime;
                    if (progress.TryGetValue(ep.SeriesId, out var prev))
                    {
                        var latest = prev.LastPlayedUtc;
                        if (lp.HasValue && (!latest.HasValue || lp.Value > latest.Value))
                        {
                            latest = lp;
                        }

                        progress[ep.SeriesId] = (prev.Count + 1, latest);
                    }
                    else
                    {
                        progress[ep.SeriesId] = (1, lp);
                    }
                }
            }
            catch
            {
                // Best-effort episode scan; never fail curation
            }

            return progress;
        }

        private DateTime? GetLatestEpisodeCreatedUtc(long seriesId, Dictionary<long, DateTime?> cache)
        {
            if (cache.TryGetValue(seriesId, out var cached))
            {
                return cached;
            }

            DateTime? latest = null;
            try
            {
                var eps = _libraryManager.GetItemList(new InternalItemsQuery
                {
                    AncestorIds = new[] { seriesId },
                    IncludeItemTypes = new[] { "Episode" },
                    Recursive = true,
                    IsVirtualItem = false,
                }) ?? Array.Empty<BaseItem>();

                foreach (var ep in eps)
                {
                    if (ep == null || ep.DateCreated == default) continue;
                    var dt = ep.DateCreated.UtcDateTime;
                    if (!latest.HasValue || dt > latest.Value)
                    {
                        latest = dt;
                    }
                }
            }
            catch
            {
                latest = null;
            }

            cache[seriesId] = latest;
            return latest;
        }

        private void AnnotateFranchises(List<CandidateItem> items, PluginConfiguration config)
        {
            if (items == null || items.Count == 0) return;
            try
            {
                var byId = new Dictionary<long, CandidateItem>(items.Count);
                foreach (var c in items)
                {
                    if (c != null && c.InternalId > 0) byId[c.InternalId] = c;
                }

                // Skip DailyPicks' own curated BoxSets so they are never misclassified as movie franchises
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

                    // Only BoxSets with 2..12 movies are treated as sequential film franchises/trilogies
                    if (members.Length < 2 || members.Length > 12) continue;

                    var ordered = members
                        .Where(m => m != null && m.InternalId > 0)
                        .OrderBy(m => m.PremiereDate?.UtcDateTime ?? (m.ProductionYear.HasValue ? new DateTime(m.ProductionYear.Value, 1, 1) : DateTime.MaxValue))
                        .ThenBy(m => m.Name ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    var fKey = "bs:" + bs.InternalId.ToString(CultureInfo.InvariantCulture);
                    var fName = bs.Name.Trim();
                    for (var i = 0; i < ordered.Count; i++)
                    {
                        if (byId.TryGetValue(ordered[i].InternalId, out var cand) && string.IsNullOrEmpty(cand.FranchiseKey))
                        {
                            cand.FranchiseKey = fKey;
                            cand.FranchiseName = fName;
                            cand.FranchiseOrder = i + 1;
                        }
                    }
                }
            }
            catch
            {
                // Best-effort franchise detection; never fail curation
            }
        }

        private CandidateItem BuildCandidateItem(
            BaseItem item,
            List<string> genres,
            List<string> tags,
            bool isPlayed,
            DateTime todayLocal)
        {
            var people = ExtractKeyPeople(item);
            var studios = item.Studios != null
                ? item.Studios.Where(s => !string.IsNullOrWhiteSpace(s)).Take(2).ToList()
                : new List<string>();
            var locations = item.ProductionLocations != null
                ? item.ProductionLocations.Where(l => !string.IsNullOrWhiteSpace(l)).ToList()
                : new List<string>();
            var premiereUtc = item.PremiereDate.HasValue ? (DateTime?)item.PremiereDate.Value.UtcDateTime : null;
            int? runtimeMin = (item.RunTimeTicks.HasValue && item.RunTimeTicks.Value > 0)
                ? (int?)Math.Max(1, (int)Math.Round(item.RunTimeTicks.Value / 600_000_000.0))
                : null;
            var (specScore, specBadge) = DetectQualitySpec(item, tags);

            var mediaType = item.GetType().Name;
            var tmdbIdVal = string.Empty;
            var tmdbKey = string.Empty;
            if (item.ProviderIds != null &&
                item.ProviderIds.TryGetValue("Tmdb", out var tmdbId) &&
                !string.IsNullOrWhiteSpace(tmdbId))
            {
                tmdbIdVal = tmdbId.Trim();
                tmdbKey = $"{mediaType}:{tmdbIdVal}";
            }

            var voteCount = VoteCountResolver.Resolve(Plugin.Instance?.EmbyCachePath, mediaType, tmdbIdVal, item.Path);
            var hasCorroboration = DetectReviewCorroboration(item, tags);

            return new CandidateItem
            {
                InternalId = item.InternalId,
                Name = item.Name ?? string.Empty,
                MediaType = mediaType,
                TmdbKey = tmdbKey,
                CommunityRating = item.CommunityRating.HasValue ? (double?)item.CommunityRating.Value : null,
                CriticRating = item.CriticRating.HasValue ? (double?)item.CriticRating.Value : null,
                VoteCount = voteCount,
                HasReviewCorroboration = hasCorroboration,
                ProductionYear = item.ProductionYear,
                PremiereDateUtc = premiereUtc,
                DateCreatedUtc = item.DateCreated != default ? (DateTime?)item.DateCreated.UtcDateTime : null,
                RuntimeMinutes = runtimeMin,
                Genres = genres,
                Tags = tags,
                Studios = studios,
                People = people,
                ProductionLocations = locations,
                Region = CalendarContext.NormalizeRegion(locations),
                LeadPerson = people.Count > 0 ? people[0] : string.Empty,
                DedupKey = BuildDedupKey(item),
                OverviewSnippet = BuildCleanOverviewSnippet(item.Overview),
                OverviewLength = item.Overview?.Length ?? 0,
                QualitySpecScore = specScore,
                QualityBadge = specBadge,
                AnniversaryNote = CalendarContext.ComputeAnniversaryNote(premiereUtc, item.ProductionYear, todayLocal),
                IsPlayed = isPlayed,
            };
        }

        private static bool DetectReviewCorroboration(BaseItem item, List<string> tags)
        {
            if (item == null) return false;
            if (item.CriticRating.HasValue && item.CriticRating.Value > 0) return true;
            if (!string.IsNullOrWhiteSpace(item.Overview) &&
                item.Overview.TrimStart().StartsWith("【AI影评】", StringComparison.Ordinal))
            {
                return true;
            }

            if (tags != null && tags.Count > 0)
            {
                foreach (var t in tags)
                {
                    if (string.IsNullOrWhiteSpace(t)) continue;
                    var lower = t.Trim().ToLowerInvariant();
                    if (lower.Contains("top250") || lower.Contains("top 250") || lower.Contains("双源") ||
                        lower.Contains("豆瓣") || lower.Contains("imdb") || lower.Contains("神作"))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static (double Score, string Badge) DetectQualitySpec(BaseItem item, List<string> tags)
        {
            var path = (item.Path ?? string.Empty).ToLowerInvariant();
            var tagSet = new HashSet<string>(tags ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
            var badges = new List<string>();
            var score = 0.0;

            if (item.Width >= 3800 || path.Contains("2160p") || path.Contains("4k") || tagSet.Contains("4K"))
            {
                score += 0.45;
                badges.Add("4K");
            }

            if (path.Contains("dovi") || path.Contains("dv.") || path.Contains("dolby") || tagSet.Contains("杜比视界"))
            {
                score += 0.30;
                badges.Add("杜比视界");
            }
            else if (path.Contains("hdr") || tagSet.Contains("HDR"))
            {
                score += 0.20;
                badges.Add("HDR");
            }

            if (path.Contains("atmos") || tagSet.Contains("全景声"))
            {
                score += 0.15;
                badges.Add("全景声");
            }

            if (tagSet.Contains("LTX-中字") || tagSet.Contains("精修字幕"))
            {
                score += 0.25;
                badges.Add(tagSet.Contains("LTX-中字") ? "LTX-中字" : "精修字幕");
            }

            return (Math.Min(1.0, score), string.Join("/", badges));
        }

        private void AnnotateBirthdayPeople(List<CandidateItem> candidates, DateTime todayLocal)
        {
            if (candidates == null || candidates.Count == 0) return;
            try
            {
                var candidateNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var c in candidates)
                {
                    if (c.People == null) continue;
                    foreach (var p in c.People.Take(3))
                    {
                        if (!string.IsNullOrWhiteSpace(p)) candidateNames.Add(p);
                    }
                }

                if (candidateNames.Count == 0) return;

                var persons = _libraryManager.GetItemList(new InternalItemsQuery
                {
                    IncludeItemTypes = new[] { "Person" },
                    Recursive = true,
                }) ?? Array.Empty<BaseItem>();

                var birthdayNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var p in persons)
                {
                    if (p == null || string.IsNullOrWhiteSpace(p.Name) || !p.PremiereDate.HasValue) continue;
                    var nm = p.Name.Trim();
                    if (!candidateNames.Contains(nm)) continue;
                    if (CalendarContext.IsBirthdayNear(p.PremiereDate.Value.DateTime, todayLocal, windowDays: 3))
                    {
                        birthdayNames.Add(nm);
                    }
                }

                if (birthdayNames.Count == 0) return;

                foreach (var c in candidates)
                {
                    if (c.People == null) continue;
                    var hit = c.People.Take(3).FirstOrDefault(p => birthdayNames.Contains(p));
                    if (!string.IsNullOrEmpty(hit))
                    {
                        c.BirthdayPersonNote = $"🎂 主演/导演本周生日({hit})";
                    }
                }
            }
            catch
            {
                // Best-effort easter egg; never fail curation
            }
        }

        private static List<CandidateItem> ExtractRecentFinished(
            string profileUserId,
            List<CandidateItem> profileContext,
            List<UserInteraction> interactions,
            DateTime todayUtc)
        {
            if (profileContext == null || interactions == null || interactions.Count == 0)
            {
                return new List<CandidateItem>();
            }

            var byId = profileContext.ToDictionary(c => c.InternalId);
            var cutoff = todayUtc.AddDays(-14);
            var singleUser = !string.IsNullOrWhiteSpace(profileUserId);

            return interactions
                .Where(x => x != null
                            && x.Played
                            && x.LastPlayedDateUtc.HasValue
                            && x.LastPlayedDateUtc.Value >= cutoff
                            && byId.ContainsKey(x.ItemInternalId)
                            && (!singleUser || string.Equals(x.UserId, profileUserId, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(x => x.LastPlayedDateUtc.Value)
                .Select(x => x.ItemInternalId)
                .Distinct()
                .Take(4)
                .Select(id => byId[id])
                .ToList();
        }

        private static string BuildCleanOverviewSnippet(string rawOverview)
        {
            if (string.IsNullOrWhiteSpace(rawOverview))
            {
                return string.Empty;
            }

            var s = rawOverview.Trim();
            // Strip injected AI review block if present so LLM focuses on the original plot/synopsis
            const string sep = "\n──────────\n";
            if (s.StartsWith("【AI影评】", StringComparison.Ordinal))
            {
                var idx = s.IndexOf(sep, StringComparison.Ordinal);
                if (idx >= 0)
                {
                    s = s.Substring(idx + sep.Length).Trim();
                }
            }

            return s.Length <= 160 ? s : s.Substring(0, 160);
        }

        private static void PopulateGlobalPlayCounts(List<CandidateItem> candidates, List<UserInteraction> interactions)
        {
            if (candidates == null || interactions == null || interactions.Count == 0)
            {
                return;
            }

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
                if (counts.TryGetValue(c.InternalId, out var gp))
                {
                    c.GlobalPlayUsers = gp;
                }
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

            var byId = profileContext.ToDictionary(c => c.InternalId);
            var singleUser = !string.IsNullOrWhiteSpace(rule.ProfileUserId);
            var itemWeight = new Dictionary<long, double>();

            foreach (var x in interactions)
            {
                if (x == null || !byId.ContainsKey(x.ItemInternalId)) continue;
                if (singleUser && !string.Equals(x.UserId, rule.ProfileUserId, StringComparison.OrdinalIgnoreCase)) continue;
                var w = (x.IsFavorite ? 5.0 : 0.0) + (x.PlayCount >= 2 ? 3.0 : (x.Played ? 1.5 : 0.0));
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
            List<CandidateItem> candidates,
            List<CandidateItem> profileContext,
            List<UserInteraction> interactions,
            Dictionary<string, Dictionary<long, string>> seriesCatchupByUser,
            ExternalContextInfo externalContext,
            Dictionary<string, UserPickSlate> prevUserPicks,
            DateTime todayLocal,
            bool forceRotate,
            LlmSettings llmSettings,
            CancellationToken cancellationToken)
        {
            var result = new Dictionary<string, UserPickSlate>(StringComparer.OrdinalIgnoreCase);
            if (candidates == null || candidates.Count == 0 || interactions == null || interactions.Count == 0)
            {
                return result;
            }

            var candidateById = candidates.ToDictionary(c => c.InternalId);

            // Group played items, nostalgia rewatch favorites (>=365d old), upgrade rewatch favorites (4K/HDR/sub upgraded after watch), and active users
            var playedByUser = new Dictionary<string, HashSet<long>>(StringComparer.OrdinalIgnoreCase);
            var nostalgiaByUser = new Dictionary<string, HashSet<long>>(StringComparer.OrdinalIgnoreCase);
            var upgradeRewatchByUser = new Dictionary<string, HashSet<long>>(StringComparer.OrdinalIgnoreCase);
            var activeUsers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var rewatchCutoffUtc = DateTime.UtcNow.AddDays(-365);

            foreach (var x in interactions)
            {
                if (x == null || string.IsNullOrWhiteSpace(x.UserId)) continue;
                var uid = NormalizeUserId(x.UserId);
                if (x.IsFavorite || x.Played || x.PlayCount > 0)
                {
                    activeUsers.Add(uid);
                }

                if (x.Played)
                {
                    if (!playedByUser.TryGetValue(uid, out var set))
                    {
                        set = new HashSet<long>();
                        playedByUser[uid] = set;
                    }

                    set.Add(x.ItemInternalId);

                    if (rule.EnableRichDimensions && rule.AllowNostalgiaRewatch && x.IsFavorite && x.LastPlayedDateUtc.HasValue)
                    {
                        // v5.0 Dim 3: Upgrade / Remaster Rewatch (favorited item upgraded to 4K/DV/HDR/LTX-sub AFTER last watch)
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
            var sem = new SemaphoreSlim(useUserLlm ? 3 : 6);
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
                        if (prevUserPicks != null)
                        {
                            prevUserPicks.TryGetValue(capturedUid, out prevSlate);
                        }

                        // Keep today's cached slate if already computed today (and already LLM-curated when requested)
                        if (!forceRotate &&
                            prevSlate != null &&
                            string.Equals(prevSlate.LastDate, todayStr, StringComparison.Ordinal) &&
                            prevSlate.ItemIds != null &&
                            prevSlate.ItemIds.Count >= Math.Min(targetCount, 10) &&
                            (!useUserLlm || prevSlate.UsedLlm))
                        {
                            lock (dictLock)
                            {
                                result[capturedUid] = prevSlate;
                            }

                            return;
                        }

                        var playedSet = playedByUser.TryGetValue(capturedUid, out var ps) ? ps : null;
                        var nostalgiaSet = nostalgiaByUser.TryGetValue(capturedUid, out var ns) ? ns : null;
                        var upgradeSet = upgradeRewatchByUser.TryGetValue(capturedUid, out var us) ? us : null;
                        var userCatchups = (seriesCatchupByUser != null && seriesCatchupByUser.TryGetValue(capturedUid, out var cu)) ? cu : null;

                        var basePool = (playedSet != null && playedSet.Count > 0)
                            ? candidates.Where(c =>
                                !playedSet.Contains(c.InternalId)
                                || (nostalgiaSet != null && nostalgiaSet.Contains(c.InternalId))
                                || (upgradeSet != null && upgradeSet.Contains(c.InternalId))).ToList()
                            : candidates;
                        var sourcePool = basePool.Count >= Math.Min(targetCount, 10) ? basePool : candidates;
                        // Shallow clone candidates per user so concurrent per-user flags never race
                        var userPool = sourcePool.Select(c =>
                        {
                            string catchupNote = null;
                            var isCatchup = userCatchups != null && userCatchups.TryGetValue(c.InternalId, out catchupNote);
                            return CloneCandidate(
                                c,
                                isNostalgiaRewatch: nostalgiaSet != null && nostalgiaSet.Contains(c.InternalId),
                                isUpgradeRewatch: upgradeSet != null && upgradeSet.Contains(c.InternalId),
                                isSeriesCatchup: isCatchup,
                                seriesCatchupNote: catchupNote ?? string.Empty);
                        }).ToList();

                        var userRule = CloneRuleWithCount(rule, recallCount);
                        userRule.Id = $"{rule.Id}:u:{capturedUid}";
                        userRule.SelectionMode = "SmartTaste";
                        userRule.ProfileUserId = capturedUid;
                        userRule.ExcludePlayedForUserId = string.Empty; // Already excluded via userPool
                        userRule.UseLlm = false;

                        var prevHist = prevSlate != null
                            ? new RuleHistory
                            {
                                LastDate = prevSlate.LastDate ?? string.Empty,
                                TodayItemIds = prevSlate.ItemIds ?? new List<long>(),
                                RecentKeys = prevSlate.RecentKeys ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                            }
                            : null;

                        // Force fresh selection when upgrading today's non-LLM slate to LLM
                        var needUpgradeToLlm = useUserLlm && (prevSlate == null || !prevSlate.UsedLlm);
                        var sel = SelectionEngine.SelectDailyItems(
                            userRule,
                            userPool,
                            prevHist,
                            todayLocal,
                            forceRotate || needUpgradeToLlm,
                            customSeed: null,
                            profileContextItems: profileContext,
                            interactions: interactions,
                            externalContext: externalContext);

                        var finalItems = sel.Selected;
                        var usedLlm = false;
                        var userTheme = string.Empty;

                        if (useUserLlm && finalItems.Count > 0)
                        {
                            try
                            {
                                var userSeeds = ExtractTasteSeeds(userRule, profileContext, interactions);
                                var userRecent = rule.EnableRichDimensions
                                    ? ExtractRecentFinished(capturedUid, profileContext, interactions, DateTime.UtcNow)
                                    : null;
                                var prompt = LlmCurator.BuildUserPrompt(rule, finalItems, userSeeds, todayLocal, targetCount, userRecent, externalContext);
                                var llmResp = await LlmClient.CompleteAsync(llmSettings, LlmCurator.SystemPrompt, prompt, cancellationToken)
                                    .ConfigureAwait(false);
                                if (llmResp.Success)
                                {
                                    var curated = LlmCurator.ParseAndValidate(llmResp.Content, rule, finalItems, targetCount);
                                    if (curated != null && curated.Selected.Count > 0)
                                    {
                                        finalItems = curated.Selected;
                                        usedLlm = true;
                                        userTheme = curated.Theme ?? string.Empty;
                                    }
                                }
                            }
                            catch (Exception ex)
                            {
                                _logger.Warn("DailyPicks [{0}] per-user LLM failed for {1}: {2}", rule.Name, capturedUid, ex.Message);
                            }
                        }

                        if (finalItems.Count > targetCount)
                        {
                            finalItems = finalItems.Take(targetCount).ToList();
                        }

                        var updatedHist = RebuildHistoryForFinalSelection(prevHist, finalItems, todayLocal, rule.CooldownDays);
                        lock (dictLock)
                        {
                            result[capturedUid] = new UserPickSlate
                            {
                                LastDate = todayStr,
                                UsedLlm = usedLlm,
                                Theme = userTheme,
                                ItemIds = finalItems.Select(s => s.InternalId).ToList(),
                                RecentKeys = updatedHist.RecentKeys,
                            };
                        }
                    }
                    finally
                    {
                        sem.Release();
                    }
                }, cancellationToken));
            }

            await Task.WhenAll(tasks).ConfigureAwait(false);
            return result;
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
            };
        }

        private static CandidateItem CloneCandidate(
            CandidateItem c,
            bool isNostalgiaRewatch,
            bool isUpgradeRewatch,
            bool isSeriesCatchup,
            string seriesCatchupNote)
        {
            return new CandidateItem
            {
                InternalId = c.InternalId,
                Name = c.Name,
                MediaType = c.MediaType,
                TmdbKey = c.TmdbKey,
                CommunityRating = c.CommunityRating,
                CriticRating = c.CriticRating,
                VoteCount = c.VoteCount,
                HasReviewCorroboration = c.HasReviewCorroboration,
                EffectiveRating = null,
                IsLowVoteOutlier = false,
                ProductionYear = c.ProductionYear,
                PremiereDateUtc = c.PremiereDateUtc,
                DateCreatedUtc = c.DateCreatedUtc,
                RuntimeMinutes = c.RuntimeMinutes,
                Genres = c.Genres,
                Tags = c.Tags,
                Studios = c.Studios,
                People = c.People,
                ProductionLocations = c.ProductionLocations,
                Region = c.Region,
                LeadPerson = c.LeadPerson,
                DedupKey = c.DedupKey,
                OverviewSnippet = c.OverviewSnippet,
                OverviewLength = c.OverviewLength,
                QualitySpecScore = c.QualitySpecScore,
                QualityBadge = c.QualityBadge,
                GlobalPlayUsers = c.GlobalPlayUsers,
                GlobalFavoriteUsers = c.GlobalFavoriteUsers,
                RecentPeerPlayUsers = c.RecentPeerPlayUsers,
                AnniversaryNote = c.AnniversaryNote,
                BirthdayPersonNote = c.BirthdayPersonNote,
                FranchiseKey = c.FranchiseKey,
                FranchiseName = c.FranchiseName,
                FranchiseOrder = c.FranchiseOrder,
                IsFranchiseNext = false,
                IsFranchiseSpoiler = false,
                FilmographyGapCreator = string.Empty,
                IsDustyGem = c.IsDustyGem,
                IsCultGem = c.IsCultGem,
                IsNostalgiaRewatch = isNostalgiaRewatch,
                IsUpgradeRewatch = isUpgradeRewatch,
                IsPostBingeMatch = false,
                IsSeasonalMemoryMatch = false,
                IsAntiBubbleWildcard = false,
                WildcardReason = string.Empty,
                IsSeriesCatchup = isSeriesCatchup,
                SeriesCatchupNote = seriesCatchupNote ?? string.Empty,
                IsTmdbTrending = false,
                IsPlayed = c.IsPlayed,
            };
        }

        private static RuleHistory RebuildHistoryForFinalSelection(
            RuleHistory prevHistory,
            List<CandidateItem> finalSelected,
            DateTime todayLocal,
            int cooldownDays)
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
                        string.Compare(kv.Value, cutoffStr, StringComparison.Ordinal) >= 0)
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
                LastUpdatedUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                LastTargetId = prevHistory?.LastTargetId ?? string.Empty,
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
                if (people == null || people.Count == 0)
                {
                    return result;
                }

                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                // Top 4 actors first (first actor becomes LeadPerson)
                foreach (var p in people)
                {
                    if (p == null || string.IsNullOrWhiteSpace(p.Name) || p.Type != PersonType.Actor)
                    {
                        continue;
                    }

                    var name = p.Name.Trim();
                    if (seen.Add(name))
                    {
                        result.Add(name);
                        if (result.Count >= 4)
                        {
                            break;
                        }
                    }
                }

                // Also add primary Director for rich taste-profile / MMR feature vector
                var director = people.FirstOrDefault(p =>
                    p != null &&
                    !string.IsNullOrWhiteSpace(p.Name) &&
                    p.Type == PersonType.Director);
                if (director != null && seen.Add(director.Name.Trim()))
                {
                    result.Add(director.Name.Trim());
                }

                // Fallback for documentaries/series without actors or directors
                if (result.Count == 0)
                {
                    var any = people.FirstOrDefault(p => p != null && !string.IsNullOrWhiteSpace(p.Name));
                    if (any != null)
                    {
                        result.Add(any.Name.Trim());
                    }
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
                foreach (var prov in new[] { "Tmdb", "Imdb", "Tvdb", "MetaTube" })
                {
                    if (item.ProviderIds.TryGetValue(prov, out var val) && !string.IsNullOrWhiteSpace(val))
                    {
                        return $"{mediaType}:{prov}:{val.Trim()}";
                    }
                }
            }

            // Fallback: normalize code prefix (e.g. "SSIS-586") or title + production year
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
            string overviewText = null)
        {
            var existing = FindBoxSetByName(rule.Name);
            if (existing == null)
            {
                if (wantIds.Length == 0)
                {
                    return (string.Empty, 0, 0);
                }

                var created = await _collectionManager.CreateCollection(new CollectionCreationOptions
                {
                    Name = rule.Name,
                    ItemIdList = wantIds,
                    IsLocked = false,
                }).ConfigureAwait(false);

                if (!string.IsNullOrWhiteSpace(overviewText))
                {
                    UpdateBoxSetOverviewSafe(created, overviewText);
                }

                return (created.InternalId.ToString(CultureInfo.InvariantCulture), wantIds.Length, 0);
            }

            var currentChildren = _libraryManager.GetItemList(new InternalItemsQuery
            {
                CollectionIds = new[] { existing.InternalId },
                Recursive = true,
            }) ?? Array.Empty<BaseItem>();

            var currentSet = new HashSet<long>(currentChildren.Select(c => c.InternalId));
            var wantSet = new HashSet<long>(wantIds);

            var toRemove = currentSet.Where(id => !wantSet.Contains(id)).ToArray();
            var toAdd = wantIds.Where(id => !currentSet.Contains(id)).ToArray();

            if (toRemove.Length > 0)
            {
                _collectionManager.RemoveFromCollection(existing, toRemove);
            }

            if (toAdd.Length > 0)
            {
                await _collectionManager.AddToCollection(existing.InternalId, toAdd).ConfigureAwait(false);
            }

            if (!string.IsNullOrWhiteSpace(overviewText))
            {
                UpdateBoxSetOverviewSafe(existing, overviewText);
            }

            return (existing.InternalId.ToString(CultureInfo.InvariantCulture), toAdd.Length, toRemove.Length);
        }

        private void UpdateBoxSetOverviewSafe(BoxSet boxSet, string overviewText)
        {
            if (boxSet == null || string.IsNullOrWhiteSpace(overviewText))
            {
                return;
            }

            try
            {
                if (!string.Equals(boxSet.Overview, overviewText, StringComparison.Ordinal))
                {
                    boxSet.Overview = overviewText;
                    _libraryManager.UpdateItem(boxSet, boxSet.GetParent(), ItemUpdateType.MetadataEdit);
                }
            }
            catch (Exception ex)
            {
                _logger.Warn("DailyPicks: failed to update BoxSet overview for '{0}': {1}", boxSet.Name, ex.Message);
            }
        }

        private async Task<(string TargetId, int Added, int Removed)> SyncPlaylistAsync(
            PickRule rule,
            long[] wantIds,
            CancellationToken cancellationToken)
        {
            var owner = ResolveUser(rule.PlaylistUserId) ?? ResolveFirstAdminUser();
            if (owner == null)
            {
                throw new InvalidOperationException("未找到可用的 Emby 用户以创建或同步播放列表。");
            }

            var existing = FindPlaylistByName(rule.Name);
            if (existing == null)
            {
                if (wantIds.Length == 0)
                {
                    return (string.Empty, 0, 0);
                }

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
            var currentItemIds = new HashSet<long>(currentItems.Select(x => x.InternalId));
            var wantSet = new HashSet<long>(wantIds);

            var entryIdsToRemove = currentItems
                .Where(x => !wantSet.Contains(x.InternalId) && x.ListItemEntryId > 0)
                .Select(x => x.ListItemEntryId)
                .ToArray();

            var toAdd = wantIds.Where(id => !currentItemIds.Contains(id)).ToArray();

            if (entryIdsToRemove.Length > 0)
            {
                await _playlistManager.RemoveFromPlaylist(existing, entryIdsToRemove).ConfigureAwait(false);
            }

            if (toAdd.Length > 0)
            {
                await _playlistManager.AddToPlaylist(existing, toAdd, skipDuplicates: true, owner, cancellationToken)
                    .ConfigureAwait(false);
            }

            return (existing.InternalId.ToString(CultureInfo.InvariantCulture), toAdd.Length, entryIdsToRemove.Length);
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

        private Playlist FindPlaylistByName(string name)
        {
            var playlists = _libraryManager.GetItemList(new InternalItemsQuery
            {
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
            if (string.IsNullOrWhiteSpace(userId))
            {
                return null;
            }

            try
            {
                return _userManager.GetUserById(userId);
            }
            catch
            {
                return null;
            }
        }

        private User ResolveFirstAdminUser()
        {
            var users = _userManager.GetUserList(new UserQuery());
            if (users == null)
            {
                return null;
            }

            return users.FirstOrDefault(u => u != null && _userManager.GetUserPolicy(u)?.IsAdministrator == true)
                   ?? users.FirstOrDefault(u => u != null);
        }
    }
}
