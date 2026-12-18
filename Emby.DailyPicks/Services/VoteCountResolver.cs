using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Emby.DailyPicks.Engine;

namespace Emby.DailyPicks.Services
{
    /// <summary>
    /// Zero-network local vote-count resolver for Emby items:
    /// 1) Reads Emby's own local TMDB cache JSON (cache/tmdb-movies2/&lt;id&gt;/all-*.json &amp; cache/tmdb-tv/&lt;id&gt;/series-*.json)
    ///    and parses ONLY the top-level "vote_count" field.
    /// 2) Falls back to reading &lt;votes&gt; from adjacent Kodi/TMM/Emby .nfo files (first 4KB only) when present.
    /// </summary>
    public static class VoteCountResolver
    {
        private static readonly ConcurrentDictionary<string, int?> Cache =
            new ConcurrentDictionary<string, int?>(StringComparer.OrdinalIgnoreCase);

        private static readonly Regex NfoVotesRe =
            new Regex(@"<votes>\s*([\d,]+)\s*</votes>", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static int? Resolve(string embyCachePath, string mediaType, string tmdbId, string itemPath)
        {
            var isSeries = string.Equals(mediaType, "Series", StringComparison.OrdinalIgnoreCase);

            if (!string.IsNullOrWhiteSpace(tmdbId) && !string.IsNullOrWhiteSpace(embyCachePath))
            {
                var key = $"{(isSeries ? "tv" : "mv")}:{tmdbId.Trim()}";
                var cached = Cache.GetOrAdd(key, _ => TryReadFromEmbyTmdbCache(embyCachePath, isSeries, tmdbId.Trim()));
                if (cached.HasValue)
                {
                    return cached;
                }
            }

            if (!string.IsNullOrWhiteSpace(itemPath))
            {
                var nfoKey = "nfo:" + itemPath;
                return Cache.GetOrAdd(nfoKey, _ => TryReadFromNfo(itemPath, isSeries));
            }

            return null;
        }

        public static int? ParseTopLevelTmdbVoteCount(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }

            var root = LlmCurator.MiniJson.Parse(json) as Dictionary<string, object>;
            if (root == null || !root.TryGetValue("vote_count", out var vcObj) || vcObj == null)
            {
                return null;
            }

            if (vcObj is long l && l >= 0) return (int)Math.Min(int.MaxValue, l);
            if (vcObj is int i && i >= 0) return i;
            if (vcObj is double d && d >= 0) return (int)Math.Min(int.MaxValue, Math.Round(d));

            if (int.TryParse(
                Convert.ToString(vcObj, CultureInfo.InvariantCulture)?.Trim(),
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var parsed) && parsed >= 0)
            {
                return parsed;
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

        private static int? TryReadFromEmbyTmdbCache(string cachePath, bool isSeries, string tmdbId)
        {
            try
            {
                var dir = Path.Combine(cachePath, isSeries ? "tmdb-tv" : "tmdb-movies2", tmdbId);
                if (!Directory.Exists(dir))
                {
                    return null;
                }

                // Only read main item JSON (all-*.json for Movies, series-*.json for Series); never episode JSONs!
                var pattern = isSeries ? "series*.json" : "all*.json";
                var files = Directory.GetFiles(dir, pattern);
                if (files.Length == 0)
                {
                    return null;
                }

                foreach (var file in files)
                {
                    var text = File.ReadAllText(file, Encoding.UTF8);
                    var vc = ParseTopLevelTmdbVoteCount(text);
                    if (vc.HasValue)
                    {
                        return vc;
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
                    var buf = new char[4096];
                    var read = sr.Read(buf, 0, buf.Length);
                    if (read <= 0) return null;
                    return ParseNfoVotes(new string(buf, 0, read));
                }
            }
            catch
            {
                return null;
            }
        }
    }
}
