using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Emby.DailyPicks.Configuration;

namespace Emby.DailyPicks.Engine
{
    public enum SignalFamily
    {
        Affinity,
        Continuity,
        Context,
        Discovery,
    }

    public class SignalHit
    {
        public string Code { get; set; } = string.Empty;
        public SignalFamily Family { get; set; }
        public double Delta { get; set; }
        public string Label { get; set; } = string.Empty;
    }

    public class WeatherContextInfo
    {
        public string LocationLabel { get; set; } = string.Empty;
        public string ConditionLabel { get; set; } = string.Empty;
        public string CategoryLabel { get; set; } = string.Empty;
        public string MoodHint { get; set; } = string.Empty;
        public HashSet<string> MoodKeywords { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    public class TheatricalContextInfo
    {
        public HashSet<string> TmdbMovieIds { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> NormalizedTitles { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    }

    public class WatchlistContextInfo
    {
        public HashSet<string> TmdbKeys { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> NormalizedTitles { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    public class ImpressionRecord
    {
        public int ActiveCount { get; set; }
        public string LastSeenDate { get; set; } = string.Empty;
        public string LastCountedSlateDate { get; set; } = string.Empty;
    }

    public class ExternalTasteSample
    {
        public string Title { get; set; } = string.Empty;
        public string Year { get; set; } = string.Empty;
        public string MediaType { get; set; } = "Movie";
        public int Rating { get; set; } // 1..5 stars
        public double PublicRating { get; set; } // 0..10 Douban public score
        public string Comment { get; set; } = string.Empty;
        public List<string> Tags { get; set; } = new List<string>();
        public List<string> Genres { get; set; } = new List<string>();
        public bool IsInLibrary { get; set; }
    }

    public class ExternalUserProfileData
    {
        public Dictionary<string, double> PositiveFeatures { get; set; } =
            new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, double> NegativeFeatures { get; set; } =
            new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        public int PositiveSampleCount { get; set; }
        public int NegativeSampleCount { get; set; }
        public List<ExternalTasteSample> LovedExamples { get; set; } = new List<ExternalTasteSample>();
        public List<ExternalTasteSample> DislikedExamples { get; set; } = new List<ExternalTasteSample>();
        public List<ExternalTasteSample> WishExamples { get; set; } = new List<ExternalTasteSample>();
    }

    public class ExternalContextInfo
    {
        public WeatherContextInfo Weather { get; set; }
        public HashSet<string> TmdbTrendingKeys { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public TheatricalContextInfo Theatrical { get; set; }
        public WatchlistContextInfo Watchlist { get; set; }
        public Dictionary<long, float[]> ItemEmbeddings { get; set; }
        public float[] CuratorPromptEmbedding { get; set; }
        public string DiscoveryBoostTag { get; set; } = string.Empty;

        /// <summary>
        /// Per-user personal wishlist ItemIds from built-in external sources (e.g. Douban wish), keyed by normalized Emby UserId.
        /// </summary>
        public Dictionary<string, HashSet<long>> UserWishItemIds { get; set; } =
            new Dictionary<string, HashSet<long>>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Per-user out-of-library feature profile (e.g. Douban watched items not present in Emby), keyed by normalized Emby UserId.
        /// </summary>
        public Dictionary<string, ExternalUserProfileData> ExternalUserProfiles { get; set; } =
            new Dictionary<string, ExternalUserProfileData>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Optional active-day impression counts (DedupKey -> active unclicked count) for gentle tie-breaker decay.
        /// </summary>
        public Dictionary<string, int> ActiveImpressionCounts { get; set; }

        public ExternalContextInfo ShallowCloneForScope(Dictionary<string, int> scopedImpressions)
        {
            return new ExternalContextInfo
            {
                Weather = Weather,
                TmdbTrendingKeys = TmdbTrendingKeys,
                Theatrical = Theatrical,
                Watchlist = Watchlist,
                ItemEmbeddings = ItemEmbeddings,
                CuratorPromptEmbedding = CuratorPromptEmbedding,
                DiscoveryBoostTag = DiscoveryBoostTag,
                UserWishItemIds = UserWishItemIds,
                ExternalUserProfiles = ExternalUserProfiles,
                ActiveImpressionCounts = scopedImpressions,
            };
        }
    }

    public class TfIdfCorpus
    {
        public Dictionary<long, Dictionary<string, double>> Vectors { get; set; } =
            new Dictionary<long, Dictionary<string, double>>();
    }

    public class CandidateItem
    {
        public long InternalId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string MediaType { get; set; } = "Movie"; // "Movie" or "Series"
        public string TmdbKey { get; set; } = string.Empty; // "Movie:123" or "Series:456"
        public string ImdbId { get; set; } = string.Empty;
        public double? CommunityRating { get; set; }
        public double? CriticRating { get; set; }
        public int? VoteCount { get; set; }
        public double? ImdbRating { get; set; }
        public int? ImdbVotes { get; set; }
        public bool HasReviewCorroboration { get; set; }
        public double? EffectiveRating { get; set; }
        public bool IsLowVoteOutlier { get; set; }
        public int? ProductionYear { get; set; }
        public DateTime? PremiereDateUtc { get; set; }
        public DateTime? DateCreatedUtc { get; set; }
        public int? RuntimeMinutes { get; set; }
        public string SeriesStatus { get; set; } = string.Empty; // "Ended" / "Continuing"
        public int TotalEpisodeCount { get; set; }
        public int UserPlayedEpisodeCount { get; set; }
        public List<string> Genres { get; set; } = new List<string>();
        public List<string> Tags { get; set; } = new List<string>();
        public List<string> Studios { get; set; } = new List<string>();
        public List<string> People { get; set; } = new List<string>();
        public List<string> TmdbKeywords { get; set; } = new List<string>();
        public List<string> ProductionLocations { get; set; } = new List<string>();
        public string Region { get; set; } = string.Empty;
        public string LeadPerson { get; set; } = string.Empty;
        public string DedupKey { get; set; } = string.Empty;
        public string OverviewSnippet { get; set; } = string.Empty;
        public int OverviewLength { get; set; }
        public double QualitySpecScore { get; set; }
        public string QualityBadge { get; set; } = string.Empty;
        public bool HasChineseSubtitle { get; set; }
        public bool HasBilingualOrStyledSub { get; set; }
        public bool HasChineseAudio { get; set; }
        public string OriginalLanguage { get; set; } = string.Empty;
        public string OfficialRating { get; set; } = string.Empty;
        public bool IsMatureRating { get; set; }
        public bool IsEpisodicSeries { get; set; }
        public bool IsForeignLanguage { get; set; }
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
        public List<SignalHit> SignalHits { get; set; } = new List<SignalHit>();

        public CandidateItem ShallowCloneForScoring()
        {
            return new CandidateItem
            {
                InternalId = InternalId,
                Name = Name,
                MediaType = MediaType,
                TmdbKey = TmdbKey,
                ImdbId = ImdbId,
                CommunityRating = CommunityRating,
                CriticRating = CriticRating,
                VoteCount = VoteCount,
                ImdbRating = ImdbRating,
                ImdbVotes = ImdbVotes,
                HasReviewCorroboration = HasReviewCorroboration,
                EffectiveRating = null,
                IsLowVoteOutlier = false,
                ProductionYear = ProductionYear,
                PremiereDateUtc = PremiereDateUtc,
                DateCreatedUtc = DateCreatedUtc,
                RuntimeMinutes = RuntimeMinutes,
                SeriesStatus = SeriesStatus,
                TotalEpisodeCount = TotalEpisodeCount,
                UserPlayedEpisodeCount = UserPlayedEpisodeCount,
                Genres = Genres,
                Tags = Tags,
                Studios = Studios,
                People = People,
                TmdbKeywords = TmdbKeywords,
                ProductionLocations = ProductionLocations,
                Region = Region,
                LeadPerson = LeadPerson,
                DedupKey = DedupKey,
                OverviewSnippet = OverviewSnippet,
                OverviewLength = OverviewLength,
                QualitySpecScore = QualitySpecScore,
                QualityBadge = QualityBadge,
                HasChineseSubtitle = HasChineseSubtitle,
                HasBilingualOrStyledSub = HasBilingualOrStyledSub,
                HasChineseAudio = HasChineseAudio,
                OriginalLanguage = OriginalLanguage,
                OfficialRating = OfficialRating,
                IsMatureRating = IsMatureRating,
                IsEpisodicSeries = IsEpisodicSeries,
                IsForeignLanguage = IsForeignLanguage,
                GlobalPlayUsers = GlobalPlayUsers,
                GlobalFavoriteUsers = GlobalFavoriteUsers,
                RecentPeerPlayUsers = 0,
                AnniversaryNote = AnniversaryNote,
                BirthdayPersonNote = BirthdayPersonNote,
                FranchiseKey = FranchiseKey,
                FranchiseName = FranchiseName,
                FranchiseOrder = FranchiseOrder,
                IsFranchiseNext = false,
                IsFranchiseSpoiler = false,
                FilmographyGapCreator = string.Empty,
                IsDustyGem = false,
                IsCultGem = false,
                IsNostalgiaRewatch = IsNostalgiaRewatch,
                IsUpgradeRewatch = IsUpgradeRewatch,
                IsPostBingeMatch = false,
                IsSeasonalMemoryMatch = false,
                IsAntiBubbleWildcard = false,
                WildcardReason = string.Empty,
                IsSeriesCatchup = IsSeriesCatchup,
                SeriesCatchupNote = SeriesCatchupNote,
                IsTmdbTrending = false,
                IsPlayed = IsPlayed,
                SignalHits = new List<SignalHit>(),
            };
        }
    }

    public class UserPickSlate
    {
        public string LastDate { get; set; } = string.Empty;
        public string ConfigFingerprint { get; set; } = string.Empty;
        public bool UsedLlm { get; set; }
        public string LlmAttemptedDate { get; set; } = string.Empty;
        public string Theme { get; set; } = string.Empty;
        public List<long> ItemIds { get; set; } = new List<long>();
        public Dictionary<string, string> RecentKeys { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, ImpressionRecord> Impressions { get; set; } = new Dictionary<string, ImpressionRecord>(StringComparer.OrdinalIgnoreCase);
    }

    public class RuleHistory
    {
        public string LastDate { get; set; } = string.Empty;
        public string LastUpdatedUtc { get; set; } = string.Empty;
        public string LastTargetId { get; set; } = string.Empty;
        public string ConfigFingerprint { get; set; } = string.Empty;
        public string LastTheme { get; set; } = string.Empty;
        public string LastEditorial { get; set; } = string.Empty;
        public bool ManagedOverviewWritten { get; set; }
        public List<long> TodayItemIds { get; set; } = new List<long>();
        public Dictionary<string, string> RecentKeys { get; set; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, ImpressionRecord> Impressions { get; set; } = new Dictionary<string, ImpressionRecord>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, UserPickSlate> UserPicks { get; set; } = new Dictionary<string, UserPickSlate>(StringComparer.OrdinalIgnoreCase);
    }

    public class SelectionResult
    {
        public List<CandidateItem> Selected { get; set; } = new List<CandidateItem>();
        public List<CandidateItem> EligiblePool { get; set; } = new List<CandidateItem>();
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

        public static string ComputeRuleConfigFingerprint(PickRule rule)
        {
            if (rule == null) return string.Empty;
            var raw = string.Join("|", new[]
            {
                (rule.OutputType ?? "").Trim(),
                (rule.MediaTypes ?? "").Trim(),
                (rule.LibraryIds ?? "").Trim(),
                (rule.LibraryArchetype ?? "Auto").Trim(),
                rule.MinRating.ToString("0.###", CultureInfo.InvariantCulture),
                rule.MinYear.ToString(CultureInfo.InvariantCulture),
                rule.MaxYear.ToString(CultureInfo.InvariantCulture),
                (rule.IncludeGenres ?? "").Trim(),
                (rule.ExcludeGenres ?? "").Trim(),
                (rule.IncludeTags ?? "").Trim(),
                (rule.ExcludeTags ?? "").Trim(),
                (rule.BoostTags ?? "").Trim(),
                (rule.ExcludePlayedForUserId ?? "").Trim(),
                rule.Count.ToString(CultureInfo.InvariantCulture),
                rule.MaxPerLeadPerson.ToString(CultureInfo.InvariantCulture),
                (rule.SelectionMode ?? "").Trim(),
                (rule.ProfileUserId ?? "").Trim(),
                (rule.CoupleUserIds ?? "").Trim(),
                rule.MovieRatioPercent.ToString(CultureInfo.InvariantCulture),
                rule.DiversityStrength.ToString("0.###", CultureInfo.InvariantCulture),
                rule.ExplorationPercent.ToString(CultureInfo.InvariantCulture),
                rule.UseLlm ? "1" : "0",
                (rule.CuratorPrompt ?? "").Trim(),
                rule.EnablePerUserPicks ? "1" : "0",
                rule.EnablePerUserLlm ? "1" : "0",
                rule.EnableRichDimensions ? "1" : "0",
                rule.AllowNostalgiaRewatch ? "1" : "0",
                rule.DedupByWork ? "1" : "0",
                rule.PreferChineseAudio ? "1" : "0",
            });

            using (var sha = SHA256.Create())
            {
                var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(raw));
                return BitConverter.ToString(bytes, 0, 8).Replace("-", string.Empty);
            }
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
            ExternalContextInfo externalContext = null,
            DateTime? nowUtcOverride = null,
            TfIdfCorpus sharedCorpus = null)
        {
            if (rule == null)
            {
                throw new ArgumentNullException(nameof(rule));
            }

            var history = CloneHistory(existingHistory);
            var localDate = todayLocal.Date;
            var nowUtc = nowUtcOverride ?? (localDate == DateTime.Today
                ? DateTime.UtcNow
                : new DateTime(localDate.Year, localDate.Month, localDate.Day, 12, 0, 0, DateTimeKind.Utc));
            var todayStr = localDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var targetCount = Math.Max(1, rule.Count > 0 ? rule.Count : 30);
            var cooldownDays = Math.Max(0, rule.CooldownDays);
            var maxPerLead = Math.Max(0, rule.MaxPerLeadPerson);
            var fingerprint = ComputeRuleConfigFingerprint(rule);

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

            // 1. Same-day idempotency check (also respects Count and ConfigFingerprint changes)
            var configMatches = string.IsNullOrEmpty(history.ConfigFingerprint) ||
                                string.Equals(history.ConfigFingerprint, fingerprint, StringComparison.Ordinal);
            if (!forceRotate &&
                configMatches &&
                string.Equals(history.LastDate, todayStr, StringComparison.Ordinal) &&
                history.TodayItemIds != null &&
                history.TodayItemIds.Count > 0 &&
                history.TodayItemIds.Count <= targetCount)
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

            var mediaTypesTrimmed = (rule.MediaTypes ?? "Movie").Trim();
            var allowMovies = !string.Equals(mediaTypesTrimmed, "Series", StringComparison.OrdinalIgnoreCase);
            var allowSeries = !string.Equals(mediaTypesTrimmed, "Movie", StringComparison.OrdinalIgnoreCase);
            var filterPlayed = !string.IsNullOrWhiteSpace(rule.ExcludePlayedForUserId);

            var filtered = new List<CandidateItem>();
            if (candidates != null)
            {
                foreach (var item in candidates)
                {
                    if (item == null || item.InternalId <= 0) continue;

                    var isSeries = string.Equals((item.MediaType ?? "").Trim(), "Series", StringComparison.OrdinalIgnoreCase);
                    if (isSeries && !allowSeries) continue;
                    if (!isSeries && !allowMovies) continue;
                    if (filterPlayed && item.IsPlayed) continue;

                    if (rule.MinRating > 0 && (!item.CommunityRating.HasValue || item.CommunityRating.Value < rule.MinRating))
                        continue;

                    if (rule.MinYear > 0 && (!item.ProductionYear.HasValue || item.ProductionYear.Value < rule.MinYear))
                        continue;

                    if (rule.MaxYear > 0 && (!item.ProductionYear.HasValue || item.ProductionYear.Value > rule.MaxYear))
                        continue;

                    var itemGenres = item.Genres ?? new List<string>();
                    if (includeGenres.Count > 0 && !itemGenres.Any(g => !string.IsNullOrWhiteSpace(g) && includeGenres.Contains(g.Trim())))
                        continue;

                    if (excludeGenres.Count > 0 && itemGenres.Any(g => !string.IsNullOrWhiteSpace(g) && excludeGenres.Contains(g.Trim())))
                        continue;

                    var itemTags = item.Tags ?? new List<string>();
                    if (includeTags.Count > 0 && !itemTags.Any(t => !string.IsNullOrWhiteSpace(t) && includeTags.Contains(t.Trim())))
                        continue;

                    if (excludeTags.Count > 0 && itemTags.Any(t => !string.IsNullOrWhiteSpace(t) && excludeTags.Contains(t.Trim())))
                        continue;

                    filtered.Add(item);
                }
            }

            // 3. Deduplicate multiple versions of the same work (Bayesian rating + boost tags + AV quality spec)
            var eligible = DeduplicateCandidates(filtered, boostTags, rule.DedupByWork);

            // 4. Prune expired cooldown entries (strict > so CooldownDays=N re-enables on Day N)
            var cutoffStr = cooldownDays > 0
                ? localDate.AddDays(-cooldownDays).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : string.Empty;

            var recentKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (cooldownDays > 0 && history.RecentKeys != null)
            {
                foreach (var kv in history.RecentKeys)
                {
                    if (!string.IsNullOrEmpty(kv.Key) &&
                        !string.IsNullOrEmpty(kv.Value) &&
                        string.Compare(kv.Value, cutoffStr, StringComparison.Ordinal) > 0)
                    {
                        recentKeys[kv.Key] = kv.Value;
                    }
                }
            }

            // Build couple-watched exclusion set when Couple Mode is active (prevents top-up from re-injecting watched items)
            var coupleUids = new HashSet<string>(
                ParseCsvSet(rule.CoupleUserIds)
                    .Select(u => u.Replace("-", string.Empty).ToLowerInvariant())
                    .Where(u => !string.IsNullOrEmpty(u)),
                StringComparer.OrdinalIgnoreCase);
            HashSet<long> couplePlayedIds = null;
            if (coupleUids.Count >= 2 && interactions != null && interactions.Count > 0)
            {
                couplePlayedIds = new HashSet<long>();
                foreach (var inter in interactions)
                {
                    if (inter == null || !(inter.Played || inter.PlayCount > 0 || inter.IsExternalWatched) || string.IsNullOrWhiteSpace(inter.UserId)) continue;
                    var normUid = inter.UserId.Trim().Replace("-", string.Empty).ToLowerInvariant();
                    if (coupleUids.Contains(normUid)) couplePlayedIds.Add(inter.ItemInternalId);
                }
            }

            var isMixed = string.Equals(mediaTypesTrimmed, "Both", StringComparison.OrdinalIgnoreCase);
            var moviePct = Math.Max(0, Math.Min(100, rule.MovieRatioPercent));
            var enforceMedia = isMixed && moviePct > 0 && moviePct < 100;
            var movieQuota = enforceMedia ? (int)Math.Round(targetCount * (moviePct / 100.0), MidpointRounding.AwayFromZero) : targetCount;
            var seriesQuota = enforceMedia ? Math.Max(0, targetCount - movieQuota) : targetCount;

            var freshPool = eligible
                .Where(c => !recentKeys.ContainsKey(GetEffectiveKey(c)))
                .ToList();

            // Preserve freshPool even when 0 < freshPool.Count < targetCount; if mixed media ratio is enforced and one
            // media type is depleted in freshPool, supplement ONLY the scarce type from oldest cooled-down eligible items
            // so SmartRecommender can maintain exact MovieRatioPercent without wasting quota on the surplus type.
            var primaryPool = freshPool.Count > 0 ? new List<CandidateItem>(freshPool) : eligible;
            if (enforceMedia && freshPool.Count > 0 && freshPool.Count < eligible.Count)
            {
                var freshMovies = freshPool.Count(x => !string.Equals(x.MediaType, "Series", StringComparison.OrdinalIgnoreCase));
                var freshSeries = freshPool.Count - freshMovies;
                var needExtraMovies = Math.Max(0, movieQuota - freshMovies);
                var needExtraSeries = Math.Max(0, seriesQuota - freshSeries);
                if (needExtraMovies > 0 || needExtraSeries > 0)
                {
                    var freshIds = new HashSet<long>(freshPool.Select(x => x.InternalId));
                    var cooledOrdered = eligible
                        .Where(x => !freshIds.Contains(x.InternalId) && (couplePlayedIds == null || !couplePlayedIds.Contains(x.InternalId)))
                        .OrderBy(x => recentKeys.TryGetValue(GetEffectiveKey(x), out var d) ? d : "0000-00-00", StringComparer.Ordinal)
                        .ThenByDescending(x => x.CommunityRating ?? 0.0);
                    foreach (var cooled in cooledOrdered)
                    {
                        var isSer = string.Equals(cooled.MediaType, "Series", StringComparison.OrdinalIgnoreCase);
                        if (isSer && needExtraSeries > 0)
                        {
                            primaryPool.Add(cooled);
                            needExtraSeries--;
                        }
                        else if (!isSer && needExtraMovies > 0)
                        {
                            primaryPool.Add(cooled);
                            needExtraMovies--;
                        }

                        if (needExtraMovies == 0 && needExtraSeries == 0) break;
                    }
                }
            }

            // 5. Compute RNG seed
            var seed = customSeed ?? (forceRotate
                ? Guid.NewGuid().GetHashCode()
                : ComputeStableSeed($"{todayStr}|{rule.Id}|{rule.Name}"));
            var rng = new Random(seed);

            // 6. Select items according to SelectionMode
            var mode = (rule.SelectionMode ?? "SmartTaste").Trim();
            var primaryTarget = Math.Min(targetCount, primaryPool.Count);
            List<CandidateItem> picked = RunModeSelection(
                mode, rule, primaryPool, profileContextItems ?? candidates, interactions, boostTags,
                primaryTarget, maxPerLead, localDate, nowUtc, rng, externalContext, sharedCorpus);

            // 7. If still under targetCount, top up from remaining eligible items sorted by OLDEST picked date first
            if (picked.Count < targetCount && eligible.Count > picked.Count)
            {
                var pickedIds = new HashSet<long>(picked.Select(x => x.InternalId));
                var pickedKeys = new HashSet<string>(picked.Select(GetEffectiveKey), StringComparer.OrdinalIgnoreCase);
                var leadCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (var p in picked)
                {
                    if (!string.IsNullOrWhiteSpace(p.LeadPerson))
                    {
                        leadCounts[p.LeadPerson] = leadCounts.TryGetValue(p.LeadPerson, out var lc) ? lc + 1 : 1;
                    }
                }

                var pickedMovies = picked.Count(x => !string.Equals(x.MediaType, "Series", StringComparison.OrdinalIgnoreCase));
                var pickedSeries = picked.Count - pickedMovies;
                var ratedVals = eligible.Where(x => x.CommunityRating.HasValue && x.CommunityRating.Value > 0).Select(x => x.CommunityRating.Value).ToList();
                var poolMean = ratedVals.Count > 0 ? ratedVals.Average() : 7.0;

                var extras = eligible
                    .Where(x => !pickedIds.Contains(x.InternalId)
                                && (!rule.DedupByWork || !pickedKeys.Contains(GetEffectiveKey(x)))
                                && (couplePlayedIds == null || !couplePlayedIds.Contains(x.InternalId)))
                    .OrderBy(x => recentKeys.TryGetValue(GetEffectiveKey(x), out var d) ? d : "0000-00-00", StringComparer.Ordinal)
                    .ThenByDescending(x => x.EffectiveRating ?? SmartRecommender.ComputeBayesianRating(x, poolMean))
                    .ToList();

                void TopUpPass(bool strictMedia, bool strictLead)
                {
                    foreach (var ex in extras)
                    {
                        if (picked.Count >= targetCount) break;
                        if (pickedIds.Contains(ex.InternalId)) continue;
                        if (rule.DedupByWork && pickedKeys.Contains(GetEffectiveKey(ex))) continue;

                        var isSer = string.Equals(ex.MediaType, "Series", StringComparison.OrdinalIgnoreCase);
                        if (strictMedia && enforceMedia)
                        {
                            if (isSer ? pickedSeries >= seriesQuota : pickedMovies >= movieQuota) continue;
                        }

                        if (strictLead && maxPerLead > 0 && !string.IsNullOrWhiteSpace(ex.LeadPerson))
                        {
                            if (leadCounts.TryGetValue(ex.LeadPerson, out var cnt) && cnt >= maxPerLead) continue;
                        }

                        picked.Add(ex.ShallowCloneForScoring());
                        pickedIds.Add(ex.InternalId);
                        pickedKeys.Add(GetEffectiveKey(ex));
                        if (isSer) pickedSeries++; else pickedMovies++;
                        if (!string.IsNullOrWhiteSpace(ex.LeadPerson))
                        {
                            leadCounts[ex.LeadPerson] = leadCounts.TryGetValue(ex.LeadPerson, out var cnt) ? cnt + 1 : 1;
                        }
                    }
                }

                TopUpPass(strictMedia: true, strictLead: true);
                TopUpPass(strictMedia: true, strictLead: false);
                TopUpPass(strictMedia: false, strictLead: true);
                TopUpPass(strictMedia: false, strictLead: false);
            }

            // 8. Record new history (preserving UserPicks!)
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
                LastUpdatedUtc = nowUtc.ToString("o", CultureInfo.InvariantCulture),
                LastTargetId = history.LastTargetId,
                ConfigFingerprint = fingerprint,
                ManagedOverviewWritten = history.ManagedOverviewWritten,
                TodayItemIds = picked.Select(p => p.InternalId).ToList(),
                RecentKeys = recentKeys,
                Impressions = history.Impressions,
                UserPicks = history.UserPicks,
            };

            var toolBasePool = freshPool.Count >= Math.Min(targetCount, 10) ? freshPool : eligible;
            var toolEligiblePool = (couplePlayedIds != null && couplePlayedIds.Count > 0)
                ? toolBasePool.Where(c => !couplePlayedIds.Contains(c.InternalId)).ToList()
                : toolBasePool;

            return new SelectionResult
            {
                Selected = picked,
                EligiblePool = toolEligiblePool,
                UpdatedHistory = updated,
                Rotated = true,
                EligiblePoolCount = eligible.Count,
                FreshPoolCount = freshPool.Count,
            };
        }

        private static List<CandidateItem> RunModeSelection(
            string mode,
            PickRule rule,
            List<CandidateItem> pool,
            IReadOnlyList<CandidateItem> profileContextItems,
            IReadOnlyList<UserInteraction> interactions,
            HashSet<string> boostTags,
            int targetCount,
            int maxPerLead,
            DateTime todayLocal,
            DateTime nowUtc,
            Random rng,
            ExternalContextInfo externalContext,
            TfIdfCorpus sharedCorpus)
        {
            if (pool.Count == 0 || targetCount <= 0) return new List<CandidateItem>();

            if (string.Equals(mode, "SmartTaste", StringComparison.OrdinalIgnoreCase))
            {
                return SmartRecommender.SelectSmartTaste(
                    rule,
                    pool,
                    profileContextItems,
                    interactions,
                    boostTags,
                    targetCount,
                    maxPerLead,
                    nowUtc,
                    rng,
                    externalContext,
                    todayLocal,
                    sharedCorpus);
            }

            if (string.Equals(mode, "Random", StringComparison.OrdinalIgnoreCase))
            {
                return PickUniformRandom(pool, targetCount, maxPerLead, rng);
            }

            if (string.Equals(mode, "TopRated", StringComparison.OrdinalIgnoreCase))
            {
                return PickTopRated(pool, boostTags, targetCount, maxPerLead, rng);
            }

            return PickBalanced(pool, boostTags, targetCount, maxPerLead, rng);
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

            var rated = items.Where(c => c.CommunityRating.HasValue).Select(c => c.CommunityRating.Value).ToList();
            var poolMean = rated.Count > 0 ? rated.Average() : 7.5;

            var bestByKey = new Dictionary<string, (double Priority, CandidateItem Item)>(StringComparer.OrdinalIgnoreCase);
            foreach (var it in items)
            {
                var key = GetEffectiveKey(it);
                var eff = SmartRecommender.ComputeBayesianRating(it, poolMean);
                var prio = ComputeItemQualityScore(it, boostTags, eff) + Math.Max(0.0, it.QualitySpecScore) * 0.4;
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

            var ranked = pool
                .Select(c =>
                {
                    var clone = c.ShallowCloneForScoring();
                    var eff = SmartRecommender.ComputeBayesianRating(clone, poolMean, out var isOutlier);
                    clone.EffectiveRating = eff;
                    clone.IsLowVoteOutlier = isOutlier;
                    var score = ComputeItemQualityScore(clone, boostTags, eff) + (rng.NextDouble() * 0.5 - 0.25);
                    return (Score: score, Item: clone);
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
            var personFreq = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var it in pool)
            {
                if (!string.IsNullOrWhiteSpace(it.LeadPerson))
                {
                    personFreq[it.LeadPerson] = personFreq.TryGetValue(it.LeadPerson, out var cnt) ? cnt + 1 : 1;
                }
            }

            var ratedVals = pool.Where(c => c.CommunityRating.HasValue).Select(c => c.CommunityRating.Value).ToList();
            var poolMean = ratedVals.Count > 0 ? ratedVals.Average() : 7.5;
            var effList = new List<(CandidateItem Item, double Eff)>(pool.Count);
            foreach (var it in pool)
            {
                effList.Add((it, SmartRecommender.ComputeBayesianRating(it, poolMean)));
            }

            var sortedEff = effList.Select(x => x.Eff).OrderBy(v => v).ToList();
            var highRatingCutoff = sortedEff.Count >= 4 ? sortedEff[(int)(sortedEff.Count * 0.75)] : 8.0;

            var bucketBoost = new List<CandidateItem>();
            var bucketTop = new List<CandidateItem>();
            var bucketGeneral = new List<CandidateItem>();

            foreach (var (it, eff) in effList)
            {
                var hasBoostTag = boostTags.Count > 0 && (it.Tags != null && it.Tags.Any(t => !string.IsNullOrWhiteSpace(t) && boostTags.Contains(t.Trim())));
                var isHighRated = eff >= highRatingCutoff;
                var isFrequentPerson = !string.IsNullOrWhiteSpace(it.LeadPerson) &&
                                       personFreq.TryGetValue(it.LeadPerson, out var fc) && fc >= 5;

                if (hasBoostTag) bucketBoost.Add(it);
                else if (isHighRated || isFrequentPerson) bucketTop.Add(it);
                else bucketGeneral.Add(it);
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
                    if (taken >= quota || picked.Count >= targetCount) break;
                    if (usedIds.Contains(it.InternalId)) continue;

                    if (enforceLeadCap && maxPerLead > 0 && !string.IsNullOrWhiteSpace(it.LeadPerson))
                    {
                        if (leadCounts.TryGetValue(it.LeadPerson, out var cnt) && cnt >= maxPerLead) continue;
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

            foreach (var (bucket, quota) in bucketList) TryTake(bucket, quota, enforceLeadCap: true);
            if (picked.Count < targetCount)
            {
                foreach (var (bucket, _) in bucketList) TryTake(bucket, targetCount - picked.Count, enforceLeadCap: true);
            }

            if (picked.Count < targetCount)
            {
                foreach (var (bucket, _) in bucketList) TryTake(bucket, targetCount - picked.Count, enforceLeadCap: false);
            }

            return picked;
        }

        private static double ComputeItemQualityScore(CandidateItem it, HashSet<string> boostTags, double? overrideRating = null)
        {
            var score = overrideRating ?? it.EffectiveRating ?? it.CommunityRating ?? 0.0;
            if (boostTags != null && boostTags.Count > 0 && it.Tags != null)
            {
                var hits = it.Tags.Count(t => !string.IsNullOrWhiteSpace(t) && boostTags.Contains(t.Trim()));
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
            if (src == null) return new RuleHistory();

            return new RuleHistory
            {
                LastDate = src.LastDate ?? string.Empty,
                LastUpdatedUtc = src.LastUpdatedUtc ?? string.Empty,
                LastTargetId = src.LastTargetId ?? string.Empty,
                ConfigFingerprint = src.ConfigFingerprint ?? string.Empty,
                LastTheme = src.LastTheme ?? string.Empty,
                LastEditorial = src.LastEditorial ?? string.Empty,
                ManagedOverviewWritten = src.ManagedOverviewWritten,
                TodayItemIds = src.TodayItemIds != null ? new List<long>(src.TodayItemIds) : new List<long>(),
                RecentKeys = src.RecentKeys != null
                    ? new Dictionary<string, string>(src.RecentKeys, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                Impressions = CloneImpressions(src.Impressions),
                UserPicks = CloneUserPicks(src.UserPicks),
            };
        }

        internal static Dictionary<string, ImpressionRecord> CloneImpressions(Dictionary<string, ImpressionRecord> src)
        {
            var copy = new Dictionary<string, ImpressionRecord>(StringComparer.OrdinalIgnoreCase);
            if (src == null) return copy;
            foreach (var kv in src)
            {
                if (string.IsNullOrWhiteSpace(kv.Key) || kv.Value == null) continue;
                copy[kv.Key] = new ImpressionRecord
                {
                    ActiveCount = kv.Value.ActiveCount,
                    LastSeenDate = kv.Value.LastSeenDate ?? string.Empty,
                    LastCountedSlateDate = kv.Value.LastCountedSlateDate ?? string.Empty,
                };
            }

            return copy;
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
                    ConfigFingerprint = kv.Value.ConfigFingerprint ?? string.Empty,
                    UsedLlm = kv.Value.UsedLlm,
                    LlmAttemptedDate = kv.Value.LlmAttemptedDate ?? string.Empty,
                    Theme = kv.Value.Theme ?? string.Empty,
                    ItemIds = kv.Value.ItemIds != null ? new List<long>(kv.Value.ItemIds) : new List<long>(),
                    RecentKeys = kv.Value.RecentKeys != null
                        ? new Dictionary<string, string>(kv.Value.RecentKeys, StringComparer.OrdinalIgnoreCase)
                        : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                    Impressions = CloneImpressions(kv.Value.Impressions),
                };
            }

            return copy;
        }
    }
}
