using System;
using System.Collections.Generic;
using Emby.DailyPicks.Engine;
using MediaBrowser.Controller.Entities;

namespace Emby.DailyPicks.Services
{
    internal sealed class ActivityPlaybackIndex
    {
        public DateTime WindowStartUtc { get; set; }

        public Dictionary<string, HashSet<string>> TitlesByUserId { get; } =
            new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, HashSet<long>> ItemIdsByUserId { get; } =
            new Dictionary<string, HashSet<long>>(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, DateTime> LatestActiveUtcByUserId { get; } =
            new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        public bool HasRealPlayback(string uidStr, long itemInternalId, string name, string originalTitle)
        {
            if (ItemIdsByUserId.TryGetValue(uidStr, out var ids) && ids.Contains(itemInternalId)) return true;
            if (!TitlesByUserId.TryGetValue(uidStr, out var titles) || titles.Count == 0) return false;
            var n1 = UserActivityAggregator.NormalizePlaybackTitle(name);
            if (!string.IsNullOrEmpty(n1) && titles.Contains(n1)) return true;
            var n2 = UserActivityAggregator.NormalizePlaybackTitle(originalTitle);
            if (!string.IsNullOrEmpty(n2) && titles.Contains(n2)) return true;
            return false;
        }

        public void RecordUserActive(string uidStr, DateTime utc)
        {
            if (string.IsNullOrEmpty(uidStr)) return;
            if (!LatestActiveUtcByUserId.TryGetValue(uidStr, out var prev) || utc > prev)
            {
                LatestActiveUtcByUserId[uidStr] = utc;
            }
        }
    }

    internal sealed class BatchRunCache
    {
        public User[] AllUsers;
        public HashSet<string> BirthdayPersonNames;
        public Dictionary<long, (string Key, string Name, int Order)> FranchiseByItemId;
        public Dictionary<long, int> SeriesEpisodeCountById = new Dictionary<long, int>();
        public Dictionary<long, int> SeriesMaxSeasonNumberById = new Dictionary<long, int>();
        public bool ActivityPlaybackLoaded;
        public ActivityPlaybackIndex ActivityPlayback;
        public bool DoubanLoaded;
        public DoubanCacheDocument DoubanCache;
        public HashSet<string> DoubanSyncedKeysThisRun = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }
}
