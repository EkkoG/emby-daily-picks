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
        public DateTime? LastPlayedDateUtc { get; set; }
    }

    /// <summary>
    /// Industrial-grade local recommendation pipeline for Emby libraries:
    /// 1) Sparse TF-IDF item feature vectors (genres, cast/directors, studios, tags, decade)
    /// 2) Time-decayed implicit-feedback Taste Profile (single-user or user-normalized collective)
    /// 3) Multi-user Item-Item Collaborative Filtering (cosine with popularity shrinkage)
    /// 4) Explore-Exploit 3-channel scoring (Taste+CF / Freshness+Quality / Hidden-Gem Serendipity)
    /// 5) MMR (Maximal Marginal Relevance) greedy diversity reranking + exact Movie/Series ratio control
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

            var vectors = BuildTfIdfVectors(allItemsById);

            // 2. Build implicit-feedback weights per (user, item)
            var cleanInteractions = (interactions ?? Array.Empty<UserInteraction>())
                .Where(x => x != null && x.ItemInternalId > 0 && !string.IsNullOrWhiteSpace(x.UserId) && (x.IsFavorite || x.Played || x.PlayCount > 0))
                .ToList();

            var profileVec = BuildUserTasteProfile(cleanInteractions, vectors, rule.ProfileUserId, todayUtc);
            var hasTasteProfile = profileVec.Count > 0;

            // 3. Build Item-Item Collaborative Filtering scores
            var cfScores = ComputeCollaborativeScores(cleanInteractions, rule.ProfileUserId, todayUtc);
            var hasCf = cfScores.Count > 0;

            // 4. Global item play/favorite stats (from interactions or pre-populated fields)
            var globalPlayCount = new Dictionary<long, int>();
            foreach (var x in cleanInteractions)
            {
                if (x.Played || x.PlayCount > 0 || x.IsFavorite)
                {
                    globalPlayCount[x.ItemInternalId] = globalPlayCount.TryGetValue(x.ItemInternalId, out var c) ? c + 1 : 1;
                }
            }

            // 5. Score every candidate in activePool across Quality, Freshness, Taste, CF, Explore
            var ratingValues = activePool.Where(c => c.CommunityRating.HasValue).Select(c => c.CommunityRating.Value).ToList();
            var meanRating = ratingValues.Count > 0 ? ratingValues.Average() : 7.5;
            var minR = ratingValues.Count > 0 ? ratingValues.Min() : 5.0;
            var maxR = ratingValues.Count > 0 ? Math.Max(ratingValues.Max(), minR + 0.5) : 10.0;

            var scored = new List<ScoredCandidate>(activePool.Count);
            foreach (var item in activePool)
            {
                vectors.TryGetValue(item.InternalId, out var vec);
                var taste = (hasTasteProfile && vec != null) ? Dot(vec, profileVec) : 0.0;
                var cf = cfScores.TryGetValue(item.InternalId, out var cfs) ? cfs : 0.0;

                // Quality score [0, 1]: normalized rating + critic rating + boost tags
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

                var quality = Clamp01(normRating * 0.85 + boostBonus + (item.OverviewLength >= 30 ? 0.05 : 0.0));

                // Freshness score [0, 1]: exponential decay with 60-day half-life on DateCreatedUtc
                var freshness = 0.25;
                if (item.DateCreatedUtc.HasValue)
                {
                    var ageDays = Math.Max(0.0, (todayUtc - item.DateCreatedUtc.Value).TotalDays);
                    freshness = Math.Exp(-ageDays * Math.Log(2.0) / 60.0);
                }

                // Serendipity / Explore score [0, 1]: rewards high-quality under-watched & novel items
                var plays = Math.Max(item.GlobalPlayUsers, globalPlayCount.TryGetValue(item.InternalId, out var gp) ? gp : 0);
                var underWatched = plays == 0 ? 1.0 : (plays == 1 ? 0.62 : 1.0 / (1.0 + Math.Log(1.0 + plays)));
                var novelty = hasTasteProfile ? Clamp01(1.0 - Math.Abs(taste - 0.18) * 1.1) : 0.65;
                var explore = Clamp01(underWatched * 0.55 + novelty * 0.25 + quality * 0.20);

                // Small daily jitter so ties and close neighbors rotate organically across days
                var jitter = rng.NextDouble();

                double exploitRel;
                if (hasTasteProfile && hasCf)
                {
                    exploitRel = 0.40 * taste + 0.26 * cf + 0.24 * quality + 0.10 * jitter;
                }
                else if (hasTasteProfile)
                {
                    exploitRel = 0.54 * taste + 0.34 * quality + 0.12 * jitter;
                }
                else if (hasCf)
                {
                    exploitRel = 0.46 * cf + 0.40 * quality + 0.14 * jitter;
                }
                else
                {
                    // Cold-start fallback (brand-new Emby server with zero watch history)
                    exploitRel = 0.60 * quality + 0.25 * freshness + 0.15 * jitter;
                }

                var freshRel = 0.48 * quality + 0.38 * freshness + 0.14 * jitter;
                var exploreRel = 0.52 * explore + 0.34 * quality + 0.14 * jitter;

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

            // Build interleaved channel schedule so MMR balances all 3 channels seamlessly
            var schedule = BuildChannelSchedule(exploitQuota, freshQuota, exploreQuota);

            var selected = new List<ScoredCandidate>(targetCount);
            var usedIds = new HashSet<long>();
            var leadCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var pickedMovies = 0;
            var pickedSeries = 0;

            bool CanPickMedia(CandidateItem it, bool strictMedia)
            {
                if (!strictMedia || !enforceMediaRatio)
                {
                    return true;
                }

                var isSeries = string.Equals(it.MediaType, "Series", StringComparison.OrdinalIgnoreCase);
                return isSeries ? pickedSeries < seriesQuota : pickedMovies < movieQuota;
            }

            bool CanPickLead(CandidateItem it, bool strictLead)
            {
                if (!strictLead || maxPerLead <= 0 || string.IsNullOrWhiteSpace(it.LeadPerson))
                {
                    return true;
                }

                return !leadCounts.TryGetValue(it.LeadPerson, out var cnt) || cnt < maxPerLead;
            }

            ScoredCandidate PickBestMmr(Channel ch, bool strictMedia, bool strictLead)
            {
                ScoredCandidate best = null;
                var bestMmr = double.NegativeInfinity;

                for (var i = 0; i < scored.Count; i++)
                {
                    var cand = scored[i];
                    if (usedIds.Contains(cand.Item.InternalId))
                    {
                        continue;
                    }

                    if (!CanPickMedia(cand.Item, strictMedia) || !CanPickLead(cand.Item, strictLead))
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
                        if (sim > maxSim)
                        {
                            maxSim = sim;
                        }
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
                if (selected.Count >= targetCount)
                {
                    break;
                }

                // Try strict (media ratio + lead cap) -> relax lead cap -> relax media ratio
                var pick = PickBestMmr(ch, strictMedia: true, strictLead: true)
                           ?? PickBestMmr(ch, strictMedia: true, strictLead: false)
                           ?? PickBestMmr(ch, strictMedia: false, strictLead: true)
                           ?? PickBestMmr(ch, strictMedia: false, strictLead: false);

                if (pick == null)
                {
                    break;
                }

                selected.Add(pick);
                usedIds.Add(pick.Item.InternalId);
                if (string.Equals(pick.Item.MediaType, "Series", StringComparison.OrdinalIgnoreCase))
                {
                    pickedSeries++;
                }
                else
                {
                    pickedMovies++;
                }

                if (!string.IsNullOrWhiteSpace(pick.Item.LeadPerson))
                {
                    leadCounts[pick.Item.LeadPerson] =
                        leadCounts.TryGetValue(pick.Item.LeadPerson, out var cnt) ? cnt + 1 : 1;
                }
            }

            return selected.Select(x => x.Item).ToList();
        }

        private enum Channel
        {
            Exploit,
            Fresh,
            Explore,
        }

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
            Dictionary<long, CandidateItem> itemsById)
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
                        if (!string.IsNullOrWhiteSpace(g))
                        {
                            feats["g:" + g.Trim()] = 1.0;
                        }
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
                        if (string.IsNullOrWhiteSpace(p))
                        {
                            continue;
                        }

                        // Lead cast/director weighted higher than supporting cast
                        feats["p:" + p.Trim()] = idx == 0 ? 1.45 : (idx <= 2 ? 1.1 : 0.85);
                        idx++;
                        if (idx >= 5)
                        {
                            break;
                        }
                    }
                }

                if (it.Studios != null)
                {
                    foreach (var s in it.Studios.Take(2))
                    {
                        if (!string.IsNullOrWhiteSpace(s))
                        {
                            feats["s:" + s.Trim()] = 1.1;
                        }
                    }
                }

                if (it.Tags != null)
                {
                    foreach (var t in it.Tags.Take(6))
                    {
                        if (!string.IsNullOrWhiteSpace(t))
                        {
                            feats["t:" + t.Trim()] = 1.15;
                        }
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
                    foreach (var k in vec.Keys.ToList())
                    {
                        vec[k] *= invNorm;
                    }
                }

                normalized[kv.Key] = vec;
            }

            return normalized;
        }

        private static double InteractionWeight(UserInteraction x, DateTime todayUtc)
        {
            var w = 0.0;
            if (x.IsFavorite)
            {
                w += 5.0;
            }

            if (x.PlayCount >= 2)
            {
                w += 3.2;
            }
            else if (x.Played || x.PlayCount == 1)
            {
                w += 1.8;
            }

            if (w <= 0)
            {
                return 0.0;
            }

            if (x.LastPlayedDateUtc.HasValue)
            {
                var days = Math.Max(0.0, (todayUtc - x.LastPlayedDateUtc.Value).TotalDays);
                var decay = 0.35 + 0.65 * Math.Exp(-days / 90.0);
                // Favorites remain durable signals even if older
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
            if (interactions.Count == 0)
            {
                return profile;
            }

            var targetSingleUser = !string.IsNullOrWhiteSpace(profileUserId);
            var perUserTotals = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            var weightedRows = new List<(string UserId, long ItemId, double Weight)>();

            foreach (var x in interactions)
            {
                if (targetSingleUser && !string.Equals(x.UserId, profileUserId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!vectors.ContainsKey(x.ItemInternalId))
                {
                    continue;
                }

                var w = InteractionWeight(x, todayUtc);
                if (w <= 0)
                {
                    continue;
                }

                weightedRows.Add((x.UserId, x.ItemInternalId, w));
                perUserTotals[x.UserId] = perUserTotals.TryGetValue(x.UserId, out var cur) ? cur + w : w;
            }

            foreach (var (uid, iid, w) in weightedRows)
            {
                // In collective multi-user mode, normalize each user's total weight so power users don't drown out others
                var scale = targetSingleUser ? 1.0 : (1.0 / Math.Sqrt(Math.Max(1.0, perUserTotals[uid])));
                var effW = w * scale;
                var vec = vectors[iid];
                foreach (var kv in vec)
                {
                    profile[kv.Key] = profile.TryGetValue(kv.Key, out var cur) ? cur + kv.Value * effW : kv.Value * effW;
                }
            }

            var normSq = profile.Values.Sum(v => v * v);
            if (normSq > 1e-12)
            {
                var inv = 1.0 / Math.Sqrt(normSq);
                foreach (var k in profile.Keys.ToList())
                {
                    profile[k] *= inv;
                }
            }

            return profile;
        }

        private static Dictionary<long, double> ComputeCollaborativeScores(
            List<UserInteraction> interactions,
            string profileUserId,
            DateTime todayUtc)
        {
            var result = new Dictionary<long, double>();
            if (interactions.Count < 4)
            {
                return result;
            }

            // Build item -> { userId -> weight } and user -> { itemId -> weight }
            var itemUsers = new Dictionary<long, Dictionary<string, double>>();
            var userItems = new Dictionary<string, Dictionary<long, double>>(StringComparer.OrdinalIgnoreCase);

            foreach (var x in interactions)
            {
                var w = InteractionWeight(x, todayUtc);
                if (w <= 0)
                {
                    continue;
                }

                if (!itemUsers.TryGetValue(x.ItemInternalId, out var uMap))
                {
                    uMap = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                    itemUsers[x.ItemInternalId] = uMap;
                }

                if (!uMap.TryGetValue(x.UserId, out var prevW) || w > prevW)
                {
                    uMap[x.UserId] = w;
                }

                if (!userItems.TryGetValue(x.UserId, out var iMap))
                {
                    iMap = new Dictionary<long, double>();
                    userItems[x.UserId] = iMap;
                }

                if (!iMap.TryGetValue(x.ItemInternalId, out var prevIW) || w > prevIW)
                {
                    iMap[x.ItemInternalId] = w;
                }
            }

            // Need at least 2 distinct users for collaborative filtering
            if (userItems.Count < 2)
            {
                return result;
            }

            // Select seed items (user's top positives, or server consensus top positives in shared mode)
            var seeds = new Dictionary<long, double>();
            if (!string.IsNullOrWhiteSpace(profileUserId) &&
                userItems.TryGetValue(profileUserId, out var myItems) &&
                myItems.Count > 0)
            {
                foreach (var kv in myItems.OrderByDescending(k => k.Value).Take(30))
                {
                    seeds[kv.Key] = kv.Value;
                }
            }
            else
            {
                // Collective consensus seeds: items liked/played by >= 2 users (or top weighted)
                var ranked = itemUsers
                    .Select(kv => (ItemId: kv.Key, Users: kv.Value.Count, Score: kv.Value.Values.Sum()))
                    .OrderByDescending(x => x.Users >= 2 ? 1 : 0)
                    .ThenByDescending(x => x.Score)
                    .Take(35);

                foreach (var r in ranked)
                {
                    seeds[r.ItemId] = r.Score;
                }
            }

            if (seeds.Count == 0)
            {
                return result;
            }

            // Precompute L2 norms of item user vectors (with shrinkage +2 to damp 1-user noise)
            var itemNorms = new Dictionary<long, double>(itemUsers.Count);
            foreach (var kv in itemUsers)
            {
                var sq = kv.Value.Values.Sum(v => v * v);
                itemNorms[kv.Key] = Math.Sqrt(sq + 2.0);
            }

            // Accumulate co-occurrence similarity for every candidate item via inverted user index
            var rawScores = new Dictionary<long, double>();
            foreach (var seedKv in seeds)
            {
                var seedId = seedKv.Key;
                var seedWeight = Math.Log(1.0 + seedKv.Value);
                if (!itemUsers.TryGetValue(seedId, out var seedUsers))
                {
                    continue;
                }

                var seedNorm = itemNorms[seedId];
                var dotWithSeed = new Dictionary<long, double>();

                foreach (var su in seedUsers)
                {
                    if (!userItems.TryGetValue(su.Key, out var coItems))
                    {
                        continue;
                    }

                    // Dampen hyper-active users (log penalty)
                    var userDamp = 1.0 / Math.Log(2.0 + coItems.Count);
                    foreach (var co in coItems)
                    {
                        if (co.Key == seedId)
                        {
                            continue;
                        }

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

            if (rawScores.Count == 0)
            {
                return result;
            }

            var maxRaw = rawScores.Values.Max();
            if (maxRaw > 1e-12)
            {
                foreach (var kv in rawScores)
                {
                    result[kv.Key] = Clamp01(kv.Value / maxRaw);
                }
            }

            return result;
        }

        private static double Dot(Dictionary<string, double> a, Dictionary<string, double> b)
        {
            if (a == null || b == null || a.Count == 0 || b.Count == 0)
            {
                return 0.0;
            }

            var small = a.Count <= b.Count ? a : b;
            var large = a.Count <= b.Count ? b : a;
            var sum = 0.0;
            foreach (var kv in small)
            {
                if (large.TryGetValue(kv.Key, out var lv))
                {
                    sum += kv.Value * lv;
                }
            }

            return sum;
        }

        private static double Clamp01(double v)
        {
            if (v < 0.0) return 0.0;
            if (v > 1.0) return 1.0;
            return v;
        }
    }
}
