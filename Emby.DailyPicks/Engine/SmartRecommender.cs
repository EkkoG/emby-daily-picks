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
    /// v4.0 All-Dimensions Local Recommendation Pipeline for Emby:
    /// 1) Sparse TF-IDF vectors (genres, cast/directors, studios, tags, cultural region, decade)
    /// 2) Time-decayed implicit positive Taste Profile + Abandoned negative feedback vector + Post-Binge 14d Bridge
    /// 3) Multi-user Item-Item Collaborative Filtering + Server Buzz (14d peer trending) + Cult Ratio (high fav/play)
    /// 4) Calendar/Chinese Lunar holiday + Season + Weekday/Weekend runtime pacing + Anniversaries + Cast Birthdays + AV Spec
    /// 5) Explore-Exploit 3-channel mix (with Dusty Gems &amp; capped Nostalgia Rewatch) + MMR Diversity Reranking + Movie/Series Ratio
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
            Random rng)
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

            // 3. Multi-user Item-Item Collaborative Filtering
            var cfScores = ComputeCollaborativeScores(positiveInteractions, rule.ProfileUserId, todayUtc);
            var hasCf = cfScores.Count > 0;

            // 4. Global & peer social stats (plays, favorites, recent 14d peer buzz)
            var globalPlayUsers = new Dictionary<long, HashSet<string>>();
            var globalFavUsers = new Dictionary<long, HashSet<string>>();
            var recentPeerUsers = new Dictionary<long, HashSet<string>>();
            var buzzCutoff = todayUtc.AddDays(-14);
            var targetSingleUid = (rule.ProfileUserId ?? string.Empty).Trim();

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
            var ratingValues = activePool.Where(c => c.CommunityRating.HasValue).Select(c => c.CommunityRating.Value).ToList();
            var meanRating = ratingValues.Count > 0 ? ratingValues.Average() : 7.5;
            var minR = ratingValues.Count > 0 ? ratingValues.Min() : 5.0;
            var maxR = ratingValues.Count > 0 ? Math.Max(ratingValues.Max(), minR + 0.5) : 10.0;
            var dustyCutoff = todayUtc.AddDays(-180);

            var scored = new List<ScoredCandidate>(activePool.Count);
            foreach (var item in activePool)
            {
                vectors.TryGetValue(item.InternalId, out var vec);
                var taste = (hasTasteProfile && vec != null) ? Dot(vec, profileVec) : 0.0;
                var negSim = (hasNegProfile && vec != null) ? Dot(vec, negProfileVec) : 0.0;
                var postBingeSim = (hasRecentFinished && vec != null) ? Dot(vec, recentFinishedVec) : 0.0;
                var cf = cfScores.TryGetValue(item.InternalId, out var cfs) ? cfs : 0.0;

                var plays = Math.Max(item.GlobalPlayUsers, globalPlayUsers.TryGetValue(item.InternalId, out var pset) ? pset.Count : 0);
                var favs = Math.Max(item.GlobalFavoriteUsers, globalFavUsers.TryGetValue(item.InternalId, out var fset) ? fset.Count : 0);
                var peerBuzz = Math.Max(item.RecentPeerPlayUsers, recentPeerUsers.TryGetValue(item.InternalId, out var rset) ? rset.Count : 0);

                item.GlobalPlayUsers = plays;
                item.GlobalFavoriteUsers = favs;
                item.RecentPeerPlayUsers = peerBuzz;

                // Quality score [0, 1]: rating + critic + boost tags + AV quality spec
                var effRating = item.CommunityRating ?? meanRating;
                if (item.CriticRating.HasValue && item.CriticRating.Value > 0)
                {
                    var critic10 = item.CriticRating.Value > 10.0 ? item.CriticRating.Value / 10.0 : item.CriticRating.Value;
                    effRating = effRating * 0.78 + critic10 * 0.22;
                }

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

                    // Dim 8: Nostalgia Rewatch boost (capped strictly to max 2 items during selection)
                    if (item.IsNostalgiaRewatch)
                    {
                        contextBonus += 0.14;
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

                var freshRel = 0.44 * quality + 0.36 * freshness + 0.12 * jitter + contextBonus * 0.5 - negPenalty;
                var exploreRel = 0.50 * explore + 0.32 * quality + 0.12 * jitter + exploreBonus * 0.4 - negPenalty;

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

            var schedule = BuildChannelSchedule(exploitQuota, freshQuota, exploreQuota);

            var selected = new List<ScoredCandidate>(targetCount);
            var usedIds = new HashSet<long>();
            var leadCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var pickedMovies = 0;
            var pickedSeries = 0;
            var pickedRewatches = 0;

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
                return !strictRewatch || !it.IsNostalgiaRewatch || pickedRewatches < maxRewatchSlots;
            }

            ScoredCandidate PickBestMmr(Channel ch, bool strictMedia, bool strictLead, bool strictRewatch)
            {
                ScoredCandidate best = null;
                var bestMmr = double.NegativeInfinity;

                for (var i = 0; i < scored.Count; i++)
                {
                    var cand = scored[i];
                    if (usedIds.Contains(cand.Item.InternalId)) continue;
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

            foreach (var ch in schedule)
            {
                if (selected.Count >= targetCount) break;

                var pick = PickBestMmr(ch, strictMedia: true, strictLead: true, strictRewatch: true)
                           ?? PickBestMmr(ch, strictMedia: true, strictLead: false, strictRewatch: true)
                           ?? PickBestMmr(ch, strictMedia: false, strictLead: true, strictRewatch: true)
                           ?? PickBestMmr(ch, strictMedia: false, strictLead: false, strictRewatch: false);

                if (pick == null) break;

                selected.Add(pick);
                usedIds.Add(pick.Item.InternalId);
                if (string.Equals(pick.Item.MediaType, "Series", StringComparison.OrdinalIgnoreCase)) pickedSeries++;
                else pickedMovies++;
                if (pick.Item.IsNostalgiaRewatch) pickedRewatches++;

                if (!string.IsNullOrWhiteSpace(pick.Item.LeadPerson))
                {
                    leadCounts[pick.Item.LeadPerson] =
                        leadCounts.TryGetValue(pick.Item.LeadPerson, out var cnt) ? cnt + 1 : 1;
                }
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
