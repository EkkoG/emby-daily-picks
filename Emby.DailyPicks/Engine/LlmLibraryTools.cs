using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Emby.DailyPicks.Engine
{
    public class LlmToolDefinition
    {
        public string Name { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string ParametersJson { get; set; } = "{}";
    }

    public class LlmToolCallRequest
    {
        public string CallId { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string ArgumentsJson { get; set; } = "{}";
    }

    /// <summary>
    /// Per-curation, strictly read-only, user-scoped, zero-network in-memory library tools for Emby.DailyPicks LLM curation.
    /// Guarantees multi-user isolation: search_library &amp; get_item_detail ONLY inspect the caller's permitted eligible pool,
    /// and get_user_watch_history ONLY inspects interactions belonging to the scoped user(s) (fail-closed on empty non-null scope).
    /// </summary>
    public class LlmLibraryToolSession
    {
        private const int MaxOutputChars = 3600;
        private readonly Dictionary<long, CandidateItem> _eligibleById;
        private readonly HashSet<long> _recalledIds;
        private readonly List<CandidateItem> _eligiblePool;
        private readonly double _poolMeanRating;
        private readonly Dictionary<long, CandidateItem> _lookupById;
        private readonly Dictionary<string, CandidateItem> _lookupByDedupKey;
        private readonly List<UserInteraction> _scopedInteractions;
        private readonly RuleHistory _prevHistory;
        private readonly DateTime _todayLocal;
        private readonly DateTime _nowUtc;
        private readonly TfIdfCorpus _sharedCorpus;
        private readonly Dictionary<long, float[]> _itemEmbeddings;
        private readonly string _discoveryBoostTag;
        private readonly List<ExternalUserProfileData> _scopedExternalProfiles;
        private readonly string _previousTheme;
        private readonly bool _allowPersonalComments;
        private readonly HashSet<long> _scopedPlayedIds;
        private readonly HashSet<long> _discoveredIds = new HashSet<long>();
        private readonly Dictionary<string, int> _usageCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private readonly object _sync = new object();

        public LlmLibraryToolSession(
            IReadOnlyList<CandidateItem> eligiblePool,
            IReadOnlyList<CandidateItem> recalledCandidates,
            IReadOnlyList<CandidateItem> profileContextItems,
            IReadOnlyList<UserInteraction> interactions,
            IReadOnlyCollection<string> scopedUserIds,
            RuleHistory prevHistory,
            DateTime todayLocal,
            DateTime? nowUtcOverride = null,
            TfIdfCorpus sharedCorpus = null,
            Dictionary<long, float[]> itemEmbeddings = null,
            string discoveryBoostTag = null,
            IReadOnlyList<ExternalUserProfileData> scopedExternalProfiles = null,
            string previousTheme = null)
        {
            _previousTheme = previousTheme ?? string.Empty;
            // Deduplicate by InternalId and let scored recalledCandidates overwrite unscored originals
            // so SignalHits, EffectiveRating, and IsLowVoteOutlier are preserved in get_item_detail & search_library.
            _eligibleById = new Dictionary<long, CandidateItem>();
            if (eligiblePool != null)
            {
                foreach (var c in eligiblePool)
                {
                    if (c != null && c.InternalId > 0)
                    {
                        _eligibleById[c.InternalId] = c;
                    }
                }
            }

            _recalledIds = new HashSet<long>();
            if (recalledCandidates != null)
            {
                foreach (var c in recalledCandidates)
                {
                    if (c != null && c.InternalId > 0)
                    {
                        _recalledIds.Add(c.InternalId);
                        _eligibleById[c.InternalId] = c;
                    }
                }
            }

            _eligiblePool = _eligibleById.Values.ToList();

            var ratingSum = 0.0;
            var ratingCnt = 0;
            foreach (var c in _eligiblePool)
            {
                var raw = c.CommunityRating ?? c.ImdbRating;
                if (raw.HasValue && raw.Value > 0)
                {
                    ratingSum += raw.Value;
                    ratingCnt++;
                }
            }

            _poolMeanRating = ratingCnt > 0 ? ratingSum / ratingCnt : 7.0;

            _lookupById = new Dictionary<long, CandidateItem>();
            _lookupByDedupKey = new Dictionary<string, CandidateItem>(StringComparer.OrdinalIgnoreCase);
            void IndexLookup(IReadOnlyList<CandidateItem> source)
            {
                if (source == null) return;
                foreach (var item in source)
                {
                    if (item == null || item.InternalId <= 0) continue;
                    if (!_lookupById.ContainsKey(item.InternalId)) _lookupById[item.InternalId] = item;
                    if (!string.IsNullOrWhiteSpace(item.DedupKey) && !_lookupByDedupKey.ContainsKey(item.DedupKey))
                    {
                        _lookupByDedupKey[item.DedupKey] = item;
                    }
                }
            }

            IndexLookup(_eligiblePool);
            IndexLookup(profileContextItems);

            // Fail-closed: only null means server-wide collective rule; non-null empty collection matches zero users.
            HashSet<string> userFilter = null;
            if (scopedUserIds != null)
            {
                userFilter = new HashSet<string>(
                    scopedUserIds.Where(u => !string.IsNullOrWhiteSpace(u)).Select(NormalizeUid),
                    StringComparer.OrdinalIgnoreCase);
            }

            _scopedInteractions = new List<UserInteraction>();
            _scopedPlayedIds = new HashSet<long>();
            if (interactions != null)
            {
                foreach (var inter in interactions)
                {
                    if (inter == null || inter.ItemInternalId <= 0) continue;
                    if (userFilter != null && !userFilter.Contains(NormalizeUid(inter.UserId))) continue;
                    _scopedInteractions.Add(inter);
                    if (inter.Played || inter.IsExternalWatched) _scopedPlayedIds.Add(inter.ItemInternalId);
                }
            }

            _prevHistory = prevHistory;
            _todayLocal = todayLocal;
            _nowUtc = nowUtcOverride ?? DateTime.UtcNow;
            _sharedCorpus = sharedCorpus;
            _itemEmbeddings = itemEmbeddings;
            _discoveryBoostTag = (discoveryBoostTag ?? string.Empty).Trim();
            // Fail-closed: collective mode (userFilter == null) and empty non-null scope both disallow personal external profiles
            if (userFilter == null || userFilter.Count == 0)
            {
                _scopedExternalProfiles = new List<ExternalUserProfileData>();
            }
            else
            {
                _scopedExternalProfiles = scopedExternalProfiles != null
                    ? scopedExternalProfiles.Where(p => p != null).ToList()
                    : new List<ExternalUserProfileData>();
            }

            _allowPersonalComments = userFilter != null && userFilter.Count == 1 && _scopedExternalProfiles.Count == 1;
        }

        public IReadOnlyList<CandidateItem> EligiblePool => _eligiblePool;

        /// <summary>
        /// Returns ONLY candidates outside the initial recalled shortlist that were actually surfaced to the LLM
        /// by search_library or get_item_detail during this session (strict whitelist against hallucinated ID collisions).
        /// </summary>
        public List<CandidateItem> GetDiscoveredCandidates()
        {
            lock (_sync)
            {
                var list = new List<CandidateItem>(_discoveredIds.Count);
                foreach (var id in _discoveredIds)
                {
                    if (_eligibleById.TryGetValue(id, out var cand))
                    {
                        list.Add(cand);
                    }
                }

                return list;
            }
        }

        public IReadOnlyList<LlmToolDefinition> GetToolDefinitions()
        {
            return new List<LlmToolDefinition>
            {
                new LlmToolDefinition
                {
                    Name = "search_library",
                    Description = "在当前用户有权限的完整媒体库候选池中按关键词、类型、题材、评分或时长检索未看/可推荐影片（毫秒级内存查询）。返回的高分遗珠 id 可直接选入 picks。",
                    ParametersJson =
                        "{\"type\":\"object\",\"properties\":{" +
                        "\"query\":{\"type\":\"string\",\"description\":\"可选检索词，匹配片名、导演/主演、标签、关键词、地区或简介\"}," +
                        "\"media_type\":{\"type\":\"string\",\"enum\":[\"all\",\"Movie\",\"Series\"],\"description\":\"筛选类型：all、Movie 或 Series\"}," +
                        "\"genre\":{\"type\":\"string\",\"description\":\"可选题材名，如科幻、悬疑、喜剧、动画\"}," +
                        "\"min_rating\":{\"type\":\"number\",\"description\":\"可选最低校准评分，如 7.5\"}," +
                        "\"max_runtime_min\":{\"type\":\"integer\",\"description\":\"可选最大片长（分钟），如 100（仅返回已知片长且不超过该值的影片）\"}," +
                        "\"limit\":{\"type\":\"integer\",\"description\":\"返回条数上限（1-15，默认 10）\"}" +
                        "}}"
                },
                new LlmToolDefinition
                {
                    Name = "get_item_detail",
                    Description = "查看当前候选池中某部影片的完整详情（完整简介、主创名单、全部标签含智能淘片推荐依据、时长、剧集观看进度、画质和中文字幕情况）。",
                    ParametersJson =
                        "{\"type\":\"object\",\"properties\":{" +
                        "\"id\":{\"type\":\"integer\",\"description\":\"影片内部数字 id\"}" +
                        "},\"required\":[\"id\"]}"
                },
                new LlmToolDefinition
                {
                    Name = "get_user_watch_history",
                    Description = "查看当前用户的观影细账，可区分真实播放看过、手动标记已看、红心收藏、中途弃剧，以及豆瓣高星心头好(douban_loved)、近期想看风向(douban_wish)与低星避雷(douban_disliked，含库外片单与短评)，也可按题材过滤。",
                    ParametersJson =
                        "{\"type\":\"object\",\"properties\":{" +
                        "\"category\":{\"type\":\"string\",\"enum\":[\"real_watched\",\"manual_marked\",\"favorites\",\"abandoned\",\"douban_loved\",\"douban_wish\",\"douban_disliked\",\"all\"],\"description\":\"维度：real_watched(真实播放)、manual_marked(手动标已看)、favorites(收藏)、abandoned(弃剧)、douban_loved(豆瓣4-5星好评含库外)、douban_wish(豆瓣想看风向含库外)、douban_disliked(豆瓣1-2星避雷含库外)、all(全部)\"}," +
                        "\"genre\":{\"type\":\"string\",\"description\":\"可选题材过滤词\"}," +
                        "\"limit\":{\"type\":\"integer\",\"description\":\"返回条数上限（1-20，默认 12）\"}" +
                        "}}"
                },
                new LlmToolDefinition
                {
                    Name = "get_recent_recommendations",
                    Description = "查看最近 N 天已经给当前规则/用户推荐过的影片与微主题，便于主动避开审美疲劳并制造风格反差。",
                    ParametersJson =
                        "{\"type\":\"object\",\"properties\":{" +
                        "\"days\":{\"type\":\"integer\",\"description\":\"回看天数（1-30，默认 14）\"}" +
                        "}}"
                },
                new LlmToolDefinition
                {
                    Name = "find_similar_in_library",
                    Description = "在当前允许的片库候选池中，用内容与语义相似度为某部已选定影片寻找最契合的双片联映搭子或同气质佳作（返回 id 可直接选入 picks）。",
                    ParametersJson =
                        "{\"type\":\"object\",\"properties\":{" +
                        "\"id\":{\"type\":\"integer\",\"description\":\"参考影片的内部数字 id\"}," +
                        "\"limit\":{\"type\":\"integer\",\"description\":\"返回条数上限（1-10，默认 6）\"}" +
                        "},\"required\":[\"id\"]}"
                },
                new LlmToolDefinition
                {
                    Name = "get_library_overview",
                    Description = "快速盘点当前允许片库的题材、地区、年代存量分布，以及最近刚入库的新片和带智能淘片标签的新片（返回的新片 id 可直接选入 picks）。",
                    ParametersJson = "{\"type\":\"object\",\"properties\":{}}"
                },
                new LlmToolDefinition
                {
                    Name = "get_franchise_status",
                    Description = "查看某个系列（传参考影片 id 或系列名）在库内的各部顺序及当前用户观看进度，精准推荐下一部应看的续集、避免跳部剧透。",
                    ParametersJson =
                        "{\"type\":\"object\",\"properties\":{" +
                        "\"id\":{\"type\":\"integer\",\"description\":\"可选参考影片数字 id\"}," +
                        "\"franchise_name\":{\"type\":\"string\",\"description\":\"可选系列名称关键词\"}" +
                        "}}"
                },
            };
        }

        public Dictionary<string, int> GetUsageSnapshot()
        {
            lock (_sync)
            {
                return new Dictionary<string, int>(_usageCounts, StringComparer.OrdinalIgnoreCase);
            }
        }

        public int DiscoveredCount
        {
            get
            {
                lock (_sync) return _discoveredIds.Count;
            }
        }

        public string Execute(string toolName, string argumentsJson)
        {
            var name = (toolName ?? string.Empty).Trim();
            var args = ParseArgs(argumentsJson);
            try
            {
                if (string.Equals(name, "search_library", StringComparison.OrdinalIgnoreCase))
                {
                    RecordUsage("search_library");
                    return ExecuteSearchLibrary(args);
                }

                if (string.Equals(name, "get_item_detail", StringComparison.OrdinalIgnoreCase))
                {
                    RecordUsage("get_item_detail");
                    return ExecuteGetItemDetail(args);
                }

                if (string.Equals(name, "get_user_watch_history", StringComparison.OrdinalIgnoreCase))
                {
                    RecordUsage("get_user_watch_history");
                    return ExecuteGetUserWatchHistory(args);
                }

                if (string.Equals(name, "get_recent_recommendations", StringComparison.OrdinalIgnoreCase))
                {
                    RecordUsage("get_recent_recommendations");
                    return ExecuteGetRecentRecommendations(args);
                }

                if (string.Equals(name, "find_similar_in_library", StringComparison.OrdinalIgnoreCase))
                {
                    RecordUsage("find_similar_in_library");
                    return ExecuteFindSimilarInLibrary(args);
                }

                if (string.Equals(name, "get_library_overview", StringComparison.OrdinalIgnoreCase))
                {
                    RecordUsage("get_library_overview");
                    return ExecuteGetLibraryOverview();
                }

                if (string.Equals(name, "get_franchise_status", StringComparison.OrdinalIgnoreCase))
                {
                    RecordUsage("get_franchise_status");
                    return ExecuteGetFranchiseStatus(args);
                }

                return "{\"error\":\"未知库内只读工具\"}";
            }
            catch
            {
                return "{\"error\":\"库内工具查询异常\"}";
            }
        }

        private double GetEffectiveRatingForRanking(CandidateItem c, out bool isLowVoteOutlier)
        {
            if (c.EffectiveRating.HasValue)
            {
                isLowVoteOutlier = c.IsLowVoteOutlier;
                return c.EffectiveRating.Value;
            }

            return SmartRecommender.ComputeBayesianRating(c, _poolMeanRating, out isLowVoteOutlier);
        }

        private string ExecuteSearchLibrary(Dictionary<string, object> args)
        {
            var query = GetStringArg(args, "query", 60);
            var mediaType = GetStringArg(args, "media_type", 16);
            var genre = GetStringArg(args, "genre", 30);
            var minRating = GetDoubleArg(args, "min_rating", 0.0, 0.0, 10.0);
            var maxRuntime = GetIntArg(args, "max_runtime_min", 0, 0, 1000);
            var limit = GetIntArg(args, "limit", 10, 1, 15);

            var filterMovie = string.Equals(mediaType, "Movie", StringComparison.OrdinalIgnoreCase);
            var filterSeries = string.Equals(mediaType, "Series", StringComparison.OrdinalIgnoreCase);

            var matched = new List<(CandidateItem Item, double EffRating, bool IsLowVoteOutlier)>();
            foreach (var c in _eligiblePool)
            {
                if (filterMovie && !string.Equals(c.MediaType, "Movie", StringComparison.OrdinalIgnoreCase)) continue;
                if (filterSeries && !string.Equals(c.MediaType, "Series", StringComparison.OrdinalIgnoreCase)) continue;

                var eff = GetEffectiveRatingForRanking(c, out var lowVote);
                var displayRating = lowVote ? eff : (c.CommunityRating ?? eff);
                if (minRating > 0 && displayRating < minRating) continue;

                if (maxRuntime > 0 && (!c.RuntimeMinutes.HasValue || c.RuntimeMinutes.Value <= 0 || c.RuntimeMinutes.Value > maxRuntime))
                {
                    continue;
                }

                if (!string.IsNullOrEmpty(genre))
                {
                    var hasGenre = c.Genres != null && c.Genres.Any(g => g != null && g.IndexOf(genre, StringComparison.OrdinalIgnoreCase) >= 0);
                    if (!hasGenre) continue;
                }

                if (!string.IsNullOrEmpty(query) && !MatchesQuery(c, query))
                {
                    continue;
                }

                matched.Add((c, eff, lowVote));
            }

            // Rank by Bayesian effective rating first so 1-vote 9.8/10.0 outliers never outrank high-vote classics
            var ordered = matched
                .OrderByDescending(x => x.EffRating)
                .ThenByDescending(x => Math.Max(x.Item.ImdbVotes ?? 0, x.Item.VoteCount ?? 0))
                .ThenBy(x => x.Item.InternalId)
                .Take(limit)
                .ToList();

            var itemJsons = new List<string>(ordered.Count);
            var emittedIds = new List<long>(ordered.Count);
            var approxLen = 64;
            foreach (var entry in ordered)
            {
                var itemJson = BuildCompactCandidateJson(entry.Item, entry.EffRating, entry.IsLowVoteOutlier);
                if (itemJsons.Count > 0 && approxLen + itemJson.Length + 8 > MaxOutputChars)
                {
                    break;
                }

                itemJsons.Add(itemJson);
                emittedIds.Add(entry.Item.InternalId);
                approxLen += itemJson.Length + 1;
            }

            lock (_sync)
            {
                foreach (var id in emittedIds)
                {
                    if (!_recalledIds.Contains(id))
                    {
                        _discoveredIds.Add(id);
                    }
                }
            }

            var sb = new StringBuilder(approxLen + 32);
            sb.Append('{');
            sb.Append($"\"pool_size\":{_eligiblePool.Count},");
            sb.Append($"\"matched_total\":{matched.Count},");
            sb.Append($"\"count\":{itemJsons.Count},");
            sb.Append("\"items\":[");
            sb.Append(string.Join(",", itemJsons));
            sb.Append("]}");
            return sb.ToString();
        }

        private string ExecuteGetItemDetail(Dictionary<string, object> args)
        {
            var id = GetLongArg(args, "id");
            if (id <= 0 || !_eligibleById.TryGetValue(id, out var c))
            {
                return "{\"error\":\"未在当前允许的片库候选池中找到该 id\"}";
            }

            if (!_recalledIds.Contains(c.InternalId))
            {
                lock (_sync)
                {
                    _discoveredIds.Add(c.InternalId);
                }
            }

            var eff = GetEffectiveRatingForRanking(c, out var lowVote);
            var sb = new StringBuilder(1024);
            sb.Append('{');
            sb.Append($"\"id\":{c.InternalId},");
            sb.Append($"\"type\":{LlmCurator.JsonString(c.MediaType)},");
            sb.Append($"\"title\":{LlmCurator.JsonString(CleanSnippet(c.Name, 80))},");
            if (c.ProductionYear.HasValue) sb.Append($"\"year\":{c.ProductionYear.Value},");
            if (c.CommunityRating.HasValue) sb.Append($"\"rating\":{c.CommunityRating.Value.ToString("0.0", CultureInfo.InvariantCulture)},");
            sb.Append($"\"eff_rating\":{eff.ToString("0.0", CultureInfo.InvariantCulture)},");
            if (lowVote) sb.Append("\"low_vote_outlier\":true,");
            var votes = Math.Max(c.ImdbVotes ?? 0, c.VoteCount ?? 0);
            if (votes > 0) sb.Append($"\"votes\":{votes},");
            if (c.RuntimeMinutes.HasValue && c.RuntimeMinutes.Value > 0) sb.Append($"\"min\":{c.RuntimeMinutes.Value},");
            if (!string.IsNullOrEmpty(c.Region)) sb.Append($"\"region\":{LlmCurator.JsonString(c.Region)},");
            if (!string.IsNullOrEmpty(c.QualityBadge)) sb.Append($"\"spec\":{LlmCurator.JsonString(c.QualityBadge)},");
            sb.Append($"\"has_cn_sub\":{(c.HasChineseSubtitle ? "true" : "false")},");
            sb.Append($"\"in_shortlist\":{(_recalledIds.Contains(c.InternalId) ? "true" : "false")},");
            sb.Append($"\"plays\":{c.GlobalPlayUsers},");
            if (string.Equals(c.MediaType, "Series", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrEmpty(c.SeriesStatus)) sb.Append($"\"series_status\":{LlmCurator.JsonString(c.SeriesStatus)},");
                if (c.TotalEpisodeCount > 0) sb.Append($"\"total_episodes\":{c.TotalEpisodeCount},");
                if (c.UserPlayedEpisodeCount > 0) sb.Append($"\"played_episodes\":{c.UserPlayedEpisodeCount},");
            }

            if (!string.IsNullOrEmpty(c.FranchiseName))
            {
                sb.Append($"\"franchise\":{LlmCurator.JsonString(c.FranchiseOrder > 0 ? $"{c.FranchiseName} #{c.FranchiseOrder}" : c.FranchiseName)},");
            }

            AppendStringArray(sb, "genres", c.Genres, 6, 24);
            sb.Append(',');
            AppendStringArray(sb, "people", c.People, 8, 36);
            sb.Append(',');
            AppendStringArray(sb, "tags", c.Tags, 8, 60);
            if (c.TmdbKeywords != null && c.TmdbKeywords.Count > 0)
            {
                sb.Append(',');
                AppendStringArray(sb, "keywords", c.TmdbKeywords, 8, 30);
            }

            if (c.SignalHits != null && c.SignalHits.Count > 0)
            {
                var sigLabels = c.SignalHits
                    .Where(h => h != null && !string.IsNullOrWhiteSpace(h.Label))
                    .OrderByDescending(h => Math.Abs(h.Delta))
                    .Select(h => h.Label)
                    .Distinct()
                    .Take(5)
                    .ToList();
                if (sigLabels.Count > 0)
                {
                    sb.Append(',');
                    AppendStringArray(sb, "signals", sigLabels, 5, 48);
                }
            }

            sb.Append($",\"overview\":{LlmCurator.JsonString(CleanSnippet(c.OverviewSnippet, 360))}");
            sb.Append('}');
            return sb.ToString();
        }

        private string ExecuteGetUserWatchHistory(Dictionary<string, object> args)
        {
            var category = GetStringArg(args, "category", 24).ToLowerInvariant();
            if (string.IsNullOrEmpty(category)) category = "real_watched";
            var genre = GetStringArg(args, "genre", 30);
            var limit = GetIntArg(args, "limit", 12, 1, 20);

            if (category == "douban_loved" || category == "douban_wish" || category == "douban_disliked")
            {
                return ExecuteGetDoubanTasteHistory(category, genre, limit);
            }

            var byItem = new Dictionary<long, (CandidateItem Item, bool IsFavorite, bool IsManualMarked, bool IsAbandoned, DateTime? LatestUtc, int Users, int MaxDoubanStar)>();
            foreach (var inter in _scopedInteractions)
            {
                var include = category == "all"
                    || (category == "real_watched" && inter.Played && !inter.IsManualMarked)
                    || (category == "manual_marked" && (inter.Played || inter.IsExternalWatched) && inter.IsManualMarked)
                    || (category == "favorites" && inter.IsFavorite)
                    || (category == "abandoned" && inter.IsAbandoned);
                if (!include) continue;

                if (!_lookupById.TryGetValue(inter.ItemInternalId, out var item)) continue;
                if (!string.IsNullOrEmpty(genre))
                {
                    var hasGenre = item.Genres != null && item.Genres.Any(g => g != null && g.IndexOf(genre, StringComparison.OrdinalIgnoreCase) >= 0);
                    if (!hasGenre) continue;
                }

                if (byItem.TryGetValue(item.InternalId, out var prev))
                {
                    var latest = (inter.LastPlayedDateUtc ?? DateTime.MinValue) > (prev.LatestUtc ?? DateTime.MinValue)
                        ? inter.LastPlayedDateUtc
                        : prev.LatestUtc;
                    // Preserve any user's favorite / abandoned signal while keeping manual_marked true only if all matched entries are manual
                    byItem[item.InternalId] = (
                        item,
                        prev.IsFavorite || inter.IsFavorite,
                        prev.IsManualMarked && inter.IsManualMarked,
                        prev.IsAbandoned || inter.IsAbandoned,
                        latest,
                        prev.Users + 1,
                        Math.Max(prev.MaxDoubanStar, inter.ExternalRating));
                }
                else
                {
                    byItem[item.InternalId] = (item, inter.IsFavorite, inter.IsManualMarked, inter.IsAbandoned, inter.LastPlayedDateUtc, 1, inter.ExternalRating);
                }
            }

            var ordered = byItem.Values
                .OrderByDescending(x => x.IsFavorite)
                .ThenByDescending(x => x.MaxDoubanStar >= 4 ? 1 : 0)
                .ThenByDescending(x => x.LatestUtc ?? DateTime.MinValue)
                .ThenByDescending(x => x.Users)
                .Take(limit)
                .ToList();

            var itemJsons = new List<string>(ordered.Count);
            var approxLen = 64;
            foreach (var x in ordered)
            {
                var entry = new StringBuilder(192);
                entry.Append('{');
                entry.Append($"\"title\":{LlmCurator.JsonString(CleanSnippet(x.Item.Name, 50))},");
                entry.Append($"\"type\":{LlmCurator.JsonString(x.Item.MediaType)},");
                if (x.Item.ProductionYear.HasValue) entry.Append($"\"year\":{x.Item.ProductionYear.Value},");
                AppendStringArray(entry, "genres", x.Item.Genres, 3, 20);
                entry.Append($",\"favorite\":{(x.IsFavorite ? "true" : "false")}");
                entry.Append($",\"manual_marked\":{(x.IsManualMarked ? "true" : "false")}");
                if (x.MaxDoubanStar > 0) entry.Append($",\"douban_star\":{x.MaxDoubanStar}");
                if (x.IsAbandoned) entry.Append(",\"abandoned\":true");
                if (x.Users > 1) entry.Append($",\"users\":{x.Users}");
                if (x.LatestUtc.HasValue)
                {
                    var daysAgo = Math.Max(0, (int)(_nowUtc - x.LatestUtc.Value).TotalDays);
                    entry.Append($",\"days_ago\":{daysAgo}");
                }

                entry.Append('}');
                var entryStr = entry.ToString();
                if (itemJsons.Count > 0 && approxLen + entryStr.Length + 8 > MaxOutputChars) break;
                itemJsons.Add(entryStr);
                approxLen += entryStr.Length + 1;
            }

            var sb = new StringBuilder(approxLen + 48);
            sb.Append('{');
            sb.Append($"\"category\":{LlmCurator.JsonString(category)},");
            sb.Append($"\"count\":{itemJsons.Count},");
            sb.Append("\"items\":[");
            sb.Append(string.Join(",", itemJsons));
            sb.Append("]}");
            return sb.ToString();
        }

        private string ExecuteGetDoubanTasteHistory(string category, string genre, int limit)
        {
            if (_scopedExternalProfiles == null || _scopedExternalProfiles.Count == 0)
            {
                return $"{{\"category\":{LlmCurator.JsonString(category)},\"count\":0,\"items\":[]}}";
            }

            var wantLoved = category == "douban_loved";
            var wantWish = category == "douban_wish";

            IEnumerable<ExternalTasteSample> ordered;
            if (wantWish)
            {
                // Round-robin interleave across scoped profiles so Partner B is not starved in Couple Mode
                var lists = _scopedExternalProfiles
                    .Select(p => (p.WishExamples ?? Enumerable.Empty<ExternalTasteSample>()).Where(s => s != null && !string.IsNullOrWhiteSpace(s.Title)).ToList())
                    .Where(l => l.Count > 0)
                    .ToList();
                var interleaved = new List<ExternalTasteSample>();
                for (var idx = 0; lists.Count > 0; idx++)
                {
                    var any = false;
                    foreach (var l in lists)
                    {
                        if (idx >= l.Count) continue;
                        any = true;
                        interleaved.Add(l[idx]);
                    }

                    if (!any) break;
                }

                ordered = interleaved;
            }
            else
            {
                var pool = _scopedExternalProfiles
                    .SelectMany(p => wantLoved
                        ? (p.LovedExamples ?? Enumerable.Empty<ExternalTasteSample>())
                        : (p.DislikedExamples ?? Enumerable.Empty<ExternalTasteSample>()))
                    .Where(s => s != null && !string.IsNullOrWhiteSpace(s.Title));
                ordered = wantLoved
                    ? pool.OrderByDescending(s => s.Rating).ThenByDescending(s => _allowPersonalComments && !string.IsNullOrEmpty(s.Comment) ? 1 : 0)
                    : pool.OrderBy(s => s.Rating).ThenByDescending(s => _allowPersonalComments && !string.IsNullOrEmpty(s.Comment) ? 1 : 0);
            }

            if (!string.IsNullOrEmpty(genre))
            {
                ordered = ordered.Where(s =>
                    (s.Genres != null && s.Genres.Any(g => g != null && g.IndexOf(genre, StringComparison.OrdinalIgnoreCase) >= 0)) ||
                    (_allowPersonalComments && s.Tags != null && s.Tags.Any(t => t != null && t.IndexOf(genre, StringComparison.OrdinalIgnoreCase) >= 0)));
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var itemJsons = new List<string>();
            var approxLen = 64;
            foreach (var s in ordered)
            {
                if (!seen.Add(s.Title.Trim())) continue;
                var entry = new StringBuilder(192);
                entry.Append('{');
                entry.Append($"\"title\":{LlmCurator.JsonString(CleanSnippet(s.Title, 48))},");
                entry.Append($"\"type\":{LlmCurator.JsonString(CleanSnippet(string.IsNullOrWhiteSpace(s.MediaType) ? "Movie" : s.MediaType, 16))},");
                var cleanYear = CleanSnippet(s.Year, 8);
                if (!string.IsNullOrEmpty(cleanYear)) entry.Append($"\"year\":{LlmCurator.JsonString(cleanYear)},");
                if (s.Rating > 0) entry.Append($"\"douban_star\":{s.Rating},");
                entry.Append($"\"in_library\":{(s.IsInLibrary ? "true" : "false")}");
                if (s.Genres != null && s.Genres.Count > 0)
                {
                    entry.Append(',');
                    AppendStringArray(entry, "genres", s.Genres, 3, 20);
                }

                if (_allowPersonalComments && s.Tags != null && s.Tags.Count > 0)
                {
                    entry.Append(',');
                    AppendStringArray(entry, "tags", s.Tags, 3, 20);
                }

                if (_allowPersonalComments && !string.IsNullOrWhiteSpace(s.Comment))
                {
                    entry.Append($",\"comment\":{LlmCurator.JsonString(CleanSnippet(s.Comment, 64))}");
                }

                entry.Append('}');
                var entryStr = entry.ToString();
                if (itemJsons.Count > 0 && approxLen + entryStr.Length + 8 > MaxOutputChars) break;
                itemJsons.Add(entryStr);
                approxLen += entryStr.Length + 1;
                if (itemJsons.Count >= limit) break;
            }

            var sb = new StringBuilder(approxLen + 48);
            sb.Append('{');
            sb.Append($"\"category\":{LlmCurator.JsonString(category)},");
            sb.Append($"\"count\":{itemJsons.Count},");
            sb.Append("\"items\":[");
            sb.Append(string.Join(",", itemJsons));
            sb.Append("]}");
            return sb.ToString();
        }

        private string ExecuteGetRecentRecommendations(Dictionary<string, object> args)
        {
            var days = GetIntArg(args, "days", 14, 1, 30);
            if (_prevHistory == null)
            {
                return "{\"count\":0,\"items\":[]}";
            }

            var cutoff = _todayLocal.Date.AddDays(-days);
            var rows = new List<(DateTime Date, string Title)>();
            var seenTitles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (_prevHistory.RecentKeys != null)
            {
                foreach (var kv in _prevHistory.RecentKeys)
                {
                    if (!DateTime.TryParseExact(kv.Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var recDate))
                    {
                        continue;
                    }

                    if (recDate < cutoff) continue;
                    string title = kv.Key;
                    if (_lookupByDedupKey.TryGetValue(kv.Key, out var item))
                    {
                        title = item.Name;
                    }

                    if (!string.IsNullOrWhiteSpace(title) && seenTitles.Add(title))
                    {
                        rows.Add((recDate, title));
                    }
                }
            }

            if (_prevHistory.TodayItemIds != null &&
                DateTime.TryParseExact(_prevHistory.LastDate ?? string.Empty, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var lastDate) &&
                lastDate >= cutoff)
            {
                foreach (var id in _prevHistory.TodayItemIds)
                {
                    if (_lookupById.TryGetValue(id, out var item) && !string.IsNullOrWhiteSpace(item.Name) && seenTitles.Add(item.Name))
                    {
                        rows.Add((lastDate, item.Name));
                    }
                }
            }

            var ordered = rows.OrderByDescending(r => r.Date).Take(25).ToList();
            var itemJsons = new List<string>(ordered.Count);
            var approxLen = 128;
            foreach (var r in ordered)
            {
                var rowJson = $"{{\"date\":{LlmCurator.JsonString(r.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))},\"title\":{LlmCurator.JsonString(CleanSnippet(r.Title, 50))}}}";
                if (itemJsons.Count > 0 && approxLen + rowJson.Length + 8 > MaxOutputChars) break;
                itemJsons.Add(rowJson);
                approxLen += rowJson.Length + 1;
            }

            var sb = new StringBuilder(approxLen + 64);
            sb.Append('{');
            sb.Append($"\"last_date\":{LlmCurator.JsonString(_prevHistory.LastDate ?? string.Empty)},");
            sb.Append($"\"last_theme\":{LlmCurator.JsonString(CleanSnippet(_previousTheme, 40))},");
            sb.Append($"\"days\":{days},");
            sb.Append($"\"count\":{itemJsons.Count},");
            sb.Append("\"items\":[");
            sb.Append(string.Join(",", itemJsons));
            sb.Append("]}");
            return sb.ToString();
        }

        private string ExecuteFindSimilarInLibrary(Dictionary<string, object> args)
        {
            var refId = GetLongArg(args, "id");
            var limit = GetIntArg(args, "limit", 6, 1, 10);
            if (refId <= 0 || !_eligibleById.TryGetValue(refId, out var anchor))
            {
                return "{\"error\":\"未在当前允许的片库候选池中找到该参考 id\"}";
            }

            Dictionary<string, double> anchorTfidf = null;
            _sharedCorpus?.Vectors?.TryGetValue(refId, out anchorTfidf);
            float[] anchorEmb = null;
            _itemEmbeddings?.TryGetValue(refId, out anchorEmb);

            var anchorGenres = new HashSet<string>((anchor.Genres ?? new List<string>()).Where(g => !string.IsNullOrWhiteSpace(g)), StringComparer.OrdinalIgnoreCase);
            var anchorPeople = new HashSet<string>((anchor.People ?? new List<string>()).Where(p => !string.IsNullOrWhiteSpace(p)), StringComparer.OrdinalIgnoreCase);
            var anchorKeywords = new HashSet<string>((anchor.TmdbKeywords ?? new List<string>()).Where(k => !string.IsNullOrWhiteSpace(k)), StringComparer.OrdinalIgnoreCase);

            var scored = new List<(CandidateItem Item, double Sim, double Eff, bool LowVote, string OverlapHint)>();
            foreach (var c in _eligiblePool)
            {
                if (c.InternalId == refId) continue;

                var sim = 0.0;
                if (anchorEmb != null && _itemEmbeddings != null && _itemEmbeddings.TryGetValue(c.InternalId, out var candEmb) && candEmb != null)
                {
                    sim += Math.Max(0.0, DotProduct(anchorEmb, candEmb)) * 0.55;
                }

                if (anchorTfidf != null && _sharedCorpus?.Vectors != null && _sharedCorpus.Vectors.TryGetValue(c.InternalId, out var candTfidf) && candTfidf != null)
                {
                    sim += SparseCosine(anchorTfidf, candTfidf) * 0.45;
                }

                var sharedGenres = (c.Genres ?? new List<string>()).Where(g => !string.IsNullOrWhiteSpace(g) && anchorGenres.Contains(g)).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToList();
                var sharedPeople = (c.People ?? new List<string>()).Where(p => !string.IsNullOrWhiteSpace(p) && anchorPeople.Contains(p)).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToList();
                var sharedKw = (c.TmdbKeywords ?? new List<string>()).Where(k => !string.IsNullOrWhiteSpace(k) && anchorKeywords.Contains(k)).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToList();

                // Fallback structural overlap when TF-IDF / embedding vectors aren't populated
                if (sim <= 1e-6)
                {
                    sim += sharedGenres.Count * 0.18 + sharedPeople.Count * 0.30 + sharedKw.Count * 0.22;
                    if (!string.IsNullOrEmpty(anchor.Region) && string.Equals(anchor.Region, c.Region, StringComparison.OrdinalIgnoreCase)) sim += 0.08;
                }
                else
                {
                    sim += sharedPeople.Count * 0.08 + sharedKw.Count * 0.06;
                }

                if (sim <= 0.05) continue;

                var eff = GetEffectiveRatingForRanking(c, out var lowVote);
                var hintParts = new List<string>();
                if (sharedPeople.Count > 0) hintParts.Add("同主创:" + string.Join("/", sharedPeople));
                if (sharedKw.Count > 0) hintParts.Add("同母题:" + string.Join("/", sharedKw));
                if (hintParts.Count == 0 && sharedGenres.Count > 0) hintParts.Add("同类型:" + string.Join("/", sharedGenres));

                scored.Add((c, sim, eff, lowVote, string.Join("；", hintParts)));
            }

            var top = scored
                .OrderByDescending(x => x.Sim * 0.75 + (x.Eff / 10.0) * 0.25)
                .ThenByDescending(x => x.Eff)
                .Take(limit)
                .ToList();

            var itemJsons = new List<string>(top.Count);
            var emittedIds = new List<long>(top.Count);
            var approxLen = 96;
            foreach (var x in top)
            {
                var baseJson = BuildCompactCandidateJson(x.Item, x.Eff, x.LowVote);
                var extra = $",\"sim\":{x.Sim.ToString("0.00", CultureInfo.InvariantCulture)}";
                if (!string.IsNullOrEmpty(x.OverlapHint))
                {
                    extra += $",\"match\":{LlmCurator.JsonString(CleanSnippet(x.OverlapHint, 48))}";
                }

                var merged = baseJson.Substring(0, baseJson.Length - 1) + extra + "}";
                if (itemJsons.Count > 0 && approxLen + merged.Length + 8 > MaxOutputChars) break;
                itemJsons.Add(merged);
                emittedIds.Add(x.Item.InternalId);
                approxLen += merged.Length + 1;
            }

            lock (_sync)
            {
                foreach (var id in emittedIds)
                {
                    if (!_recalledIds.Contains(id)) _discoveredIds.Add(id);
                }
            }

            var sb = new StringBuilder(approxLen + 64);
            sb.Append('{');
            sb.Append($"\"anchor_id\":{anchor.InternalId},");
            sb.Append($"\"anchor_title\":{LlmCurator.JsonString(CleanSnippet(anchor.Name, 50))},");
            sb.Append($"\"count\":{itemJsons.Count},");
            sb.Append("\"items\":[");
            sb.Append(string.Join(",", itemJsons));
            sb.Append("]}");
            return sb.ToString();
        }

        private string ExecuteGetLibraryOverview()
        {
            var movies = 0;
            var series = 0;
            var genreCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var regionCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var decadeCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var recentCutoff = _nowUtc.AddDays(-21);
            var recentOrDiscovery = new List<(CandidateItem Item, bool IsDiscovery, DateTime Created)>();

            foreach (var c in _eligiblePool)
            {
                if (string.Equals(c.MediaType, "Series", StringComparison.OrdinalIgnoreCase)) series++; else movies++;
                if (c.Genres != null)
                {
                    foreach (var g in c.Genres.Where(x => !string.IsNullOrWhiteSpace(x)).Take(3))
                    {
                        var gk = g.Trim();
                        genreCounts[gk] = genreCounts.TryGetValue(gk, out var cnt) ? cnt + 1 : 1;
                    }
                }

                if (!string.IsNullOrWhiteSpace(c.Region))
                {
                    var rk = c.Region.Trim();
                    regionCounts[rk] = regionCounts.TryGetValue(rk, out var cnt) ? cnt + 1 : 1;
                }

                if (c.ProductionYear.HasValue && c.ProductionYear.Value >= 1920)
                {
                    var dec = $"{(c.ProductionYear.Value / 10) * 10}s";
                    decadeCounts[dec] = decadeCounts.TryGetValue(dec, out var cnt) ? cnt + 1 : 1;
                }

                var hasDiscoveryTag = !string.IsNullOrEmpty(_discoveryBoostTag) &&
                                      c.Tags != null &&
                                      c.Tags.Any(t => !string.IsNullOrWhiteSpace(t) &&
                                                      (string.Equals(t.Trim(), _discoveryBoostTag, StringComparison.OrdinalIgnoreCase) ||
                                                       t.Trim().StartsWith(_discoveryBoostTag + "：", StringComparison.OrdinalIgnoreCase) ||
                                                       t.Trim().StartsWith(_discoveryBoostTag + ":", StringComparison.OrdinalIgnoreCase)));
                var isRecent = c.DateCreatedUtc.HasValue && c.DateCreatedUtc.Value >= recentCutoff;
                if (hasDiscoveryTag || isRecent)
                {
                    recentOrDiscovery.Add((c, hasDiscoveryTag, c.DateCreatedUtc ?? DateTime.MinValue));
                }
            }

            var topRecent = recentOrDiscovery
                .OrderByDescending(x => x.IsDiscovery)
                .ThenByDescending(x => x.Created)
                .Take(8)
                .ToList();

            var emittedIds = new List<long>();
            var recentJsons = new List<string>();
            foreach (var x in topRecent)
            {
                var eff = GetEffectiveRatingForRanking(x.Item, out var lowVote);
                var j = BuildCompactCandidateJson(x.Item, eff, lowVote);
                if (x.IsDiscovery)
                {
                    j = j.Substring(0, j.Length - 1) + ",\"discovery_pick\":true}";
                }

                recentJsons.Add(j);
                emittedIds.Add(x.Item.InternalId);
            }

            lock (_sync)
            {
                foreach (var id in emittedIds)
                {
                    if (!_recalledIds.Contains(id)) _discoveredIds.Add(id);
                }
            }

            var sb = new StringBuilder(1024);
            sb.Append('{');
            sb.Append($"\"eligible_total\":{_eligiblePool.Count},\"movies\":{movies},\"series\":{series},");
            AppendCountMap(sb, "top_genres", genreCounts.OrderByDescending(kv => kv.Value).Take(10));
            sb.Append(',');
            AppendCountMap(sb, "top_regions", regionCounts.OrderByDescending(kv => kv.Value).Take(8));
            sb.Append(',');
            AppendCountMap(sb, "decades", decadeCounts.OrderByDescending(kv => kv.Key, StringComparer.Ordinal).Take(6));
            sb.Append(",\"recent_or_discovery_items\":[");
            var curLen = sb.Length;
            var writtenRecent = 0;
            foreach (var rj in recentJsons)
            {
                if (writtenRecent > 0 && curLen + rj.Length + 16 > MaxOutputChars) break;
                if (writtenRecent > 0) { sb.Append(','); curLen++; }
                sb.Append(rj);
                curLen += rj.Length;
                writtenRecent++;
            }

            sb.Append("]}");
            return sb.ToString();
        }

        private string ExecuteGetFranchiseStatus(Dictionary<string, object> args)
        {
            var refId = GetLongArg(args, "id");
            var franchiseQuery = GetStringArg(args, "franchise_name", 60);
            var franchiseKey = string.Empty;

            if (refId > 0 && _eligibleById.TryGetValue(refId, out var anchor))
            {
                franchiseKey = anchor.FranchiseKey ?? string.Empty;
                if (string.IsNullOrEmpty(franchiseQuery)) franchiseQuery = anchor.FranchiseName ?? string.Empty;
            }

            if (string.IsNullOrEmpty(franchiseKey) && string.IsNullOrEmpty(franchiseQuery))
            {
                return "{\"error\":\"请提供有效系列影片 id 或 franchise_name\"}";
            }

            // Strictly scope to items either in _eligibleById OR already played by the scoped user(s) (zero cross-user library leak)
            var matched = new Dictionary<long, CandidateItem>();
            void CollectFrom(IEnumerable<CandidateItem> src, bool requirePlayedByScopedUser)
            {
                foreach (var c in src)
                {
                    if (c == null || c.InternalId <= 0 || matched.ContainsKey(c.InternalId)) continue;
                    if (requirePlayedByScopedUser && !_scopedPlayedIds.Contains(c.InternalId)) continue;
                    var hitKey = !string.IsNullOrEmpty(franchiseKey) && string.Equals(c.FranchiseKey, franchiseKey, StringComparison.OrdinalIgnoreCase);
                    var hitName = !string.IsNullOrEmpty(franchiseQuery) &&
                                  ((!string.IsNullOrEmpty(c.FranchiseName) && c.FranchiseName.IndexOf(franchiseQuery, StringComparison.OrdinalIgnoreCase) >= 0) ||
                                   (!string.IsNullOrEmpty(c.Name) && c.Name.IndexOf(franchiseQuery, StringComparison.OrdinalIgnoreCase) >= 0));
                    if (hitKey || hitName)
                    {
                        matched[c.InternalId] = c;
                    }
                }
            }

            CollectFrom(_eligiblePool, requirePlayedByScopedUser: false);
            CollectFrom(_lookupById.Values, requirePlayedByScopedUser: true);

            var ordered = matched.Values
                .OrderBy(c => c.FranchiseOrder > 0 ? c.FranchiseOrder : 999)
                .ThenBy(c => c.ProductionYear ?? 9999)
                .ThenBy(c => c.InternalId)
                .Take(12)
                .ToList();

            var emittedEligibleIds = new List<long>();
            var rows = new List<string>(ordered.Count);
            foreach (var c in ordered)
            {
                var isEligible = _eligibleById.ContainsKey(c.InternalId);
                var isWatched = _scopedPlayedIds.Contains(c.InternalId);
                var row = new StringBuilder(160);
                row.Append('{');
                if (isEligible)
                {
                    row.Append($"\"id\":{c.InternalId},");
                    emittedEligibleIds.Add(c.InternalId);
                }

                if (c.FranchiseOrder > 0) row.Append($"\"order\":{c.FranchiseOrder},");
                row.Append($"\"title\":{LlmCurator.JsonString(CleanSnippet(c.Name, 50))},");
                if (c.ProductionYear.HasValue) row.Append($"\"year\":{c.ProductionYear.Value},");
                row.Append($"\"watched\":{(isWatched ? "true" : "false")},");
                row.Append($"\"eligible\":{(isEligible ? "true" : "false")}");
                row.Append('}');
                rows.Add(row.ToString());
            }

            lock (_sync)
            {
                foreach (var id in emittedEligibleIds)
                {
                    if (!_recalledIds.Contains(id)) _discoveredIds.Add(id);
                }
            }

            var sb = new StringBuilder(512);
            sb.Append('{');
            sb.Append($"\"franchise\":{LlmCurator.JsonString(CleanSnippet(franchiseQuery, 50))},");
            sb.Append($"\"count\":{rows.Count},");
            sb.Append("\"items\":[");
            sb.Append(string.Join(",", rows));
            sb.Append("]}");
            return sb.ToString();
        }

        private static double DotProduct(float[] a, float[] b)
        {
            if (a == null || b == null || a.Length != b.Length || a.Length == 0) return 0.0;
            double sum = 0.0;
            for (var i = 0; i < a.Length; i++) sum += a[i] * b[i];
            return sum;
        }

        private static double SparseCosine(Dictionary<string, double> a, Dictionary<string, double> b)
        {
            if (a == null || b == null || a.Count == 0 || b.Count == 0) return 0.0;
            var small = a.Count <= b.Count ? a : b;
            var large = ReferenceEquals(small, a) ? b : a;
            double dot = 0.0, normA = 0.0, normB = 0.0;
            foreach (var kv in a) normA += kv.Value * kv.Value;
            foreach (var kv in b) normB += kv.Value * kv.Value;
            if (normA <= 1e-12 || normB <= 1e-12) return 0.0;
            foreach (var kv in small)
            {
                if (large.TryGetValue(kv.Key, out var v)) dot += kv.Value * v;
            }

            return dot / (Math.Sqrt(normA) * Math.Sqrt(normB));
        }

        private static void AppendCountMap(StringBuilder sb, string key, IEnumerable<KeyValuePair<string, int>> items)
        {
            sb.Append(LlmCurator.JsonString(key)).Append(":{");
            var first = true;
            foreach (var kv in items)
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append(LlmCurator.JsonString(CleanSnippet(kv.Key, 24))).Append(':').Append(kv.Value);
            }

            sb.Append('}');
        }

        private string BuildCompactCandidateJson(CandidateItem c, double effRating, bool isLowVoteOutlier)
        {
            var sb = new StringBuilder(256);
            sb.Append('{');
            sb.Append($"\"id\":{c.InternalId},");
            sb.Append($"\"type\":{LlmCurator.JsonString(c.MediaType)},");
            sb.Append($"\"title\":{LlmCurator.JsonString(CleanSnippet(c.Name, 48))},");
            if (c.ProductionYear.HasValue) sb.Append($"\"year\":{c.ProductionYear.Value},");
            var rating = isLowVoteOutlier ? effRating : (c.CommunityRating ?? effRating);
            sb.Append($"\"rating\":{rating.ToString("0.0", CultureInfo.InvariantCulture)},");
            if (Math.Abs(effRating - rating) >= 0.25)
            {
                sb.Append($"\"eff_rating\":{effRating.ToString("0.0", CultureInfo.InvariantCulture)},");
            }

            var votes = Math.Max(c.ImdbVotes ?? 0, c.VoteCount ?? 0);
            if (votes > 0) sb.Append($"\"votes\":{votes},");
            if (c.RuntimeMinutes.HasValue && c.RuntimeMinutes.Value > 0) sb.Append($"\"min\":{c.RuntimeMinutes.Value},");
            sb.Append($"\"in_shortlist\":{(_recalledIds.Contains(c.InternalId) ? "true" : "false")},");
            AppendStringArray(sb, "genres", c.Genres, 3, 18);
            if (c.People != null && c.People.Count > 0)
            {
                sb.Append(',');
                AppendStringArray(sb, "cast", c.People, 3, 28);
            }

            if (c.Tags != null && c.Tags.Count > 0)
            {
                sb.Append(',');
                AppendStringArray(sb, "tags", c.Tags, 3, 40);
            }

            sb.Append('}');
            return sb.ToString();
        }

        private static bool MatchesQuery(CandidateItem c, string query)
        {
            if (string.IsNullOrEmpty(query)) return true;
            if (!string.IsNullOrEmpty(c.Name) && c.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (!string.IsNullOrEmpty(c.LeadPerson) && c.LeadPerson.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (!string.IsNullOrEmpty(c.Region) && c.Region.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (!string.IsNullOrEmpty(c.FranchiseName) && c.FranchiseName.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (!string.IsNullOrEmpty(c.OverviewSnippet) && c.OverviewSnippet.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            if (c.Genres != null && c.Genres.Any(g => g != null && g.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)) return true;
            if (c.People != null && c.People.Any(p => p != null && p.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)) return true;
            if (c.Tags != null && c.Tags.Any(t => t != null && t.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)) return true;
            if (c.TmdbKeywords != null && c.TmdbKeywords.Any(k => k != null && k.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)) return true;
            return false;
        }

        private void RecordUsage(string name)
        {
            if (string.IsNullOrEmpty(name)) return;
            lock (_sync)
            {
                _usageCounts[name] = _usageCounts.TryGetValue(name, out var prev) ? prev + 1 : 1;
            }
        }

        private static Dictionary<string, object> ParseArgs(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return new Dictionary<string, object>();
            return LlmCurator.MiniJson.Parse(json) as Dictionary<string, object> ?? new Dictionary<string, object>();
        }

        private static string GetStringArg(Dictionary<string, object> args, string key, int maxLen)
        {
            if (args == null || !args.TryGetValue(key, out var val) || val == null) return string.Empty;
            var s = Convert.ToString(val, CultureInfo.InvariantCulture) ?? string.Empty;
            return CleanSnippet(s, maxLen);
        }

        private static int GetIntArg(Dictionary<string, object> args, string key, int def, int min, int max)
        {
            if (args == null || !args.TryGetValue(key, out var val) || val == null || val is bool) return def;
            if (val is long l) return (int)Math.Max(min, Math.Min(max, l));
            if (val is int i) return Math.Max(min, Math.Min(max, i));
            if (val is double d && !double.IsNaN(d) && !double.IsInfinity(d)) return (int)Math.Max(min, Math.Min(max, Math.Round(d)));
            return int.TryParse(Convert.ToString(val, CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? Math.Max(min, Math.Min(max, parsed))
                : def;
        }

        private static long GetLongArg(Dictionary<string, object> args, string key)
        {
            if (args == null || !args.TryGetValue(key, out var val) || val == null || val is bool) return 0;
            if (val is long l) return l;
            if (val is int i) return i;
            if (val is double d && !double.IsNaN(d) && !double.IsInfinity(d)) return (long)Math.Round(d);
            return long.TryParse(Convert.ToString(val, CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : 0;
        }

        private static double GetDoubleArg(Dictionary<string, object> args, string key, double def, double min, double max)
        {
            if (args == null || !args.TryGetValue(key, out var val) || val == null || val is bool) return def;
            if (val is double d && !double.IsNaN(d) && !double.IsInfinity(d)) return Math.Max(min, Math.Min(max, d));
            if (val is long l) return Math.Max(min, Math.Min(max, l));
            return double.TryParse(Convert.ToString(val, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                ? Math.Max(min, Math.Min(max, parsed))
                : def;
        }

        private static void AppendStringArray(StringBuilder sb, string key, IReadOnlyList<string> values, int maxItems, int maxItemLen)
        {
            sb.Append(LlmCurator.JsonString(key)).Append(":[");
            if (values != null)
            {
                var written = 0;
                foreach (var v in values)
                {
                    if (written >= maxItems) break;
                    var clean = CleanSnippet(v, maxItemLen);
                    if (string.IsNullOrEmpty(clean)) continue;
                    if (written > 0) sb.Append(',');
                    sb.Append(LlmCurator.JsonString(clean));
                    written++;
                }
            }

            sb.Append(']');
        }

        private static string CleanSnippet(string s, int maxLen)
        {
            if (string.IsNullOrWhiteSpace(s)) return string.Empty;
            var trimmed = s.Trim();
            var sb = new StringBuilder(Math.Min(trimmed.Length, maxLen + 8));
            var prevSpace = false;
            for (var i = 0; i < trimmed.Length; i++)
            {
                var ch = trimmed[i];
                if (ch < 32 || ch == 127 || char.IsWhiteSpace(ch))
                {
                    if (!prevSpace)
                    {
                        if (sb.Length >= maxLen) break;
                        sb.Append(' ');
                        prevSpace = true;
                    }

                    continue;
                }

                if (char.IsHighSurrogate(ch))
                {
                    if (i + 1 < trimmed.Length && char.IsLowSurrogate(trimmed[i + 1]))
                    {
                        if (sb.Length + 2 > maxLen) break;
                        sb.Append(ch);
                        sb.Append(trimmed[i + 1]);
                        i++;
                        prevSpace = false;
                    }

                    continue;
                }

                if (char.IsLowSurrogate(ch)) continue;
                if (sb.Length >= maxLen) break;
                sb.Append(ch);
                prevSpace = false;
            }

            return sb.ToString().Trim();
        }

        private static string NormalizeUid(string uid)
        {
            return string.IsNullOrWhiteSpace(uid) ? string.Empty : uid.Trim().Replace("-", string.Empty);
        }
    }
}
