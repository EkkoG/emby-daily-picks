using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Emby.DailyPicks.Configuration;
using Emby.DailyPicks.Services;

namespace Emby.DailyPicks.Engine
{
    public class UserInteraction
    {
        public string UserId { get; set; } = string.Empty;
        public long ItemInternalId { get; set; }
        public bool IsFavorite { get; set; }
        public bool Played { get; set; }
        public int PlayCount { get; set; }
        public bool IsAbandoned { get; set; }
        public bool IsManualMarked { get; set; }
        public bool IsExternalWatched { get; set; }
        public int ExternalRating { get; set; } // 0 = none, 1..5 stars (e.g. Douban)
        public double BingeSpeedMultiplier { get; set; } = 1.0;
        public DateTime? LastPlayedDateUtc { get; set; }
    }

    /// <summary>
    /// v6.0 Four-Family Soft-Saturated Recommendation Engine for Emby:
    /// - Family 1 (Affinity): P5-P95 normalized TF-IDF Taste, de-biased multi-user Item-Item CF,
    ///   optional /v1/embeddings &amp; CuratorPrompt semantic similarity, Taste Twin, Couple/Family Golden Overlap,
    ///   and Bayesian-shrunk n/(n+3) abandoned negative feedback.
    /// - Family 2 (Continuity, soft-capped [-0.55, +0.28]): FranchiseOrder continuity &amp; spoiler guard,
    ///   Series Finale Push (75%-95%), Series Catch-up, Completionist Milestone, Filmography Gap,
    ///   Post-Binge Bridge, Prior-Year Seasonal Memory, Upgrade/Nostalgia Rewatch, External Watchlist Ready.
    /// - Family 3 (Context, soft-capped [-0.08, +0.22]): Theatrical Now-Playing/Upcoming Prequel Link,
    ///   TMDB Trending, Open-Meteo Weather, Gregorian+Chinese Lunar Holidays, Festival Season, Prestige Awards,
    ///   Anniversaries, Cast Birthdays, Personal Watch-Time Fingerprint, Completed Miniseries, Server Buzz,
    ///   Chinese Subtitle Readiness.
    /// - Family 4 (Discovery Slots): Anti-Bubble Wildcard, Binge-Fatigue Palette Cleanser, Weekday <=95m Budget,
    ///   Bridge Film (>=2 favorite creators), Critic/Audience Divergence, IMDb Certified Hidden Gem, Dusty/Cult Gems.
    /// - O(N*K*d) Incremental MMR Diversity Reranking + LibraryArchetype adaptation + exact Movie/Series ratio.
    /// </summary>
    public static class SmartRecommender
    {
        private static readonly HashSet<string> DarkHeavyGenres = new HashSet<string>(
            new[] { "恐怖", "惊悚", "犯罪", "战争", "悬疑", "灾难", "Horror", "Thriller", "Crime", "War", "Mystery" },
            StringComparer.OrdinalIgnoreCase);

        private static readonly HashSet<string> LightUpbeatGenres = new HashSet<string>(
            new[] { "喜剧", "动画", "音乐", "家庭", "爱情", "Comedy", "Animation", "Music", "Family", "Romance" },
            StringComparer.OrdinalIgnoreCase);

        public static TfIdfCorpus BuildSharedCorpus(IEnumerable<CandidateItem> items, bool includeRegion)
        {
            var byId = new Dictionary<long, CandidateItem>();
            if (items != null)
            {
                foreach (var it in items)
                {
                    if (it != null && it.InternalId > 0) byId[it.InternalId] = it;
                }
            }

            return new TfIdfCorpus
            {
                Vectors = BuildTfIdfVectors(byId, includeRegion),
            };
        }

        public static string ResolveArchetype(PickRule rule, IReadOnlyList<CandidateItem> pool)
        {
            var explicitType = (rule?.LibraryArchetype ?? "Auto").Trim();
            if (!string.IsNullOrEmpty(explicitType) && !string.Equals(explicitType, "Auto", StringComparison.OrdinalIgnoreCase))
            {
                return explicitType;
            }

            if (pool == null || pool.Count == 0) return "Cinema";

            var step = Math.Max(1, pool.Count / 250);
            var sampled = 0;
            var codeCount = 0;
            var animeCount = 0;
            var docCount = 0;
            var highSpecCount = 0;

            for (var i = 0; i < pool.Count && sampled < 250; i += step)
            {
                var c = pool[i];
                if (c == null) continue;
                sampled++;
                if ((!string.IsNullOrEmpty(c.DedupKey) &&
                     (c.DedupKey.IndexOf(":CODE:", StringComparison.OrdinalIgnoreCase) >= 0 ||
                      c.DedupKey.IndexOf(":MetaTube:", StringComparison.OrdinalIgnoreCase) >= 0)) ||
                    (c.Tags != null && c.Tags.Any(t => !string.IsNullOrWhiteSpace(t) &&
                        (t.IndexOf("LTX", StringComparison.OrdinalIgnoreCase) >= 0 || t.Contains("无码")))))
                {
                    codeCount++;
                }

                if (c.Genres != null)
                {
                    if (c.Genres.Any(g => !string.IsNullOrWhiteSpace(g) &&
                        (g.IndexOf("动画", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         g.IndexOf("Animation", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         g.IndexOf("Anime", StringComparison.OrdinalIgnoreCase) >= 0)))
                    {
                        animeCount++;
                    }

                    if (c.Genres.Any(g => !string.IsNullOrWhiteSpace(g) &&
                        (g.IndexOf("纪录", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         g.IndexOf("Documentary", StringComparison.OrdinalIgnoreCase) >= 0)))
                    {
                        docCount++;
                    }
                }

                if (c.QualitySpecScore >= 0.65) highSpecCount++;
            }

            if (sampled == 0) return "Cinema";
            if ((double)codeCount / sampled >= 0.25) return "AdultCollector";
            if ((double)animeCount / sampled >= 0.45) return "Anime";
            if ((double)docCount / sampled >= 0.45) return "Documentary";
            if ((double)highSpecCount / sampled >= 0.60) return "4KShowcase";
            return "Cinema";
        }

        public static List<CandidateItem> SelectSmartTaste(
            PickRule rule,
            IReadOnlyList<CandidateItem> activePool,
            IReadOnlyList<CandidateItem> profileContextItems,
            IReadOnlyList<UserInteraction> interactions,
            HashSet<string> boostTags,
            int targetCount,
            int maxPerLead,
            DateTime nowUtc,
            Random rng,
            ExternalContextInfo externalContext = null,
            DateTime? todayLocalOverride = null,
            TfIdfCorpus sharedCorpus = null)
        {
            if (activePool == null || activePool.Count == 0 || targetCount <= 0)
            {
                return new List<CandidateItem>();
            }

            var rich = rule.EnableRichDimensions;
            var todayLocal = (todayLocalOverride ?? nowUtc.ToLocalTime()).Date;
            var archetype = ResolveArchetype(rule, activePool);
            var isAdult = string.Equals(archetype, "AdultCollector", StringComparison.OrdinalIgnoreCase);
            var is4KShowcase = string.Equals(archetype, "4KShowcase", StringComparison.OrdinalIgnoreCase);
            var cal = rich ? CalendarContext.Build(todayLocal) : null;

            // Clone activePool items so scoring NEVER mutates caller's shared CandidateItem instances!
            var workingPool = new List<CandidateItem>(activePool.Count);
            var activePoolIds = new HashSet<long>();
            foreach (var src in activePool)
            {
                if (src == null || src.InternalId <= 0) continue;
                workingPool.Add(src.ShallowCloneForScoring());
                activePoolIds.Add(src.InternalId);
            }

            if (workingPool.Count == 0) return new List<CandidateItem>();

            // 1. Build or reuse unified item dictionary & TF-IDF vectors
            var allItemsById = new Dictionary<long, CandidateItem>();
            if (profileContextItems != null)
            {
                foreach (var it in profileContextItems)
                {
                    if (it != null && it.InternalId > 0) allItemsById[it.InternalId] = it;
                }
            }

            foreach (var it in workingPool)
            {
                allItemsById[it.InternalId] = it;
            }

            Dictionary<long, Dictionary<string, double>> vectors;
            if (sharedCorpus?.Vectors != null && allItemsById.Keys.All(id => sharedCorpus.Vectors.ContainsKey(id)))
            {
                vectors = sharedCorpus.Vectors;
            }
            else
            {
                vectors = BuildTfIdfVectors(allItemsById, includeRegion: rich && !isAdult);
            }

            // 2. Normalize user IDs & partition interactions
            var targetSingleUid = NormalizeUserId(rule.ProfileUserId);
            var coupleUids = SelectionEngine.ParseCsvSet(rule.CoupleUserIds)
                .Select(NormalizeUserId)
                .Where(u => !string.IsNullOrEmpty(u))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var isCoupleMode = coupleUids.Count >= 2;
            var isSingleUser = !isCoupleMode && !string.IsNullOrEmpty(targetSingleUid);
            var targetUids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (isCoupleMode)
            {
                foreach (var cu in coupleUids) targetUids.Add(cu);
            }
            else if (isSingleUser)
            {
                targetUids.Add(targetSingleUid);
            }

            var allInteractions = (interactions ?? Array.Empty<UserInteraction>())
                .Where(x => x != null && x.ItemInternalId > 0 && !string.IsNullOrWhiteSpace(x.UserId))
                .Select(x => new UserInteraction
                {
                    UserId = NormalizeUserId(x.UserId),
                    ItemInternalId = x.ItemInternalId,
                    IsFavorite = x.IsFavorite,
                    Played = x.Played,
                    PlayCount = x.PlayCount,
                    IsAbandoned = x.IsAbandoned,
                    IsManualMarked = x.IsManualMarked,
                    IsExternalWatched = x.IsExternalWatched,
                    ExternalRating = x.ExternalRating,
                    BingeSpeedMultiplier = x.BingeSpeedMultiplier > 0 ? x.BingeSpeedMultiplier : 1.0,
                    LastPlayedDateUtc = x.LastPlayedDateUtc,
                })
                .ToList();

            var positiveInteractions = allInteractions
                .Where(x => (x.IsFavorite || x.Played || x.PlayCount > 0 || x.IsExternalWatched || x.ExternalRating >= 4)
                            && !(x.ExternalRating >= 1 && x.ExternalRating <= 2 && !x.IsFavorite))
                .ToList();

            var abandonedInteractions = rich
                ? allInteractions.Where(x =>
                    (x.IsAbandoned && !x.IsFavorite && !x.Played) ||
                    (x.ExternalRating >= 1 && x.ExternalRating <= 2 && !x.IsFavorite)).ToList()
                : new List<UserInteraction>();

            var targetInteractions = targetUids.Count > 0
                ? positiveInteractions.Where(x => targetUids.Contains(x.UserId)).ToList()
                : positiveInteractions;

            var targetAllUserInteractions = targetUids.Count > 0
                ? allInteractions.Where(x => targetUids.Contains(x.UserId)).ToList()
                : allInteractions;

            var targetPlayedIds = new HashSet<long>(
                targetAllUserInteractions
                    .Where(x => x.Played || x.PlayCount > 0 || x.IsExternalWatched)
                    .Select(x => x.ItemInternalId));

            // In Couple Mode, exclude items already played by ANY member BEFORE CF & P5-P95/quantile stats!
            if (isCoupleMode && targetPlayedIds.Count > 0)
            {
                workingPool = workingPool
                    .Where(it => !targetPlayedIds.Contains(it.InternalId) || it.IsNostalgiaRewatch || it.IsUpgradeRewatch)
                    .ToList();
                if (workingPool.Count == 0) return new List<CandidateItem>();
                activePoolIds = new HashSet<long>(workingPool.Select(it => it.InternalId));
            }

            // 3. Profiles (Taste + Off-Library External Profile, Couple Overlap, Negative with Bayesian shrinkage, Post-Binge, Seasonal Memory, Embeddings)
            var profileVec = BuildUserTasteProfile(positiveInteractions, vectors, isCoupleMode ? string.Empty : targetSingleUid, nowUtc);
            if (!isCoupleMode && externalContext?.ExternalUserProfiles != null && externalContext.ExternalUserProfiles.Count > 0)
            {
                profileVec = BlendExternalPositiveProfiles(profileVec, targetInteractions.Count, externalContext.ExternalUserProfiles, targetUids);
            }
            var hasTasteProfile = profileVec.Count > 0;

            var coupleProfiles = new List<Dictionary<string, double>>();
            if (isCoupleMode)
            {
                foreach (var cuid in coupleUids)
                {
                    var cv = BuildUserTasteProfile(positiveInteractions, vectors, cuid, nowUtc);
                    if (externalContext?.ExternalUserProfiles != null &&
                        externalContext.ExternalUserProfiles.TryGetValue(cuid, out var extC))
                    {
                        var localCnt = positiveInteractions.Count(x => string.Equals(x.UserId, cuid, StringComparison.OrdinalIgnoreCase));
                        cv = BlendSingleExternalProfile(cv, localCnt, extC.PositiveFeatures, extC.PositiveSampleCount);
                    }
                    if (cv.Count > 0) coupleProfiles.Add(cv);
                }

                if (coupleProfiles.Count == 1)
                {
                    profileVec = coupleProfiles[0];
                    hasTasteProfile = true;
                }
            }

            var (negProfileVec, negSampleCount) = rich
                ? BuildNegativeProfile(abandonedInteractions, vectors, isCoupleMode ? null : targetSingleUid, coupleUids)
                : (EmptyVec, 0);
            if (rich && externalContext?.ExternalUserProfiles != null && externalContext.ExternalUserProfiles.Count > 0)
            {
                (negProfileVec, negSampleCount) = BlendExternalNegativeProfiles(
                    negProfileVec, negSampleCount, externalContext.ExternalUserProfiles, targetUids);
            }
            var negShrinkFactor = negSampleCount > 0 ? (0.65 + 0.35 * (negSampleCount / (negSampleCount + 2.0))) : 0.0;

            var recentFinishedVec = rich
                ? BuildRecentFinishedProfile(positiveInteractions, vectors, targetUids, nowUtc)
                : EmptyVec;
            var hasRecentFinished = recentFinishedVec.Count > 0;

            var seasonalMemoryVec = rich
                ? BuildSeasonalMemoryProfile(positiveInteractions, vectors, targetUids, todayLocal)
                : EmptyVec;
            var hasSeasonalMemory = seasonalMemoryVec.Count > 0;

            // Optional embedding taste centroid from user's positive items
            float[] embeddingTasteCentroid = null;
            if (externalContext?.ItemEmbeddings != null && externalContext.ItemEmbeddings.Count > 0 && targetInteractions.Count > 0)
            {
                embeddingTasteCentroid = BuildEmbeddingCentroid(targetInteractions, externalContext.ItemEmbeddings, nowUtc, normalizePerUser: !isSingleUser);
            }

            // 4. Multi-user CF (de-biased: excludes self/couple co-occurrence & normalizes strictly over activePool!)
            var cfScores = ComputeCollaborativeScores(positiveInteractions, targetUids, activePoolIds, nowUtc);
            var hasCf = cfScores.Count > 0;

            // Taste Twin (User-User cosine peer discovery in single-user mode)
            var tasteTwinItems = (rich && isSingleUser)
                ? ComputeTasteTwinRecommendations(positiveInteractions, targetSingleUid)
                : new Dictionary<long, string>();

            // 5. Contextual structures (Franchise, Filmography/Completionist, Bridge creators, Binge-Fatigue, Personal Runtime Fingerprint, Taxonomy)
            var franchiseNextIds = new HashSet<long>();
            var franchiseSpoilerIds = new HashSet<long>();
            var filmographyGapCreators = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var completionistMilestones = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var favoriteCreators = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenGenres = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenRegions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenDecades = new HashSet<int>();
            var needPaletteCleanser = false;
            int? personalPreferredRuntime = null;

            if (rich)
            {
                if (!isAdult)
                {
                    var franchisePlayed = targetPlayedIds;
                    if (isCoupleMode)
                    {
                        // In Couple Mode, only advance franchise continuity when ALL couple members have finished the previous part (including external watches)
                        franchisePlayed = ComputeCoupleIntersectionPlayedIds(targetAllUserInteractions, coupleUids);
                    }

                    ComputeFranchiseContinuity(allItemsById.Values, franchisePlayed, isSingleUser || isCoupleMode, franchiseNextIds, franchiseSpoilerIds);
                }

                ComputeCreatorAffinityAndMilestones(
                    targetInteractions, allItemsById, isSingleUser,
                    filmographyGapCreators, completionistMilestones, favoriteCreators);
                CollectSeenTaxonomy(targetInteractions, allItemsById, seenGenres, seenRegions, seenDecades);
                needPaletteCleanser = DetectBingeFatigue(targetInteractions, allItemsById, nowUtc);
                personalPreferredRuntime = ComputePersonalTimeRuntimePreference(targetInteractions, allItemsById, cal?.PreferLongRuntime ?? false);
            }

            // 6. Global & peer social stats (strictly computed fresh from interactions — zero stale bleed!)
            var globalPlayUsers = new Dictionary<long, HashSet<string>>();
            var globalFavUsers = new Dictionary<long, HashSet<string>>();
            var recentPeerUsers = new Dictionary<long, HashSet<string>>();
            var recentPeerFavUsers = new Dictionary<long, HashSet<string>>();
            var buzzCutoff = nowUtc.AddDays(-14);

            // Defense in depth: treat IsExternalWatched as external-only when the user has NOT actually played the item in Emby
            static bool IsExternalOnly(UserInteraction x) => x.IsExternalWatched && !x.Played && x.PlayCount == 0;

            foreach (var x in positiveInteractions)
            {
                if (x.Played || x.PlayCount > 0 || x.IsFavorite)
                {
                    if (!globalPlayUsers.TryGetValue(x.ItemInternalId, out var ps))
                    {
                        ps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        globalPlayUsers[x.ItemInternalId] = ps;
                    }

                    ps.Add(x.UserId);
                }

                if (x.IsFavorite)
                {
                    if (!globalFavUsers.TryGetValue(x.ItemInternalId, out var fs))
                    {
                        fs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        globalFavUsers[x.ItemInternalId] = fs;
                    }

                    fs.Add(x.UserId);
                }

                if (rich && !x.IsManualMarked && !IsExternalOnly(x) && x.LastPlayedDateUtc.HasValue && x.LastPlayedDateUtc.Value >= buzzCutoff && x.LastPlayedDateUtc.Value <= nowUtc.AddDays(1))
                {
                    if (targetUids.Count == 0 || !targetUids.Contains(x.UserId))
                    {
                        if (!recentPeerUsers.TryGetValue(x.ItemInternalId, out var rs))
                        {
                            rs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            recentPeerUsers[x.ItemInternalId] = rs;
                        }

                        rs.Add(x.UserId);

                        if (x.IsFavorite)
                        {
                            if (!recentPeerFavUsers.TryGetValue(x.ItemInternalId, out var rfs))
                            {
                                rfs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                recentPeerFavUsers[x.ItemInternalId] = rfs;
                            }

                            rfs.Add(x.UserId);
                        }
                    }
                }
            }

            // Peer Douban High-Star Endorsement (other mapped users gave 4-5★ and zero 1-2★ from anyone including self!)
            var peerDoubanHighUsers = new Dictionary<long, Dictionary<string, int>>();
            var peerDoubanLowItems = new HashSet<long>();
            if (rich)
            {
                foreach (var x in allInteractions)
                {
                    if (x == null || x.ItemInternalId <= 0 || x.ExternalRating <= 0) continue;
                    if (x.ExternalRating <= 2)
                    {
                        peerDoubanLowItems.Add(x.ItemInternalId);
                        continue;
                    }

                    if (targetUids.Count > 0 && targetUids.Contains(x.UserId)) continue;
                    if (x.ExternalRating >= 4)
                    {
                        if (!peerDoubanHighUsers.TryGetValue(x.ItemInternalId, out var uMap))
                        {
                            uMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                            peerDoubanHighUsers[x.ItemInternalId] = uMap;
                        }

                        var uidKey = string.IsNullOrWhiteSpace(x.UserId) ? "_anon" : x.UserId;
                        if (!uMap.TryGetValue(uidKey, out var prevStar) || x.ExternalRating > prevStar)
                        {
                            uMap[uidKey] = x.ExternalRating;
                        }
                    }
                }
            }

            // Personal Douban/External wishlist items scoped strictly to target user(s)
            var personalWishIds = new HashSet<long>();
            if (externalContext?.UserWishItemIds != null && externalContext.UserWishItemIds.Count > 0 && targetUids.Count > 0)
            {
                foreach (var tuid in targetUids)
                {
                    if (externalContext.UserWishItemIds.TryGetValue(tuid, out var wset) && wset != null)
                    {
                        foreach (var wid in wset) personalWishIds.Add(wid);
                    }
                }
            }

            // Couple mode mature-rating tolerance check (avoid awkward R/NC-17 picks unless couple regularly watches them)
            var coupleAvoidMature = false;
            if (isCoupleMode && !isAdult && targetInteractions.Count >= 6)
            {
                var ratedCount = 0;
                var matureCount = 0;
                foreach (var x in targetInteractions)
                {
                    if (allItemsById.TryGetValue(x.ItemInternalId, out var cit) && !string.IsNullOrWhiteSpace(cit.OfficialRating))
                    {
                        ratedCount++;
                        if (cit.IsMatureRating) matureCount++;
                    }
                }

                if (ratedCount >= 4 && ((double)matureCount / ratedCount) < 0.15)
                {
                    coupleAvoidMature = true;
                }
            }

            var activeImpressions = externalContext?.ActiveImpressionCounts;

            // 7. Pre-compute Bayesian effective ratings & robust P5-P95 affinity scale
            var hasInteractions = allInteractions.Count > 0;
            var rawRatingValues = workingPool.Where(c => c.CommunityRating.HasValue).Select(c => c.CommunityRating.Value).ToList();
            var meanRating = rawRatingValues.Count > 0 ? rawRatingValues.Average() : 7.5;

            var effRatings = new double[workingPool.Count];
            var rawTasteArr = new double[workingPool.Count];
            for (var i = 0; i < workingPool.Count; i++)
            {
                var it = workingPool[i];
                if (hasInteractions)
                {
                    it.GlobalPlayUsers = globalPlayUsers.TryGetValue(it.InternalId, out var psp) ? psp.Count : it.GlobalPlayUsers;
                    it.GlobalFavoriteUsers = globalFavUsers.TryGetValue(it.InternalId, out var fsp) ? fsp.Count : 0;
                    it.RecentPeerPlayUsers = recentPeerUsers.TryGetValue(it.InternalId, out var rsp) ? rsp.Count : 0;
                }

                var eff = ComputeBayesianRating(it, meanRating, out var isLowVoteOutlier);
                it.EffectiveRating = eff;
                it.IsLowVoteOutlier = isLowVoteOutlier;
                effRatings[i] = eff;

                vectors.TryGetValue(it.InternalId, out var vec);
                if (isCoupleMode && coupleProfiles.Count >= 2 && vec != null)
                {
                    // Nash social welfare: geometric mean across all couple/family members
                    var prod = 1.0;
                    foreach (var cp in coupleProfiles)
                    {
                        prod *= Math.Max(0.01, Dot(vec, cp));
                    }

                    rawTasteArr[i] = Math.Pow(prod, 1.0 / coupleProfiles.Count);
                }
                else
                {
                    rawTasteArr[i] = (hasTasteProfile && vec != null) ? Dot(vec, profileVec) : 0.0;
                }
            }

            var sortedEff = effRatings.OrderBy(v => v).ToList();
            var minR = sortedEff.Count > 0 ? sortedEff[0] : 5.0;
            var maxR = sortedEff.Count > 0 ? Math.Max(sortedEff[sortedEff.Count - 1], minR + 0.5) : 10.0;
            var topFivePctRating = sortedEff.Count >= 10
                ? Math.Max(8.0, sortedEff[Math.Min(sortedEff.Count - 1, (int)(sortedEff.Count * 0.92))])
                : (sortedEff.Count > 0 ? Math.Max(8.0, sortedEff[sortedEff.Count - 1] - 0.1) : 8.5);

            // P5-P95 robust normalization for rawTaste so taste & MMR stay well-calibrated across all library sizes
            var (tasteP5, tasteP95) = ComputeQuantiles(rawTasteArr, 0.05, 0.95);
            var tasteSpan = Math.Max(0.12, tasteP95 - tasteP5);

            var dustyCutoff = nowUtc.AddDays(-120);
            var weather = externalContext?.Weather;
            var tmdbTrending = externalContext?.TmdbTrendingKeys;
            var theatrical = externalContext?.Theatrical;
            var watchlist = externalContext?.Watchlist;
            var hasHistoryForWildcard = seenGenres.Count >= 2;

            // 8. Score every candidate across the 4 Orthogonal Signal Families
            var scored = new List<ScoredCandidate>(workingPool.Count);
            for (var i = 0; i < workingPool.Count; i++)
            {
                var item = workingPool[i];
                vectors.TryGetValue(item.InternalId, out var vec);
                var rawTaste = rawTasteArr[i];
                var normTaste = (hasTasteProfile || coupleProfiles.Count >= 2)
                    ? Clamp01((rawTaste - tasteP5) / tasteSpan)
                    : 0.0;

                var negSim = (negShrinkFactor > 0 && vec != null) ? Dot(vec, negProfileVec) : 0.0;
                var postBingeSim = (hasRecentFinished && vec != null) ? Dot(vec, recentFinishedVec) : 0.0;
                var seasonalSim = (hasSeasonalMemory && vec != null) ? Dot(vec, seasonalMemoryVec) : 0.0;
                var cf = cfScores.TryGetValue(item.InternalId, out var cfs) ? cfs : 0.0;

                // Optional /v1/embeddings semantic similarity (plot vibe + CuratorPrompt full-library recall!)
                var peerSemanticBonus = 0.0;
                var promptSemanticBonus = 0.0;
                if (externalContext?.ItemEmbeddings != null &&
                    externalContext.ItemEmbeddings.TryGetValue(item.InternalId, out var embVec) &&
                    embVec != null)
                {
                    if (embeddingTasteCentroid != null)
                    {
                        var semTaste = Math.Max(0.0, EmbeddingStore.CosineDot(embVec, embeddingTasteCentroid));
                        peerSemanticBonus += semTaste * 0.14;
                    }

                    if (externalContext.CuratorPromptEmbedding != null)
                    {
                        var promptSim = Math.Max(0.0, EmbeddingStore.CosineDot(embVec, externalContext.CuratorPromptEmbedding));
                        if (promptSim >= 0.32)
                        {
                            var pb = Math.Min(0.22, (promptSim - 0.25) * 0.45);
                            promptSemanticBonus = pb;
                            item.SignalHits.Add(new SignalHit { Code = "prompt_semantic", Family = SignalFamily.Affinity, Delta = pb, Label = "高度契合策展主题语义" });
                        }
                    }
                }

                // Taste Twin boost (capped separately from CuratorPrompt semantic recall!)
                if (tasteTwinItems.TryGetValue(item.InternalId, out var twinNote))
                {
                    peerSemanticBonus += 0.16;
                    item.SignalHits.Add(new SignalHit { Code = "taste_twin", Family = SignalFamily.Affinity, Delta = 0.16, Label = twinNote });
                }

                var plays = item.GlobalPlayUsers;
                var favs = item.GlobalFavoriteUsers;
                var peerBuzz = item.RecentPeerPlayUsers;
                var effRating = effRatings[i];
                var normRating = Clamp01((effRating - minR) / (maxR - minR));

                var boostBonus = 0.0;
                if (boostTags != null && boostTags.Count > 0 && item.Tags != null)
                {
                    var hits = item.Tags.Count(t => !string.IsNullOrWhiteSpace(t) && boostTags.Contains(t.Trim()));
                    if (hits > 0) boostBonus = Math.Min(0.22 + (hits - 1) * 0.06, 0.32);
                }

                var avWeight = is4KShowcase ? 0.18 : 0.09;
                var avSpecBonus = rich ? Math.Min(avWeight, Math.Max(0.0, item.QualitySpecScore) * avWeight) : 0.0;
                var quality = Clamp01(normRating * 0.80 + boostBonus + avSpecBonus + (item.OverviewLength >= 30 ? 0.04 : 0.0));

                // Emby-native backlog rescue curve:
                // avoids duplicating Emby's own home "Latest" 0-7d shelf and peaks on 14-120d forgotten backlog,
                // while trusting items tagged with DiscoveryBoostTag (e.g. "智能淘片") whose TTL is managed by the tagger
                // (so multi-season next-season series and old-mtime PT files are never silently dropped).
                var discoveryBoostTag = externalContext?.DiscoveryBoostTag;
                var hasAutoDiscoveryTag = TryExtractDiscoveryBoost(item, discoveryBoostTag, out var autoDiscoveryReason);
                var freshness = ComputeEmbyBacklogFreshness(item, nowUtc, discoveryBoostTag);

                // Orthogonal signal accumulators
                double contPos = 0.0, contNeg = 0.0;
                double ctxPos = 0.0, ctxNeg = 0.0;
                double discBonus = 0.0;
                if (hasAutoDiscoveryTag && !targetPlayedIds.Contains(item.InternalId))
                {
                    ctxPos += 0.16;
                    discBonus += 0.16;
                    var signalLabel = string.IsNullOrEmpty(autoDiscoveryReason)
                        ? "智能淘片新入库"
                        : $"智能淘片新入库({autoDiscoveryReason})";
                    item.SignalHits.Add(new SignalHit
                    {
                        Code = "auto_discovered",
                        Family = SignalFamily.Discovery,
                        Delta = 0.16,
                        Label = signalLabel,
                    });
                }
                var isPaletteCleanser = false;
                var isRuntimeBudget = false;
                var isDivergenceSlot = false;

                if (rich)
                {
                    // --- FAMILY 2: CONTINUITY (soft-capped [-0.55, +0.28]) ---
                    if (franchiseNextIds.Contains(item.InternalId))
                    {
                        item.IsFranchiseNext = true;
                        contPos += 0.24;
                        item.SignalHits.Add(new SignalHit
                        {
                            Code = "franchise_next",
                            Family = SignalFamily.Continuity,
                            Delta = 0.24,
                            Label = $"系列续集追看({item.FranchiseName}第{item.FranchiseOrder}部)",
                        });
                    }
                    else if (franchiseSpoilerIds.Contains(item.InternalId))
                    {
                        item.IsFranchiseSpoiler = true;
                        contNeg += isSingleUser ? 0.52 : 0.26;
                    }

                    // Finale Push (75%-95% of series watched!) vs regular Series Catch-up
                    if (item.IsSeriesCatchup)
                    {
                        var isFinalePush = item.TotalEpisodeCount >= 4 &&
                                           item.UserPlayedEpisodeCount >= 3 &&
                                           item.UserPlayedEpisodeCount < item.TotalEpisodeCount &&
                                           ((double)item.UserPlayedEpisodeCount / item.TotalEpisodeCount) >= 0.72;
                        var delta = isFinalePush ? 0.24 : 0.16;
                        contPos += delta;
                        var remain = Math.Max(1, item.TotalEpisodeCount - item.UserPlayedEpisodeCount);
                        var lbl = isFinalePush
                            ? $"临门一脚收官(仅剩最后{remain}集)"
                            : (string.IsNullOrEmpty(item.SeriesCatchupNote) ? "高分剧集回血续追" : $"剧集续追({item.SeriesCatchupNote})");
                        item.SignalHits.Add(new SignalHit { Code = isFinalePush ? "finale_push" : "series_catchup", Family = SignalFamily.Continuity, Delta = delta, Label = lbl });
                    }

                    // Completionist Milestone (only 1-2 works left in library!) & Filmography Gap
                    if (!targetPlayedIds.Contains(item.InternalId))
                    {
                        var peopleList = (item.People != null && item.People.Count > 0)
                            ? item.People.Take(5).Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()).ToList()
                            : (!string.IsNullOrWhiteSpace(item.LeadPerson) ? new List<string> { item.LeadPerson.Trim() } : null);

                        if (peopleList != null && peopleList.Count > 0)
                        {
                            var milestoneHit = peopleList.FirstOrDefault(p => completionistMilestones.ContainsKey(p));
                            if (!string.IsNullOrEmpty(milestoneHit))
                            {
                                item.FilmographyGapCreator = milestoneHit;
                                contPos += 0.20;
                                item.SignalHits.Add(new SignalHit
                                {
                                    Code = "completionist_milestone",
                                    Family = SignalFamily.Continuity,
                                    Delta = 0.20,
                                    Label = $"全集收集里程碑({milestoneHit}库内共{completionistMilestones[milestoneHit]}部仅差最后1~2部)",
                                });
                            }
                            else
                            {
                                var gapHit = peopleList.FirstOrDefault(p => filmographyGapCreators.Contains(p));
                                if (!string.IsNullOrEmpty(gapHit))
                                {
                                    item.FilmographyGapCreator = gapHit;
                                    contPos += 0.14;
                                    item.SignalHits.Add(new SignalHit
                                    {
                                        Code = "filmography_gap",
                                        Family = SignalFamily.Continuity,
                                        Delta = 0.14,
                                        Label = $"大师/常追影人补完({gapHit})",
                                    });
                                }
                            }

                            // Bridge Film ("双厨狂喜": unwatched work matching >= 2 distinct favorite creators!)
                            if (favoriteCreators.Count >= 2)
                            {
                                var matchedFavs = peopleList.Where(p => favoriteCreators.Contains(p)).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToList();
                                if (matchedFavs.Count >= 2)
                                {
                                    discBonus += 0.16;
                                    item.SignalHits.Add(new SignalHit
                                    {
                                        Code = "bridge_film",
                                        Family = SignalFamily.Discovery,
                                        Delta = 0.16,
                                        Label = $"双厨狂喜桥接片({matchedFavs[0]}×{matchedFavs[1]})",
                                    });
                                }
                            }
                        }
                    }

                    if (postBingeSim >= 0.25)
                    {
                        item.IsPostBingeMatch = true;
                        var pb = Math.Min(0.14, postBingeSim * 0.24);
                        contPos += pb;
                        item.SignalHits.Add(new SignalHit { Code = "post_binge", Family = SignalFamily.Continuity, Delta = pb, Label = "刚看完接档推荐" });
                    }

                    if (seasonalSim >= 0.22)
                    {
                        item.IsSeasonalMemoryMatch = true;
                        var sm = Math.Min(0.12, seasonalSim * 0.20);
                        contPos += sm;
                        item.SignalHits.Add(new SignalHit { Code = "seasonal_memory", Family = SignalFamily.Continuity, Delta = sm, Label = "去年同月口味记忆" });
                    }

                    if (item.IsUpgradeRewatch)
                    {
                        contPos += 0.18;
                        item.SignalHits.Add(new SignalHit
                        {
                            Code = "upgrade_rewatch",
                            Family = SignalFamily.Continuity,
                            Delta = 0.18,
                            Label = string.IsNullOrEmpty(item.QualityBadge) ? "顶配洗版重温" : $"顶配洗版重温({item.QualityBadge})",
                        });
                    }
                    else if (item.IsNostalgiaRewatch)
                    {
                        contPos += 0.12;
                        item.SignalHits.Add(new SignalHit { Code = "nostalgia_rewatch", Family = SignalFamily.Continuity, Delta = 0.12, Label = "久违重温红心经典" });
                    }

                    // External Watchlist Ready in Local Library (per-user Douban wish OR global RSS watchlist)
                    if (personalWishIds.Contains(item.InternalId) && !targetPlayedIds.Contains(item.InternalId))
                    {
                        contPos += 0.22;
                        item.SignalHits.Add(new SignalHit { Code = "douban_wish_ready", Family = SignalFamily.Continuity, Delta = 0.22, Label = "你的豆瓣想看库内已就绪" });
                    }
                    else if (watchlist != null && MatchesWatchlist(item, watchlist))
                    {
                        contPos += 0.22;
                        item.SignalHits.Add(new SignalHit { Code = "watchlist_ready", Family = SignalFamily.Continuity, Delta = 0.22, Label = "你的外部想看清单库内已就绪" });
                    }

                    // --- FAMILY 3: CONTEXT (soft-capped [-0.08, +0.22]) ---
                    if (!isAdult)
                    {
                        // Holiday & Season mood match
                        if (cal != null && cal.SeasonalMoodKeywords.Count > 0 && MatchesKeywords(item, cal.SeasonalMoodKeywords))
                        {
                            ctxPos += !string.IsNullOrEmpty(cal.HolidayLabel) ? 0.10 : 0.04;
                        }

                        // Festival Season & Offline Prestige Awards Table
                        var awardLabel = CalendarContext.LookupPrestigeAward(item.TmdbKey);
                        if (!string.IsNullOrEmpty(awardLabel))
                        {
                            var awardDelta = (cal != null && !string.IsNullOrEmpty(cal.FestivalLabel)) ? 0.10 : 0.05;
                            ctxPos += awardDelta;
                            item.SignalHits.Add(new SignalHit { Code = "prestige_award", Family = SignalFamily.Context, Delta = awardDelta, Label = awardLabel });
                        }
                        else if (cal != null && !string.IsNullOrEmpty(cal.FestivalLabel))
                        {
                            var reg = !string.IsNullOrWhiteSpace(item.Region) ? item.Region : CalendarContext.NormalizeRegion(item.ProductionLocations);
                            if (!string.IsNullOrEmpty(reg) && cal.FestivalRegions.Contains(reg) &&
                                (MatchesKeywords(item, cal.FestivalGenres) || normRating >= 0.70))
                            {
                                ctxPos += 0.06;
                            }
                        }

                        // Personal watch-time runtime preference OR Weekday/Weekend default pacing
                        if (item.RuntimeMinutes.HasValue && item.RuntimeMinutes.Value > 0)
                        {
                            var rt = item.RuntimeMinutes.Value;
                            if (personalPreferredRuntime.HasValue)
                            {
                                if (Math.Abs(rt - personalPreferredRuntime.Value) <= 22) ctxPos += 0.05;
                            }
                            else if (cal != null)
                            {
                                if (cal.PreferLongRuntime && (rt >= 135 || string.Equals(item.MediaType, "Series", StringComparison.OrdinalIgnoreCase)))
                                    ctxPos += 0.04;
                                else if (!cal.PreferLongRuntime && rt >= 75 && rt <= 125)
                                    ctxPos += 0.04;
                            }

                            // Weekday <=95m light-watch budget candidate
                            if (cal != null && !cal.PreferLongRuntime &&
                                !string.Equals(item.MediaType, "Series", StringComparison.OrdinalIgnoreCase) &&
                                rt >= 65 && rt <= 95 && normRating >= 0.55)
                            {
                                isRuntimeBudget = true;
                            }
                        }

                        // Completed bingeable miniseries (Ended & <= 16 episodes: stronger on weekends for <=10ep, also helpful on weekdays!)
                        if (string.Equals(item.MediaType, "Series", StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(item.SeriesStatus, "Ended", StringComparison.OrdinalIgnoreCase) &&
                            item.TotalEpisodeCount >= 3 && item.TotalEpisodeCount <= 16 &&
                            normRating >= 0.55)
                        {
                            var isWeekendSprint = cal != null && cal.PreferLongRuntime && item.TotalEpisodeCount <= 10;
                            var delta = isWeekendSprint ? 0.09 : 0.05;
                            ctxPos += delta;
                            item.SignalHits.Add(new SignalHit
                            {
                                Code = "completed_miniseries",
                                Family = SignalFamily.Context,
                                Delta = delta,
                                Label = isWeekendSprint
                                    ? $"周末可一气呵成的完结短剧({item.TotalEpisodeCount}集)"
                                    : $"已完结可放心开追的短剧({item.TotalEpisodeCount}集)",
                            });
                        }

                        // Theatrical Now-Playing / Upcoming Prequel Link!
                        if (theatrical != null && TryMatchTheatricalPrequel(item, theatrical, out var theatricalTitle))
                        {
                            ctxPos += 0.18;
                            item.SignalHits.Add(new SignalHit { Code = "theatrical_prequel", Family = SignalFamily.Context, Delta = 0.18, Label = $"院线新片《{theatricalTitle}》热映/将映 · 重温库内前作" });
                        }

                        // TMDB Weekly Trending
                        if (tmdbTrending != null && tmdbTrending.Count > 0 &&
                            !string.IsNullOrEmpty(item.TmdbKey) && tmdbTrending.Contains(item.TmdbKey))
                        {
                            item.IsTmdbTrending = true;
                            ctxPos += 0.16;
                            item.SignalHits.Add(new SignalHit { Code = "tmdb_trending", Family = SignalFamily.Context, Delta = 0.16, Label = "全网TMDB本周热播×库内已有" });
                        }

                        // Weather Mood
                        if (weather != null && weather.MoodKeywords != null && weather.MoodKeywords.Count > 0 &&
                            MatchesKeywords(item, weather.MoodKeywords))
                        {
                            ctxPos += 0.08;
                        }

                        // Anniversary
                        if (string.IsNullOrEmpty(item.AnniversaryNote))
                        {
                            item.AnniversaryNote = CalendarContext.ComputeAnniversaryNote(item.PremiereDateUtc, item.ProductionYear, todayLocal);
                        }

                        if (!string.IsNullOrEmpty(item.AnniversaryNote))
                        {
                            ctxPos += 0.07;
                            item.SignalHits.Add(new SignalHit { Code = "anniversary", Family = SignalFamily.Context, Delta = 0.07, Label = item.AnniversaryNote });
                        }

                        // Weekday episodic/anthology light-watch series boost (sitcoms, anthology, docuseries)
                        if (cal != null && !cal.PreferLongRuntime && item.IsEpisodicSeries && (normRating >= 0.50 || effRating >= 7.5))
                        {
                            ctxPos += 0.06;
                            item.SignalHits.Add(new SignalHit
                            {
                                Code = "episodic_weekday",
                                Family = SignalFamily.Context,
                                Delta = 0.06,
                                Label = "工作日轻松下饭/单元剧",
                            });
                        }

                        // Foreign-language film missing Chinese subtitles -> gentle penalty; bilingual/styled sub -> small bonus
                        if (item.IsForeignLanguage && !item.HasChineseSubtitle)
                        {
                            ctxNeg += 0.08;
                        }
                        else if (item.IsForeignLanguage && item.HasBilingualOrStyledSub)
                        {
                            ctxPos += 0.03;
                            item.SignalHits.Add(new SignalHit { Code = "styled_sub", Family = SignalFamily.Context, Delta = 0.03, Label = "精校/双语特效字幕" });
                        }

                        if (rule.PreferChineseAudio && item.HasChineseAudio)
                        {
                            ctxPos += 0.14;
                            item.SignalHits.Add(new SignalHit { Code = "chinese_audio", Family = SignalFamily.Context, Delta = 0.14, Label = "含国语/粤语配音" });
                        }

                        if (coupleAvoidMature && item.IsMatureRating)
                        {
                            ctxNeg += 0.06;
                        }
                    }

                    // Cast/Director/Actress birthday works for ALL archetypes
                    if (!string.IsNullOrEmpty(item.BirthdayPersonNote))
                    {
                        ctxPos += 0.11;
                        item.SignalHits.Add(new SignalHit { Code = "birthday", Family = SignalFamily.Context, Delta = 0.11, Label = item.BirthdayPersonNote });
                    }

                    // Peer Recent-Favorite Relay (another member favorited within last 14d!)
                    if (!tasteTwinItems.ContainsKey(item.InternalId) &&
                        recentPeerFavUsers.TryGetValue(item.InternalId, out var rfavSet) &&
                        rfavSet.Count >= 1)
                    {
                        ctxPos += 0.10;
                        item.SignalHits.Add(new SignalHit
                        {
                            Code = "peer_recent_fav",
                            Family = SignalFamily.Context,
                            Delta = 0.10,
                            Label = rfavSet.Count >= 2 ? $"友邻近期红心热荐({rfavSet.Count}人)" : "友邻近期红心推荐",
                        });
                    }

                    // Peer Douban High-Star Endorsement (internal family口碑分: peers gave 4-5★ with zero 1-2★)
                    if (!peerDoubanLowItems.Contains(item.InternalId) &&
                        peerDoubanHighUsers.TryGetValue(item.InternalId, out var peerStarMap) &&
                        peerStarMap.Count >= 1)
                    {
                        var peerCount = peerStarMap.Count;
                        var avgStar = peerStarMap.Values.Average();
                        if (peerCount >= 2 && avgStar >= 4.2)
                        {
                            var pdDelta = Math.Min(0.16, 0.10 + (peerCount - 2) * 0.025);
                            ctxPos += pdDelta;
                            item.SignalHits.Add(new SignalHit
                            {
                                Code = "peer_douban_high_star",
                                Family = SignalFamily.Context,
                                Delta = pdDelta,
                                Label = $"同库亲友豆瓣高星({peerCount}人均{avgStar:0.0}★)",
                            });
                        }
                        else if (peerCount == 1 && avgStar >= 5.0)
                        {
                            ctxPos += 0.08;
                            item.SignalHits.Add(new SignalHit
                            {
                                Code = "peer_douban_high_star",
                                Family = SignalFamily.Context,
                                Delta = 0.08,
                                Label = "同库亲友豆瓣5★力荐",
                            });
                        }
                    }

                    // Server Buzz (2+ peers watched in last 14d, strictly excluding self)
                    if (peerBuzz >= 2)
                    {
                        var bz = Math.Min(0.14, 0.07 + (peerBuzz - 2) * 0.025);
                        ctxPos += bz;
                        item.SignalHits.Add(new SignalHit { Code = "server_buzz", Family = SignalFamily.Context, Delta = bz, Label = $"友邻近14天热看({peerBuzz}人)" });
                    }

                    // Gentle Active-Day Impression Decay: ONLY triggers after >= 3 active-user exposures, capped at -0.08!
                    if (activeImpressions != null && activeImpressions.Count > 0)
                    {
                        var impKey = !string.IsNullOrWhiteSpace(item.DedupKey) ? item.DedupKey : ("id:" + item.InternalId);
                        if (activeImpressions.TryGetValue(impKey, out var impCount) && impCount >= 3)
                        {
                            ctxNeg += Math.Min(0.08, (impCount - 2) * 0.025);
                        }
                    }

                    // --- FAMILY 4: DISCOVERY ---
                    // IMDb Certified Hidden Gem (5k..45k votes & IMDb >= 7.8)
                    if (item.ImdbVotes.HasValue && item.ImdbRating.HasValue &&
                        item.ImdbVotes.Value >= 5000 && item.ImdbVotes.Value <= 45000 &&
                        item.ImdbRating.Value >= 7.8)
                    {
                        discBonus += 0.15;
                        item.SignalHits.Add(new SignalHit { Code = "imdb_hidden_gem", Family = SignalFamily.Discovery, Delta = 0.15, Label = $"IMDb认证小众遗珠({item.ImdbRating.Value:0.0}分/{item.ImdbVotes.Value / 1000.0:0.0}k票)" });
                    }

                    // Critic vs Audience Divergence Slot (Guilty Pleasure vs Critic Darling)
                    if (!isAdult && item.CommunityRating.HasValue && item.CriticRating.HasValue && item.CriticRating.Value > 0 && !item.IsLowVoteOutlier)
                    {
                        var critic10 = item.CriticRating.Value / 10.0;
                        var gap = item.CommunityRating.Value - critic10;
                        if (gap >= 1.8 && item.CommunityRating.Value >= 7.5)
                        {
                            isDivergenceSlot = true;
                            discBonus += 0.10;
                            item.SignalHits.Add(new SignalHit { Code = "guilty_pleasure", Family = SignalFamily.Discovery, Delta = 0.10, Label = $"口碑反差解压爽片(观众{item.CommunityRating.Value:0.0} vs 影评{critic10:0.0})" });
                        }
                        else if (gap <= -1.6 && critic10 >= 8.2)
                        {
                            isDivergenceSlot = true;
                            discBonus += 0.10;
                            item.SignalHits.Add(new SignalHit { Code = "critic_darling", Family = SignalFamily.Discovery, Delta = 0.10, Label = $"影评人私藏实验作(影评{critic10:0.0} vs 观众{item.CommunityRating.Value:0.0})" });
                        }
                    }

                    // Binge-Fatigue Palette Cleanser (signal tag added ONLY if actually picked for the cleanser slot!)
                    if (needPaletteCleanser && !isAdult && MatchesKeywords(item, LightUpbeatGenres) &&
                        !MatchesKeywords(item, DarkHeavyGenres) &&
                        (!item.RuntimeMinutes.HasValue || item.RuntimeMinutes.Value <= 120) &&
                        normRating >= 0.45)
                    {
                        isPaletteCleanser = true;
                    }

                    // Dusty Gems (in library >= 120d, 0 plays, high quality)
                    if (plays == 0 && item.DateCreatedUtc.HasValue && item.DateCreatedUtc.Value <= dustyCutoff && normRating >= 0.55)
                    {
                        item.IsDustyGem = true;
                        discBonus += 0.14;
                        item.SignalHits.Add(new SignalHit { Code = "dusty_gem", Family = SignalFamily.Discovery, Delta = 0.14, Label = "吃灰高分遗珠" });
                    }

                    // Cult Classics (1..5 plays, >= 60% favorite rate)
                    if (plays >= 1 && plays <= 5 && favs >= 1 && ((double)favs / plays) >= 0.6)
                    {
                        item.IsCultGem = true;
                        discBonus += 0.16;
                        item.SignalHits.Add(new SignalHit { Code = "cult_gem", Family = SignalFamily.Discovery, Delta = 0.16, Label = "高红心率小众神作" });
                    }

                    // Anti-Bubble Wildcard (Top-tier Bayesian masterpiece in unseen genre/region/decade)
                    if (hasHistoryForWildcard && !item.IsFranchiseSpoiler && !item.IsLowVoteOutlier && effRating >= topFivePctRating)
                    {
                        var wildcardReason = DetectAntiBubbleReason(item, seenGenres, seenRegions, seenDecades);
                        if (!string.IsNullOrEmpty(wildcardReason))
                        {
                            item.IsAntiBubbleWildcard = true;
                            item.WildcardReason = wildcardReason;
                            discBonus += 0.14;
                            item.SignalHits.Add(new SignalHit { Code = "anti_bubble", Family = SignalFamily.Discovery, Delta = 0.14, Label = $"反茧房拓圈({wildcardReason})" });
                        }
                    }
                }

                // Soft-saturated orthogonal family totals (guarantees Affinity & MMR scale NEVER break!)
                var continuityDelta = SoftCapPos(contPos, 0.28) - Math.Min(0.55, contNeg);
                var contextDelta = SoftCapPos(ctxPos, 0.22) - Math.Min(0.08, ctxNeg);
                var discoveryDelta = SoftCapPos(discBonus, 0.26);
                var negPenalty = negShrinkFactor * 0.55 * negSim;

                var underWatched = plays == 0 ? 1.0 : (plays == 1 ? 0.62 : 1.0 / (1.0 + Math.Log(1.0 + plays)));
                var novelty = hasTasteProfile ? Clamp01(1.0 - Math.Abs(normTaste - 0.25) * 1.1) : 0.65;
                var explore = Clamp01(underWatched * 0.48 + novelty * 0.20 + quality * 0.20 + discoveryDelta);

                var jitter = rng.NextDouble();
                var affinityExtra = Math.Min(0.22, peerSemanticBonus) + promptSemanticBonus;

                double exploitRel;
                if ((hasTasteProfile || coupleProfiles.Count >= 2) && hasCf)
                {
                    exploitRel = 0.36 * normTaste + 0.24 * cf + 0.22 * quality + 0.08 * jitter + affinityExtra + continuityDelta + contextDelta - negPenalty;
                }
                else if (hasTasteProfile || coupleProfiles.Count >= 2)
                {
                    exploitRel = 0.48 * normTaste + 0.32 * quality + 0.08 * jitter + affinityExtra + continuityDelta + contextDelta - negPenalty;
                }
                else if (hasCf)
                {
                    exploitRel = 0.42 * cf + 0.38 * quality + 0.10 * jitter + affinityExtra + continuityDelta + contextDelta - negPenalty;
                }
                else
                {
                    exploitRel = 0.56 * quality + 0.24 * freshness + 0.10 * jitter + affinityExtra + continuityDelta + contextDelta - negPenalty;
                }

                // Fresh channel stays dedicated to fresh arrivals (does not get hijacked by old franchise/trending items, still respects spoiler guard!)
                var spoilerPenalty = item.IsFranchiseSpoiler ? (isSingleUser ? 0.45 : 0.25) : 0.0;
                var freshRel = 0.44 * quality + 0.38 * freshness + 0.10 * jitter + contextDelta * 0.35 - spoilerPenalty - negPenalty;
                var exploreRel = 0.52 * explore + 0.30 * quality + 0.10 * jitter + contextDelta * 0.25 - spoilerPenalty - negPenalty;

                scored.Add(new ScoredCandidate
                {
                    Item = item,
                    Vector = vec ?? EmptyVec,
                    ExploitScore = exploitRel,
                    FreshScore = freshRel,
                    ExploreScore = exploreRel,
                    IsPaletteCleanser = isPaletteCleanser,
                    IsRuntimeBudget = isRuntimeBudget,
                    IsDivergenceSlot = isDivergenceSlot,
                });
            }

            // 9. Channel quotas & dedicated Discovery slots (taken cleanly out of explore/total budget)
            var explorePct = Math.Max(0, Math.Min(60, rule.ExplorationPercent));
            var exploreQuota = (int)Math.Round(targetCount * (explorePct / 100.0), MidpointRounding.AwayFromZero);

            var wildcardQuota = (rich && hasHistoryForWildcard && exploreQuota > 0 && targetCount >= 5)
                ? Math.Min(exploreQuota, targetCount >= 24 ? 2 : 1)
                : 0;
            var cleanserQuota = (rich && needPaletteCleanser && !isAdult && targetCount >= 8) ? 1 : 0;
            var runtimeQuota = (rich && cal != null && !cal.PreferLongRuntime && !isAdult && targetCount >= 8) ? 1 : 0;
            var divergenceQuota = (rich && !isAdult && targetCount >= 12) ? 1 : 0;

            var mainExploreQuota = Math.Max(0, exploreQuota - wildcardQuota);
            var mainTarget = Math.Max(0, targetCount - wildcardQuota - cleanserQuota - runtimeQuota - divergenceQuota);
            var remaining = Math.Max(0, mainTarget - mainExploreQuota);
            var exploitQuota = (int)Math.Round(remaining * 0.68, MidpointRounding.AwayFromZero);
            var freshQuota = Math.Max(0, remaining - exploitQuota);

            var div = Math.Max(0.0, Math.Min(0.8, rule.DiversityStrength));
            var lambda = 1.0 - div;

            var isMixed = string.Equals((rule.MediaTypes ?? "").Trim(), "Both", StringComparison.OrdinalIgnoreCase);
            var moviePct = Math.Max(0, Math.Min(100, rule.MovieRatioPercent));
            var enforceMediaRatio = isMixed && moviePct > 0 && moviePct < 100;
            var movieQuota = enforceMediaRatio ? (int)Math.Round(targetCount * (moviePct / 100.0), MidpointRounding.AwayFromZero) : targetCount;
            var seriesQuota = enforceMediaRatio ? Math.Max(0, targetCount - movieQuota) : targetCount;
            var maxRewatchSlots = Math.Max(1, Math.Min(2, targetCount / 12));
            var maxCatchupSlots = Math.Max(1, Math.Min(3, targetCount / 8));

            var schedule = BuildChannelSchedule(exploitQuota, freshQuota, mainExploreQuota);

            var selected = new List<ScoredCandidate>(targetCount);
            var usedIds = new HashSet<long>();
            var leadCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var maxSimToSelected = new double[scored.Count]; // O(N*K*d) incremental MMR cache!
            var pickedMovies = 0;
            var pickedSeries = 0;
            var pickedRewatches = 0;
            var pickedCatchups = 0;

            bool CanPickMedia(CandidateItem it, bool strictMedia)
            {
                if (!strictMedia || !enforceMediaRatio) return true;
                var isSeries = string.Equals(it.MediaType, "Series", StringComparison.OrdinalIgnoreCase);
                return isSeries ? pickedSeries < seriesQuota : pickedMovies < movieQuota;
            }

            bool CanPickLead(CandidateItem it, bool strictLead)
            {
                if (!strictLead || maxPerLead <= 0 || string.IsNullOrWhiteSpace(it.LeadPerson)) return true;
                return !leadCounts.TryGetValue(it.LeadPerson, out var cnt) || cnt < maxPerLead;
            }

            bool CanPickRewatch(CandidateItem it, bool strictRewatch)
            {
                if (!strictRewatch) return true;
                if ((it.IsNostalgiaRewatch || it.IsUpgradeRewatch) && pickedRewatches >= maxRewatchSlots) return false;
                if (it.IsSeriesCatchup && pickedCatchups >= maxCatchupSlots) return false;
                return true;
            }

            void RecordPick(int pickedIdx)
            {
                var pick = scored[pickedIdx];
                selected.Add(pick);
                usedIds.Add(pick.Item.InternalId);
                if (string.Equals(pick.Item.MediaType, "Series", StringComparison.OrdinalIgnoreCase)) pickedSeries++;
                else pickedMovies++;
                if (pick.Item.IsNostalgiaRewatch || pick.Item.IsUpgradeRewatch) pickedRewatches++;
                if (pick.Item.IsSeriesCatchup) pickedCatchups++;

                if (!string.IsNullOrWhiteSpace(pick.Item.LeadPerson))
                {
                    leadCounts[pick.Item.LeadPerson] =
                        leadCounts.TryGetValue(pick.Item.LeadPerson, out var cnt) ? cnt + 1 : 1;
                }

                // Incrementally update maxSimToSelected in O(N * d) once per pick!
                var pickVec = pick.Vector;
                if (pickVec != null && pickVec.Count > 0)
                {
                    for (var j = 0; j < scored.Count; j++)
                    {
                        if (usedIds.Contains(scored[j].Item.InternalId)) continue;
                        var sim = Dot(scored[j].Vector, pickVec);
                        if (sim > maxSimToSelected[j]) maxSimToSelected[j] = sim;
                    }
                }
            }

            int PickBestMmrIndex(Channel ch, bool strictMedia, bool strictLead, bool strictRewatch, Func<ScoredCandidate, bool> slotFilter = null)
            {
                var bestIdx = -1;
                var bestMmr = double.NegativeInfinity;

                for (var idx = 0; idx < scored.Count; idx++)
                {
                    var cand = scored[idx];
                    if (usedIds.Contains(cand.Item.InternalId)) continue;
                    if (slotFilter != null && !slotFilter(cand)) continue;
                    if (!CanPickMedia(cand.Item, strictMedia) ||
                        !CanPickLead(cand.Item, strictLead) ||
                        !CanPickRewatch(cand.Item, strictRewatch))
                    {
                        continue;
                    }

                    var rel = ch == Channel.Exploit
                        ? cand.ExploitScore
                        : (ch == Channel.Fresh ? cand.FreshScore : cand.ExploreScore);

                    // Scale positive relevance cleanly into [0, 1] so MMR lambda stays calibrated against [0, 1] cosine similarity
                    var normRel = Math.Min(1.0, rel / 1.15);
                    var mmr = lambda * normRel - (1.0 - lambda) * maxSimToSelected[idx];
                    if (mmr > bestMmr)
                    {
                        bestMmr = mmr;
                        bestIdx = idx;
                    }
                }

                return bestIdx;
            }

            // 10. Main Exploit/Fresh/Explore MMR loop FIRST (so special Discovery slots never distort top Exploit MMR!)
            foreach (var ch in schedule)
            {
                if (selected.Count >= mainTarget) break;

                var idx = PickBestMmrIndex(ch, true, true, true);
                if (idx < 0) idx = PickBestMmrIndex(ch, true, false, true);
                if (idx < 0) idx = PickBestMmrIndex(ch, false, true, true);
                if (idx < 0) idx = PickBestMmrIndex(ch, false, false, false);
                if (idx < 0) break;
                RecordPick(idx);
            }

            // 11. Dedicated Discovery slots appended cleanly near the tail (strictMedia: true always preserved!):
            //     Palette Cleanser, Weekday <=95m Budget, Critic/Audience Divergence, and Anti-Bubble Wildcard
            void TryPickSpecialSlot(int count, Channel ch, Func<ScoredCandidate, bool> filter, string slotTagLabel = null)
            {
                for (var s = 0; s < count && selected.Count < targetCount; s++)
                {
                    var idx = PickBestMmrIndex(ch, true, true, true, filter);
                    if (idx >= 0)
                    {
                        if (!string.IsNullOrEmpty(slotTagLabel) && !scored[idx].Item.SignalHits.Any(h => h.Label == slotTagLabel))
                        {
                            scored[idx].Item.SignalHits.Add(new SignalHit { Code = "slot_tag", Family = SignalFamily.Discovery, Delta = 0.12, Label = slotTagLabel });
                        }

                        RecordPick(idx);
                    }
                }
            }

            TryPickSpecialSlot(cleanserQuota, Channel.Explore, c => c.IsPaletteCleanser, "连看暗黑片后的轻松解腻调剂");
            TryPickSpecialSlot(runtimeQuota, Channel.Exploit, c => c.IsRuntimeBudget, "今晚95分钟无压力轻享");
            TryPickSpecialSlot(divergenceQuota, Channel.Explore, c => c.IsDivergenceSlot);
            TryPickSpecialSlot(wildcardQuota, Channel.Explore, c => c.Item.IsAntiBubbleWildcard);

            // Top up any unfilled special slots back via Exploit/Explore MMR
            while (selected.Count < targetCount)
            {
                var idx = PickBestMmrIndex(Channel.Exploit, true, true, true);
                if (idx < 0) idx = PickBestMmrIndex(Channel.Explore, true, false, true);
                if (idx < 0) idx = PickBestMmrIndex(Channel.Exploit, false, true, true);
                if (idx < 0) idx = PickBestMmrIndex(Channel.Exploit, false, false, false);
                if (idx < 0) break;
                RecordPick(idx);
            }

            return selected.Select(x => x.Item).ToList();
        }

        private enum Channel { Exploit, Fresh, Explore }

        private class ScoredCandidate
        {
            public CandidateItem Item;
            public Dictionary<string, double> Vector;
            public double ExploitScore;
            public double FreshScore;
            public double ExploreScore;
            public bool IsPaletteCleanser;
            public bool IsRuntimeBudget;
            public bool IsDivergenceSlot;
        }

        private static readonly Dictionary<string, double> EmptyVec =
            new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        internal static bool HasDiscoveryBoostTag(CandidateItem item, string discoveryBoostTag)
        {
            return TryExtractDiscoveryBoost(item, discoveryBoostTag, out _);
        }

        /// <summary>
        /// Matches either an exact tag ("智能淘片") or a reason-bearing structured tag
        /// ("智能淘片：5人常看《仙逆》关联高分" / "智能淘片:..."). Prefers a tag with a non-empty reason.
        /// </summary>
        internal static bool TryExtractDiscoveryBoost(CandidateItem item, string discoveryBoostTag, out string reason)
        {
            reason = string.Empty;
            if (item == null || string.IsNullOrWhiteSpace(discoveryBoostTag) || item.Tags == null || item.Tags.Count == 0)
            {
                return false;
            }

            var prefix = discoveryBoostTag.Trim().TrimEnd('：', ':');
            if (string.IsNullOrEmpty(prefix))
            {
                return false;
            }

            var matched = false;
            foreach (var raw in item.Tags)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                var t = raw.Trim();
                if (string.Equals(t, prefix, StringComparison.OrdinalIgnoreCase))
                {
                    matched = true;
                    continue;
                }

                if (t.Length > prefix.Length &&
                    t.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                    (t[prefix.Length] == '：' || t[prefix.Length] == ':'))
                {
                    matched = true;
                    var extracted = t.Substring(prefix.Length + 1).Trim();
                    if (!string.IsNullOrEmpty(extracted))
                    {
                        reason = extracted.Length > 60 ? extracted.Substring(0, 60) : extracted;
                        return true;
                    }
                }
            }

            return matched;
        }

        /// <summary>
        /// Emby-native backlog freshness curve:
        /// - Items carrying the configured DiscoveryBoostTag (exact or "tag：reason") return 1.0 until the tagger removes it.
        /// - 0..7d newly downloaded items get 0.32 so Daily Picks does not duplicate Emby's own "Latest" shelf.
        /// - 7..14d ramps smoothly from 0.32 to 1.0.
        /// - 14..120d peaks at 1.0..0.85 to rescue forgotten hoarded items that slipped off "Latest".
        /// - &gt;120d decays smoothly while handing off unwatched gems to DustyGem.
        /// </summary>
        internal static double ComputeEmbyBacklogFreshness(CandidateItem item, DateTime nowUtc, string discoveryBoostTag = null)
        {
            var hasDiscoveryTag = HasDiscoveryBoostTag(item, discoveryBoostTag);
            if (hasDiscoveryTag) return 1.0;
            if (item == null || !item.DateCreatedUtc.HasValue) return 0.25;
            var ageDays = Math.Max(0.0, (nowUtc - item.DateCreatedUtc.Value).TotalDays);
            if (ageDays <= 7.0) return 0.32;
            if (ageDays < 14.0) return 0.32 + (ageDays - 7.0) / 7.0 * 0.68;
            if (ageDays <= 120.0) return 1.0 - (ageDays - 14.0) / 106.0 * 0.15;
            return Math.Max(0.20, 0.85 * Math.Exp(-(ageDays - 120.0) / 180.0));
        }

        private static double SoftCapPos(double x, double maxCap)
        {
            if (x <= 0.0 || maxCap <= 0.0) return 0.0;
            return maxCap * (1.0 - Math.Exp(-x / maxCap));
        }

        private static (double Low, double High) ComputeQuantiles(double[] values, double qLow, double qHigh)
        {
            if (values == null || values.Length == 0) return (0.0, 1.0);
            var copy = (double[])values.Clone();
            Array.Sort(copy);
            var iLow = Math.Max(0, Math.Min(copy.Length - 1, (int)Math.Floor(copy.Length * qLow)));
            var iHigh = Math.Max(0, Math.Min(copy.Length - 1, (int)Math.Floor(copy.Length * qHigh)));
            return (copy[iLow], copy[iHigh]);
        }

        private static string NormalizeUserId(string userId)
        {
            if (string.IsNullOrWhiteSpace(userId)) return string.Empty;
            return userId.Trim().Replace("-", string.Empty).ToLowerInvariant();
        }

        private static bool MatchesKeywords(CandidateItem item, HashSet<string> keywords)
        {
            if (item == null || keywords == null || keywords.Count == 0) return false;
            if (item.Genres != null && item.Genres.Any(g => !string.IsNullOrWhiteSpace(g) && keywords.Contains(g.Trim()))) return true;
            if (item.Tags != null && item.Tags.Any(t => !string.IsNullOrWhiteSpace(t) && keywords.Contains(t.Trim()))) return true;
            return false;
        }

        private static bool MatchesWatchlist(CandidateItem item, WatchlistContextInfo watchlist)
        {
            if (item == null || watchlist == null) return false;
            if (!string.IsNullOrEmpty(item.TmdbKey) && watchlist.TmdbKeys.Contains(item.TmdbKey)) return true;
            if (!string.IsNullOrWhiteSpace(item.Name) && watchlist.NormalizedTitles.Count > 0)
            {
                var norm = ExternalSignalsClient.NormalizeWatchlistTitle(item.Name);
                if (!string.IsNullOrEmpty(norm) && watchlist.NormalizedTitles.Contains(norm)) return true;
            }

            return false;
        }

        private static bool TryMatchTheatricalPrequel(CandidateItem item, TheatricalContextInfo theatrical, out string matchedTitle)
        {
            matchedTitle = string.Empty;
            if (item == null || theatrical == null || theatrical.NormalizedTitles.Count == 0) return false;
            // Skip if this item itself IS the currently playing theatrical movie
            if (!string.IsNullOrEmpty(item.TmdbKey) && item.TmdbKey.StartsWith("Movie:", StringComparison.OrdinalIgnoreCase))
            {
                var idPart = item.TmdbKey.Substring(6);
                if (theatrical.TmdbMovieIds.Contains(idPart)) return false;
            }

            var itemStem = ExternalSignalsClient.ExtractFranchiseStem(item.FranchiseName);
            if (!string.IsNullOrEmpty(itemStem) && theatrical.NormalizedTitles.TryGetValue(itemStem, out matchedTitle) &&
                !string.Equals(item.Name?.Trim(), matchedTitle, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var nameStem = ExternalSignalsClient.ExtractFranchiseStem(item.Name);
            if (!string.IsNullOrEmpty(nameStem) && theatrical.NormalizedTitles.TryGetValue(nameStem, out matchedTitle) &&
                !string.Equals(item.Name?.Trim(), matchedTitle, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }

        private static List<Channel> BuildChannelSchedule(int exploit, int fresh, int explore)
        {
            var schedule = new List<Channel>(exploit + fresh + explore);
            int e = exploit, f = fresh, x = explore;
            while (e > 0 || f > 0 || x > 0)
            {
                if (e > 0) { schedule.Add(Channel.Exploit); e--; }
                if (e > 0) { schedule.Add(Channel.Exploit); e--; }
                if (f > 0) { schedule.Add(Channel.Fresh); f--; }
                if (x > 0) { schedule.Add(Channel.Explore); x--; }
            }

            return schedule;
        }

        private static Dictionary<long, Dictionary<string, double>> BuildTfIdfVectors(
            Dictionary<long, CandidateItem> itemsById,
            bool includeRegion)
        {
            var rawFeatures = new Dictionary<long, Dictionary<string, double>>(itemsById.Count);
            var df = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            foreach (var kv in itemsById)
            {
                var it = kv.Value;
                var feats = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

                if (it.Genres != null)
                {
                    foreach (var g in it.Genres)
                    {
                        if (!string.IsNullOrWhiteSpace(g)) feats["g:" + g.Trim()] = 1.0;
                    }
                }

                var people = (it.People != null && it.People.Count > 0)
                    ? it.People
                    : (!string.IsNullOrWhiteSpace(it.LeadPerson) ? new List<string> { it.LeadPerson } : null);
                if (people != null)
                {
                    var idx = 0;
                    foreach (var p in people)
                    {
                        if (string.IsNullOrWhiteSpace(p)) continue;
                        var key = "p:" + p.Trim();
                        var w = idx == 0 ? 1.45 : (idx <= 2 ? 1.1 : 0.85);
                        if (!feats.TryGetValue(key, out var prevW) || w > prevW) feats[key] = w;
                        idx++;
                        if (idx >= 6) break;
                    }
                }

                if (it.Studios != null)
                {
                    foreach (var s in it.Studios.Take(3))
                    {
                        if (!string.IsNullOrWhiteSpace(s))
                        {
                            var st = s.Trim();
                            feats["s:" + st] = IsAuteurStudio(st) ? 1.25 : 1.1;
                        }
                    }
                }

                if (it.Tags != null)
                {
                    foreach (var t in it.Tags.Take(6))
                    {
                        if (!string.IsNullOrWhiteSpace(t)) feats["t:" + t.Trim()] = 1.15;
                    }
                }

                if (it.TmdbKeywords != null)
                {
                    foreach (var kw in it.TmdbKeywords.Take(6))
                    {
                        if (!string.IsNullOrWhiteSpace(kw)) feats["k:" + kw.Trim()] = 0.90;
                    }
                }

                if (includeRegion)
                {
                    var reg = !string.IsNullOrWhiteSpace(it.Region)
                        ? it.Region
                        : CalendarContext.NormalizeRegion(it.ProductionLocations);
                    if (!string.IsNullOrWhiteSpace(reg)) feats["r:" + reg.Trim()] = 0.95;

                    if (!string.IsNullOrWhiteSpace(it.OriginalLanguage))
                    {
                        feats["lang:" + it.OriginalLanguage.Trim().ToLowerInvariant()] = 0.75;
                    }
                }

                if (it.ProductionYear.HasValue && it.ProductionYear.Value >= 1920)
                {
                    var decade = (it.ProductionYear.Value / 10) * 10;
                    feats["d:" + decade.ToString(CultureInfo.InvariantCulture)] = 0.6;
                }

                rawFeatures[kv.Key] = feats;
                foreach (var fk in feats.Keys)
                {
                    df[fk] = df.TryGetValue(fk, out var c) ? c + 1 : 1;
                }
            }

            var n = Math.Max(1, itemsById.Count);
            var normalized = new Dictionary<long, Dictionary<string, double>>(itemsById.Count);

            foreach (var kv in rawFeatures)
            {
                var vec = new Dictionary<string, double>(kv.Value.Count, StringComparer.OrdinalIgnoreCase);
                var normSq = 0.0;
                foreach (var f in kv.Value)
                {
                    var idf = Math.Log(1.0 + (double)n / (1.0 + df[f.Key]));
                    var val = f.Value * idf;
                    vec[f.Key] = val;
                    normSq += val * val;
                }

                if (normSq > 1e-12)
                {
                    var invNorm = 1.0 / Math.Sqrt(normSq);
                    foreach (var k in vec.Keys.ToList()) vec[k] *= invNorm;
                }

                normalized[kv.Key] = vec;
            }

            return normalized;
        }

        private static readonly HashSet<string> AuteurStudios = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "A24", "HBO", "Studio Ghibli", "吉卜力", "吉卜力工作室", "Pixar", "皮克斯",
            "Kyoto Animation", "京都动画", "Searchlight Pictures", "Fox Searchlight Pictures",
            "Criterion", "Apple TV+", "BBC", "NHK", "Laika", "Cartoon Saloon", "NEON", "MUBI",
            "Blumhouse", "CoMix Wave Films", "MAPPA", "ufotable", "Studio Trigger", "Madhouse",
        };

        private static bool IsAuteurStudio(string studio)
        {
            if (string.IsNullOrWhiteSpace(studio)) return false;
            if (AuteurStudios.Contains(studio)) return true;
            foreach (var s in AuteurStudios)
            {
                if (studio.IndexOf(s, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }

            return false;
        }

        private static Dictionary<string, double> BlendExternalPositiveProfiles(
            Dictionary<string, double> baseVec,
            int localPositiveCount,
            Dictionary<string, ExternalUserProfileData> extProfiles,
            HashSet<string> targetUids)
        {
            var agg = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var totalSamples = 0;
            foreach (var kv in extProfiles)
            {
                if (kv.Value == null || kv.Value.PositiveFeatures == null || kv.Value.PositiveFeatures.Count == 0) continue;
                if (targetUids.Count > 0 && !targetUids.Contains(kv.Key)) continue;
                var normExt = NormalizeVector(kv.Value.PositiveFeatures);
                foreach (var fk in normExt)
                {
                    agg[fk.Key] = agg.TryGetValue(fk.Key, out var cur) ? cur + fk.Value : fk.Value;
                }

                totalSamples += Math.Max(1, kv.Value.PositiveSampleCount);
            }

            return BlendSingleExternalProfile(baseVec, localPositiveCount, agg, totalSamples);
        }

        private static Dictionary<string, double> BlendSingleExternalProfile(
            Dictionary<string, double> baseVec,
            int localCount,
            Dictionary<string, double> extFeatures,
            int extSampleCount)
        {
            if (extFeatures == null || extFeatures.Count == 0 || extSampleCount <= 0) return baseVec;
            var normExt = NormalizeVector(extFeatures);
            if (normExt.Count == 0) return baseVec;
            if (baseVec == null || baseVec.Count == 0 || localCount <= 0) return normExt;

            // Adaptive blend: cold-start users rely heavily on off-library Douban taste; rich Emby users blend gently (up to 0.35)
            var extWeight = Math.Min(0.75, Math.Max(0.18, (double)extSampleCount / (localCount * 2.0 + extSampleCount)));
            if (localCount >= 30) extWeight = Math.Min(extWeight, 0.35);
            var baseWeight = 1.0 - extWeight;

            var merged = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in baseVec) merged[kv.Key] = kv.Value * baseWeight;
            foreach (var kv in normExt)
            {
                merged[kv.Key] = merged.TryGetValue(kv.Key, out var cur) ? cur + kv.Value * extWeight : kv.Value * extWeight;
            }

            return NormalizeVector(merged);
        }

        private static (Dictionary<string, double> Vector, int SampleCount) BlendExternalNegativeProfiles(
            Dictionary<string, double> baseNegVec,
            int baseNegCount,
            Dictionary<string, ExternalUserProfileData> extProfiles,
            HashSet<string> targetUids)
        {
            var agg = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var extSamples = 0;
            foreach (var kv in extProfiles)
            {
                if (kv.Value == null || kv.Value.NegativeFeatures == null || kv.Value.NegativeFeatures.Count == 0) continue;
                if (targetUids.Count > 0 && !targetUids.Contains(kv.Key)) continue;
                var normExt = NormalizeVector(kv.Value.NegativeFeatures);
                foreach (var fk in normExt)
                {
                    agg[fk.Key] = agg.TryGetValue(fk.Key, out var cur) ? cur + fk.Value : fk.Value;
                }

                extSamples += Math.Max(1, kv.Value.NegativeSampleCount);
            }

            if (agg.Count == 0 || extSamples == 0) return (baseNegVec, baseNegCount);
            var normAgg = NormalizeVector(agg);
            if (baseNegVec == null || baseNegVec.Count == 0 || baseNegCount <= 0) return (normAgg, extSamples);

            var merged = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in baseNegVec) merged[kv.Key] = kv.Value * 0.55;
            foreach (var kv in normAgg)
            {
                merged[kv.Key] = merged.TryGetValue(kv.Key, out var cur) ? cur + kv.Value * 0.45 : kv.Value * 0.45;
            }

            return (NormalizeVector(merged), baseNegCount + extSamples);
        }

        private static double InteractionWeight(UserInteraction x, DateTime nowUtc)
        {
            // External low ratings (1-2 stars) are handled in negative profile, not positive weight
            if (x.ExternalRating >= 1 && x.ExternalRating <= 2 && !x.IsFavorite)
            {
                return 0.0;
            }

            var speedMult = x.BingeSpeedMultiplier > 0
                ? Math.Max(0.75, Math.Min(1.40, x.BingeSpeedMultiplier))
                : 1.0;

            var isExternalOnly = x.IsExternalWatched && !x.Played && x.PlayCount == 0;
            if (x.IsManualMarked || isExternalOnly)
            {
                // 手动标记已看或纯外部（豆瓣）看过：保留收藏与 4~5 星高评价权重，3 星/未评仅给温和历史权重，不给近因高衰减峰值
                var extW = 0.0;
                if (x.IsFavorite) extW += 5.0 * 0.85;
                if (x.ExternalRating == 5) extW = Math.Max(extW, 4.2);
                else if (x.ExternalRating == 4) extW = Math.Max(extW, 2.6);
                else if (extW <= 0 && (x.Played || x.PlayCount > 0 || x.IsExternalWatched)) extW = 0.55;
                return extW;
            }

            var w = 0.0;
            if (x.IsFavorite) w += 5.0;
            if (x.PlayCount >= 2) w += 3.2;
            else if (x.Played || x.PlayCount == 1) w += 1.8;
            if (x.ExternalRating == 5) w += 1.8;
            else if (x.ExternalRating == 4) w += 0.9;
            if (w <= 0) return 0.0;

            w *= speedMult;

            if (x.LastPlayedDateUtc.HasValue)
            {
                var days = Math.Max(0.0, (nowUtc - x.LastPlayedDateUtc.Value).TotalDays);
                var decay = 0.35 + 0.65 * Math.Exp(-days / 90.0);
                w = x.IsFavorite ? (w * (0.65 + 0.35 * decay)) : (w * decay);
            }

            return w;
        }

        private static Dictionary<string, double> BuildUserTasteProfile(
            List<UserInteraction> interactions,
            Dictionary<long, Dictionary<string, double>> vectors,
            string normalizedProfileUserId,
            DateTime nowUtc)
        {
            var profile = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            if (interactions.Count == 0) return profile;

            var targetSingleUser = !string.IsNullOrWhiteSpace(normalizedProfileUserId);
            var perUserTotals = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var weightedRows = new List<(string UserId, long ItemId, double Weight)>();

            foreach (var x in interactions)
            {
                if (targetSingleUser && !string.Equals(x.UserId, normalizedProfileUserId, StringComparison.OrdinalIgnoreCase)) continue;
                if (!vectors.ContainsKey(x.ItemInternalId)) continue;
                var w = InteractionWeight(x, nowUtc);
                if (w <= 0) continue;

                weightedRows.Add((x.UserId, x.ItemInternalId, w));
                perUserTotals[x.UserId] = perUserTotals.TryGetValue(x.UserId, out var cur) ? cur + w : w;
            }

            foreach (var (uid, iid, w) in weightedRows)
            {
                var scale = targetSingleUser ? 1.0 : (1.0 / Math.Sqrt(Math.Max(1.0, perUserTotals[uid])));
                var effW = w * scale;
                foreach (var kv in vectors[iid])
                {
                    profile[kv.Key] = profile.TryGetValue(kv.Key, out var cur) ? cur + kv.Value * effW : kv.Value * effW;
                }
            }

            return NormalizeVector(profile);
        }

        private static float[] BuildEmbeddingCentroid(
            List<UserInteraction> targetInteractions,
            Dictionary<long, float[]> itemEmbeddings,
            DateTime nowUtc,
            bool normalizePerUser)
        {
            var perUserTotals = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var rows = new List<(string UserId, float[] Vec, double Weight)>();
            foreach (var x in targetInteractions)
            {
                if (!itemEmbeddings.TryGetValue(x.ItemInternalId, out var vec) || vec == null || vec.Length == 0) continue;
                var w = InteractionWeight(x, nowUtc);
                if (w <= 0) continue;
                rows.Add((x.UserId, vec, w));
                if (normalizePerUser)
                {
                    perUserTotals[x.UserId] = perUserTotals.TryGetValue(x.UserId, out var cur) ? cur + w : w;
                }
            }

            if (rows.Count == 0) return null;
            var sum = new float[rows[0].Vec.Length];
            var count = 0;
            foreach (var (uid, vec, w) in rows)
            {
                if (vec.Length != sum.Length) continue;
                var scale = normalizePerUser ? (1.0 / Math.Sqrt(Math.Max(1.0, perUserTotals[uid]))) : 1.0;
                var effW = (float)(w * scale);
                for (var i = 0; i < vec.Length; i++) sum[i] += vec[i] * effW;
                count++;
            }

            if (count == 0) return null;
            double normSq = 0;
            for (var i = 0; i < sum.Length; i++) normSq += sum[i] * sum[i];
            if (normSq <= 1e-12) return null;
            var inv = (float)(1.0 / Math.Sqrt(normSq));
            for (var i = 0; i < sum.Length; i++) sum[i] *= inv;
            return sum;
        }

        private static (Dictionary<string, double> Vector, int SampleCount) BuildNegativeProfile(
            List<UserInteraction> abandoned,
            Dictionary<long, Dictionary<string, double>> vectors,
            string normalizedProfileUserId,
            List<string> coupleUids)
        {
            var profile = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            if (abandoned == null || abandoned.Count == 0) return (profile, 0);

            var targetSingleUser = !string.IsNullOrWhiteSpace(normalizedProfileUserId);
            var isCouple = coupleUids != null && coupleUids.Count >= 2;
            var perUserCount = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var matched = new List<UserInteraction>();

            foreach (var x in abandoned)
            {
                if (isCouple && !coupleUids.Contains(x.UserId, StringComparer.OrdinalIgnoreCase)) continue;
                if (!isCouple && targetSingleUser && !string.Equals(x.UserId, normalizedProfileUserId, StringComparison.OrdinalIgnoreCase)) continue;
                if (!vectors.ContainsKey(x.ItemInternalId)) continue;
                matched.Add(x);
                perUserCount[x.UserId] = perUserCount.TryGetValue(x.UserId, out var c) ? c + 1 : 1;
            }

            foreach (var x in matched)
            {
                var scale = (targetSingleUser || isCouple) ? 1.0 : (1.0 / Math.Sqrt(Math.Max(1.0, perUserCount[x.UserId])));
                var ratingMult = x.ExternalRating == 1 ? 1.40 : (x.ExternalRating == 2 ? 0.85 : 1.0);
                var effScale = scale * ratingMult;
                foreach (var kv in vectors[x.ItemInternalId])
                {
                    profile[kv.Key] = profile.TryGetValue(kv.Key, out var cur) ? cur + kv.Value * effScale : kv.Value * effScale;
                }
            }

            return (NormalizeVector(profile), matched.Count);
        }

        private static Dictionary<string, double> BuildRecentFinishedProfile(
            List<UserInteraction> positive,
            Dictionary<long, Dictionary<string, double>> vectors,
            HashSet<string> targetUserIds,
            DateTime nowUtc)
        {
            var profile = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            if (positive == null || positive.Count == 0) return profile;

            var cutoff = nowUtc.AddDays(-14);
            var filterUsers = targetUserIds != null && targetUserIds.Count > 0;
            var singleUser = targetUserIds != null && targetUserIds.Count == 1;
            var perUserCount = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var matched = new List<(UserInteraction X, double Recency)>();

            foreach (var x in positive)
            {
                if (!x.Played || x.IsManualMarked || (x.IsExternalWatched && x.PlayCount == 0 && !x.Played) || !x.LastPlayedDateUtc.HasValue || x.LastPlayedDateUtc.Value < cutoff) continue;
                if (filterUsers && !targetUserIds.Contains(x.UserId)) continue;
                if (!vectors.ContainsKey(x.ItemInternalId)) continue;
                var ageDays = Math.Max(0.0, (nowUtc - x.LastPlayedDateUtc.Value).TotalDays);
                var recency = 1.0 + Math.Max(0.0, 14.0 - ageDays) / 14.0;
                matched.Add((x, recency));
                perUserCount[x.UserId] = perUserCount.TryGetValue(x.UserId, out var c) ? c + 1 : 1;
            }

            foreach (var (x, recency) in matched)
            {
                var scale = singleUser ? 1.0 : (1.0 / Math.Sqrt(Math.Max(1.0, perUserCount[x.UserId])));
                var w = recency * scale;
                foreach (var kv in vectors[x.ItemInternalId])
                {
                    profile[kv.Key] = profile.TryGetValue(kv.Key, out var cur) ? cur + kv.Value * w : kv.Value * w;
                }
            }

            return NormalizeVector(profile);
        }

        private static Dictionary<string, double> BuildSeasonalMemoryProfile(
            List<UserInteraction> positive,
            Dictionary<long, Dictionary<string, double>> vectors,
            HashSet<string> targetUserIds,
            DateTime todayLocal)
        {
            var profile = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            if (positive == null || positive.Count == 0) return profile;

            var filterUsers = targetUserIds != null && targetUserIds.Count > 0;
            var singleUser = targetUserIds != null && targetUserIds.Count == 1;
            var todayDoy = todayLocal.DayOfYear;
            var perUserCount = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var matched = new List<(UserInteraction X, double Weight)>();

            foreach (var x in positive)
            {
                if (x.IsManualMarked || (x.IsExternalWatched && !x.Played && x.PlayCount == 0) || !x.LastPlayedDateUtc.HasValue) continue;
                var lpLocal = x.LastPlayedDateUtc.Value.ToLocalTime();
                if (lpLocal.Year >= todayLocal.Year) continue;
                if (filterUsers && !targetUserIds.Contains(x.UserId)) continue;
                if (!vectors.ContainsKey(x.ItemInternalId)) continue;

                var delta = Math.Abs(lpLocal.DayOfYear - todayDoy);
                var circularDelta = Math.Min(delta, 365 - delta);
                if (circularDelta > 20) continue;

                var weight = (x.IsFavorite ? 2.0 : 1.0) * (1.0 - circularDelta / 25.0);
                matched.Add((x, weight));
                perUserCount[x.UserId] = perUserCount.TryGetValue(x.UserId, out var c) ? c + 1 : 1;
            }

            foreach (var (x, weight) in matched)
            {
                var scale = singleUser ? 1.0 : (1.0 / Math.Sqrt(Math.Max(1.0, perUserCount[x.UserId])));
                var effW = weight * scale;
                foreach (var kv in vectors[x.ItemInternalId])
                {
                    profile[kv.Key] = profile.TryGetValue(kv.Key, out var cur) ? cur + kv.Value * effW : kv.Value * effW;
                }
            }

            return NormalizeVector(profile);
        }

        private static HashSet<long> ComputeCoupleIntersectionPlayedIds(
            List<UserInteraction> targetInteractions,
            List<string> coupleUids)
        {
            if (coupleUids == null || coupleUids.Count == 0) return new HashSet<long>();
            var playedByUid = new Dictionary<string, HashSet<long>>(StringComparer.OrdinalIgnoreCase);
            foreach (var u in coupleUids) playedByUid[u] = new HashSet<long>();
            foreach (var x in targetInteractions)
            {
                if ((x.Played || x.PlayCount > 0 || x.IsExternalWatched) && playedByUid.TryGetValue(x.UserId, out var set))
                {
                    set.Add(x.ItemInternalId);
                }
            }

            HashSet<long> shared = null;
            foreach (var set in playedByUid.Values)
            {
                if (shared == null) shared = new HashSet<long>(set);
                else shared.IntersectWith(set);
            }

            return shared ?? new HashSet<long>();
        }

        /// <summary>
        /// Franchise continuity indexed strictly by FranchiseOrder (not raw list index),
        /// handling multi-version duplicates (1080p + 4K both Order=1) and missing Part 1 cleanly.
        /// </summary>
        private static void ComputeFranchiseContinuity(
            IEnumerable<CandidateItem> allItems,
            HashSet<long> targetPlayedIds,
            bool isSingleUser,
            HashSet<long> franchiseNextIds,
            HashSet<long> franchiseSpoilerIds)
        {
            var groups = new Dictionary<string, List<CandidateItem>>(StringComparer.OrdinalIgnoreCase);
            foreach (var it in allItems)
            {
                if (it == null || string.IsNullOrWhiteSpace(it.FranchiseKey) || it.FranchiseOrder <= 0) continue;
                if (!groups.TryGetValue(it.FranchiseKey, out var list))
                {
                    list = new List<CandidateItem>();
                    groups[it.FranchiseKey] = list;
                }

                list.Add(it);
            }

            foreach (var kv in groups)
            {
                var distinctOrders = kv.Value.Select(x => x.FranchiseOrder).Distinct().OrderBy(o => o).ToList();
                if (distinctOrders.Count < 2) continue;

                var highestPlayedOrder = 0;
                foreach (var it in kv.Value)
                {
                    if (targetPlayedIds.Contains(it.InternalId) && it.FranchiseOrder > highestPlayedOrder)
                    {
                        highestPlayedOrder = it.FranchiseOrder;
                    }
                }

                if (highestPlayedOrder > 0)
                {
                    var nextOrder = distinctOrders.FirstOrDefault(o => o > highestPlayedOrder);
                    foreach (var it in kv.Value)
                    {
                        if (isSingleUser && nextOrder > 0 && it.FranchiseOrder == nextOrder && !targetPlayedIds.Contains(it.InternalId))
                        {
                            franchiseNextIds.Add(it.InternalId);
                        }
                        else if (nextOrder > 0 && it.FranchiseOrder > nextOrder)
                        {
                            franchiseSpoilerIds.Add(it.InternalId);
                        }
                    }
                }
                else
                {
                    // Nothing watched yet -> guard all FranchiseOrder >= 2 against jumping mid-franchise
                    foreach (var it in kv.Value)
                    {
                        if (it.FranchiseOrder >= 2)
                        {
                            franchiseSpoilerIds.Add(it.InternalId);
                        }
                    }
                }
            }
        }

        private static void ComputeCreatorAffinityAndMilestones(
            List<UserInteraction> targetInteractions,
            Dictionary<long, CandidateItem> allItemsById,
            bool isSingleUser,
            HashSet<string> gapCreatorsOut,
            Dictionary<string, int> completionistMilestonesOut,
            HashSet<string> favoriteCreatorsOut)
        {
            if (targetInteractions == null || targetInteractions.Count == 0) return;

            // Total distinct works per creator in the library (deduped by DedupKey)
            var libraryWorksByPerson = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var it in allItemsById.Values)
            {
                var workKey = !string.IsNullOrWhiteSpace(it.DedupKey) ? it.DedupKey : ("id:" + it.InternalId);
                var people = (it.People != null && it.People.Count > 0)
                    ? it.People.Take(5)
                    : (!string.IsNullOrWhiteSpace(it.LeadPerson) ? new[] { it.LeadPerson } : Array.Empty<string>());
                foreach (var p in people)
                {
                    if (string.IsNullOrWhiteSpace(p)) continue;
                    var nm = p.Trim();
                    if (!libraryWorksByPerson.TryGetValue(nm, out var set))
                    {
                        set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        libraryWorksByPerson[nm] = set;
                    }

                    set.Add(workKey);
                }
            }

            var watchedByPerson = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            var favByPerson = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

            foreach (var x in targetInteractions)
            {
                if (!allItemsById.TryGetValue(x.ItemInternalId, out var it)) continue;
                var workKey = !string.IsNullOrWhiteSpace(it.DedupKey) ? it.DedupKey : ("id:" + it.InternalId);
                var people = (it.People != null && it.People.Count > 0)
                    ? it.People.Take(5)
                    : (!string.IsNullOrWhiteSpace(it.LeadPerson) ? new[] { it.LeadPerson } : Array.Empty<string>());

                foreach (var p in people)
                {
                    if (string.IsNullOrWhiteSpace(p)) continue;
                    var nm = p.Trim();
                    if (x.Played || x.PlayCount > 0)
                    {
                        if (!watchedByPerson.TryGetValue(nm, out var wset))
                        {
                            wset = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            watchedByPerson[nm] = wset;
                        }

                        wset.Add(workKey);
                    }

                    if (x.IsFavorite)
                    {
                        if (!favByPerson.TryGetValue(nm, out var fset))
                        {
                            fset = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            favByPerson[nm] = fset;
                        }

                        fset.Add(workKey);
                    }
                }
            }

            foreach (var kv in watchedByPerson)
            {
                var wCount = kv.Value.Count;
                var fCount = favByPerson.TryGetValue(kv.Key, out var fs) ? fs.Count : 0;
                var qualifies = isSingleUser
                    ? (fCount >= 2 || (wCount >= 3 && fCount >= 1 && (double)fCount / wCount >= 0.4))
                    : (fCount >= 3 && wCount >= 4);

                if (qualifies)
                {
                    gapCreatorsOut.Add(kv.Key);
                    favoriteCreatorsOut.Add(kv.Key);

                    if (isSingleUser && libraryWorksByPerson.TryGetValue(kv.Key, out var totalWorks))
                    {
                        var remaining = totalWorks.Count - wCount;
                        if (totalWorks.Count >= 4 && remaining >= 1 && remaining <= 2)
                        {
                            completionistMilestonesOut[kv.Key] = totalWorks.Count;
                        }
                    }
                }
            }
        }

        private static bool DetectBingeFatigue(
            List<UserInteraction> targetInteractions,
            Dictionary<long, CandidateItem> allItemsById,
            DateTime nowUtc)
        {
            var cutoff = nowUtc.AddDays(-7);
            var recent = targetInteractions
                .Where(x => x.Played && !x.IsManualMarked && x.LastPlayedDateUtc.HasValue && x.LastPlayedDateUtc.Value >= cutoff && allItemsById.ContainsKey(x.ItemInternalId))
                .OrderByDescending(x => x.LastPlayedDateUtc.Value)
                .Take(3)
                .ToList();

            if (recent.Count < 2) return false;
            // Require the most recent play to be dark/heavy AND at least 2 of the latest 3 plays to be dark/heavy
            if (!MatchesKeywords(allItemsById[recent[0].ItemInternalId], DarkHeavyGenres)) return false;
            var heavyCount = recent.Count(x => MatchesKeywords(allItemsById[x.ItemInternalId], DarkHeavyGenres));
            return heavyCount >= 2;
        }

        private static int? ComputePersonalTimeRuntimePreference(
            List<UserInteraction> targetInteractions,
            Dictionary<long, CandidateItem> allItemsById,
            bool isWeekend)
        {
            var runtimes = new List<int>();
            foreach (var x in targetInteractions)
            {
                if (!x.Played || x.IsManualMarked || !x.LastPlayedDateUtc.HasValue) continue;
                var dow = x.LastPlayedDateUtc.Value.ToLocalTime().DayOfWeek;
                var watchWasWeekend = dow == DayOfWeek.Friday || dow == DayOfWeek.Saturday || dow == DayOfWeek.Sunday;
                if (watchWasWeekend != isWeekend) continue;
                if (!allItemsById.TryGetValue(x.ItemInternalId, out var it)) continue;
                if (string.Equals(it.MediaType, "Series", StringComparison.OrdinalIgnoreCase)) continue;
                if (it.RuntimeMinutes.HasValue && it.RuntimeMinutes.Value >= 50 && it.RuntimeMinutes.Value <= 240)
                {
                    runtimes.Add(it.RuntimeMinutes.Value);
                }
            }

            if (runtimes.Count < 5) return null;
            runtimes.Sort();
            return runtimes[runtimes.Count / 2];
        }

        private static Dictionary<long, string> ComputeTasteTwinRecommendations(
            List<UserInteraction> positive,
            string normalizedUserId)
        {
            var result = new Dictionary<long, string>();
            var byUser = new Dictionary<string, HashSet<long>>(StringComparer.OrdinalIgnoreCase);
            var favsByUser = new Dictionary<string, HashSet<long>>(StringComparer.OrdinalIgnoreCase);

            foreach (var x in positive)
            {
                if (!byUser.TryGetValue(x.UserId, out var set))
                {
                    set = new HashSet<long>();
                    byUser[x.UserId] = set;
                }

                set.Add(x.ItemInternalId);

                if (x.IsFavorite)
                {
                    if (!favsByUser.TryGetValue(x.UserId, out var fset))
                    {
                        fset = new HashSet<long>();
                        favsByUser[x.UserId] = fset;
                    }

                    fset.Add(x.ItemInternalId);
                }
            }

            if (!byUser.TryGetValue(normalizedUserId, out var mySet) || mySet.Count < 3) return result;

            var peers = new List<(string PeerId, double Sim)>();
            foreach (var kv in byUser)
            {
                if (string.Equals(kv.Key, normalizedUserId, StringComparison.OrdinalIgnoreCase)) continue;
                if (kv.Value.Count < 3) continue;
                var overlap = 0;
                foreach (var id in mySet)
                {
                    if (kv.Value.Contains(id)) overlap++;
                }

                if (overlap < 2) continue;
                var sim = overlap / Math.Sqrt((double)mySet.Count * kv.Value.Count);
                if (sim >= 0.15) peers.Add((kv.Key, sim));
            }

            foreach (var (peerId, sim) in peers.OrderByDescending(p => p.Sim).Take(2))
            {
                if (!favsByUser.TryGetValue(peerId, out var peerFavs)) continue;
                var pct = Math.Min(99, (int)Math.Round(sim * 100));
                foreach (var fid in peerFavs)
                {
                    if (!mySet.Contains(fid) && !result.ContainsKey(fid))
                    {
                        result[fid] = $"口味双生子友邻红心私藏(重合度{pct}%)";
                    }
                }
            }

            return result;
        }

        private static void CollectSeenTaxonomy(
            List<UserInteraction> targetInteractions,
            Dictionary<long, CandidateItem> allItemsById,
            HashSet<string> seenGenres,
            HashSet<string> seenRegions,
            HashSet<int> seenDecades)
        {
            if (targetInteractions == null) return;
            foreach (var x in targetInteractions)
            {
                if (!allItemsById.TryGetValue(x.ItemInternalId, out var it)) continue;
                if (it.Genres != null)
                {
                    foreach (var g in it.Genres)
                    {
                        if (!string.IsNullOrWhiteSpace(g)) seenGenres.Add(g.Trim());
                    }
                }

                var reg = !string.IsNullOrWhiteSpace(it.Region)
                    ? it.Region
                    : CalendarContext.NormalizeRegion(it.ProductionLocations);
                if (!string.IsNullOrWhiteSpace(reg)) seenRegions.Add(reg.Trim());

                if (it.ProductionYear.HasValue && it.ProductionYear.Value >= 1920)
                {
                    seenDecades.Add((it.ProductionYear.Value / 10) * 10);
                }
            }
        }

        private static string DetectAntiBubbleReason(
            CandidateItem item,
            HashSet<string> seenGenres,
            HashSet<string> seenRegions,
            HashSet<int> seenDecades)
        {
            if (item.Genres != null && item.Genres.Count > 0)
            {
                var nonEmpty = item.Genres.Where(g => !string.IsNullOrWhiteSpace(g)).Select(g => g.Trim()).ToList();
                if (nonEmpty.Count > 0 && nonEmpty.All(g => !seenGenres.Contains(g)))
                {
                    return $"从未涉猎的「{nonEmpty[0]}」高分神作";
                }
            }

            var reg = !string.IsNullOrWhiteSpace(item.Region)
                ? item.Region
                : CalendarContext.NormalizeRegion(item.ProductionLocations);
            if (!string.IsNullOrEmpty(reg) && seenRegions.Count > 0 && !seenRegions.Contains(reg.Trim()))
            {
                return $"从未涉猎的「{reg}」口碑佳作";
            }

            if (item.ProductionYear.HasValue && item.ProductionYear.Value >= 1930 && item.ProductionYear.Value < 2000 && seenDecades.Count > 0)
            {
                var dec = (item.ProductionYear.Value / 10) * 10;
                if (!seenDecades.Contains(dec))
                {
                    return $"尚未探索的 {dec}s 影史经典";
                }
            }

            return string.Empty;
        }

        public static double ComputeBayesianRating(CandidateItem item, double poolMeanRating, double m = 50.0)
        {
            return ComputeBayesianRating(item, poolMeanRating, out _, m);
        }

        /// <summary>
        /// Three-layer Bayesian weighted rating &amp; small-sample outlier protection:
        /// 1) Prefers true vote counts (IMDb dataset votes or Emby TMDB cache / NFO &lt;votes&gt;, strictly &gt; 0)
        ///    with capped prior mean C &lt;= 7.6 and m &gt;= 1.0.
        /// 2) Emby CriticRating is always 0..100 percentage scale (divided by 10.0).
        /// 3) Unverified exact 10.0 ceiling ratings (without CriticRating or VoteCount) always shrink conservatively.
        /// </summary>
        public static double ComputeBayesianRating(CandidateItem item, double poolMeanRating, out bool isLowVoteOutlier, double m = 50.0)
        {
            isLowVoteOutlier = false;
            if (item == null) return poolMeanRating;

            var safeM = Math.Max(1.0, m);
            var raw = item.CommunityRating ?? item.ImdbRating ?? poolMeanRating;
            var priorMean = Math.Min(poolMeanRating, 7.6);
            var hasCritic = item.CriticRating.HasValue && item.CriticRating.Value > 0;
            // Emby stores CriticRating on a 0..100 scale (e.g. Rotten Tomatoes 9% -> 0.9, 89% -> 8.9)
            var critic10 = hasCritic ? Clamp(item.CriticRating.Value / 10.0, 0.0, 10.0) : 0.0;
            var corroborated = hasCritic || item.HasReviewCorroboration || item.GlobalFavoriteUsers >= 2;

            // Choose strongest available real vote count (> 0)
            int? bestVotes = null;
            double bestRaw = raw;
            if (item.ImdbVotes.HasValue && item.ImdbVotes.Value > 0 && item.ImdbRating.HasValue && item.ImdbRating.Value > 0)
            {
                if (!item.VoteCount.HasValue || item.ImdbVotes.Value >= item.VoteCount.Value)
                {
                    bestVotes = item.ImdbVotes.Value;
                    // Guard against small-sample local TMDB rating (e.g. 2 votes = 10.0) inheriting 50k IMDb votes!
                    var lowLocalVotes = !item.VoteCount.HasValue || item.VoteCount.Value < 30;
                    if (item.ImdbVotes.Value >= 200 && lowLocalVotes)
                    {
                        bestRaw = item.CommunityRating.HasValue
                            ? (item.CommunityRating.Value * 0.15 + item.ImdbRating.Value * 0.85)
                            : item.ImdbRating.Value;
                    }
                    else
                    {
                        bestRaw = item.CommunityRating.HasValue
                            ? (item.CommunityRating.Value * 0.55 + item.ImdbRating.Value * 0.45)
                            : item.ImdbRating.Value;
                    }
                }
            }

            if (!bestVotes.HasValue && item.VoteCount.HasValue && item.VoteCount.Value > 0)
            {
                bestVotes = item.VoteCount.Value;
            }

            if (bestVotes.HasValue && bestVotes.Value > 0)
            {
                var v = (double)bestVotes.Value;
                var eff = (v / (v + safeM)) * bestRaw + (safeM / (v + safeM)) * priorMean;
                if (v < 25 && raw >= 9.0 && !corroborated)
                {
                    isLowVoteOutlier = true;
                }

                if (hasCritic)
                {
                    eff = eff * 0.80 + critic10 * 0.20;
                }

                return eff;
            }

            if (hasCritic)
            {
                return raw * 0.78 + critic10 * 0.22;
            }

            if (raw >= 9.95 && item.GlobalFavoriteUsers < 3)
            {
                isLowVoteOutlier = true;
                const double virtualVotes = 5.0;
                return (virtualVotes / (virtualVotes + safeM)) * raw + (safeM / (virtualVotes + safeM)) * priorMean;
            }

            if (!corroborated && raw >= 9.6)
            {
                isLowVoteOutlier = true;
                const double virtualVotes = 18.0;
                return (virtualVotes / (virtualVotes + safeM)) * raw + (safeM / (virtualVotes + safeM)) * priorMean;
            }

            if (!corroborated && raw > priorMean)
            {
                return raw * 0.94 + priorMean * 0.06;
            }

            return raw;
        }

        private static Dictionary<string, double> NormalizeVector(Dictionary<string, double> vec)
        {
            var normSq = vec.Values.Sum(v => v * v);
            if (normSq > 1e-12)
            {
                var inv = 1.0 / Math.Sqrt(normSq);
                foreach (var k in vec.Keys.ToList()) vec[k] *= inv;
            }

            return vec;
        }

        /// <summary>
        /// De-biased Multi-user Item-Item Collaborative Filtering:
        /// Excludes profileUserId from seedUsers (eliminating self-co-occurrence inflation)
        /// and normalizes maxRaw strictly over candidate items in activePoolIds.
        /// </summary>
        private static Dictionary<long, double> ComputeCollaborativeScores(
            List<UserInteraction> interactions,
            HashSet<string> targetUserIds,
            HashSet<long> activePoolIds,
            DateTime nowUtc)
        {
            var result = new Dictionary<long, double>();
            if (interactions.Count < 4) return result;

            var itemUsers = new Dictionary<long, Dictionary<string, double>>();
            var userItems = new Dictionary<string, Dictionary<long, double>>(StringComparer.OrdinalIgnoreCase);

            foreach (var x in interactions)
            {
                var w = InteractionWeight(x, nowUtc);
                if (w <= 0) continue;

                if (!itemUsers.TryGetValue(x.ItemInternalId, out var uMap))
                {
                    uMap = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                    itemUsers[x.ItemInternalId] = uMap;
                }

                if (!uMap.TryGetValue(x.UserId, out var prevW) || w > prevW) uMap[x.UserId] = w;

                if (!userItems.TryGetValue(x.UserId, out var iMap))
                {
                    iMap = new Dictionary<long, double>();
                    userItems[x.UserId] = iMap;
                }

                if (!iMap.TryGetValue(x.ItemInternalId, out var prevIW) || w > prevIW) iMap[x.ItemInternalId] = w;
            }

            if (userItems.Count < 2) return result;

            var hasTargetUsers = targetUserIds != null && targetUserIds.Count > 0;
            var seeds = new Dictionary<long, double>();
            if (hasTargetUsers)
            {
                var combinedSeeds = new Dictionary<long, double>();
                foreach (var tuid in targetUserIds)
                {
                    if (userItems.TryGetValue(tuid, out var myItems) && myItems.Count > 0)
                    {
                        foreach (var kv in myItems)
                        {
                            combinedSeeds[kv.Key] = combinedSeeds.TryGetValue(kv.Key, out var cur) ? cur + kv.Value : kv.Value;
                        }
                    }
                }

                foreach (var kv in combinedSeeds.OrderByDescending(k => k.Value).Take(30)) seeds[kv.Key] = kv.Value;
            }
            else
            {
                var ranked = itemUsers
                    .Select(kv => (ItemId: kv.Key, Users: kv.Value.Count, Score: kv.Value.Values.Sum()))
                    .OrderByDescending(x => x.Users >= 2 ? 1 : 0)
                    .ThenByDescending(x => x.Score)
                    .Take(35);
                foreach (var r in ranked) seeds[r.ItemId] = r.Score;
            }

            if (seeds.Count == 0) return result;

            var itemNorms = new Dictionary<long, double>(itemUsers.Count);
            foreach (var kv in itemUsers)
            {
                itemNorms[kv.Key] = Math.Sqrt(kv.Value.Values.Sum(v => v * v) + 2.0);
            }

            var rawScores = new Dictionary<long, double>();
            foreach (var seedKv in seeds)
            {
                var seedId = seedKv.Key;
                var seedWeight = Math.Log(1.0 + seedKv.Value);
                if (!itemUsers.TryGetValue(seedId, out var seedUsers)) continue;

                var seedNorm = itemNorms[seedId];
                var dotWithSeed = new Dictionary<long, double>();

                foreach (var su in seedUsers)
                {
                    // Critical fix: exclude target user(s) from co-occurrence loop so self/couple overlap doesn't crush peer CF!
                    if (hasTargetUsers && targetUserIds.Contains(su.Key))
                    {
                        continue;
                    }

                    if (!userItems.TryGetValue(su.Key, out var coItems)) continue;
                    var userDamp = 1.0 / Math.Log(2.0 + coItems.Count);
                    foreach (var co in coItems)
                    {
                        if (co.Key == seedId) continue;
                        if (activePoolIds != null && !activePoolIds.Contains(co.Key)) continue;
                        var contrib = su.Value * co.Value * userDamp;
                        dotWithSeed[co.Key] = dotWithSeed.TryGetValue(co.Key, out var cur) ? cur + contrib : contrib;
                    }
                }

                foreach (var d in dotWithSeed)
                {
                    var sim = d.Value / (seedNorm * itemNorms[d.Key]);
                    rawScores[d.Key] = rawScores.TryGetValue(d.Key, out var cur) ? cur + sim * seedWeight : sim * seedWeight;
                }
            }

            if (rawScores.Count == 0) return result;

            var maxRaw = rawScores.Values.Max();
            if (maxRaw > 1e-12)
            {
                foreach (var kv in rawScores) result[kv.Key] = Clamp01(kv.Value / maxRaw);
            }

            return result;
        }

        private static double Dot(Dictionary<string, double> a, Dictionary<string, double> b)
        {
            if (a == null || b == null || a.Count == 0 || b.Count == 0) return 0.0;
            var small = a.Count <= b.Count ? a : b;
            var large = a.Count <= b.Count ? b : a;
            var sum = 0.0;
            foreach (var kv in small)
            {
                if (large.TryGetValue(kv.Key, out var lv)) sum += kv.Value * lv;
            }

            return sum;
        }

        private static double Clamp01(double v) => v < 0.0 ? 0.0 : (v > 1.0 ? 1.0 : v);
        private static double Clamp(double v, double lo, double hi) => v < lo ? lo : (v > hi ? hi : v);
    }
}
