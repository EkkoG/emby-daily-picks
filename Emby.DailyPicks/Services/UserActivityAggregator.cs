using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Emby.DailyPicks.Configuration;
using Emby.DailyPicks.Engine;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Activity;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Serialization;

namespace Emby.DailyPicks.Services
{
    /// <summary>
    /// Aggregates per-user viewing interactions from Emby UserData, Episode progress,
    /// ActivityLog real playback logs, optional Douban history/wishlist, and active-day impression records.
    /// </summary>
    internal sealed class UserActivityAggregator
    {
        private static readonly Regex WsCollapseRe = new Regex(@"\s+", RegexOptions.Compiled);
        private static readonly Regex TitleNoiseRe = new Regex(@"[\s\p{P}\p{S}]+", RegexOptions.Compiled);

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

        private readonly ILibraryManager _libraryManager;
        private readonly IUserManager _userManager;
        private readonly IUserDataManager _userDataManager;
        private readonly IJsonSerializer _jsonSerializer;
        private readonly ILogger _logger;
        private readonly IActivityManager _activityManager;
        private readonly CandidateCatalogLoader _catalogLoader;

        public UserActivityAggregator(
            ILibraryManager libraryManager,
            IUserManager userManager,
            IUserDataManager userDataManager,
            IJsonSerializer jsonSerializer,
            ILogger logger,
            IActivityManager activityManager,
            CandidateCatalogLoader catalogLoader)
        {
            _libraryManager = libraryManager;
            _userManager = userManager;
            _userDataManager = userDataManager;
            _jsonSerializer = jsonSerializer;
            _logger = logger;
            _activityManager = activityManager;
            _catalogLoader = catalogLoader;
        }

        public static string NormalizeUserId(string userId)
        {
            if (string.IsNullOrWhiteSpace(userId)) return string.Empty;
            return userId.Trim().Replace("-", string.Empty).ToLowerInvariant();
        }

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

        public User ResolveUser(string userId)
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

        public (List<UserInteraction> Interactions, List<CandidateItem> ProfileContext, Dictionary<string, Dictionary<long, (int PlayedCount, string Note)>> SeriesCatchupByUser) LoadSmartInteractions(
            PickRule rule,
            List<CandidateItem> eligibleCandidates,
            DateTime todayLocal,
            DateTime nowUtc,
            BatchRunCache batchCache)
        {
            var interactions = new List<UserInteraction>();
            var seriesCatchupByUser = new Dictionary<string, Dictionary<long, (int PlayedCount, string Note)>>(StringComparer.OrdinalIgnoreCase);
            var contextById = new Dictionary<long, CandidateItem>(eligibleCandidates.Count);
            foreach (var c in eligibleCandidates) contextById[c.InternalId] = c;

            var users = batchCache?.AllUsers ?? (_userManager.GetUserList(new UserQuery()) ?? Array.Empty<User>());
            if (batchCache != null && batchCache.AllUsers == null) batchCache.AllUsers = users;

            var playbackIndex = LoadRecentRealPlaybackIndex(users, nowUtc, batchCache);
            var includeTypes = _catalogLoader.GetIncludeTypesForRule(rule);
            var includesSeries = includeTypes.Any(t => string.Equals(t, "Series", StringComparison.OrdinalIgnoreCase)) &&
                                 eligibleCandidates.Any(c => string.Equals(c.MediaType, "Series", StringComparison.OrdinalIgnoreCase));
            var parentIds = _catalogLoader.ParseLibraryIds(rule.LibraryIds);
            var abandonedCutoffUtc = nowUtc.AddDays(-30);
            var latestEpisodeCreatedCache = new Dictionary<long, DateTime?>();
            var totalEpCountCache = batchCache?.SeriesEpisodeCountById ?? new Dictionary<long, int>();
            var shouldScanEpisodes = rule.EnableRichDimensions && includesSeries;

            foreach (var u in users)
            {
                if (u == null) continue;
                var uidStr = NormalizeUserId(u.Id.ToString("N"));
                var seenForUser = new HashSet<long>();
                var playedSeriesIds = new HashSet<long>();
                var multiEpSeriesForUser = new HashSet<long>();

                Dictionary<long, (int Count, DateTime? FirstPlayedUtc, DateTime? LastPlayedUtc)> epProgressBySeries = null;
                if (shouldScanEpisodes)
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
                            contextById[it.InternalId] = _catalogLoader.BuildCandidateItem(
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

        public async Task<HashSet<string>> ApplyDoubanSignalsAsync(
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
                        var coversFullWork = true;
                        if (string.Equals(rec.CandidateMediaType, "Series", StringComparison.OrdinalIgnoreCase))
                        {
                            var localMaxSeason = GetSeriesMaxSeasonNumber(rec.CandidateInternalId, maxSeasonCache);
                            var doubanMaxSeason = maxDoubanSeasonBySeries.TryGetValue(rec.CandidateInternalId, out var dm) ? dm : 1;
                            coversFullWork = localMaxSeason <= 1 || doubanMaxSeason >= localMaxSeason;
                        }

                        if (interactionIndex.TryGetValue(key, out var existing))
                        {
                            if (existing.ExternalRating == 0 && it.Rating > 0) existing.ExternalRating = it.Rating;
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

        public static void PopulateGlobalPlayCounts(List<CandidateItem> candidates, List<UserInteraction> interactions)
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

        public static List<CandidateItem> ExtractTasteSeeds(
            string targetUserId,
            List<CandidateItem> profileContext,
            List<UserInteraction> interactions)
        {
            if (profileContext == null || interactions == null || interactions.Count == 0)
            {
                return new List<CandidateItem>();
            }

            var byId = PerUserCurator.BuildSafeDict(profileContext);
            var normProfile = NormalizeUserId(targetUserId);
            var singleUser = !string.IsNullOrEmpty(normProfile);
            var itemWeight = new Dictionary<long, double>();

            foreach (var x in interactions)
            {
                if (x == null || !byId.ContainsKey(x.ItemInternalId)) continue;
                if (x.ExternalRating >= 1 && x.ExternalRating <= 2 && !x.IsFavorite) continue;
                var xUid = NormalizeUserId(x.UserId);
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

        public static List<CandidateItem> ExtractRecentFinished(
            string targetUserId,
            List<CandidateItem> profileContext,
            List<UserInteraction> interactions,
            DateTime nowUtc)
        {
            if (profileContext == null || interactions == null || interactions.Count == 0)
            {
                return new List<CandidateItem>();
            }

            var byId = PerUserCurator.BuildSafeDict(profileContext);
            var normProfile = NormalizeUserId(targetUserId);
            var filterUsers = !string.IsNullOrEmpty(normProfile);
            var cutoff = nowUtc.AddDays(-14);

            return interactions
                .Where(x => x != null
                            && x.Played
                            && !x.IsManualMarked
                            && !(x.ExternalRating >= 1 && x.ExternalRating <= 2 && !x.IsFavorite)
                            && x.LastPlayedDateUtc.HasValue
                            && x.LastPlayedDateUtc.Value >= cutoff
                            && byId.ContainsKey(x.ItemInternalId)
                            && (!filterUsers || string.Equals(NormalizeUserId(x.UserId), normProfile, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(x => x.LastPlayedDateUtc.Value)
                .Select(x => x.ItemInternalId)
                .Distinct()
                .Take(4)
                .Select(id => byId[id])
                .ToList();
        }

        public static List<ExternalUserProfileData> ResolveScopedExternalProfiles(
            ExternalContextInfo externalContext,
            IReadOnlyCollection<string> scopedUserIds)
        {
            var list = new List<ExternalUserProfileData>();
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

            var candById = PerUserCurator.BuildSafeDict(candidates);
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
    }
}
