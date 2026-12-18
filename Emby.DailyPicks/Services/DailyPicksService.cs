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
            var candidates = LoadCandidatesForRule(rule);
            historyDoc.Rules.TryGetValue(ruleKey, out var prevHistory);

            var selection = SelectionEngine.SelectDailyItems(
                rule,
                candidates,
                prevHistory,
                todayLocal,
                forceRotate);

            var selectedIds = selection.Selected.Select(x => x.InternalId).ToArray();
            var isPlaylist = string.Equals(rule.OutputType, "Playlist", StringComparison.OrdinalIgnoreCase);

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

            var statusText = selection.Rotated
                ? $"已轮换精选 {selectedIds.Length} 项（候选池 {selection.EligiblePoolCount}，新增 {added}，移出 {removed}）"
                : $"今日已刷新，保持 {selectedIds.Length} 项（新增 {added}，移出 {removed}）";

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

        private List<CandidateItem> LoadCandidatesForRule(PickRule rule)
        {
            var includeTypes = new List<string>();
            if (string.Equals(rule.MediaTypes, "Series", StringComparison.OrdinalIgnoreCase))
            {
                includeTypes.Add("Series");
            }
            else if (string.Equals(rule.MediaTypes, "Both", StringComparison.OrdinalIgnoreCase))
            {
                includeTypes.Add("Movie");
                includeTypes.Add("Series");
            }
            else
            {
                includeTypes.Add("Movie");
            }

            var query = new InternalItemsQuery
            {
                IncludeItemTypes = includeTypes.ToArray(),
                Recursive = true,
                IsVirtualItem = false,
            };

            var parentIds = ParseLibraryIds(rule.LibraryIds);
            if (parentIds.Length > 0)
            {
                query.AncestorIds = parentIds;
            }

            var items = _libraryManager.GetItemList(query) ?? Array.Empty<BaseItem>();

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

                var isPlayed = false;
                if (playedUser != null)
                {
                    var ud = _userDataManager.GetUserData(playedUser, item);
                    isPlayed = ud != null && ud.Played;
                }

                var leadPerson = ExtractLeadPerson(item);
                var dedupKey = BuildDedupKey(item);

                candidates.Add(new CandidateItem
                {
                    InternalId = item.InternalId,
                    Name = item.Name ?? string.Empty,
                    MediaType = item.GetType().Name,
                    CommunityRating = item.CommunityRating.HasValue ? (double?)item.CommunityRating.Value : null,
                    ProductionYear = item.ProductionYear,
                    Genres = item.Genres != null ? item.Genres.Where(g => !string.IsNullOrWhiteSpace(g)).ToList() : new List<string>(),
                    Tags = item.Tags != null ? item.Tags.Where(t => !string.IsNullOrWhiteSpace(t)).ToList() : new List<string>(),
                    LeadPerson = leadPerson,
                    DedupKey = dedupKey,
                    OverviewLength = item.Overview?.Length ?? 0,
                    IsPlayed = isPlayed,
                });
            }

            return candidates;
        }

        private string ExtractLeadPerson(BaseItem item)
        {
            try
            {
                var people = _libraryManager.GetItemPeople(item);
                if (people == null || people.Count == 0)
                {
                    return string.Empty;
                }

                // Prefer first Actor; fallback to Director/Creator for documentaries/series without actors
                var actor = people.FirstOrDefault(p =>
                    p != null &&
                    !string.IsNullOrWhiteSpace(p.Name) &&
                    p.Type == PersonType.Actor);

                if (actor != null)
                {
                    return actor.Name.Trim();
                }

                var any = people.FirstOrDefault(p => p != null && !string.IsNullOrWhiteSpace(p.Name));
                return any?.Name?.Trim() ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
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
