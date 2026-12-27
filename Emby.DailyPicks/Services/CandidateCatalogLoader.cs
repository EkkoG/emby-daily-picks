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
using MediaBrowser.Model.Entities;

namespace Emby.DailyPicks.Services
{
    /// <summary>
    /// Loads and enriches read-only media candidates from the Emby library:
    /// filtering, dedup keys, MediaStreams AV/subtitle specs, local TMDB/NFO metadata,
    /// IMDb public ratings/votes, cast birthdays, and movie franchise order.
    /// </summary>
    internal sealed class CandidateCatalogLoader
    {
        private static readonly string[] DedupProviders = { "Tmdb", "Imdb", "Tvdb", "MetaTube" };

        private static readonly Regex LeadingBracketTagRe =
            new Regex(@"^\s*(?:\[[^\]]{1,20}\]\s*)+", RegexOptions.Compiled);

        private static readonly Regex CodePrefixRe =
            new Regex(@"^([A-Z]{2,8})[-_ ]?0*(\d{2,6})\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex ChineseWordTokenRe =
            new Regex(@"(?:^|[\s._\-\[\]()/])(?:chs|cht|zh-cn|zh-tw|zh-hk|zh-hans|zh-hant)(?:$|[\s._\-\[\]()/])", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly HashSet<string> ChineseIsoCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "chi", "zho", "cmn", "yue", "zh", "zh-cn", "zh-tw", "zh-hk", "zh-hans", "zh-hant", "chs", "cht",
        };

        private readonly ILibraryManager _libraryManager;

        public CandidateCatalogLoader(ILibraryManager libraryManager)
        {
            _libraryManager = libraryManager;
        }

        public string[] GetIncludeTypesForRule(PickRule rule)
        {
            var mt = (rule?.MediaTypes ?? "Both").Trim();
            if (string.Equals(mt, "Series", StringComparison.OrdinalIgnoreCase)) return new[] { "Series" };
            if (string.Equals(mt, "Movie", StringComparison.OrdinalIgnoreCase)) return new[] { "Movie" };
            return new[] { "Movie", "Series" };
        }

        public long[] ParseLibraryIds(string csv)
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

        public List<CandidateItem> LoadCandidatesForRule(
            PickRule rule,
            DateTime todayLocal,
            bool needPeople,
            bool needVotes,
            bool probeMediaStreams)
        {
            var query = new InternalItemsQuery
            {
                IncludeItemTypes = GetIncludeTypesForRule(rule),
                Recursive = true,
                IsVirtualItem = false,
            };

            if (rule.MinRating > 0) query.MinCommunityRating = rule.MinRating;

            var parentIds = ParseLibraryIds(rule.LibraryIds);
            if (parentIds.Length > 0) query.AncestorIds = parentIds;

            var items = _libraryManager.GetItemList(query) ?? Array.Empty<BaseItem>();

            var includeGenres = SelectionEngine.ParseCsvSet(rule.IncludeGenres);
            var excludeGenres = SelectionEngine.ParseCsvSet(rule.ExcludeGenres);
            var includeTags = SelectionEngine.ParseCsvSet(rule.IncludeTags);
            var excludeTags = SelectionEngine.ParseCsvSet(rule.ExcludeTags);

            var candidates = new List<CandidateItem>(items.Length);
            var seenIds = new HashSet<long>();
            foreach (var item in items)
            {
                if (item == null || item.InternalId <= 0 || !seenIds.Add(item.InternalId)) continue;

                if (rule.MinYear > 0 && (!item.ProductionYear.HasValue || item.ProductionYear.Value < rule.MinYear)) continue;
                if (rule.MaxYear > 0 && (!item.ProductionYear.HasValue || item.ProductionYear.Value > rule.MaxYear)) continue;

                var genres = item.Genres != null
                    ? item.Genres.Where(g => !string.IsNullOrWhiteSpace(g)).Select(g => g.Trim()).ToList()
                    : new List<string>();
                if (includeGenres.Count > 0 && !genres.Any(g => includeGenres.Contains(g))) continue;
                if (excludeGenres.Count > 0 && genres.Any(g => excludeGenres.Contains(g))) continue;

                var tags = item.Tags != null
                    ? item.Tags.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).ToList()
                    : new List<string>();
                if (includeTags.Count > 0 && !tags.Any(t => includeTags.Contains(t))) continue;
                if (excludeTags.Count > 0 && tags.Any(t => excludeTags.Contains(t))) continue;

                candidates.Add(BuildCandidateItem(
                    item,
                    genres,
                    tags,
                    isPlayed: false,
                    todayLocal,
                    needPeople,
                    needLocalTmdbMeta: needVotes || rule.EnableRichDimensions,
                    probeNfo: needVotes,
                    probeMediaStreams: probeMediaStreams));
            }

            return candidates;
        }

        public Dictionary<long, BaseItem> ResolveBaseItems(IEnumerable<CandidateItem> candidates)
        {
            var baseItemById = new Dictionary<long, BaseItem>();
            if (candidates == null) return baseItemById;
            foreach (var c in candidates)
            {
                if (c != null && c.InternalId > 0 && !baseItemById.ContainsKey(c.InternalId))
                {
                    baseItemById[c.InternalId] = _libraryManager.GetItemById(c.InternalId);
                }
            }

            return baseItemById;
        }

        public async Task EnrichImdbRatingsAsync(List<CandidateItem> candidates, CancellationToken cancellationToken)
        {
            var needed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in candidates)
            {
                if (!string.IsNullOrWhiteSpace(c.ImdbId)) needed.Add(c.ImdbId);
            }

            if (needed.Count == 0) return;

            var ratings = await ImdbDatasetStore.GetRatingsForLocalIdsAsync(
                Plugin.Instance?.ImdbCacheFilePath, needed, cancellationToken).ConfigureAwait(false);
            if (ratings == null || ratings.Count == 0) return;

            foreach (var c in candidates)
            {
                if (!string.IsNullOrWhiteSpace(c.ImdbId) && ratings.TryGetValue(c.ImdbId, out var entry))
                {
                    c.ImdbRating = entry.Rating;
                    c.ImdbVotes = entry.Votes;
                }
            }
        }

        public void AnnotateBirthdayPeople(List<CandidateItem> candidates, DateTime todayLocal, BatchRunCache batchCache)
        {
            if (candidates == null || candidates.Count == 0) return;
            try
            {
                if (batchCache.BirthdayPersonNames == null)
                {
                    var persons = _libraryManager.GetItemList(new InternalItemsQuery
                    {
                        IncludeItemTypes = new[] { "Person" },
                        Recursive = true,
                    }) ?? Array.Empty<BaseItem>();

                    var bNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var p in persons)
                    {
                        if (p == null || string.IsNullOrWhiteSpace(p.Name) || !p.PremiereDate.HasValue) continue;
                        if (CalendarContext.IsBirthdayNear(p.PremiereDate.Value.DateTime, todayLocal, windowDays: 3))
                        {
                            bNames.Add(p.Name.Trim());
                        }
                    }

                    batchCache.BirthdayPersonNames = bNames;
                }

                if (batchCache.BirthdayPersonNames.Count == 0) return;

                foreach (var c in candidates)
                {
                    if (c.People == null) continue;
                    var hit = c.People.Take(4).FirstOrDefault(p => !string.IsNullOrWhiteSpace(p) && batchCache.BirthdayPersonNames.Contains(p.Trim()));
                    if (!string.IsNullOrEmpty(hit))
                    {
                        c.BirthdayPersonNote = $"主创本周生日({hit})";
                    }
                }
            }
            catch
            {
                // Best-effort easter egg
            }
        }

        public void AnnotateFranchises(List<CandidateItem> items, PluginConfiguration config, BatchRunCache batchCache)
        {
            if (items == null || items.Count == 0) return;
            try
            {
                if (batchCache.FranchiseByItemId == null)
                {
                    var map = new Dictionary<long, (string Key, string Name, int Order)>();
                    var ownRuleNames = new HashSet<string>(
                        (config?.Rules ?? new List<PickRule>())
                            .Where(r => r != null && !string.IsNullOrWhiteSpace(r.Name))
                            .Select(r => r.Name.Trim()),
                        StringComparer.OrdinalIgnoreCase);

                    // Read-only scan of existing Emby movie franchise collections for sequel order & spoiler guard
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

                        if (members.Length < 2 || members.Length > 12) continue;

                        var ordered = members
                            .Where(m => m != null && m.InternalId > 0)
                            .OrderBy(m => m.PremiereDate?.UtcDateTime ?? (m.ProductionYear.HasValue ? new DateTime(m.ProductionYear.Value, 1, 1) : DateTime.MaxValue))
                            .ThenBy(m => m.Name ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                            .ToList();

                        var fKey = "bs:" + bs.InternalId.ToString(CultureInfo.InvariantCulture);
                        var fName = bs.Name.Trim();

                        // Assign identical FranchiseOrder to duplicate versions of the same work
                        var orderByDedupKey = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                        var nextOrder = 1;
                        foreach (var m in ordered)
                        {
                            var dk = BuildDedupKey(m);
                            if (!orderByDedupKey.TryGetValue(dk, out var ord))
                            {
                                ord = nextOrder++;
                                orderByDedupKey[dk] = ord;
                            }

                            if (!map.ContainsKey(m.InternalId))
                            {
                                map[m.InternalId] = (fKey, fName, ord);
                            }
                        }
                    }

                    batchCache.FranchiseByItemId = map;
                }

                // Apply Emby collection franchises unconditionally so franchises never split against tcol:
                foreach (var c in items)
                {
                    if (c == null) continue;
                    if (batchCache.FranchiseByItemId.TryGetValue(c.InternalId, out var f))
                    {
                        c.FranchiseKey = f.Key;
                        c.FranchiseName = f.Name;
                        c.FranchiseOrder = f.Order;
                    }
                }

                // Fallback: group movies sharing a TMDB belongs_to_collection
                var byTmdbCol = items
                    .Where(c => c != null && !string.IsNullOrEmpty(c.FranchiseKey) && c.FranchiseKey.StartsWith("tcol:", StringComparison.Ordinal))
                    .GroupBy(c => c.FranchiseKey, StringComparer.OrdinalIgnoreCase);

                foreach (var grp in byTmdbCol)
                {
                    var ordered = grp
                        .OrderBy(c => c.PremiereDateUtc ?? (c.ProductionYear.HasValue ? new DateTime(c.ProductionYear.Value, 1, 1) : DateTime.MaxValue))
                        .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    var orderByDk = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    var nextOrd = 1;
                    foreach (var c in ordered)
                    {
                        var dk = !string.IsNullOrEmpty(c.DedupKey) ? c.DedupKey : ("id:" + c.InternalId);
                        if (!orderByDk.TryGetValue(dk, out var ord))
                        {
                            ord = nextOrd++;
                            orderByDk[dk] = ord;
                        }

                        c.FranchiseOrder = ord;
                    }
                }
            }
            catch
            {
                // Best-effort franchise detection
            }
        }

        public CandidateItem BuildCandidateItem(
            BaseItem item,
            List<string> genres,
            List<string> tags,
            bool isPlayed,
            DateTime todayLocal,
            bool needPeople,
            bool needLocalTmdbMeta,
            bool probeNfo,
            bool probeMediaStreams)
        {
            var people = needPeople ? ExtractKeyPeople(item) : new List<string>();
            var studios = item.Studios != null
                ? item.Studios.Where(s => !string.IsNullOrWhiteSpace(s)).Take(3).ToList()
                : new List<string>();
            var locations = item.ProductionLocations != null
                ? item.ProductionLocations.Where(l => !string.IsNullOrWhiteSpace(l)).ToList()
                : new List<string>();
            var premiereUtc = item.PremiereDate.HasValue ? (DateTime?)item.PremiereDate.Value.UtcDateTime : null;
            int? runtimeMin = (item.RunTimeTicks.HasValue && item.RunTimeTicks.Value > 0)
                ? (int?)Math.Max(1, (int)Math.Round(item.RunTimeTicks.Value / 600_000_000.0))
                : null;

            var (specScore, specBadge, hasChineseSub, isForeignLang, hasChineseAudio, hasStyledSub, origLang) =
                DetectMediaStreamSpec(item, tags, locations, probeMediaStreams);

            var mediaType = item.GetType().Name;
            var tmdbIdVal = string.Empty;
            var tmdbKey = string.Empty;
            var imdbIdVal = string.Empty;
            if (item.ProviderIds != null)
            {
                if (item.ProviderIds.TryGetValue("Tmdb", out var tmdbId) && !string.IsNullOrWhiteSpace(tmdbId))
                {
                    tmdbIdVal = tmdbId.Trim();
                    tmdbKey = $"{mediaType}:{tmdbIdVal}";
                }

                if (item.ProviderIds.TryGetValue("Imdb", out var imdbId) && !string.IsNullOrWhiteSpace(imdbId))
                {
                    imdbIdVal = imdbId.Trim();
                }
            }

            LocalTmdbMetadata localMeta = null;
            if (needLocalTmdbMeta)
            {
                localMeta = VoteCountResolver.ResolveMetadata(Plugin.Instance?.EmbyCachePath, mediaType, tmdbIdVal, item.Path, probeNfo: probeNfo);
            }

            var seriesStatus = string.Empty;
            if (item is Series ser && ser.Status.HasValue)
            {
                seriesStatus = ser.Status.Value.ToString();
            }

            var officialRating = (item.OfficialRating ?? string.Empty).Trim();
            var keywords = localMeta?.Keywords ?? new List<string>();
            var isEpisodic = string.Equals(mediaType, "Series", StringComparison.OrdinalIgnoreCase) &&
                             DetectEpisodicSeries(genres, tags, keywords, runtimeMin);

            return new CandidateItem
            {
                InternalId = item.InternalId,
                Name = item.Name ?? string.Empty,
                MediaType = mediaType,
                TmdbKey = tmdbKey,
                ImdbId = imdbIdVal,
                CommunityRating = item.CommunityRating.HasValue ? (double?)item.CommunityRating.Value : null,
                CriticRating = item.CriticRating.HasValue ? (double?)item.CriticRating.Value : null,
                VoteCount = localMeta?.VoteCount,
                HasReviewCorroboration = DetectReviewCorroboration(item, tags),
                ProductionYear = item.ProductionYear,
                PremiereDateUtc = premiereUtc,
                DateCreatedUtc = item.DateCreated != default ? (DateTime?)item.DateCreated.UtcDateTime : null,
                RuntimeMinutes = runtimeMin,
                SeriesStatus = seriesStatus,
                Genres = genres,
                Tags = tags,
                Studios = studios,
                People = people,
                TmdbKeywords = keywords,
                FranchiseKey = !string.IsNullOrEmpty(localMeta?.CollectionId) ? ("tcol:" + localMeta.CollectionId) : string.Empty,
                FranchiseName = localMeta?.CollectionName ?? string.Empty,
                ProductionLocations = locations,
                Region = CalendarContext.NormalizeRegion(locations),
                LeadPerson = people.Count > 0 ? people[0] : string.Empty,
                DedupKey = BuildDedupKey(item),
                OverviewSnippet = BuildCleanOverviewSnippet(item.Overview),
                OverviewLength = item.Overview?.Length ?? 0,
                QualitySpecScore = specScore,
                QualityBadge = specBadge,
                HasChineseSubtitle = hasChineseSub,
                HasBilingualOrStyledSub = hasStyledSub,
                HasChineseAudio = hasChineseAudio,
                OriginalLanguage = origLang,
                OfficialRating = officialRating,
                IsMatureRating = IsMatureOfficialRating(officialRating),
                IsEpisodicSeries = isEpisodic,
                IsForeignLanguage = isForeignLang,
                AnniversaryNote = CalendarContext.ComputeAnniversaryNote(premiereUtc, item.ProductionYear, todayLocal),
                IsPlayed = isPlayed,
            };
        }

        private List<string> ExtractKeyPeople(BaseItem item)
        {
            var result = new List<string>();
            try
            {
                var people = _libraryManager.GetItemPeople(item);
                if (people == null || people.Count == 0) return result;

                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                // Top 4 Actors (index 0 becomes LeadPerson)
                foreach (var p in people)
                {
                    if (p == null || string.IsNullOrWhiteSpace(p.Name) || p.Type != PersonType.Actor) continue;
                    var name = p.Name.Trim();
                    if (seen.Add(name))
                    {
                        result.Add(name);
                        if (result.Count >= 4) break;
                    }
                }

                // Behind-the-scenes soul creators: Director, Composer, Writer
                foreach (var role in new[] { PersonType.Director, PersonType.Composer, PersonType.Writer })
                {
                    var match = people.FirstOrDefault(p => p != null && !string.IsNullOrWhiteSpace(p.Name) && p.Type == role);
                    if (match != null && seen.Add(match.Name.Trim()))
                    {
                        result.Add(match.Name.Trim());
                    }
                }

                if (result.Count == 0)
                {
                    var any = people.FirstOrDefault(p => p != null && !string.IsNullOrWhiteSpace(p.Name));
                    if (any != null) result.Add(any.Name.Trim());
                }
            }
            catch
            {
                // Ignore transient metadata read errors
            }

            return result;
        }

        internal static string BuildDedupKey(BaseItem item)
        {
            var mediaType = item.GetType().Name;
            if (item.ProviderIds != null && item.ProviderIds.Count > 0)
            {
                foreach (var prov in DedupProviders)
                {
                    if (item.ProviderIds.TryGetValue(prov, out var val) && !string.IsNullOrWhiteSpace(val))
                    {
                        return $"{mediaType}:{prov}:{val.Trim()}";
                    }
                }
            }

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

        internal static bool IsMatureOfficialRating(string officialRating)
        {
            if (string.IsNullOrWhiteSpace(officialRating)) return false;
            var r = officialRating.Trim().ToUpperInvariant();
            return r == "R" || r == "NC-17" || r == "TV-MA" || r == "X" || r == "XXX" ||
                   r == "18+" || r == "CAT III" || r == "III" || r == "三级" || r == "R18" || r == "R-18";
        }

        internal static bool DetectEpisodicSeries(List<string> genres, List<string> tags, List<string> keywords, int? episodeRuntimeMin)
        {
            var episodicMarkers = new[]
            {
                "情景喜剧", "单元剧", "脱口秀", "综艺", "真人秀", "纪录", "纪录片",
                "sitcom", "anthology", "episodic", "talk show", "reality", "sketch", "documentary", "stand-up",
            };
            bool HasAnyMarker(IEnumerable<string> list)
            {
                if (list == null) return false;
                foreach (var s in list)
                {
                    if (string.IsNullOrWhiteSpace(s)) continue;
                    foreach (var m in episodicMarkers)
                    {
                        if (s.IndexOf(m, StringComparison.OrdinalIgnoreCase) >= 0) return true;
                    }
                }

                return false;
            }

            if (HasAnyMarker(genres) || HasAnyMarker(tags) || HasAnyMarker(keywords)) return true;

            if (episodeRuntimeMin.HasValue && episodeRuntimeMin.Value <= 32 && genres != null)
            {
                if (genres.Any(g => !string.IsNullOrWhiteSpace(g) &&
                    (g.IndexOf("喜剧", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     g.IndexOf("Comedy", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     g.IndexOf("动画", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     g.IndexOf("Animation", StringComparison.OrdinalIgnoreCase) >= 0)))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool DetectReviewCorroboration(BaseItem item, List<string> tags)
        {
            if (item == null) return false;
            if (item.CriticRating.HasValue && item.CriticRating.Value > 0) return true;

            if (tags != null && tags.Count > 0)
            {
                foreach (var t in tags)
                {
                    if (string.IsNullOrWhiteSpace(t)) continue;
                    var lower = t.Trim().ToLowerInvariant();
                    if (lower.Contains("top250") || lower.Contains("top 250") ||
                        lower.Contains("豆瓣top") || lower.Contains("imdb top"))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static string BuildCleanOverviewSnippet(string rawOverview)
        {
            if (string.IsNullOrWhiteSpace(rawOverview)) return string.Empty;

            var s = rawOverview.Trim();
            const string sep = "\n──────────\n";
            if (s.StartsWith("【AI影评】", StringComparison.Ordinal))
            {
                var idx = s.IndexOf(sep, StringComparison.Ordinal);
                if (idx >= 0) s = s.Substring(idx + sep.Length).Trim();
            }

            return LlmCurator.TrimSnippet(s, 160);
        }

        private static (double Score, string Badge, bool HasChineseSub, bool IsForeignLang, bool HasChineseAudio, bool HasStyledSub, string OriginalLang) DetectMediaStreamSpec(
            BaseItem item,
            List<string> tags,
            List<string> locations,
            bool probeMediaStreams)
        {
            var path = (item.Path ?? string.Empty).ToLowerInvariant();
            var tagSet = new HashSet<string>(tags ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
            var badges = new List<string>();
            var score = 0.0;
            var has4K = false;
            var hasDovi = false;
            var hasHdr = false;
            var hasAtmos = false;
            var hasChineseSub = false;
            var hasStyledSub = false;
            var hasChineseAudio = false;
            var hasAnyAudio = false;
            var origLang = string.Empty;

            if (probeMediaStreams && !(item is Series))
            {
                try
                {
                    var streams = item.GetMediaStreams();
                    if (streams != null && streams.Count > 0)
                    {
                        foreach (var s in streams)
                        {
                            if (s == null) continue;
                            if (s.Type == MediaStreamType.Video)
                            {
                                if ((s.Width.HasValue && s.Width.Value >= 3800) || item.Width >= 3800) has4K = true;
                                if (s.ExtendedVideoType == ExtendedVideoTypes.DolbyVision ||
                                    (!string.IsNullOrEmpty(s.VideoRange) && s.VideoRange.IndexOf("Dolby", StringComparison.OrdinalIgnoreCase) >= 0))
                                {
                                    hasDovi = true;
                                }
                                else if (s.ExtendedVideoType == ExtendedVideoTypes.Hdr10 ||
                                         s.ExtendedVideoType == ExtendedVideoTypes.Hdr10Plus ||
                                         s.ExtendedVideoType == ExtendedVideoTypes.HyperLogGamma ||
                                         (!string.IsNullOrEmpty(s.VideoRange) && s.VideoRange.IndexOf("HDR", StringComparison.OrdinalIgnoreCase) >= 0))
                                {
                                    hasHdr = true;
                                }
                            }
                            else if (s.Type == MediaStreamType.Audio)
                            {
                                hasAnyAudio = true;
                                var title = (s.DisplayTitle ?? s.Title ?? string.Empty).ToLowerInvariant();
                                var codec = (s.Codec ?? string.Empty).ToLowerInvariant();
                                if (title.Contains("atmos") || title.Contains("dts:x") ||
                                    ((codec == "truehd" || codec == "dts") && (s.Channels ?? 0) >= 6))
                                {
                                    hasAtmos = true;
                                }

                                if (IsChineseLanguage(s.Language, s.DisplayLanguage, s.Title)) hasChineseAudio = true;
                                if (string.IsNullOrEmpty(origLang))
                                {
                                    origLang = NormalizeAudioLanguage(s.Language, s.DisplayLanguage, s.Title);
                                }
                            }
                            else if (s.Type == MediaStreamType.Subtitle)
                            {
                                if (IsChineseLanguage(s.Language, s.DisplayLanguage, s.Title))
                                {
                                    hasChineseSub = true;
                                    var subCodec = (s.Codec ?? string.Empty).ToLowerInvariant();
                                    var subTitle = (s.DisplayTitle ?? s.Title ?? string.Empty).ToLowerInvariant();
                                    if (subCodec == "ass" || subCodec == "ssa" ||
                                        subTitle.Contains("双语") || subTitle.Contains("中英") || subTitle.Contains("特效"))
                                    {
                                        hasStyledSub = true;
                                    }
                                }
                            }
                        }
                    }
                }
                catch
                {
                    // Fall back cleanly to path/tag heuristics
                }
            }

            if (has4K || item.Width >= 3800 || path.Contains("2160p") || path.Contains("4k") || tagSet.Contains("4K"))
            {
                score += 0.45;
                badges.Add("4K");
            }

            if (hasDovi || path.Contains("dovi") || path.Contains("dv.") || path.Contains("dolby") || tagSet.Contains("杜比视界"))
            {
                score += 0.30;
                badges.Add("杜比视界");
            }
            else if (hasHdr || path.Contains("hdr") || tagSet.Contains("HDR"))
            {
                score += 0.20;
                badges.Add("HDR");
            }

            if (hasAtmos || path.Contains("atmos") || tagSet.Contains("全景声"))
            {
                score += 0.15;
                badges.Add("全景声");
            }

            if (tagSet.Contains("LTX-中字") || tagSet.Contains("精修字幕"))
            {
                score += 0.25;
                hasChineseSub = true;
                hasStyledSub = true;
                badges.Add(tagSet.Contains("LTX-中字") ? "LTX-中字" : "精修字幕");
            }
            else if (path.Contains("-c.") || path.Contains("中字") || ChineseWordTokenRe.IsMatch(path))
            {
                hasChineseSub = true;
            }

            var reg = CalendarContext.NormalizeRegion(locations);
            var isChineseOrigin = string.Equals(reg, "华语", StringComparison.Ordinal);
            if (isChineseOrigin && !hasAnyAudio) hasChineseAudio = true;
            if (string.IsNullOrEmpty(origLang))
            {
                origLang = InferLanguageFromRegion(reg, locations);
            }

            var isForeignLang = hasAnyAudio && !hasChineseAudio && !isChineseOrigin;

            return (Math.Min(1.0, score), string.Join("/", badges), hasChineseSub || hasChineseAudio || isChineseOrigin, isForeignLang, hasChineseAudio, hasStyledSub, origLang);
        }

        private static string NormalizeAudioLanguage(string lang, string displayLang, string title)
        {
            var meta = $"{lang} {displayLang} {title}".ToLowerInvariant();
            if (meta.Contains("cantonese") || meta.Contains("粤语") || meta.Contains("yue")) return "yue";
            var l = (lang ?? string.Empty).Trim().ToLowerInvariant();
            if (l == "zh" || l == "chi" || l == "zho" || l == "cmn" || meta.Contains("国语") || meta.Contains("中文")) return "zh";
            if (l == "ja" || l == "jpn" || meta.Contains("japanese") || meta.Contains("日语")) return "ja";
            if (l == "ko" || l == "kor" || meta.Contains("korean") || meta.Contains("韩语")) return "ko";
            if (l == "en" || l == "eng" || meta.Contains("english")) return "en";
            if (l == "fr" || l == "fre" || l == "fra") return "fr";
            if (l == "es" || l == "spa") return "es";
            if (l == "de" || l == "ger" || l == "deu") return "de";
            if (l == "it" || l == "ita") return "it";
            if (l == "ru" || l == "rus") return "ru";
            if (l == "hi" || l == "hin") return "hi";
            if (l == "th" || l == "tha") return "th";
            if (l == "sv" || l == "swe" || l == "da" || l == "dan" || l == "no" || l == "nor") return "nordic";
            return string.Empty;
        }

        private static string InferLanguageFromRegion(string region, List<string> locations)
        {
            if (locations != null && locations.Any(loc => loc != null && (loc.IndexOf("Hong Kong", StringComparison.OrdinalIgnoreCase) >= 0 || loc.Contains("香港"))))
            {
                return "yue";
            }

            switch (region)
            {
                case "华语": return "zh";
                case "日本": return "ja";
                case "韩国": return "ko";
                case "欧美": return "en";
                case "印度": return "hi";
                default: return string.Empty;
            }
        }

        private static bool IsChineseLanguage(string lang, string displayLang, string title)
        {
            if (!string.IsNullOrWhiteSpace(lang))
            {
                var l = lang.Trim().ToLowerInvariant();
                if (ChineseIsoCodes.Contains(l)) return true;
            }

            var meta = $"{displayLang} {title}".ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(meta)) return false;
            return meta.Contains("chinese") || meta.Contains("中文") || meta.Contains("简体") ||
                   meta.Contains("繁体") || meta.Contains("中字") || meta.Contains("中英") ||
                   meta.Contains("国语") || meta.Contains("粤语") || meta.Contains("双语") ||
                   ChineseWordTokenRe.IsMatch(meta);
        }
    }
}
