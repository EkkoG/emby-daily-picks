using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Emby.DailyPicks.Configuration;

namespace Emby.DailyPicks.Engine
{
    public class WeatherContextInfo
    {
        public string LocationLabel { get; set; } = string.Empty;
        public string ConditionLabel { get; set; } = string.Empty;
        public string CategoryLabel { get; set; } = string.Empty;
        public string MoodHint { get; set; } = string.Empty;
        public HashSet<string> MoodKeywords { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    public class ExternalContextInfo
    {
        public WeatherContextInfo Weather { get; set; }
        public HashSet<string> TmdbTrendingKeys { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    public class CandidateItem
    {
        public long InternalId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string MediaType { get; set; } = "Movie"; // "Movie" or "Series"
        public string TmdbKey { get; set; } = string.Empty; // "Movie:123" or "Series:456"
        public double? CommunityRating { get; set; }
        public double? CriticRating { get; set; }
        public int? VoteCount { get; set; }
        public bool HasReviewCorroboration { get; set; }
        public double? EffectiveRating { get; set; }
        public bool IsLowVoteOutlier { get; set; }
        public int? ProductionYear { get; set; }
        public DateTime? PremiereDateUtc { get; set; }
        public DateTime? DateCreatedUtc { get; set; }
        public int? RuntimeMinutes { get; set; }
        public List<string> Genres { get; set; } = new List<string>();
        public List<string> Tags { get; set; } = new List<string>();
        public List<string> Studios { get; set; } = new List<string>();
        public List<string> People { get; set; } = new List<string>();
        public List<string> ProductionLocations { get; set; } = new List<string>();
        public string Region { get; set; } = string.Empty;
        public string LeadPerson { get; set; } = string.Empty;
        public string DedupKey { get; set; } = string.Empty;
        public string OverviewSnippet { get; set; } = string.Empty;
        public int OverviewLength { get; set; }
        public double QualitySpecScore { get; set; }
        public string QualityBadge { get; set; } = string.Empty;
        public int GlobalPlayUsers { get; set; }
        public int GlobalFavoriteUsers { get; set; }
        public int RecentPeerPlayUsers { get; set; }
        public string AnniversaryNote { get; set; } = string.Empty;
        public string BirthdayPersonNote { get; set; } = string.Empty;
        public string FranchiseKey { get; set; } = string.Empty;
        public string FranchiseName { get; set; } = string.Empty;
        public int FranchiseOrder { get; set; }
        public bool IsFranchiseNext { get; set; }
        public bool IsFranchiseSpoiler { get; set; }
        public string FilmographyGapCreator { get; set; } = string.Empty;
        public bool IsDustyGem { get; set; }
        public bool IsCultGem { get; set; }
        public bool IsNostalgiaRewatch { get; set; }
        public bool IsUpgradeRewatch { get; set; }
        public bool IsPostBingeMatch { get; set; }
        public bool IsSeasonalMemoryMatch { get; set; }
        public bool IsAntiBubbleWildcard { get; set; }
        public string WildcardReason { get; set; } = string.Empty;
        public bool IsSeriesCatchup { get; set; }
        public string SeriesCatchupNote { get; set; } = string.Empty;
        public bool IsTmdbTrending { get; set; }
        public bool IsPlayed { get; set; }
    }

    public class UserPickSlate
    {
        public string LastDate { get; set; } = string.Empty;
        public bool UsedLlm { get; set; }
        public string Theme { get; set; } = string.Empty;
        public List<long> ItemIds { get; set; } = new List<long>();
        public Dictionary<string, string> RecentKeys { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    public class RuleHistory
    {
        public string LastDate { get; set; } = string.Empty;
        public string LastUpdatedUtc { get; set; } = string.Empty;
        public string LastTargetId { get; set; } = string.Empty;
        public string LastTheme { get; set; } = string.Empty;
        public string LastEditorial { get; set; } = string.Empty;
        public List<long> TodayItemIds { get; set; } = new List<long>();
        public Dictionary<string, string> RecentKeys { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, UserPickSlate> UserPicks { get; set; } = new Dictionary<string, UserPickSlate>(StringComparer.OrdinalIgnoreCase);
    }

    public class SelectionResult
    {
        public List<CandidateItem> Selected { get; set; } = new List<CandidateItem>();
        public RuleHistory UpdatedHistory { get; set; } = new RuleHistory();
        public bool Rotated { get; set; }
        public int EligiblePoolCount { get; set; }
        public int FreshPoolCount { get; set; }
    }

    public static class SelectionEngine
    {
        private static readonly char[] SplitChars = { ',', '，', ';', '；', '\n', '\r' };

        public static HashSet<string> ParseCsvSet(string csv)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(csv))
            {
                return set;
            }

            foreach (var part in csv.Split(SplitChars, StringSplitOptions.RemoveEmptyEntries))
            {
                var trimmed = part.Trim();
                if (!string.IsNullOrEmpty(trimmed))
                {
                    set.Add(trimmed);
                }
            }

            return set;
        }

        public static SelectionResult SelectDailyItems(
            PickRule rule,
            IReadOnlyList<CandidateItem> candidates,
            RuleHistory existingHistory,
            DateTime todayLocal,
            bool forceRotate,
            int? customSeed = null,
            IReadOnlyList<CandidateItem> profileContextItems = null,
            IReadOnlyList<UserInteraction> interactions = null,
            ExternalContextInfo externalContext = null)
        {
            if (rule == null)
            {
                throw new ArgumentNullException(nameof(rule));
            }

            var history = CloneHistory(existingHistory);
            var todayStr = todayLocal.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var targetCount = Math.Max(1, rule.Count > 0 ? rule.Count : 30);
            var cooldownDays = Math.Max(0, rule.CooldownDays);
            var maxPerLead = Math.Max(0, rule.MaxPerLeadPerson);

            var byId = new Dictionary<long, CandidateItem>();
            if (candidates != null)
            {
                foreach (var c in candidates)
                {
                    if (c != null && c.InternalId > 0)
                    {
                        byId[c.InternalId] = c;
                    }
                }
            }

            // 1. Same-day idempotency check (skip rotation if already refreshed today and items still exist)
            if (!forceRotate &&
                string.Equals(history.LastDate, todayStr, StringComparison.Ordinal) &&
                history.TodayItemIds != null &&
                history.TodayItemIds.Count > 0)
            {
                var kept = history.TodayItemIds
                    .Where(id => byId.ContainsKey(id))
                    .Select(id => byId[id])
                    .ToList();

                if (kept.Count >= Math.Min(targetCount, Math.Max(1, history.TodayItemIds.Count / 2)))
                {
                    return new SelectionResult
                    {
                        Selected = kept,
                        UpdatedHistory = history,
                        Rotated = false,
                        EligiblePoolCount = candidates?.Count ?? 0,
                        FreshPoolCount = kept.Count,
                    };
                }
            }

            // 2. Filter eligible candidates
            var includeGenres = ParseCsvSet(rule.IncludeGenres);
            var excludeGenres = ParseCsvSet(rule.ExcludeGenres);
            var includeTags = ParseCsvSet(rule.IncludeTags);
            var excludeTags = ParseCsvSet(rule.ExcludeTags);
            var boostTags = ParseCsvSet(rule.BoostTags);

            var allowMovies = !string.Equals(rule.MediaTypes, "Series", StringComparison.OrdinalIgnoreCase);
            var allowSeries = !string.Equals(rule.MediaTypes, "Movie", StringComparison.OrdinalIgnoreCase);
            var filterPlayed = !string.IsNullOrWhiteSpace(rule.ExcludePlayedForUserId);

            var filtered = new List<CandidateItem>();
            if (candidates != null)
            {
                foreach (var item in candidates)
                {
                    if (item == null || item.InternalId <= 0)
                    {
                        continue;
                    }

                    var isSeries = string.Equals(item.MediaType, "Series", StringComparison.OrdinalIgnoreCase);
                    if (isSeries && !allowSeries)
                    {
                        continue;
                    }

                    if (!isSeries && !allowMovies)
                    {
                        continue;
                    }

                    if (filterPlayed && item.IsPlayed)
                    {
                        continue;
                    }

                    if (rule.MinRating > 0)
                    {
                        if (!item.CommunityRating.HasValue || item.CommunityRating.Value < rule.MinRating)
                        {
                            continue;
                        }
                    }

                    if (rule.MinYear > 0)
                    {
                        if (!item.ProductionYear.HasValue || item.ProductionYear.Value < rule.MinYear)
                        {
                            continue;
                        }
                    }

                    if (rule.MaxYear > 0)
                    {
                        if (!item.ProductionYear.HasValue || item.ProductionYear.Value > rule.MaxYear)
                        {
                            continue;
                        }
                    }

                    var itemGenres = item.Genres ?? new List<string>();
                    if (includeGenres.Count > 0 && !itemGenres.Any(g => includeGenres.Contains(g)))
                    {
                        continue;
                    }

                    if (excludeGenres.Count > 0 && itemGenres.Any(g => excludeGenres.Contains(g)))
                    {
                        continue;
                    }

                    var itemTags = item.Tags ?? new List<string>();
                    if (includeTags.Count > 0 && !itemTags.Any(t => includeTags.Contains(t)))
                    {
                        continue;
                    }

                    if (excludeTags.Count > 0 && itemTags.Any(t => excludeTags.Contains(t)))
                    {
                        continue;
                    }

                    filtered.Add(item);
                }
            }

            // 3. Deduplicate multiple versions of the same work (prefer boost-tag match -> higher rating -> richer overview)
            var eligible = DeduplicateCandidates(filtered, boostTags, rule.DedupByWork);

            // 4. Prune expired cooldown entries and split fresh vs cooled-down pool
            var cutoffStr = cooldownDays > 0
                ? todayLocal.AddDays(-cooldownDays).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : string.Empty;

            var recentKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (cooldownDays > 0 && history.RecentKeys != null)
            {
                foreach (var kv in history.RecentKeys)
                {
                    if (!string.IsNullOrEmpty(kv.Key) &&
                        !string.IsNullOrEmpty(kv.Value) &&
                        string.Compare(kv.Value, cutoffStr, StringComparison.Ordinal) >= 0)
                    {
                        recentKeys[kv.Key] = kv.Value;
                    }
                }
            }

            var freshPool = eligible
                .Where(c => !recentKeys.ContainsKey(GetEffectiveKey(c)))
                .ToList();

            var activePool = freshPool.Count >= targetCount ? freshPool : eligible;

            // 5. Compute RNG seed (deterministic per day+rule unless forceRotate)
            var seed = customSeed ?? (forceRotate
                ? Guid.NewGuid().GetHashCode()
                : ComputeStableSeed($"{todayStr}|{rule.Id}|{rule.Name}"));
            var rng = new Random(seed);

            // 6. Select items according to SelectionMode
            var mode = (rule.SelectionMode ?? "SmartTaste").Trim();
            List<CandidateItem> picked;
            if (string.Equals(mode, "SmartTaste", StringComparison.OrdinalIgnoreCase))
            {
                picked = SmartRecommender.SelectSmartTaste(
                    rule,
                    activePool,
                    profileContextItems ?? candidates,
                    interactions,
                    boostTags,
                    targetCount,
                    maxPerLead,
                    todayLocal.ToUniversalTime(),
                    rng,
                    externalContext);
            }
            else if (string.Equals(mode, "Random", StringComparison.OrdinalIgnoreCase))
            {
                picked = PickUniformRandom(activePool, targetCount, maxPerLead, rng);
            }
            else if (string.Equals(mode, "TopRated", StringComparison.OrdinalIgnoreCase))
            {
                picked = PickTopRated(activePool, boostTags, targetCount, maxPerLead, rng);
            }
            else
            {
                picked = PickBalanced(activePool, boostTags, targetCount, maxPerLead, rng);
            }

            // If freshPool was smaller than targetCount we already used eligible;
            // if activePool was freshPool and lead-person cap left us short, top up from remaining eligible items.
            if (picked.Count < targetCount && eligible.Count > picked.Count)
            {
                var pickedIds = new HashSet<long>(picked.Select(x => x.InternalId));
                var pickedKeys = new HashSet<string>(picked.Select(GetEffectiveKey), StringComparer.OrdinalIgnoreCase);
                var extras = eligible.Where(x => !pickedIds.Contains(x.InternalId) && !pickedKeys.Contains(GetEffectiveKey(x))).ToList();
                Shuffle(extras, rng);
                foreach (var ex in extras)
                {
                    if (picked.Count >= targetCount)
                    {
                        break;
                    }

                    picked.Add(ex);
                    pickedIds.Add(ex.InternalId);
                    pickedKeys.Add(GetEffectiveKey(ex));
                }
            }

            // 7. Record new history
            if (cooldownDays > 0)
            {
                foreach (var p in picked)
                {
                    recentKeys[GetEffectiveKey(p)] = todayStr;
                }
            }

            var updated = new RuleHistory
            {
                LastDate = todayStr,
                LastUpdatedUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
                LastTargetId = history.LastTargetId,
                TodayItemIds = picked.Select(p => p.InternalId).ToList(),
                RecentKeys = recentKeys,
            };

            return new SelectionResult
            {
                Selected = picked,
                UpdatedHistory = updated,
                Rotated = true,
                EligiblePoolCount = eligible.Count,
                FreshPoolCount = freshPool.Count,
            };
        }

        private static List<CandidateItem> DeduplicateCandidates(
            List<CandidateItem> items,
            HashSet<string> boostTags,
            bool dedupByWork)
        {
            if (!dedupByWork)
            {
                return items;
            }

            var bestByKey = new Dictionary<string, (double Priority, CandidateItem Item)>(StringComparer.OrdinalIgnoreCase);
            foreach (var it in items)
            {
                var key = GetEffectiveKey(it);
                var prio = ComputeItemQualityScore(it, boostTags);
                if (!bestByKey.TryGetValue(key, out var prev) || prio > prev.Priority)
                {
                    bestByKey[key] = (prio, it);
                }
            }

            return bestByKey.Values.Select(v => v.Item).ToList();
        }

        private static List<CandidateItem> PickUniformRandom(
            List<CandidateItem> pool,
            int targetCount,
            int maxPerLead,
            Random rng)
        {
            var shuffled = new List<CandidateItem>(pool);
            Shuffle(shuffled, rng);
            return TakeWithDiversity(new[] { (shuffled, targetCount) }, targetCount, maxPerLead);
        }

        private static List<CandidateItem> PickTopRated(
            List<CandidateItem> pool,
            HashSet<string> boostTags,
            int targetCount,
            int maxPerLead,
            Random rng)
        {
            var ratedVals = pool.Where(c => c.CommunityRating.HasValue).Select(c => c.CommunityRating.Value).ToList();
            var poolMean = ratedVals.Count > 0 ? ratedVals.Average() : 7.5;

            // Small daily jitter (+/- 0.25) so ties rotate naturally while keeping Bayesian top-rated items on top
            var ranked = pool
                .Select(c =>
                {
                    var eff = SmartRecommender.ComputeBayesianRating(c, poolMean);
                    c.EffectiveRating = eff;
                    var score = ComputeItemQualityScore(c, boostTags, eff) + (rng.NextDouble() * 0.5 - 0.25);
                    return (Score: score, Item: c);
                })
                .OrderByDescending(x => x.Score)
                .Select(x => x.Item)
                .ToList();

            return TakeWithDiversity(new[] { (ranked, targetCount) }, targetCount, maxPerLead);
        }

        private static List<CandidateItem> PickBalanced(
            List<CandidateItem> pool,
            HashSet<string> boostTags,
            int targetCount,
            int maxPerLead,
            Random rng)
        {
            // Compute lead-person frequency in pool to identify "popular cast / acclaimed creators"
            var personFreq = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var it in pool)
            {
                if (!string.IsNullOrWhiteSpace(it.LeadPerson))
                {
                    personFreq[it.LeadPerson] = personFreq.TryGetValue(it.LeadPerson, out var cnt) ? cnt + 1 : 1;
                }
            }

            // Compute top-quartile rating threshold dynamically so it adapts to TMDB (7.5-8.5) and JavDB (8.5-9.5) equally well
            var rated = pool.Where(c => c.CommunityRating.HasValue).Select(c => c.CommunityRating.Value).OrderBy(v => v).ToList();
            var highRatingCutoff = rated.Count >= 4 ? rated[(int)(rated.Count * 0.75)] : 8.0;

            var bucketBoost = new List<CandidateItem>();
            var bucketTop = new List<CandidateItem>();
            var bucketGeneral = new List<CandidateItem>();

            foreach (var it in pool)
            {
                var hasBoostTag = boostTags.Count > 0 && (it.Tags != null && it.Tags.Any(t => boostTags.Contains(t)));
                var isHighRated = it.CommunityRating.HasValue && it.CommunityRating.Value >= highRatingCutoff;
                var isFrequentPerson = !string.IsNullOrWhiteSpace(it.LeadPerson) &&
                                       personFreq.TryGetValue(it.LeadPerson, out var fc) && fc >= 5;

                if (hasBoostTag)
                {
                    bucketBoost.Add(it);
                }
                else if (isHighRated || isFrequentPerson)
                {
                    bucketTop.Add(it);
                }
                else
                {
                    bucketGeneral.Add(it);
                }
            }

            Shuffle(bucketBoost, rng);
            Shuffle(bucketTop, rng);
            Shuffle(bucketGeneral, rng);

            List<(List<CandidateItem> Bucket, int Quota)> buckets;
            if (bucketBoost.Count > 0)
            {
                var q1 = targetCount / 3;
                var q2 = targetCount / 3;
                var q3 = targetCount - q1 - q2;
                buckets = new List<(List<CandidateItem>, int)>
                {
                    (bucketBoost, q1),
                    (bucketTop, q2),
                    (bucketGeneral, q3),
                };
            }
            else
            {
                // No boost tags configured (typical for regular Movie/TV servers): split 55% top-tier / 45% discovery
                var q1 = (int)Math.Ceiling(targetCount * 0.55);
                var q2 = targetCount - q1;
                buckets = new List<(List<CandidateItem>, int)>
                {
                    (bucketTop, q1),
                    (bucketGeneral, q2),
                };
            }

            return TakeWithDiversity(buckets, targetCount, maxPerLead);
        }

        private static List<CandidateItem> TakeWithDiversity(
            IEnumerable<(List<CandidateItem> Bucket, int Quota)> buckets,
            int targetCount,
            int maxPerLead)
        {
            var bucketList = buckets.ToList();
            var picked = new List<CandidateItem>();
            var usedIds = new HashSet<long>();
            var leadCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            void TryTake(List<CandidateItem> bucket, int quota, bool enforceLeadCap)
            {
                var taken = 0;
                foreach (var it in bucket)
                {
                    if (taken >= quota || picked.Count >= targetCount)
                    {
                        break;
                    }

                    if (usedIds.Contains(it.InternalId))
                    {
                        continue;
                    }

                    if (enforceLeadCap && maxPerLead > 0 && !string.IsNullOrWhiteSpace(it.LeadPerson))
                    {
                        if (leadCounts.TryGetValue(it.LeadPerson, out var cnt) && cnt >= maxPerLead)
                        {
                            continue;
                        }
                    }

                    picked.Add(it);
                    usedIds.Add(it.InternalId);
                    if (!string.IsNullOrWhiteSpace(it.LeadPerson))
                    {
                        leadCounts[it.LeadPerson] = leadCounts.TryGetValue(it.LeadPerson, out var cur) ? cur + 1 : 1;
                    }

                    taken++;
                }
            }

            // Pass 1: stratified quota with lead-person diversity cap
            foreach (var (bucket, quota) in bucketList)
            {
                TryTake(bucket, quota, enforceLeadCap: true);
            }

            // Pass 2: fill any remaining quota across buckets while keeping lead-person cap
            if (picked.Count < targetCount)
            {
                foreach (var (bucket, _) in bucketList)
                {
                    TryTake(bucket, targetCount - picked.Count, enforceLeadCap: true);
                }
            }

            // Pass 3: relax lead-person cap only if still under targetCount
            if (picked.Count < targetCount)
            {
                foreach (var (bucket, _) in bucketList)
                {
                    TryTake(bucket, targetCount - picked.Count, enforceLeadCap: false);
                }
            }

            return picked;
        }

        private static double ComputeItemQualityScore(CandidateItem it, HashSet<string> boostTags, double? overrideRating = null)
        {
            var score = overrideRating ?? it.EffectiveRating ?? it.CommunityRating ?? 0.0;
            if (boostTags != null && boostTags.Count > 0 && it.Tags != null)
            {
                var hits = it.Tags.Count(t => boostTags.Contains(t));
                if (hits > 0)
                {
                    score += 1.0 + Math.Min(hits * 0.2, 0.6);
                }
            }

            if (it.OverviewLength >= 30)
            {
                score += 0.1;
            }

            return score;
        }

        private static string GetEffectiveKey(CandidateItem item)
        {
            if (!string.IsNullOrWhiteSpace(item.DedupKey))
            {
                return item.DedupKey;
            }

            return $"id:{item.InternalId}";
        }

        private static int ComputeStableSeed(string input)
        {
            using (var sha = SHA256.Create())
            {
                var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(input ?? string.Empty));
                return BitConverter.ToInt32(bytes, 0);
            }
        }

        private static void Shuffle<T>(IList<T> list, Random rng)
        {
            for (var i = list.Count - 1; i > 0; i--)
            {
                var j = rng.Next(i + 1);
                var tmp = list[i];
                list[i] = list[j];
                list[j] = tmp;
            }
        }

        private static RuleHistory CloneHistory(RuleHistory src)
        {
            if (src == null)
            {
                return new RuleHistory();
            }

            return new RuleHistory
            {
                LastDate = src.LastDate ?? string.Empty,
                LastUpdatedUtc = src.LastUpdatedUtc ?? string.Empty,
                LastTargetId = src.LastTargetId ?? string.Empty,
                LastTheme = src.LastTheme ?? string.Empty,
                LastEditorial = src.LastEditorial ?? string.Empty,
                TodayItemIds = src.TodayItemIds != null ? new List<long>(src.TodayItemIds) : new List<long>(),
                RecentKeys = src.RecentKeys != null
                    ? new Dictionary<string, string>(src.RecentKeys, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                UserPicks = CloneUserPicks(src.UserPicks),
            };
        }

        private static Dictionary<string, UserPickSlate> CloneUserPicks(Dictionary<string, UserPickSlate> src)
        {
            var copy = new Dictionary<string, UserPickSlate>(StringComparer.OrdinalIgnoreCase);
            if (src == null) return copy;
            foreach (var kv in src)
            {
                if (kv.Value == null) continue;
                copy[kv.Key] = new UserPickSlate
                {
                    LastDate = kv.Value.LastDate ?? string.Empty,
                    UsedLlm = kv.Value.UsedLlm,
                    Theme = kv.Value.Theme ?? string.Empty,
                    ItemIds = kv.Value.ItemIds != null ? new List<long>(kv.Value.ItemIds) : new List<long>(),
                    RecentKeys = kv.Value.RecentKeys != null
                        ? new Dictionary<string, string>(kv.Value.RecentKeys, StringComparer.OrdinalIgnoreCase)
                        : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                };
            }

            return copy;
        }
    }
}
