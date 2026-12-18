using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace Emby.DailyPicks.Services
{
    public class LocalTmdbMetadata
    {
        public int? VoteCount { get; set; }
        public string CollectionId { get; set; } = string.Empty;
        public string CollectionName { get; set; } = string.Empty;
        public List<string> Keywords { get; set; } = new List<string>();
    }

    /// <summary>
    /// Zero-network, bounded-TTL local metadata &amp; vote-count resolver for Emby items:
    /// 1) Reads Emby's local TMDB cache JSON (cache/tmdb-movies2/&lt;id&gt;/all-*.json &amp; cache/tmdb-tv/&lt;id&gt;/series-*.json)
    ///    using a fast lightweight scanner (no multi-MB DOM allocation) to extract:
    ///    - top-level "vote_count"
    ///    - "belongs_to_collection" id &amp; name (powers franchise graph even without Emby Auto BoxSets)
    ///    - "keywords" (powers hidden micro-theme clustering for LLM curation)
    /// 2) Falls back to reading &lt;votes&gt; from local .nfo files (up to 64KB, skipping remote/.strm URIs).
    /// 3) Enforces bounded cache size (50,000 entries max) and separate TTLs (6h for misses, 7d for hits).
    /// </summary>
    public static class VoteCountResolver
    {
        private const int MaxCacheEntries = 50000;
        private static readonly TimeSpan HitTtl = TimeSpan.FromDays(7);
        private static readonly TimeSpan MissTtl = TimeSpan.FromHours(6);

        private sealed class CacheBox
        {
            public LocalTmdbMetadata Data;
            public DateTime ExpiresUtc;
        }

        private static readonly ConcurrentDictionary<string, CacheBox> Cache =
            new ConcurrentDictionary<string, CacheBox>(StringComparer.OrdinalIgnoreCase);

        private static int _insertCounter;

        private static readonly Regex DigitsOnlyRe = new Regex(@"^\d+$", RegexOptions.Compiled);
        private static readonly Regex NfoVotesRe = new Regex(@"<votes>\s*([\d,]+)\s*</votes>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex TopVoteCountRe = new Regex(@"""vote_count""\s*:\s*(\d+)", RegexOptions.Compiled);
        private static readonly Regex CollectionBlockRe = new Regex(
            @"""belongs_to_collection""\s*:\s*\{[^{}]*""id""\s*:\s*(\d+)[^{}]*""name""\s*:\s*""([^""]{1,80})""",
            RegexOptions.Compiled);
        private static readonly Regex KeywordsBlockRe = new Regex(
            @"""keywords""\s*:\s*(?:\{\s*""(?:keywords|results)""\s*:\s*)?\[([^\]]{1,4000})\]",
            RegexOptions.Compiled);
        private static readonly Regex KeywordNameRe = new Regex(@"""name""\s*:\s*""([^""]{2,40})""", RegexOptions.Compiled);

        public static LocalTmdbMetadata ResolveMetadata(string embyCachePath, string mediaType, string tmdbId, string itemPath, bool probeNfo = true)
        {
            var isSeries = string.Equals(mediaType, "Series", StringComparison.OrdinalIgnoreCase);
            var nowUtc = DateTime.UtcNow;

            if ((Interlocked.Increment(ref _insertCounter) & 1023) == 0 && Cache.Count > MaxCacheEntries)
            {
                EvictExpiredOrTrim(nowUtc);
            }

            LocalTmdbMetadata tmdbMeta = null;
            if (!string.IsNullOrWhiteSpace(tmdbId) && !string.IsNullOrWhiteSpace(embyCachePath))
            {
                var trimmedId = tmdbId.Trim();
                if (DigitsOnlyRe.IsMatch(trimmedId))
                {
                    var key = $"{(isSeries ? "tv" : "mv")}:{trimmedId}";
                    if (Cache.TryGetValue(key, out var existing) && existing != null && existing.ExpiresUtc > nowUtc)
                    {
                        tmdbMeta = existing.Data;
                    }
                    else
                    {
                        tmdbMeta = TryReadFromEmbyTmdbCache(embyCachePath, isSeries, trimmedId);
                        Cache[key] = new CacheBox
                        {
                            Data = tmdbMeta,
                            ExpiresUtc = nowUtc.Add(tmdbMeta != null ? HitTtl : MissTtl),
                        };
                    }

                    if (tmdbMeta != null && tmdbMeta.VoteCount.HasValue)
                    {
                        return tmdbMeta;
                    }
                }
            }

            if (probeNfo && !string.IsNullOrWhiteSpace(itemPath) && IsSafeLocalMediaPath(itemPath))
            {
                var nfoKey = "nfo:" + itemPath;
                LocalTmdbMetadata nfoData;
                if (Cache.TryGetValue(nfoKey, out var existing) && existing != null && existing.ExpiresUtc > nowUtc)
                {
                    nfoData = existing.Data;
                }
                else
                {
                    var votes = TryReadFromNfo(itemPath, isSeries);
                    nfoData = votes.HasValue ? new LocalTmdbMetadata { VoteCount = votes } : null;
                    Cache[nfoKey] = new CacheBox
                    {
                        Data = nfoData,
                        ExpiresUtc = nowUtc.Add(nfoData != null ? HitTtl : MissTtl),
                    };
                }

                if (nfoData != null && nfoData.VoteCount.HasValue)
                {
                    if (tmdbMeta != null)
                    {
                        return new LocalTmdbMetadata
                        {
                            VoteCount = nfoData.VoteCount,
                            CollectionId = tmdbMeta.CollectionId,
                            CollectionName = tmdbMeta.CollectionName,
                            Keywords = tmdbMeta.Keywords,
                        };
                    }

                    return nfoData;
                }
            }

            // Always return tmdbMeta (preserving CollectionId & Keywords) even when VoteCount was null!
            return tmdbMeta;
        }

        public static int? Resolve(string embyCachePath, string mediaType, string tmdbId, string itemPath)
        {
            return ResolveMetadata(embyCachePath, mediaType, tmdbId, itemPath)?.VoteCount;
        }

        /// <summary>
        /// Fast zero-DOM extraction of top-level vote_count, belongs_to_collection, and keywords from TMDB JSON.
        /// Safely ignores nested "similar" / "recommendations" / "credits" arrays by scanning brace depth for vote_count.
        /// </summary>
        public static LocalTmdbMetadata ParseTmdbCacheJson(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }

            var meta = new LocalTmdbMetadata
            {
                VoteCount = ParseTopLevelTmdbVoteCount(json),
            };

            var colMatch = CollectionBlockRe.Match(json);
            if (colMatch.Success)
            {
                meta.CollectionId = colMatch.Groups[1].Value;
                meta.CollectionName = colMatch.Groups[2].Value.Trim();
            }

            var kwBlock = KeywordsBlockRe.Match(json);
            if (kwBlock.Success)
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (Match km in KeywordNameRe.Matches(kwBlock.Groups[1].Value))
                {
                    var kw = km.Groups[1].Value.Trim();
                    if (!string.IsNullOrEmpty(kw) && seen.Add(kw))
                    {
                        meta.Keywords.Add(kw);
                        if (meta.Keywords.Count >= 8) break;
                    }
                }
            }

            return (meta.VoteCount.HasValue || !string.IsNullOrEmpty(meta.CollectionId) || meta.Keywords.Count > 0)
                ? meta
                : null;
        }

        /// <summary>
        /// Finds the top-level (brace depth == 1) "vote_count" integer without constructing a full JSON DOM.
        /// </summary>
        public static int? ParseTopLevelTmdbVoteCount(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }

            var depth = 0;
            var inString = false;
            var escaped = false;
            const string needle = "\"vote_count\"";

            for (var i = 0; i < json.Length; i++)
            {
                var ch = json[i];
                if (inString)
                {
                    if (escaped)
                    {
                        escaped = false;
                    }
                    else if (ch == '\\')
                    {
                        escaped = true;
                    }
                    else if (ch == '"')
                    {
                        inString = false;
                    }

                    continue;
                }

                if (ch == '"')
                {
                    if (depth == 1 &&
                        i + needle.Length < json.Length &&
                        string.CompareOrdinal(json, i, needle, 0, needle.Length) == 0)
                    {
                        var j = i + needle.Length;
                        while (j < json.Length && char.IsWhiteSpace(json[j])) j++;
                        if (j < json.Length && json[j] == ':')
                        {
                            j++;
                            while (j < json.Length && char.IsWhiteSpace(json[j])) j++;
                            var start = j;
                            while (j < json.Length && char.IsDigit(json[j])) j++;
                            if (j > start &&
                                int.TryParse(json.Substring(start, j - start), NumberStyles.Integer, CultureInfo.InvariantCulture, out var vc) &&
                                vc >= 0)
                            {
                                return vc;
                            }
                        }
                    }

                    inString = true;
                }
                else if (ch == '{' || ch == '[')
                {
                    depth++;
                }
                else if (ch == '}' || ch == ']')
                {
                    depth--;
                }
            }

            return null;
        }

        public static int? ParseNfoVotes(string nfoContent)
        {
            if (string.IsNullOrWhiteSpace(nfoContent))
            {
                return null;
            }

            var m = NfoVotesRe.Match(nfoContent);
            if (!m.Success)
            {
                return null;
            }

            var digits = m.Groups[1].Value.Replace(",", string.Empty);
            if (int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed >= 0)
            {
                return parsed;
            }

            return null;
        }

        private static bool IsSafeLocalMediaPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            if (path.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith("smb://", StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return true;
        }

        private static LocalTmdbMetadata TryReadFromEmbyTmdbCache(string cachePath, bool isSeries, string tmdbId)
        {
            try
            {
                var dir = Path.Combine(cachePath, isSeries ? "tmdb-tv" : "tmdb-movies2", tmdbId);
                if (!Directory.Exists(dir))
                {
                    return null;
                }

                var pattern = isSeries ? "series*.json" : "all*.json";
                var files = Directory.GetFiles(dir, pattern);
                if (files.Length == 0)
                {
                    return null;
                }

                foreach (var file in files)
                {
                    var text = File.ReadAllText(file, Encoding.UTF8);
                    var meta = ParseTmdbCacheJson(text);
                    if (meta != null)
                    {
                        return meta;
                    }
                }
            }
            catch
            {
                // Best-effort local cache read; never fail curation
            }

            return null;
        }

        private static int? TryReadFromNfo(string itemPath, bool isSeries)
        {
            try
            {
                string nfoPath;
                if (isSeries)
                {
                    nfoPath = Directory.Exists(itemPath)
                        ? Path.Combine(itemPath, "tvshow.nfo")
                        : Path.Combine(Path.GetDirectoryName(itemPath) ?? string.Empty, "tvshow.nfo");
                }
                else
                {
                    nfoPath = Path.ChangeExtension(itemPath, ".nfo");
                }

                if (string.IsNullOrWhiteSpace(nfoPath) || !File.Exists(nfoPath))
                {
                    return null;
                }

                using (var fs = new FileStream(nfoPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var sr = new StreamReader(fs, Encoding.UTF8, true, 4096))
                {
                    // Chunked 4KB reads (up to 64KB) avoid 128KB LOH allocations
                    var sb = new StringBuilder(4096);
                    var buf = new char[4096];
                    var total = 0;
                    int read;
                    while (total < 65536 && (read = sr.Read(buf, 0, buf.Length)) > 0)
                    {
                        sb.Append(buf, 0, read);
                        total += read;
                        if (sb.Length >= 16 && sb.ToString().IndexOf("</votes>", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            break;
                        }
                    }

                    return total > 0 ? ParseNfoVotes(sb.ToString()) : null;
                }
            }
            catch
            {
                return null;
            }
        }

        private static void EvictExpiredOrTrim(DateTime nowUtc)
        {
            foreach (var kv in Cache)
            {
                if (kv.Value == null || kv.Value.ExpiresUtc <= nowUtc)
                {
                    Cache.TryRemove(kv.Key, out _);
                }
            }

            if (Cache.Count > MaxCacheEntries)
            {
                Cache.Clear();
            }
        }
    }
}
