using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Emby.DailyPicks.Configuration;
using Emby.DailyPicks.Engine;

namespace Emby.DailyPicks.Services
{
    /// <summary>
    /// Optional incremental semantic embedding store backed by OpenAI-compatible /v1/embeddings.
    /// - Prioritizes user-interacted seed items first so cold-start taste centroids warm up immediately
    /// - Per-line Base64 try/catch + .bak fallback (1 corrupt line never wipes paid embeddings!)
    /// - Full SyncLock around flushed File.Replace + .tmp cleanup
    /// - 30-minute failure backoff &amp; bounded prompt vector cache (64 entries)
    /// </summary>
    public static class EmbeddingStore
    {
        private const int MaxNewItemsPerRun = 60;
        private const int BatchSize = 10;
        private const int MaxPromptCacheEntries = 64;
        private static readonly TimeSpan FailureBackoff = TimeSpan.FromMinutes(30);

        private sealed class StoredVec
        {
            public string TextHash;
            public float[] Vector;
        }

        private static readonly object SyncLock = new object();
        private static string _loadedPath = string.Empty;
        private static string _loadedModel = string.Empty;
        private static Dictionary<string, StoredVec> _vectors = new Dictionary<string, StoredVec>(StringComparer.Ordinal);
        private static readonly Dictionary<string, float[]> PromptVectorCache = new Dictionary<string, float[]>(StringComparer.Ordinal);
        private static DateTime _failUntilUtc = DateTime.MinValue;

        public static async Task<(Dictionary<long, float[]> ItemVectors, float[] PromptVector)> LoadAndWarmAsync(
            LlmSettings settings,
            string cacheFilePath,
            IReadOnlyList<CandidateItem> candidates,
            string curatorPrompt,
            CancellationToken cancellationToken,
            HashSet<long> prioritySeedIds = null)
        {
            if (settings == null || !settings.Enabled || !settings.EnableEmbeddings || string.IsNullOrWhiteSpace(settings.ApiBaseUrl))
            {
                return (null, null);
            }

            var modelKey = !string.IsNullOrWhiteSpace(settings.EmbeddingModel)
                ? settings.EmbeddingModel.Trim()
                : "text-embedding-3-small";

            EnsureLoaded(cacheFilePath, modelKey);

            var inBackoff = false;
            lock (SyncLock)
            {
                inBackoff = DateTime.UtcNow < _failUntilUtc;
            }

            var batchFailed = false;
            if (!inBackoff && candidates != null)
            {
                // Prioritize user-interacted seeds first, then higher-rated candidates so centroid warms immediately
                var ordered = candidates
                    .Where(c => c != null && c.InternalId > 0 && !string.IsNullOrWhiteSpace(c.OverviewSnippet))
                    .OrderByDescending(c => prioritySeedIds != null && prioritySeedIds.Contains(c.InternalId) ? 1 : 0)
                    .ThenByDescending(c => c.CommunityRating ?? 0.0);

                var toEmbed = new List<(string Key, string Hash, string Text)>();
                lock (SyncLock)
                {
                    foreach (var c in ordered)
                    {
                        var text = BuildItemText(c);
                        var hash = ShortHash(text);
                        var key = c.InternalId.ToString(CultureInfo.InvariantCulture);
                        if (_vectors.TryGetValue(key, out var existing) && string.Equals(existing.TextHash, hash, StringComparison.Ordinal))
                        {
                            continue;
                        }

                        toEmbed.Add((key, hash, text));
                        if (toEmbed.Count >= MaxNewItemsPerRun) break;
                    }
                }

                var dirty = false;
                for (var i = 0; i < toEmbed.Count; i += BatchSize)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var batch = toEmbed.Skip(i).Take(BatchSize).ToList();
                    var res = await LlmClient.EmbedBatchAsync(settings, batch.Select(b => b.Text).ToList(), cancellationToken)
                        .ConfigureAwait(false);
                    if (res == null || res.Count == 0)
                    {
                        batchFailed = true;
                        lock (SyncLock) _failUntilUtc = DateTime.UtcNow.Add(FailureBackoff);
                        break;
                    }

                    lock (SyncLock)
                    {
                        for (var j = 0; j < batch.Count && j < res.Count; j++)
                        {
                            if (res[j] != null && res[j].Length > 0)
                            {
                                _vectors[batch[j].Key] = new StoredVec { TextHash = batch[j].Hash, Vector = res[j] };
                                dirty = true;
                            }
                        }
                    }
                }

                if (dirty && !string.IsNullOrWhiteSpace(cacheFilePath))
                {
                    SaveToDisk(cacheFilePath, modelKey);
                }
            }

            float[] promptVec = null;
            if (!string.IsNullOrWhiteSpace(curatorPrompt))
            {
                var promptKey = $"{modelKey}|{curatorPrompt.Trim()}";
                lock (SyncLock)
                {
                    PromptVectorCache.TryGetValue(promptKey, out promptVec);
                }

                if (promptVec == null && !inBackoff && !batchFailed)
                {
                    var pRes = await LlmClient.EmbedBatchAsync(settings, new[] { curatorPrompt.Trim() }, cancellationToken)
                        .ConfigureAwait(false);
                    if (pRes != null && pRes.Count > 0 && pRes[0] != null)
                    {
                        promptVec = pRes[0];
                        lock (SyncLock)
                        {
                            if (PromptVectorCache.Count >= MaxPromptCacheEntries) PromptVectorCache.Clear();
                            PromptVectorCache[promptKey] = promptVec;
                        }
                    }
                    else
                    {
                        lock (SyncLock) _failUntilUtc = DateTime.UtcNow.Add(FailureBackoff);
                    }
                }
            }

            var itemMap = new Dictionary<long, float[]>();
            lock (SyncLock)
            {
                if (candidates != null)
                {
                    foreach (var c in candidates)
                    {
                        if (c == null) continue;
                        if (_vectors.TryGetValue(c.InternalId.ToString(CultureInfo.InvariantCulture), out var sv) && sv?.Vector != null)
                        {
                            itemMap[c.InternalId] = sv.Vector;
                        }
                    }
                }
            }

            return (itemMap.Count > 0 ? itemMap : null, promptVec);
        }

        public static double CosineDot(float[] a, float[] b)
        {
            if (a == null || b == null || a.Length == 0 || a.Length != b.Length) return 0.0;
            double sum = 0.0;
            for (var i = 0; i < a.Length; i++) sum += a[i] * b[i];
            return sum;
        }

        private static string BuildItemText(CandidateItem c)
        {
            var genres = c.Genres != null && c.Genres.Count > 0 ? string.Join("/", c.Genres.Take(4)) : "";
            var kws = c.TmdbKeywords != null && c.TmdbKeywords.Count > 0 ? " [" + string.Join(",", c.TmdbKeywords.Take(6)) + "]" : "";
            return $"{c.Name} ({c.ProductionYear}) {genres}{kws}: {c.OverviewSnippet}";
        }

        private static void EnsureLoaded(string path, string modelKey)
        {
            lock (SyncLock)
            {
                if (string.Equals(_loadedPath, path, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(_loadedModel, modelKey, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                _vectors = new Dictionary<string, StoredVec>(StringComparer.Ordinal);
                _loadedPath = path ?? string.Empty;
                _loadedModel = modelKey;

                if (string.IsNullOrWhiteSpace(path)) return;

                foreach (var candidatePath in new[] { path, path + ".bak" })
                {
                    if (!File.Exists(candidatePath)) continue;
                    try
                    {
                        using (var sr = new StreamReader(candidatePath, Encoding.UTF8))
                        {
                            var header = sr.ReadLine();
                            if (!string.Equals(header, "MODEL\t" + modelKey, StringComparison.OrdinalIgnoreCase))
                            {
                                return; // Model changed -> rebuild cleanly
                            }

                            string line;
                            while ((line = sr.ReadLine()) != null)
                            {
                                var parts = line.Split('\t');
                                if (parts.Length < 3) continue;
                                try
                                {
                                    var raw = Convert.FromBase64String(parts[2]);
                                    if (raw.Length == 0 || raw.Length % 4 != 0) continue;
                                    var vec = new float[raw.Length / 4];
                                    Buffer.BlockCopy(raw, 0, vec, 0, raw.Length);
                                    _vectors[parts[0]] = new StoredVec { TextHash = parts[1], Vector = vec };
                                }
                                catch
                                {
                                    // Skip individual corrupt line without losing all other paid embeddings!
                                }
                            }
                        }

                        return;
                    }
                    catch
                    {
                        _vectors.Clear();
                    }
                }
            }
        }

        private static void SaveToDisk(string path, string modelKey)
        {
            lock (SyncLock)
            {
                var tmp = path + "." + Guid.NewGuid().ToString("N").Substring(0, 6) + ".tmp";
                try
                {
                    var dir = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);

                    using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 8192))
                    using (var sw = new StreamWriter(fs, Encoding.UTF8))
                    {
                        sw.WriteLine("MODEL\t" + modelKey);
                        foreach (var kv in _vectors)
                        {
                            var vec = kv.Value?.Vector;
                            if (vec == null || vec.Length == 0) continue;
                            var bytes = new byte[vec.Length * 4];
                            Buffer.BlockCopy(vec, 0, bytes, 0, bytes.Length);
                            sw.Write(kv.Key);
                            sw.Write('\t');
                            sw.Write(kv.Value.TextHash);
                            sw.Write('\t');
                            sw.WriteLine(Convert.ToBase64String(bytes));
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
        }

        private static string ShortHash(string s)
        {
            using (var sha = SHA256.Create())
            {
                var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(s ?? string.Empty));
                return BitConverter.ToString(bytes, 0, 5).Replace("-", string.Empty);
            }
        }
    }
}
