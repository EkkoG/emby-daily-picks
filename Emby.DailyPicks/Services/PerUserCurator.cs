using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Emby.DailyPicks.Configuration;
using Emby.DailyPicks.Engine;
using MediaBrowser.Model.Logging;

namespace Emby.DailyPicks.Services
{
    /// <summary>
    /// Computes per-user personalized daily recommendation slates (with optional LLM + read-only library tools)
    /// and a lightweight non-LLM cold-start fallback slate for brand-new users with zero history.
    /// </summary>
    internal sealed class PerUserCurator
    {
        private readonly CandidateCatalogLoader _catalogLoader;
        private readonly UserActivityAggregator _activityAggregator;
        private readonly ILogger _logger;

        public PerUserCurator(
            CandidateCatalogLoader catalogLoader,
            UserActivityAggregator activityAggregator,
            ILogger logger)
        {
            _catalogLoader = catalogLoader;
            _activityAggregator = activityAggregator;
            _logger = logger;
        }

        public SelectionResult ComputeFallbackSlate(
            PickRule rule,
            string fingerprint,
            List<CandidateItem> candidates,
            List<CandidateItem> profileContext,
            List<UserInteraction> interactions,
            ExternalContextInfo externalContext,
            ActivityPlaybackIndex activityIndex,
            TfIdfCorpus sharedCorpus,
            RuleHistory prevHistory,
            DateTime todayLocal,
            DateTime nowUtc,
            bool forceRotate)
        {
            var fallbackImpressions = UserActivityAggregator.UpdateActiveImpressions(
                prevHistory?.Impressions,
                prevHistory?.TodayItemIds,
                prevHistory?.LastDate,
                profileContext ?? candidates,
                interactions,
                activityIndex,
                scopedUserIds: null,
                todayLocal);
            var impCounts = UserActivityAggregator.BuildActiveImpressionCounts(fallbackImpressions, todayLocal);
            var fallbackExternalContext = externalContext != null
                ? externalContext.ShallowCloneForScope(impCounts)
                : (impCounts.Count > 0 ? new ExternalContextInfo { ActiveImpressionCounts = impCounts } : null);

            var selection = SelectionEngine.SelectDailyItems(
                rule,
                candidates,
                prevHistory,
                todayLocal,
                forceRotate,
                customSeed: null,
                profileContextItems: profileContext,
                interactions: interactions,
                externalContext: fallbackExternalContext,
                nowUtcOverride: nowUtc,
                sharedCorpus: sharedCorpus,
                targetUserId: null,
                excludePlayedItems: false);

            var targetCount = Math.Max(1, rule.Count > 0 ? rule.Count : 30);
            if (selection.Selected.Count > targetCount)
            {
                selection.Selected = selection.Selected.Take(targetCount).ToList();
                selection.UpdatedHistory.TodayItemIds = selection.Selected.Select(x => x.InternalId).ToList();
            }

            selection.UpdatedHistory.Impressions = fallbackImpressions;
            selection.UpdatedHistory.ConfigFingerprint = fingerprint;
            return selection;
        }

        public async Task<Dictionary<string, UserPickSlate>> ComputePerUserSlatesAsync(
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
            if (candidates == null || candidates.Count == 0 ||
                ((interactions == null || interactions.Count == 0) && (doubanMappedUserIds == null || doubanMappedUserIds.Count == 0)))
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
                    if (!string.IsNullOrWhiteSpace(du)) activeUsers.Add(UserActivityAggregator.NormalizeUserId(du));
                }
            }

            foreach (var x in interactions)
            {
                if (x == null || string.IsNullOrWhiteSpace(x.UserId)) continue;
                var uid = UserActivityAggregator.NormalizeUserId(x.UserId);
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
            var recallMult = useUserLlm ? Math.Max(2, Math.Min(4, llmSettings.RecallMultiplier > 0 ? llmSettings.RecallMultiplier : 3)) : 1;
            var recallCount = useUserLlm
                ? Math.Min(90, Math.Max(Math.Min(60, Math.Max(targetCount, 40)), targetCount * recallMult))
                : targetCount;

            var dictLock = new object();
            var consecutiveHardLlmErrors = 0;
            var baseItemById = _catalogLoader.ResolveBaseItems(candidates);

            using (var sem = new SemaphoreSlim(useUserLlm ? 3 : 6))
            {
                var tasks = new List<Task>(activeUsers.Count);
                foreach (var uid in activeUsers)
                {
                    var capturedUid = uid;
                    tasks.Add(Task.Run(async () =>
                    {
                        await sem.WaitAsync(cancellationToken).ConfigureAwait(false);
                        UserPickSlate prevSlate = null;
                        try
                        {
                            prevUserPicks?.TryGetValue(capturedUid, out prevSlate);

                            var targetUser = _activityAggregator.ResolveUser(capturedUid);
                            if (targetUser == null)
                            {
                                return;
                            }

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
                                prevSlate.ItemIds.Count > 0 &&
                                prevSlate.ItemIds.Count <= targetCount)
                            {
                                var aliveVisible = prevSlate.ItemIds.Count(id =>
                                    baseItemById.TryGetValue(id, out var bi) && bi != null && bi.IsVisible(targetUser));
                                if (aliveVisible >= Math.Min(targetCount, Math.Max(1, prevSlate.ItemIds.Count / 2)))
                                {
                                    lock (dictLock) result[capturedUid] = prevSlate;
                                    return;
                                }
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
                            userRule.UseLlm = false;

                            var prevHist = prevSlate != null
                                ? new RuleHistory
                                {
                                    LastDate = prevSlate.LastDate ?? string.Empty,
                                    ConfigFingerprint = prevSlate.ConfigFingerprint ?? string.Empty,
                                    TodayItemIds = prevSlate.ItemIds ?? new List<long>(),
                                    RecentKeys = prevSlate.RecentKeys ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                                }
                                : null;

                            var userImpressions = UserActivityAggregator.UpdateActiveImpressions(
                                prevSlate?.Impressions,
                                prevSlate?.ItemIds,
                                prevSlate?.LastDate,
                                visibleCandidates,
                                interactions,
                                activityIndex,
                                new[] { capturedUid },
                                todayLocal);
                            var userImpCounts = UserActivityAggregator.BuildActiveImpressionCounts(userImpressions, todayLocal);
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
                                sharedCorpus: sharedCorpus,
                                targetUserId: capturedUid,
                                excludePlayedItems: false);

                            var finalItems = sel.Selected;
                            var usedLlm = false;
                            var llmAttemptedDate = string.Empty;
                            var userTheme = string.Empty;

                            if (useUserLlm && sel.Rotated && finalItems.Count > 0 && Volatile.Read(ref consecutiveHardLlmErrors) < 2)
                            {
                                llmAttemptedDate = todayStr;
                                try
                                {
                                    var userSeeds = UserActivityAggregator.ExtractTasteSeeds(capturedUid, profileContext, interactions);
                                    var userRecent = rule.EnableRichDimensions
                                        ? UserActivityAggregator.ExtractRecentFinished(capturedUid, profileContext, interactions, nowUtc)
                                        : null;
                                    var singleScope = new[] { capturedUid };
                                    var userExtProfiles = UserActivityAggregator.ResolveScopedExternalProfiles(externalContext, singleScope);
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
                                            scopedExternalProfiles: userExtProfiles,
                                            previousTheme: prevSlate?.Theme);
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

                            if (!usedLlm && finalItems.Count > targetCount)
                            {
                                // Re-run in-memory selection at exact targetCount (reusing sharedCorpus) so fallback
                                // preserves exact MovieRatioPercent, MaxPerLeadPerson, and tail Discovery slots!
                                var fallbackUserRule = CloneRuleWithCount(userRule, targetCount);
                                var fallbackSel = SelectionEngine.SelectDailyItems(
                                    fallbackUserRule,
                                    userPool,
                                    prevHist,
                                    todayLocal,
                                    forceRotate: true,
                                    customSeed: null,
                                    profileContextItems: profileContext,
                                    interactions: interactions,
                                    externalContext: userExternalContext,
                                    nowUtcOverride: nowUtc,
                                    sharedCorpus: sharedCorpus,
                                    targetUserId: capturedUid,
                                    excludePlayedItems: false);
                                finalItems = fallbackSel.Selected.Count > targetCount
                                    ? fallbackSel.Selected.Take(targetCount).ToList()
                                    : fallbackSel.Selected;
                            }
                            else if (finalItems.Count > targetCount)
                            {
                                finalItems = finalItems.Take(targetCount).ToList();
                            }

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
                            _logger.Warn("DailyPicks [{0}] per-user slate failed for {1}: {2}", rule.Name, capturedUid, ex.Message);
                            if (prevSlate != null && prevSlate.ItemIds != null && prevSlate.ItemIds.Count > 0)
                            {
                                lock (dictLock) result[capturedUid] = prevSlate;
                            }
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

        internal static Dictionary<long, CandidateItem> BuildSafeDict(IEnumerable<CandidateItem> items)
        {
            var dict = new Dictionary<long, CandidateItem>();
            if (items == null) return dict;
            foreach (var it in items)
            {
                if (it != null && it.InternalId > 0) dict[it.InternalId] = it;
            }

            return dict;
        }

        internal static PickRule CloneRuleWithCount(PickRule src, int newCount)
        {
            return new PickRule
            {
                Id = src.Id,
                Enabled = src.Enabled,
                Name = src.Name,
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
                Count = newCount,
                CooldownDays = src.CooldownDays,
                MaxPerLeadPerson = src.MaxPerLeadPerson,
                SelectionMode = src.SelectionMode,
                MovieRatioPercent = src.MovieRatioPercent,
                DiversityStrength = src.DiversityStrength,
                ExplorationPercent = src.ExplorationPercent,
                UseLlm = src.UseLlm,
                CuratorPrompt = src.CuratorPrompt,
                EnableRichDimensions = src.EnableRichDimensions,
                AllowNostalgiaRewatch = src.AllowNostalgiaRewatch,
                DedupByWork = src.DedupByWork,
                PreferChineseAudio = src.PreferChineseAudio,
            };
        }

        internal static RuleHistory RebuildHistoryForFinalSelection(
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
                ConfigFingerprint = fingerprint,
                TodayItemIds = finalSelected?.Select(x => x.InternalId).ToList() ?? new List<long>(),
                RecentKeys = recent,
            };
        }
    }
}
