using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Emby.DailyPicks.Configuration;
using Emby.DailyPicks.Engine;
using MediaBrowser.Controller.Collections;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Serialization;

namespace Emby.DailyPicks.Services
{
    public class RuleSyncResult
    {
        public string RuleId { get; set; } = string.Empty;
        public string RuleName { get; set; } = string.Empty;
        public string OutputType { get; set; } = "BoxSet";
        public string TargetId { get; set; } = string.Empty;
        public int EligibleCount { get; set; }
        public int FreshCount { get; set; }
        public int SelectedCount { get; set; }
        public int AddedCount { get; set; }
        public int RemovedCount { get; set; }
        public bool Rotated { get; set; }
        public bool Skipped { get; set; }
        public string Message { get; set; } = string.Empty;
    }

    public class DailyPicksService
    {
        private static readonly SemaphoreSlim RunLock = new SemaphoreSlim(1, 1);

        // Matches optional leading version/prefix tags like "[LTX中字] " before code extraction
        private static readonly Regex LeadingBracketTagRe =
            new Regex(@"^\s*(?:\[[^\]]{1,20}\]\s*)+", RegexOptions.Compiled);

        private static readonly Regex CodePrefixRe =
            new Regex(@"^([A-Z]{2,8})[-_ ]?0*(\d{2,6})\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private readonly ILibraryManager _libraryManager;
        private readonly ICollectionManager _collectionManager;
        private readonly IPlaylistManager _playlistManager;
        private readonly IUserManager _userManager;
        private readonly IUserDataManager _userDataManager;
        private readonly IJsonSerializer _jsonSerializer;
        private readonly ILogger _logger;

        public DailyPicksService(
            ILibraryManager libraryManager,
            ICollectionManager collectionManager,
            IPlaylistManager playlistManager,
            IUserManager userManager,
            IUserDataManager userDataManager,
            IJsonSerializer jsonSerializer,
            ILogManager logManager)
        {
            _libraryManager = libraryManager;
            _collectionManager = collectionManager;
            _playlistManager = playlistManager;
            _userManager = userManager;
            _userDataManager = userDataManager;
            _jsonSerializer = jsonSerializer;
            _logger = logManager.GetLogger(nameof(DailyPicksService));
        }

        private HistoryStore CreateHistoryStore()
        {
            var path = Plugin.Instance?.HistoryFilePath ?? "Emby.DailyPicks.history.json";
            return new HistoryStore(path, _jsonSerializer);
        }

        public DailyPicksHistoryDocument GetHistorySnapshot()
        {
            return CreateHistoryStore().Load();
        }

        public async Task<List<RuleSyncResult>> RunRulesAsync(
            string onlyRuleId,
            bool forceRotate,
            CancellationToken cancellationToken,
            IProgress<double> progress = null)
        {
            await RunLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var config = Plugin.Instance?.Configuration ?? new PluginConfiguration();
                var rules = (config.Rules ?? new List<PickRule>())
                    .Where(r => r != null && !string.IsNullOrWhiteSpace(r.Name))
                    .Where(r => string.IsNullOrWhiteSpace(onlyRuleId)
                        ? r.Enabled
                        : string.Equals(r.Id, onlyRuleId, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                var results = new List<RuleSyncResult>();
                if (rules.Count == 0)
                {
                    progress?.Report(100);
                    return results;
                }

                var store = CreateHistoryStore();
                var historyDoc = store.Load();
                var todayLocal = DateTime.Now.Date;

                for (var i = 0; i < rules.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var rule = rules[i];
                    var ruleKey = string.IsNullOrWhiteSpace(rule.Id) ? rule.Name : rule.Id;

                    try
                    {
                        var res = await RunSingleRuleAsync(rule, ruleKey, historyDoc, todayLocal, forceRotate, cancellationToken)
                            .ConfigureAwait(false);
                        results.Add(res);
                    }
                    catch (Exception ex)
                    {
                        _logger.ErrorException("DailyPicks rule '{0}' failed.", ex, rule.Name);
                        results.Add(new RuleSyncResult
                        {
                            RuleId = rule.Id,
                            RuleName = rule.Name,
                            OutputType = rule.OutputType,
                            Message = "执行失败: " + ex.Message,
                        });
                    }

                    progress?.Report((i + 1) * 100.0 / rules.Count);
                }

                store.Save(historyDoc);
                return results;
            }
            finally
            {
                RunLock.Release();
            }
        }

        private async Task<RuleSyncResult> RunSingleRuleAsync(
            PickRule rule,
            string ruleKey,
            DailyPicksHistoryDocument historyDoc,
            DateTime todayLocal,
            bool forceRotate,
            CancellationToken cancellationToken)
        {
            historyDoc.Rules.TryGetValue(ruleKey, out var prevHistory);
            var todayStr = todayLocal.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var isPlaylist = string.Equals(rule.OutputType, "Playlist", StringComparison.OrdinalIgnoreCase);

            // Fast-path: if already refreshed today and not forceRotate, verify cached IDs directly without full library scan
            if (!forceRotate &&
                prevHistory != null &&
                string.Equals(prevHistory.LastDate, todayStr, StringComparison.Ordinal) &&
                prevHistory.TodayItemIds != null &&
                prevHistory.TodayItemIds.Count > 0)
            {
                var aliveIds = prevHistory.TodayItemIds
                    .Where(id => _libraryManager.GetItemById(id) != null)
                    .ToArray();

                var targetCount = Math.Max(1, rule.Count > 0 ? rule.Count : 30);
                if (aliveIds.Length >= Math.Min(targetCount, Math.Max(1, prevHistory.TodayItemIds.Count / 2)))
                {
                    string fastTargetId;
                    int fastAdded;
                    int fastRemoved;
                    if (isPlaylist)
                    {
                        (fastTargetId, fastAdded, fastRemoved) = await SyncPlaylistAsync(rule, aliveIds, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        (fastTargetId, fastAdded, fastRemoved) = await SyncBoxSetAsync(rule, aliveIds).ConfigureAwait(false);
                    }

                    prevHistory.LastTargetId = fastTargetId ?? string.Empty;
                    historyDoc.Rules[ruleKey] = prevHistory;

                    var fastText = $"今日已刷新，保持 {aliveIds.Length} 项（新增 {fastAdded}，移出 {fastRemoved}）";
                    _logger.Info(
                        "DailyPicks [{0}] -> {1} (id={2}): {3}",
                        rule.Name,
                        isPlaylist ? "Playlist" : "BoxSet",
                        fastTargetId,
                        fastText);

                    return new RuleSyncResult
                    {
                        RuleId = rule.Id,
                        RuleName = rule.Name,
                        OutputType = isPlaylist ? "Playlist" : "BoxSet",
                        TargetId = fastTargetId ?? string.Empty,
                        EligibleCount = aliveIds.Length,
                        FreshCount = aliveIds.Length,
                        SelectedCount = aliveIds.Length,
                        AddedCount = fastAdded,
                        RemovedCount = fastRemoved,
                        Rotated = false,
                        Skipped = fastAdded == 0 && fastRemoved == 0,
                        Message = fastText,
                    };
                }
            }

            var isSmart = string.Equals(rule.SelectionMode, "SmartTaste", StringComparison.OrdinalIgnoreCase);
            var candidates = LoadCandidatesForRule(rule);

            List<UserInteraction> interactions = null;
            List<CandidateItem> profileContext = null;
            if (isSmart)
            {
                (interactions, profileContext) = LoadSmartInteractions(rule, candidates);
            }

            var selection = SelectionEngine.SelectDailyItems(
                rule,
                candidates,
                prevHistory,
                todayLocal,
                forceRotate,
                customSeed: null,
                profileContextItems: profileContext,
                interactions: interactions);

            var selectedIds = selection.Selected.Select(x => x.InternalId).ToArray();

            string targetId;
            int added;
            int removed;

            if (isPlaylist)
            {
                (targetId, added, removed) = await SyncPlaylistAsync(rule, selectedIds, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                (targetId, added, removed) = await SyncBoxSetAsync(rule, selectedIds).ConfigureAwait(false);
            }

            selection.UpdatedHistory.LastTargetId = targetId ?? string.Empty;
            historyDoc.Rules[ruleKey] = selection.UpdatedHistory;

            var modeTag = isSmart ? "SmartTaste" : (rule.SelectionMode ?? "Balanced");
            var statusText = selection.Rotated
                ? $"[{modeTag}] 已轮换精选 {selectedIds.Length} 项（候选池 {selection.EligiblePoolCount}，新增 {added}，移出 {removed}）"
                : $"[{modeTag}] 今日已刷新，保持 {selectedIds.Length} 项（新增 {added}，移出 {removed}）";

            _logger.Info(
                "DailyPicks [{0}] -> {1} (id={2}): {3}",
                rule.Name,
                isPlaylist ? "Playlist" : "BoxSet",
                targetId,
                statusText);

            return new RuleSyncResult
            {
                RuleId = rule.Id,
                RuleName = rule.Name,
                OutputType = isPlaylist ? "Playlist" : "BoxSet",
                TargetId = targetId ?? string.Empty,
                EligibleCount = selection.EligiblePoolCount,
                FreshCount = selection.FreshPoolCount,
                SelectedCount = selectedIds.Length,
                AddedCount = added,
                RemovedCount = removed,
                Rotated = selection.Rotated,
                Skipped = !selection.Rotated && added == 0 && removed == 0,
                Message = statusText,
            };
        }

        private string[] GetIncludeTypesForRule(PickRule rule)
        {
            if (string.Equals(rule.MediaTypes, "Series", StringComparison.OrdinalIgnoreCase))
            {
                return new[] { "Series" };
            }

            if (string.Equals(rule.MediaTypes, "Both", StringComparison.OrdinalIgnoreCase))
            {
                return new[] { "Movie", "Series" };
            }

            return new[] { "Movie" };
        }

        private List<CandidateItem> LoadCandidatesForRule(PickRule rule)
        {
            var query = new InternalItemsQuery
            {
                IncludeItemTypes = GetIncludeTypesForRule(rule),
                Recursive = true,
                IsVirtualItem = false,
            };

            if (rule.MinRating > 0)
            {
                query.MinCommunityRating = rule.MinRating;
            }

            var parentIds = ParseLibraryIds(rule.LibraryIds);
            if (parentIds.Length > 0)
            {
                query.AncestorIds = parentIds;
            }

            var items = _libraryManager.GetItemList(query) ?? Array.Empty<BaseItem>();

            var includeGenres = SelectionEngine.ParseCsvSet(rule.IncludeGenres);
            var excludeGenres = SelectionEngine.ParseCsvSet(rule.ExcludeGenres);
            var includeTags = SelectionEngine.ParseCsvSet(rule.IncludeTags);
            var excludeTags = SelectionEngine.ParseCsvSet(rule.ExcludeTags);

            User playedUser = null;
            if (!string.IsNullOrWhiteSpace(rule.ExcludePlayedForUserId))
            {
                playedUser = ResolveUser(rule.ExcludePlayedForUserId);
            }

            var candidates = new List<CandidateItem>(items.Length);
            foreach (var item in items)
            {
                if (item == null || item.InternalId <= 0)
                {
                    continue;
                }

                // Pre-filter cheap metadata fields BEFORE loading People / UserData
                if (rule.MinYear > 0 && (!item.ProductionYear.HasValue || item.ProductionYear.Value < rule.MinYear))
                {
                    continue;
                }

                if (rule.MaxYear > 0 && (!item.ProductionYear.HasValue || item.ProductionYear.Value > rule.MaxYear))
                {
                    continue;
                }

                var genres = item.Genres != null
                    ? item.Genres.Where(g => !string.IsNullOrWhiteSpace(g)).ToList()
                    : new List<string>();
                if (includeGenres.Count > 0 && !genres.Any(g => includeGenres.Contains(g)))
                {
                    continue;
                }

                if (excludeGenres.Count > 0 && genres.Any(g => excludeGenres.Contains(g)))
                {
                    continue;
                }

                var tags = item.Tags != null
                    ? item.Tags.Where(t => !string.IsNullOrWhiteSpace(t)).ToList()
                    : new List<string>();
                if (includeTags.Count > 0 && !tags.Any(t => includeTags.Contains(t)))
                {
                    continue;
                }

                if (excludeTags.Count > 0 && tags.Any(t => excludeTags.Contains(t)))
                {
                    continue;
                }

                var isPlayed = false;
                if (playedUser != null)
                {
                    var ud = _userDataManager.GetUserData(playedUser, item);
                    isPlayed = ud != null && ud.Played;
                    if (isPlayed)
                    {
                        continue;
                    }
                }

                candidates.Add(BuildCandidateItem(item, genres, tags, isPlayed));
            }

            return candidates;
        }

        private (List<UserInteraction> Interactions, List<CandidateItem> ProfileContext) LoadSmartInteractions(
            PickRule rule,
            List<CandidateItem> eligibleCandidates)
        {
            var interactions = new List<UserInteraction>();
            var contextById = new Dictionary<long, CandidateItem>(eligibleCandidates.Count);
            foreach (var c in eligibleCandidates)
            {
                contextById[c.InternalId] = c;
            }

            var users = _userManager.GetUserList(new UserQuery()) ?? Array.Empty<User>();
            var includeTypes = GetIncludeTypesForRule(rule);
            var parentIds = ParseLibraryIds(rule.LibraryIds);

            foreach (var u in users)
            {
                if (u == null)
                {
                    continue;
                }

                var uidStr = u.Id.ToString("N");
                var seenForUser = new HashSet<long>();

                void CollectFromQuery(bool favoritesOnly)
                {
                    var q = new InternalItemsQuery
                    {
                        User = u,
                        IncludeItemTypes = includeTypes,
                        Recursive = true,
                        IsVirtualItem = false,
                    };
                    if (favoritesOnly)
                    {
                        q.IsFavorite = true;
                    }
                    else
                    {
                        q.IsPlayed = true;
                    }

                    if (parentIds.Length > 0)
                    {
                        q.AncestorIds = parentIds;
                    }

                    var matched = _libraryManager.GetItemList(q) ?? Array.Empty<BaseItem>();
                    foreach (var it in matched)
                    {
                        if (it == null || it.InternalId <= 0 || !seenForUser.Add(it.InternalId))
                        {
                            continue;
                        }

                        var ud = _userDataManager.GetUserData(u, it);
                        if (ud == null || (!ud.IsFavorite && !ud.Played && ud.PlayCount <= 0))
                        {
                            continue;
                        }

                        interactions.Add(new UserInteraction
                        {
                            UserId = uidStr,
                            ItemInternalId = it.InternalId,
                            IsFavorite = ud.IsFavorite,
                            Played = ud.Played,
                            PlayCount = ud.PlayCount,
                            LastPlayedDateUtc = ud.LastPlayedDate?.UtcDateTime,
                        });

                        if (!contextById.ContainsKey(it.InternalId))
                        {
                            var genres = it.Genres != null
                                ? it.Genres.Where(g => !string.IsNullOrWhiteSpace(g)).ToList()
                                : new List<string>();
                            var tags = it.Tags != null
                                ? it.Tags.Where(t => !string.IsNullOrWhiteSpace(t)).ToList()
                                : new List<string>();
                            contextById[it.InternalId] = BuildCandidateItem(it, genres, tags, ud.Played);
                        }
                    }
                }

                CollectFromQuery(favoritesOnly: true);
                CollectFromQuery(favoritesOnly: false);
            }

            return (interactions, contextById.Values.ToList());
        }

        private CandidateItem BuildCandidateItem(BaseItem item, List<string> genres, List<string> tags, bool isPlayed)
        {
            var people = ExtractKeyPeople(item);
            var studios = item.Studios != null
                ? item.Studios.Where(s => !string.IsNullOrWhiteSpace(s)).Take(2).ToList()
                : new List<string>();

            return new CandidateItem
            {
                InternalId = item.InternalId,
                Name = item.Name ?? string.Empty,
                MediaType = item.GetType().Name,
                CommunityRating = item.CommunityRating.HasValue ? (double?)item.CommunityRating.Value : null,
                CriticRating = item.CriticRating.HasValue ? (double?)item.CriticRating.Value : null,
                ProductionYear = item.ProductionYear,
                DateCreatedUtc = item.DateCreated != default ? (DateTime?)item.DateCreated.UtcDateTime : null,
                Genres = genres,
                Tags = tags,
                Studios = studios,
                People = people,
                LeadPerson = people.Count > 0 ? people[0] : string.Empty,
                DedupKey = BuildDedupKey(item),
                OverviewLength = item.Overview?.Length ?? 0,
                IsPlayed = isPlayed,
            };
        }

        private List<string> ExtractKeyPeople(BaseItem item)
        {
            var result = new List<string>();
            try
            {
                var people = _libraryManager.GetItemPeople(item);
                if (people == null || people.Count == 0)
                {
                    return result;
                }

                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                // Top 4 actors first (first actor becomes LeadPerson)
                foreach (var p in people)
                {
                    if (p == null || string.IsNullOrWhiteSpace(p.Name) || p.Type != PersonType.Actor)
                    {
                        continue;
                    }

                    var name = p.Name.Trim();
                    if (seen.Add(name))
                    {
                        result.Add(name);
                        if (result.Count >= 4)
                        {
                            break;
                        }
                    }
                }

                // Also add primary Director for rich taste-profile / MMR feature vector
                var director = people.FirstOrDefault(p =>
                    p != null &&
                    !string.IsNullOrWhiteSpace(p.Name) &&
                    p.Type == PersonType.Director);
                if (director != null && seen.Add(director.Name.Trim()))
                {
                    result.Add(director.Name.Trim());
                }

                // Fallback for documentaries/series without actors or directors
                if (result.Count == 0)
                {
                    var any = people.FirstOrDefault(p => p != null && !string.IsNullOrWhiteSpace(p.Name));
                    if (any != null)
                    {
                        result.Add(any.Name.Trim());
                    }
                }
            }
            catch
            {
                // Ignore transient metadata read errors
            }

            return result;
        }

        private static string BuildDedupKey(BaseItem item)
        {
            var mediaType = item.GetType().Name;
            if (item.ProviderIds != null && item.ProviderIds.Count > 0)
            {
                foreach (var prov in new[] { "Tmdb", "Imdb", "Tvdb", "MetaTube" })
                {
                    if (item.ProviderIds.TryGetValue(prov, out var val) && !string.IsNullOrWhiteSpace(val))
                    {
                        return $"{mediaType}:{prov}:{val.Trim()}";
                    }
                }
            }

            // Fallback: normalize code prefix (e.g. "SSIS-586") or title + production year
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

        private async Task<(string TargetId, int Added, int Removed)> SyncBoxSetAsync(PickRule rule, long[] wantIds)
        {
            var existing = FindBoxSetByName(rule.Name);
            if (existing == null)
            {
                if (wantIds.Length == 0)
                {
                    return (string.Empty, 0, 0);
                }

                var created = await _collectionManager.CreateCollection(new CollectionCreationOptions
                {
                    Name = rule.Name,
                    ItemIdList = wantIds,
                    IsLocked = false,
                }).ConfigureAwait(false);

                return (created.InternalId.ToString(CultureInfo.InvariantCulture), wantIds.Length, 0);
            }

            var currentChildren = _libraryManager.GetItemList(new InternalItemsQuery
            {
                CollectionIds = new[] { existing.InternalId },
                Recursive = true,
            }) ?? Array.Empty<BaseItem>();

            var currentSet = new HashSet<long>(currentChildren.Select(c => c.InternalId));
            var wantSet = new HashSet<long>(wantIds);

            var toRemove = currentSet.Where(id => !wantSet.Contains(id)).ToArray();
            var toAdd = wantIds.Where(id => !currentSet.Contains(id)).ToArray();

            if (toRemove.Length > 0)
            {
                _collectionManager.RemoveFromCollection(existing, toRemove);
            }

            if (toAdd.Length > 0)
            {
                await _collectionManager.AddToCollection(existing.InternalId, toAdd).ConfigureAwait(false);
            }

            return (existing.InternalId.ToString(CultureInfo.InvariantCulture), toAdd.Length, toRemove.Length);
        }

        private async Task<(string TargetId, int Added, int Removed)> SyncPlaylistAsync(
            PickRule rule,
            long[] wantIds,
            CancellationToken cancellationToken)
        {
            var owner = ResolveUser(rule.PlaylistUserId) ?? ResolveFirstAdminUser();
            if (owner == null)
            {
                throw new InvalidOperationException("未找到可用的 Emby 用户以创建或同步播放列表。");
            }

            var existing = FindPlaylistByName(rule.Name);
            if (existing == null)
            {
                if (wantIds.Length == 0)
                {
                    return (string.Empty, 0, 0);
                }

                var created = await _playlistManager.CreatePlaylist(new PlaylistCreationRequest
                {
                    Name = rule.Name,
                    ItemIdList = wantIds,
                    User = owner,
                    MediaType = MediaType.Video,
                    IsPublic = string.IsNullOrWhiteSpace(rule.PlaylistUserId),
                }).ConfigureAwait(false);

                return (created?.Id ?? string.Empty, wantIds.Length, 0);
            }

            var currentItems = existing.GetItemList(new InternalItemsQuery()) ?? Array.Empty<BaseItem>();
            var currentItemIds = new HashSet<long>(currentItems.Select(x => x.InternalId));
            var wantSet = new HashSet<long>(wantIds);

            var entryIdsToRemove = currentItems
                .Where(x => !wantSet.Contains(x.InternalId) && x.ListItemEntryId > 0)
                .Select(x => x.ListItemEntryId)
                .ToArray();

            var toAdd = wantIds.Where(id => !currentItemIds.Contains(id)).ToArray();

            if (entryIdsToRemove.Length > 0)
            {
                await _playlistManager.RemoveFromPlaylist(existing, entryIdsToRemove).ConfigureAwait(false);
            }

            if (toAdd.Length > 0)
            {
                await _playlistManager.AddToPlaylist(existing, toAdd, skipDuplicates: true, owner, cancellationToken)
                    .ConfigureAwait(false);
            }

            return (existing.InternalId.ToString(CultureInfo.InvariantCulture), toAdd.Length, entryIdsToRemove.Length);
        }

        private BoxSet FindBoxSetByName(string name)
        {
            var boxSets = _libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { "BoxSet" },
                Recursive = true,
            }) ?? Array.Empty<BaseItem>();

            return boxSets
                .OfType<BoxSet>()
                .FirstOrDefault(b => string.Equals(b.Name, name, StringComparison.OrdinalIgnoreCase));
        }

        private Playlist FindPlaylistByName(string name)
        {
            var playlists = _libraryManager.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = new[] { "Playlist" },
                Recursive = true,
            }) ?? Array.Empty<BaseItem>();

            return playlists
                .OfType<Playlist>()
                .FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        }

        private long[] ParseLibraryIds(string csv)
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

        private User ResolveUser(string userId)
        {
            if (string.IsNullOrWhiteSpace(userId))
            {
                return null;
            }

            try
            {
                return _userManager.GetUserById(userId);
            }
            catch
            {
                return null;
            }
        }

        private User ResolveFirstAdminUser()
        {
            var users = _userManager.GetUserList(new UserQuery());
            if (users == null)
            {
                return null;
            }

            return users.FirstOrDefault(u => u != null && _userManager.GetUserPolicy(u)?.IsAdministrator == true)
                   ?? users.FirstOrDefault(u => u != null);
        }
    }
}
