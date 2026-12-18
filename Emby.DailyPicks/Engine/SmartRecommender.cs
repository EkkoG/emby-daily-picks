using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Emby.DailyPicks.Configuration;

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
        public DateTime? LastPlayedDateUtc { get; set; }
    }

    /// <summary>
    /// v5.0 24-Dimension Local Recommendation Pipeline for Emby:
    /// 1) Sparse TF-IDF vectors (genres, cast/directors, studios, tags, cultural region, decade)
    /// 2) Time-decayed implicit positive Taste Profile + Abandoned negative feedback + Post-Binge 14d Bridge + Prior-Year Seasonal Memory
    /// 3) Multi-user Item-Item Collaborative Filtering + Server Buzz (14d peer trending) + Cult Ratio + Filmography Gap
    /// 4) Franchise Continuity &amp; Spoiler Guard + Series Catch-up + Upgrade/Remaster &amp; Nostalgia Rewatch
    /// 5) Calendar/Chinese Lunar holiday + Festival/Awards Season + Weather Mood + TMDB Trending + Weekend pacing + Anniversaries + Cast Birthdays + AV Spec
    /// 6) Explore-Exploit 3-channel mix (with Dusty Gems &amp; Anti-Bubble Wildcard slots) + MMR Diversity Reranking + Movie/Series Ratio
    /// </summary>
    public static class SmartRecommender
    {
        public static List<CandidateItem> SelectSmartTaste(
            PickRule rule,
            IReadOnlyList<CandidateItem> activePool,
            IReadOnlyList<CandidateItem> profileContextItems,
            IReadOnlyList<UserInteraction> interactions,
            HashSet<string> boostTags,
            int targetCount,
            int maxPerLead,
            DateTime todayUtc,
            Random rng,
            ExternalContextInfo externalContext = null)
        {
            if (activePool == null || activePool.Count == 0)
            {
                return new List<CandidateItem>();
            }

            var rich = rule.EnableRichDimensions;
            var todayLocal = todayUtc.ToLocalTime();
            var cal = rich ? CalendarContext.Build(todayLocal) : null;

            // 1. Build unified item dictionary for IDF + feature vectors (eligible pool + interacted history items)
            var allItemsById = new Dictionary<long, CandidateItem>();
            if (profileContextItems != null)
            {
                foreach (var it in profileContextItems)
                {
                    if (it != null && it.InternalId > 0)
                    {
                        allItemsById[it.InternalId] = it;
                    }
                }
            }

            foreach (var it in activePool)
            {
                if (it != null && it.InternalId > 0)
                {
                    allItemsById[it.InternalId] = it;
                }
            }

            var vectors = BuildTfIdfVectors(allItemsById, includeRegion: rich);

            // 2. Partition positive vs abandoned interactions
            var allInteractions = (interactions ?? Array.Empty<UserInteraction>())
                .Where(x => x != null && x.ItemInternalId > 0 && !string.IsNullOrWhiteSpace(x.UserId))
                .ToList();

            var positiveInteractions = allInteractions
                .Where(x => x.IsFavorite || x.Played || x.PlayCount > 0)
                .ToList();

            var abandonedInteractions = rich
                ? allInteractions.Where(x => x.IsAbandoned && !x.IsFavorite && !x.Played).ToList()
                : new List<UserInteraction>();

            var profileVec = BuildUserTasteProfile(positiveInteractions, vectors, rule.ProfileUserId, todayUtc);
            var hasTasteProfile = profileVec.Count > 0;

            var negProfileVec = rich
                ? BuildNegativeProfile(abandonedInteractions, vectors, rule.ProfileUserId)
                : EmptyVec;
            var hasNegProfile = negProfileVec.Count > 0;

            var recentFinishedVec = rich
                ? BuildRecentFinishedProfile(positiveInteractions, vectors, rule.ProfileUserId, todayUtc)
                : EmptyVec;
            var hasRecentFinished = recentFinishedVec.Count > 0;

            // v5.0 Dim 6: Seasonal Personal Memory (same calendar month ±20d in prior years)
            var seasonalMemoryVec = rich
                ? BuildSeasonalMemoryProfile(positiveInteractions, vectors, rule.ProfileUserId, todayUtc)
                : EmptyVec;
            var hasSeasonalMemory = seasonalMemoryVec.Count > 0;

            // v5.0 Dim 1 & 2 & 5: Target user's played items, Filmography Gap creators, and Anti-Bubble unseen taxonomy
            var targetSingleUid = (rule.ProfileUserId ?? string.Empty).Trim();
            var targetInteractions = !string.IsNullOrEmpty(targetSingleUid)
                ? positiveInteractions.Where(x => string.Equals(x.UserId, targetSingleUid, StringComparison.OrdinalIgnoreCase)).ToList()
                : positiveInteractions;

            var targetPlayedIds = new HashSet<long>(
                targetInteractions.Where(x => x.Played || x.PlayCount > 0).Select(x => x.ItemInternalId));

            var franchiseNextIds = new HashSet<long>();
            var franchiseSpoilerIds = new HashSet<long>();
            var filmographyGapCreators = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenGenres = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenRegions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenDecades = new HashSet<int>();

            if (rich)
            {
                ComputeFranchiseContinuity(allItemsById.Values, targetPlayedIds, !string.IsNullOrEmpty(targetSingleUid), franchiseNextIds, franchiseSpoilerIds);
                ComputeFilmographyGapCreators(targetInteractions, allItemsById, !string.IsNullOrEmpty(targetSingleUid), filmographyGapCreators);
                CollectSeenTaxonomy(targetInteractions, allItemsById, seenGenres, seenRegions, seenDecades);
            }

            // 3. Multi-user Item-Item Collaborative Filtering
            var cfScores = ComputeCollaborativeScores(positiveInteractions, rule.ProfileUserId, todayUtc);
            var hasCf = cfScores.Count > 0;

            // 4. Global & peer social stats (plays, favorites, recent 14d peer buzz)
            var globalPlayUsers = new Dictionary<long, HashSet<string>>();
            var globalFavUsers = new Dictionary<long, HashSet<string>>();
            var recentPeerUsers = new Dictionary<long, HashSet<string>>();
            var buzzCutoff = todayUtc.AddDays(-14);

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

                if (rich && x.LastPlayedDateUtc.HasValue && x.LastPlayedDateUtc.Value >= buzzCutoff)
                {
                    if (string.IsNullOrEmpty(targetSingleUid) ||
                        !string.Equals(x.UserId, targetSingleUid, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!recentPeerUsers.TryGetValue(x.ItemInternalId, out var rs))
                        {
                            rs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            recentPeerUsers[x.ItemInternalId] = rs;
                        }

                        rs.Add(x.UserId);
                    }
                }
            }

            // 5. Score every candidate in activePool across all dimensions
            // Pre-compute Bayesian effective rating (vote-count shrinkage + uncorroborated extreme-score guard)
            var rawRatingValues = activePool.Where(c => c.CommunityRating.HasValue).Select(c => c.CommunityRating.Value).ToList();
            var meanRating = rawRatingValues.Count > 0 ? rawRatingValues.Average() : 7.5;

            var effRatingsById = new Dictionary<long, double>(activePool.Count);
            var effRatingList = new List<double>(activePool.Count);
            foreach (var it in activePool)
            {
                var playsPre = Math.Max(it.GlobalPlayUsers, globalPlayUsers.TryGetValue(it.InternalId, out var psp) ? psp.Count : 0);
                var favsPre = Math.Max(it.GlobalFavoriteUsers, globalFavUsers.TryGetValue(it.InternalId, out var fsp) ? fsp.Count : 0);
                it.GlobalPlayUsers = playsPre;
                it.GlobalFavoriteUsers = favsPre;

                var eff = ComputeBayesianRating(it, meanRating, out var isLowVoteOutlier);
                it.EffectiveRating = eff;
                it.IsLowVoteOutlier = isLowVoteOutlier;
                effRatingsById[it.InternalId] = eff;
                effRatingList.Add(eff);
            }

            effRatingList.Sort();
            var minR = effRatingList.Count > 0 ? effRatingList[0] : 5.0;
            var maxR = effRatingList.Count > 0 ? Math.Max(effRatingList[effRatingList.Count - 1], minR + 0.5) : 10.0;
            var topFivePctRating = effRatingList.Count >= 10
                ? Math.Max(8.0, effRatingList[Math.Min(effRatingList.Count - 1, (int)(effRatingList.Count * 0.92))])
                : (effRatingList.Count > 0 ? Math.Max(8.0, effRatingList[effRatingList.Count - 1] - 0.1) : 8.5);
            var dustyCutoff = todayUtc.AddDays(-180);
            var weather = externalContext?.Weather;
            var tmdbTrending = externalContext?.TmdbTrendingKeys;
            var hasHistoryForWildcard = seenGenres.Count >= 2;

            var scored = new List<ScoredCandidate>(activePool.Count);
            foreach (var item in activePool)
            {
                vectors.TryGetValue(item.InternalId, out var vec);
                var taste = (hasTasteProfile && vec != null) ? Dot(vec, profileVec) : 0.0;
                var negSim = (hasNegProfile && vec != null) ? Dot(vec, negProfileVec) : 0.0;
                var postBingeSim = (hasRecentFinished && vec != null) ? Dot(vec, recentFinishedVec) : 0.0;
                var seasonalSim = (hasSeasonalMemory && vec != null) ? Dot(vec, seasonalMemoryVec) : 0.0;
                var cf = cfScores.TryGetValue(item.InternalId, out var cfs) ? cfs : 0.0;

                var plays = item.GlobalPlayUsers;
                var favs = item.GlobalFavoriteUsers;
                var peerBuzz = Math.Max(item.RecentPeerPlayUsers, recentPeerUsers.TryGetValue(item.InternalId, out var rset) ? rset.Count : 0);
                item.RecentPeerPlayUsers = peerBuzz;

                // Quality score [0, 1]: Bayesian vote-weighted rating + boost tags + AV quality spec
                var effRating = effRatingsById[item.InternalId];
                var normRating = Clamp01((effRating - minR) / (maxR - minR));
                var boostBonus = 0.0;
                if (boostTags != null && boostTags.Count > 0 && item.Tags != null)
                {
                    var hits = item.Tags.Count(t => boostTags.Contains(t));
                    if (hits > 0)
                    {
                        boostBonus = Math.Min(0.22 + (hits - 1) * 0.06, 0.32);
                    }
                }

                var avSpecBonus = rich ? Math.Min(0.08, Math.Max(0.0, item.QualitySpecScore) * 0.08) : 0.0;
                var quality = Clamp01(normRating * 0.82 + boostBonus + avSpecBonus + (item.OverviewLength >= 30 ? 0.04 : 0.0));

                // Freshness score [0, 1]: 60-day half-life on DateCreatedUtc
                var freshness = 0.25;
                if (item.DateCreatedUtc.HasValue)
                {
                    var ageDays = Math.Max(0.0, (todayUtc - item.DateCreatedUtc.Value).TotalDays);
                    freshness = Math.Exp(-ageDays * Math.Log(2.0) / 60.0);
                }

                // Rich contextual bonuses (Dimensions 1-14)
                var contextBonus = 0.0;
                var exploreBonus = 0.0;

                if (rich)
                {
                    // Dim 1 & 3: Holiday & Season mood match
                    if (cal != null && cal.SeasonalMoodKeywords.Count > 0)
                    {
                        var genreMatch = item.Genres != null && item.Genres.Any(g => cal.SeasonalMoodKeywords.Contains(g));
                        var tagMatch = item.Tags != null && item.Tags.Any(t => cal.SeasonalMoodKeywords.Contains(t));
                        if (genreMatch || tagMatch)
                        {
                            contextBonus += !string.IsNullOrEmpty(cal.HolidayLabel) ? 0.11 : 0.05;
                        }
                    }

                    // Dim 2: Weekday vs Weekend/Holiday runtime pacing
                    if (cal != null && item.RuntimeMinutes.HasValue && item.RuntimeMinutes.Value > 0)
                    {
                        var rt = item.RuntimeMinutes.Value;
                        if (cal.PreferLongRuntime && (rt >= 135 || string.Equals(item.MediaType, "Series", StringComparison.OrdinalIgnoreCase)))
                        {
                            contextBonus += 0.05;
                        }
                        else if (!cal.PreferLongRuntime && rt >= 75 && rt <= 125)
                        {
                            contextBonus += 0.05;
                        }
                    }

                    // Dim 4: Release anniversary easter egg
                    if (string.IsNullOrEmpty(item.AnniversaryNote))
                    {
                        item.AnniversaryNote = CalendarContext.ComputeAnniversaryNote(item.PremiereDateUtc, item.ProductionYear, todayLocal);
                    }

                    if (!string.IsNullOrEmpty(item.AnniversaryNote))
                    {
                        contextBonus += 0.08;
                        exploreBonus += 0.08;
                    }

                    // Dim 5: Cast/Director birthday easter egg
                    if (!string.IsNullOrEmpty(item.BirthdayPersonNote))
                    {
                        contextBonus += 0.14;
                    }

                    // Dim 6: Post-Binge Bridge (similar to recently finished works in last 14 days)
                    if (postBingeSim >= 0.25)
                    {
                        item.IsPostBingeMatch = true;
                        contextBonus += Math.Min(0.20, postBingeSim * 0.35);
                    }

                    // Dim 9: Dusty Gems (in library >= 180d, 0 plays, high quality)
                    if (plays == 0 && item.DateCreatedUtc.HasValue && item.DateCreatedUtc.Value <= dustyCutoff && normRating >= 0.55)
                    {
                        item.IsDustyGem = true;
                        exploreBonus += 0.18;
                    }

                    // Dim 10: Server Buzz (2+ peers watched/favorited in last 14 days)
                    if (peerBuzz >= 2)
                    {
                        contextBonus += Math.Min(0.18, 0.09 + (peerBuzz - 2) * 0.03);
                    }

                    // Dim 11: Cult Classics (small audience 1..5 plays, >=60% favorite rate)
                    if (plays >= 1 && plays <= 5 && favs >= 1 && ((double)favs / plays) >= 0.6)
                    {
                        item.IsCultGem = true;
                        contextBonus += 0.10;
                        exploreBonus += 0.14;
                    }

                    // Dim 8: Nostalgia Rewatch & v5.0 Upgrade/Remaster Rewatch (both share strict maxRewatchSlots cap)
                    if (item.IsUpgradeRewatch)
                    {
                        contextBonus += 0.20;
                    }
                    else if (item.IsNostalgiaRewatch)
                    {
                        contextBonus += 0.14;
                    }

                    // v5.0 Dim 1: Franchise Continuity (boost next unwatched sequel; guard spoilers on later parts if earlier unseen)
                    if (franchiseNextIds.Contains(item.InternalId))
                    {
                        item.IsFranchiseNext = true;
                        contextBonus += 0.28;
                    }
                    else if (franchiseSpoilerIds.Contains(item.InternalId))
                    {
                        item.IsFranchiseSpoiler = true;
                        contextBonus -= !string.IsNullOrEmpty(targetSingleUid) ? 0.55 : 0.28;
                    }

                    // v5.0 Dim 2: Filmography Gap (unwatched work by an auteur/actor the user frequently watches & favorites)
                    if (!targetPlayedIds.Contains(item.InternalId) && filmographyGapCreators.Count > 0)
                    {
                        var peopleList = (item.People != null && item.People.Count > 0)
                            ? item.People
                            : (!string.IsNullOrWhiteSpace(item.LeadPerson) ? new List<string> { item.LeadPerson } : null);
                        if (peopleList != null)
                        {
                            var creatorHit = peopleList.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p) && filmographyGapCreators.Contains(p));
                            if (!string.IsNullOrEmpty(creatorHit))
                            {
                                item.FilmographyGapCreator = creatorHit;
                                contextBonus += 0.22;
                            }
                        }
                    }

                    // v5.0 Dim 5: Anti-Bubble Wildcard (Top-tier Bayesian masterpiece in a genre/region/decade user has NEVER watched)
                    if (hasHistoryForWildcard && !item.IsFranchiseSpoiler && !item.IsLowVoteOutlier && effRating >= topFivePctRating)
                    {
                        var wildcardReason = DetectAntiBubbleReason(item, seenGenres, seenRegions, seenDecades);
                        if (!string.IsNullOrEmpty(wildcardReason))
                        {
                            item.IsAntiBubbleWildcard = true;
                            item.WildcardReason = wildcardReason;
                            exploreBonus += 0.16;
                        }
                    }

                    // v5.0 Dim 6: Seasonal Personal Memory (prior-year same calendar month habit)
                    if (seasonalSim >= 0.22)
                    {
                        item.IsSeasonalMemoryMatch = true;
                        contextBonus += Math.Min(0.16, seasonalSim * 0.26);
                    }

                    // v5.0 Dim 7: Series Catch-up (user watched >=3 episodes & paused or new episodes arrived)
                    if (item.IsSeriesCatchup)
                    {
                        contextBonus += 0.22;
                    }

                    // v5.0 Dim 8: Local Live Weather Mood (Open-Meteo)
                    if (weather != null && weather.MoodKeywords != null && weather.MoodKeywords.Count > 0)
                    {
                        var wMatch = (item.Genres != null && item.Genres.Any(g => weather.MoodKeywords.Contains(g)))
                                     || (item.Tags != null && item.Tags.Any(t => weather.MoodKeywords.Contains(t)));
                        if (wMatch)
                        {
                            contextBonus += 0.11;
                        }
                    }

                    // v5.0 Dim 9: TMDB Weekly Global Trending Match
                    if (tmdbTrending != null && tmdbTrending.Count > 0 &&
                        !string.IsNullOrEmpty(item.TmdbKey) &&
                        tmdbTrending.Contains(item.TmdbKey))
                    {
                        item.IsTmdbTrending = true;
                        contextBonus += 0.24;
                    }

                    // v5.0 Dim 10: Global Film Festival / Awards Season
                    if (cal != null && !string.IsNullOrEmpty(cal.FestivalLabel))
                    {
                        var reg = !string.IsNullOrWhiteSpace(item.Region)
                            ? item.Region
                            : CalendarContext.NormalizeRegion(item.ProductionLocations);
                        var regMatch = !string.IsNullOrEmpty(reg) && cal.FestivalRegions.Contains(reg);
                        var genMatch = item.Genres != null && item.Genres.Any(g => cal.FestivalGenres.Contains(g));
                        if (regMatch && (genMatch || normRating >= 0.65))
                        {
                            contextBonus += 0.08;
                        }
                    }
                }

                // Serendipity / Explore score [0, 1]
                var underWatched = plays == 0 ? 1.0 : (plays == 1 ? 0.62 : 1.0 / (1.0 + Math.Log(1.0 + plays)));
                var novelty = hasTasteProfile ? Clamp01(1.0 - Math.Abs(taste - 0.18) * 1.1) : 0.65;
                var explore = Clamp01(underWatched * 0.50 + novelty * 0.22 + quality * 0.20 + exploreBonus);

                // Abandoned negative penalty (Dim 7)
                var negPenalty = hasNegProfile ? (0.55 * negSim) : 0.0;

                var jitter = rng.NextDouble();

                double exploitRel;
                if (hasTasteProfile && hasCf)
                {
                    exploitRel = 0.36 * taste + 0.24 * cf + 0.22 * quality + 0.10 * jitter + contextBonus - negPenalty;
                }
                else if (hasTasteProfile)
                {
                    exploitRel = 0.48 * taste + 0.32 * quality + 0.10 * jitter + contextBonus - negPenalty;
                }
                else if (hasCf)
                {
                    exploitRel = 0.42 * cf + 0.38 * quality + 0.12 * jitter + contextBonus - negPenalty;
                }
                else
                {
                    exploitRel = 0.56 * quality + 0.24 * freshness + 0.12 * jitter + contextBonus - negPenalty;
                }

                var freshRel = 0.44 * quality + 0.36 * freshness + 0.12 * jitter + contextBonus * 0.55 - negPenalty;
                var exploreRel = 0.50 * explore + 0.32 * quality + 0.12 * jitter + exploreBonus * 0.4 - negPenalty
                                 - (item.IsFranchiseSpoiler ? 0.45 : 0.0);

                scored.Add(new ScoredCandidate
                {
                    Item = item,
                    Vector = vec ?? EmptyVec,
                    ExploitScore = exploitRel,
                    FreshScore = freshRel,
                    ExploreScore = exploreRel,
                });
            }

            // 6. Channel quotas (Exploit / Fresh / Explore)
            var explorePct = Math.Max(0, Math.Min(60, rule.ExplorationPercent));
            var exploreQuota = (int)Math.Round(targetCount * (explorePct / 100.0));
            var remaining = Math.Max(0, targetCount - exploreQuota);
            var exploitQuota = (int)Math.Round(remaining * 0.68);
            var freshQuota = Math.Max(0, remaining - exploitQuota);

            // 7. Diversity strength (MMR lambda = 1 - diversityStrength)
            var div = Math.Max(0.0, Math.Min(0.8, rule.DiversityStrength));
            var lambda = 1.0 - div;

            // 8. Optional Movie/Series ratio quota when MediaTypes == "Both"
            var isMixed = string.Equals(rule.MediaTypes, "Both", StringComparison.OrdinalIgnoreCase);
            var moviePct = Math.Max(0, Math.Min(100, rule.MovieRatioPercent));
            var enforceMediaRatio = isMixed && moviePct > 0 && moviePct < 100;
            var movieQuota = enforceMediaRatio ? (int)Math.Round(targetCount * (moviePct / 100.0)) : targetCount;
            var seriesQuota = enforceMediaRatio ? Math.Max(0, targetCount - movieQuota) : targetCount;
            var maxRewatchSlots = Math.Max(1, Math.Min(2, targetCount / 12));
            var maxCatchupSlots = Math.Max(1, Math.Min(3, targetCount / 8));
            var wildcardQuota = (rich && hasHistoryForWildcard && targetCount >= 5)
                ? (targetCount >= 24 ? 2 : 1)
                : 0;

            var schedule = BuildChannelSchedule(exploitQuota, freshQuota, exploreQuota);

            var selected = new List<ScoredCandidate>(targetCount);
            var usedIds = new HashSet<long>();
            var leadCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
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

            void RecordPick(ScoredCandidate pick)
            {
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
            }

            ScoredCandidate PickBestMmr(Channel ch, bool strictMedia, bool strictLead, bool strictRewatch, bool onlyWildcard = false)
            {
                ScoredCandidate best = null;
                var bestMmr = double.NegativeInfinity;

                for (var i = 0; i < scored.Count; i++)
                {
                    var cand = scored[i];
                    if (usedIds.Contains(cand.Item.InternalId)) continue;
                    if (onlyWildcard && !cand.Item.IsAntiBubbleWildcard) continue;
                    if (!CanPickMedia(cand.Item, strictMedia) ||
                        !CanPickLead(cand.Item, strictLead) ||
                        !CanPickRewatch(cand.Item, strictRewatch))
                    {
                        continue;
                    }

                    var rel = ch == Channel.Exploit
                        ? cand.ExploitScore
                        : (ch == Channel.Fresh ? cand.FreshScore : cand.ExploreScore);

                    var maxSim = 0.0;
                    for (var j = 0; j < selected.Count; j++)
                    {
                        var sim = Dot(cand.Vector, selected[j].Vector);
                        if (sim > maxSim) maxSim = sim;
                    }

                    var mmr = lambda * rel - (1.0 - lambda) * maxSim;
                    if (mmr > bestMmr)
                    {
                        bestMmr = mmr;
                        best = cand;
                    }
                }

                return best;
            }

            // Reserve dedicated Anti-Bubble Wildcard slot(s) first if available (Dim 5)
            var wildcardPicked = 0;
            for (var w = 0; w < wildcardQuota && selected.Count < targetCount; w++)
            {
                var wp = PickBestMmr(Channel.Explore, strictMedia: true, strictLead: true, strictRewatch: true, onlyWildcard: true)
                         ?? PickBestMmr(Channel.Explore, strictMedia: false, strictLead: true, strictRewatch: true, onlyWildcard: true);
                if (wp == null) break;
                RecordPick(wp);
                wildcardPicked++;
            }

            foreach (var ch in schedule)
            {
                if (selected.Count >= targetCount) break;

                var pick = PickBestMmr(ch, strictMedia: true, strictLead: true, strictRewatch: true)
                           ?? PickBestMmr(ch, strictMedia: true, strictLead: false, strictRewatch: true)
                           ?? PickBestMmr(ch, strictMedia: false, strictLead: true, strictRewatch: true)
                           ?? PickBestMmr(ch, strictMedia: false, strictLead: false, strictRewatch: false);

                if (pick == null) break;
                RecordPick(pick);
            }

            // Move wildcard(s) near the back half so top picks still feel immediately on-taste
            if (wildcardPicked > 0 && selected.Count > wildcardPicked + 2)
            {
                var wilds = selected.Take(wildcardPicked).ToList();
                selected.RemoveRange(0, wildcardPicked);
                var insertAt = Math.Max(1, selected.Count - Math.Min(3, selected.Count / 3));
                selected.InsertRange(insertAt, wilds);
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
        }

        private static readonly Dictionary<string, double> EmptyVec =
            new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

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
                        feats["p:" + p.Trim()] = idx == 0 ? 1.45 : (idx <= 2 ? 1.1 : 0.85);
                        idx++;
                        if (idx >= 5) break;
                    }
                }

                if (it.Studios != null)
                {
                    foreach (var s in it.Studios.Take(2))
                    {
                        if (!string.IsNullOrWhiteSpace(s)) feats["s:" + s.Trim()] = 1.1;
                    }
                }

                if (it.Tags != null)
                {
                    foreach (var t in it.Tags.Take(6))
                    {
                        if (!string.IsNullOrWhiteSpace(t)) feats["t:" + t.Trim()] = 1.15;
                    }
                }

                if (includeRegion)
                {
                    var reg = !string.IsNullOrWhiteSpace(it.Region)
                        ? it.Region
                        : CalendarContext.NormalizeRegion(it.ProductionLocations);
                    if (!string.IsNullOrWhiteSpace(reg))
                    {
                        feats["r:" + reg.Trim()] = 0.95;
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

        private static double InteractionWeight(UserInteraction x, DateTime todayUtc)
        {
            var w = 0.0;
            if (x.IsFavorite) w += 5.0;
            if (x.PlayCount >= 2) w += 3.2;
            else if (x.Played || x.PlayCount == 1) w += 1.8;
            if (w <= 0) return 0.0;

            if (x.LastPlayedDateUtc.HasValue)
            {
                var days = Math.Max(0.0, (todayUtc - x.LastPlayedDateUtc.Value).TotalDays);
                var decay = 0.35 + 0.65 * Math.Exp(-days / 90.0);
                w = x.IsFavorite ? (w * (0.65 + 0.35 * decay)) : (w * decay);
            }

            return w;
        }

        private static Dictionary<string, double> BuildUserTasteProfile(
            List<UserInteraction> interactions,
            Dictionary<long, Dictionary<string, double>> vectors,
            string profileUserId,
            DateTime todayUtc)
        {
            var profile = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            if (interactions.Count == 0) return profile;

            var targetSingleUser = !string.IsNullOrWhiteSpace(profileUserId);
            var perUserTotals = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var weightedRows = new List<(string UserId, long ItemId, double Weight)>();

            foreach (var x in interactions)
            {
                if (targetSingleUser && !string.Equals(x.UserId, profileUserId, StringComparison.OrdinalIgnoreCase)) continue;
                if (!vectors.ContainsKey(x.ItemInternalId)) continue;
                var w = InteractionWeight(x, todayUtc);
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

        private static Dictionary<string, double> BuildNegativeProfile(
            List<UserInteraction> abandoned,
            Dictionary<long, Dictionary<string, double>> vectors,
            string profileUserId)
        {
            var profile = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            if (abandoned == null || abandoned.Count == 0) return profile;

            var targetSingleUser = !string.IsNullOrWhiteSpace(profileUserId);
            foreach (var x in abandoned)
            {
                if (targetSingleUser && !string.Equals(x.UserId, profileUserId, StringComparison.OrdinalIgnoreCase)) continue;
                if (!vectors.TryGetValue(x.ItemInternalId, out var vec)) continue;
                foreach (var kv in vec)
                {
                    profile[kv.Key] = profile.TryGetValue(kv.Key, out var cur) ? cur + kv.Value : kv.Value;
                }
            }

            return NormalizeVector(profile);
        }

        private static Dictionary<string, double> BuildRecentFinishedProfile(
            List<UserInteraction> positive,
            Dictionary<long, Dictionary<string, double>> vectors,
            string profileUserId,
            DateTime todayUtc)
        {
            var profile = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            if (positive == null || positive.Count == 0) return profile;

            var cutoff = todayUtc.AddDays(-14);
            var targetSingleUser = !string.IsNullOrWhiteSpace(profileUserId);

            foreach (var x in positive)
            {
                if (!x.Played || !x.LastPlayedDateUtc.HasValue || x.LastPlayedDateUtc.Value < cutoff) continue;
                if (targetSingleUser && !string.Equals(x.UserId, profileUserId, StringComparison.OrdinalIgnoreCase)) continue;
                if (!vectors.TryGetValue(x.ItemInternalId, out var vec)) continue;
                var recency = 1.0 + Math.Max(0.0, 14.0 - (todayUtc - x.LastPlayedDateUtc.Value).TotalDays) / 14.0;
                foreach (var kv in vec)
                {
                    profile[kv.Key] = profile.TryGetValue(kv.Key, out var cur) ? cur + kv.Value * recency : kv.Value * recency;
                }
            }

            return NormalizeVector(profile);
        }

        private static Dictionary<string, double> BuildSeasonalMemoryProfile(
            List<UserInteraction> positive,
            Dictionary<long, Dictionary<string, double>> vectors,
            string profileUserId,
            DateTime todayUtc)
        {
            var profile = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            if (positive == null || positive.Count == 0) return profile;

            var targetSingleUser = !string.IsNullOrWhiteSpace(profileUserId);
            var todayDoy = todayUtc.DayOfYear;

            foreach (var x in positive)
            {
                if (!x.LastPlayedDateUtc.HasValue) continue;
                var lp = x.LastPlayedDateUtc.Value;
                if (lp.Year >= todayUtc.Year) continue;
                if (targetSingleUser && !string.Equals(x.UserId, profileUserId, StringComparison.OrdinalIgnoreCase)) continue;
                if (!vectors.TryGetValue(x.ItemInternalId, out var vec)) continue;

                var delta = Math.Abs(lp.DayOfYear - todayDoy);
                var circularDelta = Math.Min(delta, 365 - delta);
                if (circularDelta > 20) continue;

                var weight = (x.IsFavorite ? 2.0 : 1.0) * (1.0 - circularDelta / 25.0);
                foreach (var kv in vec)
                {
                    profile[kv.Key] = profile.TryGetValue(kv.Key, out var cur) ? cur + kv.Value * weight : kv.Value * weight;
                }
            }

            return NormalizeVector(profile);
        }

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
                var ordered = kv.Value
                    .OrderBy(x => x.FranchiseOrder)
                    .ThenBy(x => x.ProductionYear ?? int.MaxValue)
                    .ToList();
                if (ordered.Count < 2) continue;

                // Find highest watched order index in this franchise
                var highestPlayedIdx = -1;
                for (var i = 0; i < ordered.Count; i++)
                {
                    if (targetPlayedIds.Contains(ordered[i].InternalId))
                    {
                        highestPlayedIdx = i;
                    }
                }

                if (highestPlayedIdx >= 0)
                {
                    // Next unwatched entry right after highestPlayedIdx gets FranchiseNext boost!
                    if (highestPlayedIdx + 1 < ordered.Count)
                    {
                        franchiseNextIds.Add(ordered[highestPlayedIdx + 1].InternalId);
                    }

                    // Entries skipping ahead (highestPlayedIdx + 2 and beyond) get spoiler guard
                    for (var i = highestPlayedIdx + 2; i < ordered.Count; i++)
                    {
                        franchiseSpoilerIds.Add(ordered[i].InternalId);
                    }
                }
                else
                {
                    // User hasn't watched part 1 yet -> guard parts 2+ against jumping mid-franchise
                    for (var i = 1; i < ordered.Count; i++)
                    {
                        if (isSingleUser || ordered[i].FranchiseOrder >= 2)
                        {
                            franchiseSpoilerIds.Add(ordered[i].InternalId);
                        }
                    }
                }
            }
        }

        private static void ComputeFilmographyGapCreators(
            List<UserInteraction> targetInteractions,
            Dictionary<long, CandidateItem> allItemsById,
            bool isSingleUser,
            HashSet<string> creatorsOut)
        {
            if (targetInteractions == null || targetInteractions.Count == 0) return;

            var watchedByPerson = new Dictionary<string, HashSet<long>>(StringComparer.OrdinalIgnoreCase);
            var favByPerson = new Dictionary<string, HashSet<long>>(StringComparer.OrdinalIgnoreCase);

            foreach (var x in targetInteractions)
            {
                if (!allItemsById.TryGetValue(x.ItemInternalId, out var it)) continue;
                var people = (it.People != null && it.People.Count > 0)
                    ? it.People
                    : (!string.IsNullOrWhiteSpace(it.LeadPerson) ? new List<string> { it.LeadPerson } : null);
                if (people == null) continue;

                foreach (var p in people.Take(4))
                {
                    if (string.IsNullOrWhiteSpace(p)) continue;
                    var name = p.Trim();
                    if (!watchedByPerson.TryGetValue(name, out var wset))
                    {
                        wset = new HashSet<long>();
                        watchedByPerson[name] = wset;
                    }

                    wset.Add(x.ItemInternalId);

                    if (x.IsFavorite)
                    {
                        if (!favByPerson.TryGetValue(name, out var fset))
                        {
                            fset = new HashSet<long>();
                            favByPerson[name] = fset;
                        }

                        fset.Add(x.ItemInternalId);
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
                    creatorsOut.Add(kv.Key);
                }
            }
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
                var unseenGenre = item.Genres.FirstOrDefault(g => !string.IsNullOrWhiteSpace(g) && !seenGenres.Contains(g.Trim()));
                if (!string.IsNullOrEmpty(unseenGenre) && item.Genres.All(g => !seenGenres.Contains(g.Trim())))
                {
                    return $"从未涉猎的「{unseenGenre}」高分神作";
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
        /// 1) When true VoteCount is known (from Emby TMDB cache or NFO &lt;votes&gt;), apply IMDB Bayesian shrinkage:
        ///    R_eff = (v / (v + m)) * R + (m / (v + m)) * C
        /// 2) When VoteCount is unavailable, use CriticRating / review corroboration / local play consensus as confidence proof.
        /// 3) Uncorroborated extreme ratings (&gt;= 9.4, especially exact 10.0) are shrunk conservatively toward pool mean
        ///    so 1-2 vote 10.0 outliers never outrank verified classics.
        /// </summary>
        public static double ComputeBayesianRating(CandidateItem item, double poolMeanRating, out bool isLowVoteOutlier, double m = 50.0)
        {
            isLowVoteOutlier = false;
            if (item == null) return poolMeanRating;

            var raw = item.CommunityRating ?? poolMeanRating;
            var priorMean = Math.Min(poolMeanRating, 7.6);
            var hasCritic = item.CriticRating.HasValue && item.CriticRating.Value > 0;
            var critic10 = hasCritic
                ? (item.CriticRating.Value > 10.0 ? item.CriticRating.Value / 10.0 : item.CriticRating.Value)
                : 0.0;
            var corroborated = hasCritic || item.HasReviewCorroboration || item.GlobalPlayUsers >= 2 || item.GlobalFavoriteUsers >= 1;

            double eff;
            if (item.VoteCount.HasValue && item.VoteCount.Value >= 0)
            {
                var v = (double)item.VoteCount.Value;
                eff = (v / (v + m)) * raw + (m / (v + m)) * priorMean;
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

            // No VoteCount available: fall back to confidence-based shrinkage
            if (hasCritic)
            {
                return raw * 0.78 + critic10 * 0.22;
            }

            // Exact 10.0 without VoteCount or CriticRating is almost always a 1-3 vote 5-star ceiling artifact
            if (raw >= 9.95 && item.GlobalFavoriteUsers < 3)
            {
                isLowVoteOutlier = true;
                const double virtualVotes = 5.0;
                return (virtualVotes / (virtualVotes + m)) * raw + (m / (virtualVotes + m)) * priorMean;
            }

            if (!corroborated && raw >= 9.6)
            {
                // Unverified 9.6-9.94 without CriticRating/corroboration is almost always a tiny-sample outlier
                isLowVoteOutlier = true;
                const double virtualVotes = 18.0;
                return (virtualVotes / (virtualVotes + m)) * raw + (m / (virtualVotes + m)) * priorMean;
            }

            if (!corroborated && raw > priorMean)
            {
                // Gentle stabilization for unverified above-prior ratings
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

        private static Dictionary<long, double> ComputeCollaborativeScores(
            List<UserInteraction> interactions,
            string profileUserId,
            DateTime todayUtc)
        {
            var result = new Dictionary<long, double>();
            if (interactions.Count < 4) return result;

            var itemUsers = new Dictionary<long, Dictionary<string, double>>();
            var userItems = new Dictionary<string, Dictionary<long, double>>(StringComparer.OrdinalIgnoreCase);

            foreach (var x in interactions)
            {
                var w = InteractionWeight(x, todayUtc);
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

            var seeds = new Dictionary<long, double>();
            if (!string.IsNullOrWhiteSpace(profileUserId) &&
                userItems.TryGetValue(profileUserId, out var myItems) &&
                myItems.Count > 0)
            {
                foreach (var kv in myItems.OrderByDescending(k => k.Value).Take(30)) seeds[kv.Key] = kv.Value;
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
                    if (!userItems.TryGetValue(su.Key, out var coItems)) continue;
                    var userDamp = 1.0 / Math.Log(2.0 + coItems.Count);
                    foreach (var co in coItems)
                    {
                        if (co.Key == seedId) continue;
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
    }
}
