using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using Emby.DailyPicks.Engine;
using MediaBrowser.Model.Serialization;

namespace Emby.DailyPicks.Services
{
    public class DailyPicksHistoryDocument
    {
        public Dictionary<string, RuleHistory> Rules { get; set; } =
            new Dictionary<string, RuleHistory>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Thread-safe, crash-safe JSON history store with:
    /// - Static path-keyed ReaderWriterLockSlim (synchronizes across all API/Task/Service instances)
    /// - Static in-memory snapshot cache invalidated on Save or external file mtime change
    /// - Atomic write with Flush(true) + File.Replace(.tmp -> primary, .bak) and .bak auto-recovery
    /// - Explicit throwOnCorrupt option so writers NEVER overwrite and wipe history after a transient read failure
    /// </summary>
    public class HistoryStore
    {
        private sealed class CacheEntry
        {
            public DateTime LastWriteUtc;
            public DailyPicksHistoryDocument Document;
        }

        private static readonly ConcurrentDictionary<string, ReaderWriterLockSlim> PathLocks =
            new ConcurrentDictionary<string, ReaderWriterLockSlim>(StringComparer.OrdinalIgnoreCase);

        private static readonly ConcurrentDictionary<string, CacheEntry> SnapshotCache =
            new ConcurrentDictionary<string, CacheEntry>(StringComparer.OrdinalIgnoreCase);

        private readonly string _filePath;
        private readonly string _normalizedPath;
        private readonly IJsonSerializer _jsonSerializer;
        private readonly ReaderWriterLockSlim _rwLock;

        public HistoryStore(string filePath, IJsonSerializer jsonSerializer)
        {
            _filePath = filePath;
            _normalizedPath = NormalizePath(filePath);
            _jsonSerializer = jsonSerializer;
            _rwLock = PathLocks.GetOrAdd(_normalizedPath, _ => new ReaderWriterLockSlim(LockRecursionPolicy.NoRecursion));
        }

        public DailyPicksHistoryDocument Load(bool throwOnCorrupt = false)
        {
            _rwLock.EnterReadLock();
            try
            {
                var bakPath = _filePath + ".bak";
                var existsPrimary = File.Exists(_filePath);
                var existsBak = File.Exists(bakPath);

                if (!existsPrimary && !existsBak)
                {
                    return new DailyPicksHistoryDocument();
                }

                if (existsPrimary)
                {
                    var mtime = File.GetLastWriteTimeUtc(_filePath);
                    if (SnapshotCache.TryGetValue(_normalizedPath, out var cached) &&
                        cached != null &&
                        cached.Document != null &&
                        cached.LastWriteUtc == mtime)
                    {
                        return DeepCloneDocument(cached.Document);
                    }
                }

                Exception primaryError = null;
                if (existsPrimary)
                {
                    var doc = TryReadDocument(_filePath, out primaryError);
                    if (doc != null)
                    {
                        SnapshotCache[_normalizedPath] = new CacheEntry
                        {
                            LastWriteUtc = File.GetLastWriteTimeUtc(_filePath),
                            Document = DeepCloneDocument(doc),
                        };
                        return doc;
                    }
                }

                Exception bakError = null;
                if (existsBak)
                {
                    var bakDoc = TryReadDocument(bakPath, out bakError);
                    if (bakDoc != null)
                    {
                        return bakDoc;
                    }
                }

                var fatalErr = primaryError ?? bakError;
                if (throwOnCorrupt && fatalErr != null)
                {
                    throw new IOException($"无法安全读取历史记录文件 '{_filePath}': {fatalErr.Message}", fatalErr);
                }

                return new DailyPicksHistoryDocument();
            }
            finally
            {
                _rwLock.ExitReadLock();
            }
        }

        public void Save(DailyPicksHistoryDocument doc)
        {
            if (doc == null)
            {
                return;
            }

            _rwLock.EnterWriteLock();
            try
            {
                var dir = Path.GetDirectoryName(_filePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                var normalizedDoc = NormalizeComparers(doc);
                var json = _jsonSerializer.SerializeToString(normalizedDoc);
                var tmpPath = _filePath + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp";
                var bakPath = _filePath + ".bak";

                try
                {
                    var bytes = Encoding.UTF8.GetBytes(json);
                    using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096))
                    {
                        fs.Write(bytes, 0, bytes.Length);
                        fs.Flush(flushToDisk: true);
                    }

                    if (File.Exists(_filePath))
                    {
                        File.Replace(tmpPath, _filePath, bakPath, ignoreMetadataErrors: true);
                    }
                    else
                    {
                        File.Move(tmpPath, _filePath);
                    }
                }
                catch
                {
                    try
                    {
                        if (File.Exists(tmpPath)) File.Delete(tmpPath);
                    }
                    catch
                    {
                        // Ignore cleanup error
                    }

                    throw;
                }

                SnapshotCache[_normalizedPath] = new CacheEntry
                {
                    LastWriteUtc = File.GetLastWriteTimeUtc(_filePath),
                    Document = DeepCloneDocument(normalizedDoc),
                };
            }
            finally
            {
                _rwLock.ExitWriteLock();
            }
        }

        private DailyPicksHistoryDocument TryReadDocument(string path, out Exception error)
        {
            error = null;
            try
            {
                var text = File.ReadAllText(path, Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(text))
                {
                    error = new InvalidDataException("History file was empty or truncated.");
                    return null;
                }

                var doc = _jsonSerializer.DeserializeFromString<DailyPicksHistoryDocument>(text);
                if (doc == null)
                {
                    error = new InvalidDataException("Deserialized history document was null.");
                    return null;
                }

                return NormalizeComparers(doc);
            }
            catch (Exception ex)
            {
                error = ex;
                return null;
            }
        }

        private static DailyPicksHistoryDocument NormalizeComparers(DailyPicksHistoryDocument doc)
        {
            var normalized = new DailyPicksHistoryDocument
            {
                Rules = new Dictionary<string, RuleHistory>(StringComparer.OrdinalIgnoreCase),
            };

            if (doc?.Rules == null) return normalized;

            foreach (var kv in doc.Rules)
            {
                if (string.IsNullOrWhiteSpace(kv.Key) || kv.Value == null) continue;
                normalized.Rules[kv.Key] = CloneRuleHistory(kv.Value);
            }

            return normalized;
        }

        private static DailyPicksHistoryDocument DeepCloneDocument(DailyPicksHistoryDocument src)
        {
            return NormalizeComparers(src);
        }

        private static RuleHistory CloneRuleHistory(RuleHistory src)
        {
            var userPicks = new Dictionary<string, UserPickSlate>(StringComparer.OrdinalIgnoreCase);
            if (src.UserPicks != null)
            {
                foreach (var kv in src.UserPicks)
                {
                    if (string.IsNullOrWhiteSpace(kv.Key) || kv.Value == null) continue;
                    userPicks[kv.Key] = new UserPickSlate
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
                        Impressions = SelectionEngine.CloneImpressions(kv.Value.Impressions),
                    };
                }
            }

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
                Impressions = SelectionEngine.CloneImpressions(src.Impressions),
                UserPicks = userPicks,
            };
        }

        private static string NormalizePath(string path)
        {
            try
            {
                return string.IsNullOrWhiteSpace(path) ? "Emby.DailyPicks.history.json" : Path.GetFullPath(path);
            }
            catch
            {
                return path ?? "Emby.DailyPicks.history.json";
            }
        }
    }
}
