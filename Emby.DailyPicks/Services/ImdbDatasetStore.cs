using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Emby.DailyPicks.Services
{
    public struct ImdbRatingEntry
    {
        public double Rating;
        public int Votes;
    }

    /// <summary>
    /// Zero-NuGet, zero-API-key loader for IMDb's official public ratings dataset
    /// (https://datasets.imdbws.com/title.ratings.tsv.gz).
    /// - Streams gzipped TSV via GZipStream asynchronously with cancellation + timeout abort
    /// - Merges (never overwrites!) IDs across rules (e.g. Movie rule + Series rule)
    /// - Tracks already-scanned missing IDs so non-IMDb titles never trigger repeated downloads
    /// - Atomic flushed write with .bak fallback &amp; .tmp cleanup
    /// </summary>
    public static class ImdbDatasetStore
    {
        private const string DatasetUrl = "https://datasets.imdbws.com/title.ratings.tsv.gz";
        private static readonly TimeSpan RefreshInterval = TimeSpan.FromDays(7);
        private static readonly TimeSpan FailureBackoff = TimeSpan.FromHours(4);

        private static readonly HttpClient Http = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(45),
        };

        private static readonly SemaphoreSlim IoLock = new SemaphoreSlim(1, 1);
        private static Dictionary<string, ImdbRatingEntry> _memCache;
        private static HashSet<string> _knownScannedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static DateTime _memLoadedUtc = DateTime.MinValue;
        private static DateTime _failUntilUtc = DateTime.MinValue;

        static ImdbDatasetStore()
        {
            var ver = typeof(ImdbDatasetStore).Assembly.GetName().Version?.ToString(2) ?? "6.0";
            Http.DefaultRequestHeaders.UserAgent.ParseAdd($"Emby.DailyPicks/{ver}");
        }

        public static async Task<Dictionary<string, ImdbRatingEntry>> GetRatingsForLocalIdsAsync(
            string cacheFilePath,
            HashSet<string> neededImdbIds,
            CancellationToken cancellationToken)
        {
            if (neededImdbIds == null || neededImdbIds.Count == 0)
            {
                return new Dictionary<string, ImdbRatingEntry>(StringComparer.OrdinalIgnoreCase);
            }

            await IoLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var nowUtc = DateTime.UtcNow;

                // Hydrate from disk once if memory cache is empty
                if (_memCache == null && !string.IsNullOrWhiteSpace(cacheFilePath) && File.Exists(cacheFilePath))
                {
                    _memCache = LoadCompactTsv(cacheFilePath);
                    _memLoadedUtc = File.GetLastWriteTimeUtc(cacheFilePath);
                    foreach (var k in _memCache.Keys) _knownScannedIds.Add(k);
                }

                var isFresh = _memCache != null && (nowUtc - _memLoadedUtc) < RefreshInterval;
                var unscannedCount = CountUnscanned(_memCache, _knownScannedIds, neededImdbIds);

                // If cache is fresh and <= 5% of needed IDs are brand-new unscanned items, serve directly from RAM!
                if (isFresh && unscannedCount <= Math.Max(3, neededImdbIds.Count / 20))
                {
                    return new Dictionary<string, ImdbRatingEntry>(_memCache, StringComparer.OrdinalIgnoreCase);
                }

                if (nowUtc < _failUntilUtc)
                {
                    return _memCache != null
                        ? new Dictionary<string, ImdbRatingEntry>(_memCache, StringComparer.OrdinalIgnoreCase)
                        : new Dictionary<string, ImdbRatingEntry>(StringComparer.OrdinalIgnoreCase);
                }

                // Download & filter for the UNION of existing cached IDs + current needed IDs so multi-rule runs never wipe each other!
                var queryIds = new HashSet<string>(neededImdbIds, StringComparer.OrdinalIgnoreCase);
                if (_memCache != null)
                {
                    foreach (var k in _memCache.Keys) queryIds.Add(k);
                }

                try
                {
                    using (var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                    {
                        cts.CancelAfter(TimeSpan.FromSeconds(45));
                        var downloaded = await DownloadAndFilterAsync(queryIds, cts.Token, cancellationToken).ConfigureAwait(false);
                        if (downloaded != null && downloaded.Count > 0)
                        {
                            var merged = _memCache != null
                                ? new Dictionary<string, ImdbRatingEntry>(_memCache, StringComparer.OrdinalIgnoreCase)
                                : new Dictionary<string, ImdbRatingEntry>(StringComparer.OrdinalIgnoreCase);
                            foreach (var kv in downloaded) merged[kv.Key] = kv.Value;

                            if (!string.IsNullOrWhiteSpace(cacheFilePath))
                            {
                                SaveCompactTsv(cacheFilePath, merged);
                            }

                            _memCache = merged;
                            foreach (var id in queryIds) _knownScannedIds.Add(id);
                            _memLoadedUtc = DateTime.UtcNow;
                            _failUntilUtc = DateTime.MinValue;
                            return new Dictionary<string, ImdbRatingEntry>(merged, StringComparer.OrdinalIgnoreCase);
                        }
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    _failUntilUtc = DateTime.UtcNow.Add(FailureBackoff);
                }

                return _memCache != null
                    ? new Dictionary<string, ImdbRatingEntry>(_memCache, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, ImdbRatingEntry>(StringComparer.OrdinalIgnoreCase);
            }
            finally
            {
                IoLock.Release();
            }
        }

        private static async Task<Dictionary<string, ImdbRatingEntry>> DownloadAndFilterAsync(
            HashSet<string> neededIds,
            CancellationToken timeoutCt,
            CancellationToken callerCt)
        {
            using (var req = new HttpRequestMessage(HttpMethod.Get, DatasetUrl))
            {
                req.Headers.ConnectionClose = true;
                using (var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeoutCt).ConfigureAwait(false))
                {
                    if (!resp.IsSuccessStatusCode) return null;

                    using (var rawStream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                    using (timeoutCt.Register(() => { try { rawStream.Dispose(); } catch { } }))
                    using (var gz = new GZipStream(rawStream, CompressionMode.Decompress))
                    using (var reader = new StreamReader(gz, Encoding.ASCII, false, 16384))
                    {
                        return await ParseFilteredTsvStreamAsync(reader, neededIds, timeoutCt, callerCt).ConfigureAwait(false);
                    }
                }
            }
        }

        public static Dictionary<string, ImdbRatingEntry> ParseFilteredTsvStream(
            TextReader reader,
            HashSet<string> neededIds,
            CancellationToken cancellationToken = default)
        {
            var result = new Dictionary<string, ImdbRatingEntry>(Math.Min(neededIds.Count, 4096), StringComparer.OrdinalIgnoreCase);
            string line;
            var isHeader = true;
            var lineCounter = 0;

            while ((line = reader.ReadLine()) != null)
            {
                if ((++lineCounter & 4095) == 0) cancellationToken.ThrowIfCancellationRequested();
                ParseLineInto(line, ref isHeader, neededIds, result);
                if (result.Count >= neededIds.Count) break;
            }

            return result;
        }

        private static async Task<Dictionary<string, ImdbRatingEntry>> ParseFilteredTsvStreamAsync(
            TextReader reader,
            HashSet<string> neededIds,
            CancellationToken timeoutCt,
            CancellationToken callerCt)
        {
            var result = new Dictionary<string, ImdbRatingEntry>(Math.Min(neededIds.Count, 4096), StringComparer.OrdinalIgnoreCase);
            string line;
            var isHeader = true;
            var lineCounter = 0;

            while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) != null)
            {
                if ((++lineCounter & 4095) == 0)
                {
                    if (callerCt.IsCancellationRequested) callerCt.ThrowIfCancellationRequested();
                    timeoutCt.ThrowIfCancellationRequested();
                }

                ParseLineInto(line, ref isHeader, neededIds, result);
                if (result.Count >= neededIds.Count) break;
            }

            return result;
        }

        private static void ParseLineInto(
            string line,
            ref bool isHeader,
            HashSet<string> neededIds,
            Dictionary<string, ImdbRatingEntry> result)
        {
            if (isHeader)
            {
                isHeader = false;
                if (line.StartsWith("tconst", StringComparison.OrdinalIgnoreCase)) return;
            }

            var t1 = line.IndexOf('\t');
            if (t1 <= 0) return;
            var id = line.Substring(0, t1);
            if (!neededIds.Contains(id)) return;

            var t2 = line.IndexOf('\t', t1 + 1);
            if (t2 <= t1 + 1) return;

            if (double.TryParse(line.Substring(t1 + 1, t2 - t1 - 1), NumberStyles.Float, CultureInfo.InvariantCulture, out var rating) &&
                int.TryParse(line.Substring(t2 + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var votes) &&
                votes > 0)
            {
                result[id] = new ImdbRatingEntry { Rating = rating, Votes = votes };
            }
        }

        private static Dictionary<string, ImdbRatingEntry> LoadCompactTsv(string path)
        {
            var dict = new Dictionary<string, ImdbRatingEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in new[] { path, path + ".bak" })
            {
                if (!File.Exists(p)) continue;
                try
                {
                    using (var sr = new StreamReader(p, Encoding.UTF8))
                    {
                        string line;
                        while ((line = sr.ReadLine()) != null)
                        {
                            var parts = line.Split('\t');
                            if (parts.Length >= 3 &&
                                double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var r) &&
                                int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) &&
                                v > 0)
                            {
                                dict[parts[0]] = new ImdbRatingEntry { Rating = r, Votes = v };
                            }
                        }
                    }

                    if (dict.Count > 0) return dict;
                }
                catch
                {
                    dict.Clear();
                }
            }

            return dict;
        }

        private static void SaveCompactTsv(string path, Dictionary<string, ImdbRatingEntry> data)
        {
            var tmp = path + "." + Guid.NewGuid().ToString("N").Substring(0, 6) + ".tmp";
            try
            {
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);

                using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 8192))
                using (var sw = new StreamWriter(fs, Encoding.UTF8))
                {
                    foreach (var kv in data)
                    {
                        sw.Write(kv.Key);
                        sw.Write('\t');
                        sw.Write(kv.Value.Rating.ToString("0.0", CultureInfo.InvariantCulture));
                        sw.Write('\t');
                        sw.WriteLine(kv.Value.Votes.ToString(CultureInfo.InvariantCulture));
                    }

                    sw.Flush();
                    fs.Flush(flushToDisk: true);
                }

                if (File.Exists(path)) File.Replace(tmp, path, path + ".bak", ignoreMetadataErrors: true);
                else File.Move(tmp, path);
            }
            catch
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }

        private static int CountUnscanned(Dictionary<string, ImdbRatingEntry> cache, HashSet<string> scanned, HashSet<string> needed)
        {
            var missing = 0;
            foreach (var id in needed)
            {
                if ((cache == null || !cache.ContainsKey(id)) && !scanned.Contains(id)) missing++;
            }

            return missing;
        }
    }
}
