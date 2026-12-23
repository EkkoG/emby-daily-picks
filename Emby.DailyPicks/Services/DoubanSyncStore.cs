using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Emby.DailyPicks.Configuration;
using Emby.DailyPicks.Engine;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Serialization;

namespace Emby.DailyPicks.Services
{
    public class DoubanInterestItem
    {
        public string SubjectId { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string Year { get; set; } = string.Empty;
        public string Type { get; set; } = string.Empty; // "movie" or "tv"
        public string Status { get; set; } = string.Empty; // "done", "wish", "doing"
        public int Rating { get; set; } // 0 = unrated, 1..5 stars
        public double PublicRating { get; set; } // 0..10 Douban public subject score
        public string CreateTime { get; set; } = string.Empty; // "YYYY-MM-DD HH:MM:SS" CST
        public string Comment { get; set; } = string.Empty; // sanitized personal short review
        public List<string> Tags { get; set; } = new List<string>();
        public List<string> Genres { get; set; } = new List<string>();
        public List<string> Directors { get; set; } = new List<string>();
        public List<string> Actors { get; set; } = new List<string>();
        public string Region { get; set; } = string.Empty;
    }

    public class DoubanUserCache
    {
        public string DoubanId { get; set; } = string.Empty;
        public string Nickname { get; set; } = string.Empty;
        public string LastSyncUtc { get; set; } = string.Empty;
        public int CacheSchemaVersion { get; set; }
        public bool FullDoneBackfill { get; set; }
        public bool FullWishBackfill { get; set; }
        public List<DoubanInterestItem> DoneItems { get; set; } = new List<DoubanInterestItem>();
        public List<DoubanInterestItem> WishItems { get; set; } = new List<DoubanInterestItem>();
        public List<DoubanInterestItem> DoingItems { get; set; } = new List<DoubanInterestItem>();
    }

    public class DoubanCacheDocument
    {
        public Dictionary<string, DoubanUserCache> Users { get; set; } =
            new Dictionary<string, DoubanUserCache>(StringComparer.OrdinalIgnoreCase);
    }

    public class DoubanVerifyResult
    {
        public bool Success { get; set; }
        public string DoubanId { get; set; } = string.Empty;
        public string Nickname { get; set; } = string.Empty;
        public int DoneTotal { get; set; }
        public int WishTotal { get; set; }
        public string Error { get; set; } = string.Empty;
    }

    public class DoubanMatchedRecord
    {
        public long CandidateInternalId { get; set; }
        public string CandidateMediaType { get; set; } = string.Empty;
        public int? TargetSeasonNumber { get; set; }
        public DoubanInterestItem Interest { get; set; }
    }

    /// <summary>
    /// Built-in optional Douban public data source (zero cookie, incremental pagination, local JSON cache,
    /// rate-limit circuit breaker &amp; graceful offline fallback).
    /// </summary>
    public static class DoubanSyncStore
    {
        private const int CurrentCacheSchemaVersion = 2; // v2: status=mark wishlist fix + PublicRating/Comment/Tags + total-based pagination
        private const int PageSize = 50;
        private const int MaxInitialDonePages = 30; // up to 1,500 watched items per user on initial backfill
        private const int MaxInitialWishPages = 16; // up to 800 wishlist items (Douban Rexxar uses status=mark)
        private const int MaxIncrementalPages = 6;  // safety cap per incremental sync
        private const int MaxResponseBytes = 2 * 1024 * 1024;
        private static readonly TimeSpan MinSyncInterval = TimeSpan.FromHours(12);
        private static readonly TimeSpan CircuitBreakDuration = TimeSpan.FromHours(6);

        private static readonly SemaphoreSlim SyncLock = new SemaphoreSlim(1, 1);
        private static DateTime _circuitOpenUntilUtc = DateTime.MinValue;

        private static readonly HttpClient Http = new HttpClient(
            new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(10),
        };

        private static readonly Regex PeopleUrlRe = new Regex(
            @"(?:^|https?://)(?:(?:www|m)\.)?douban\.com/people/([A-Za-z0-9._-]{1,64})(?:/|$|\?)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex ValidIdRe = new Regex(
            @"^[A-Za-z0-9._-]{1,64}$",
            RegexOptions.Compiled);

        private static readonly Regex YearPrefixRe = new Regex(
            @"^\s*((?:19|20)\d{2})\b",
            RegexOptions.Compiled);

        private static readonly Regex TitlePunctRe = new Regex(
            @"[\s·•・:：\-—_~～!！?？,，.。'""“”‘’()（）\[\]【】《》/\\]+",
            RegexOptions.Compiled);

        private static readonly Regex SeasonSuffixRe = new Regex(
            @"(?:(?:[\s·:：\-]*)第\s*([一二三四五六七八九十\d]{1,3})\s*季|(?:[\s·:：\-]+)(?:Season\s*(\d{1,2})|S0?(\d{1,2})))\s*$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Dictionary<string, int> CnDigitMap = new Dictionary<string, int>
        {
            ["一"] = 1, ["二"] = 2, ["三"] = 3, ["四"] = 4, ["五"] = 5,
            ["六"] = 6, ["七"] = 7, ["八"] = 8, ["九"] = 9,
        };

        private static readonly HashSet<string> ReservedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".", "..", "people", "mine", "subject", "movie", "tv", "search",
        };

        static DoubanSyncStore()
        {
            Http.DefaultRequestHeaders.TryAddWithoutValidation(
                "User-Agent",
                "Mozilla/5.0 (iPhone; CPU iPhone OS 17_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Mobile/15E148");
            Http.DefaultRequestHeaders.TryAddWithoutValidation("Referer", "https://m.douban.com/mine/movie");
            Http.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
        }

        public static string NormalizeDoubanId(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            var s = raw.Trim();
            var m = PeopleUrlRe.Match(s);
            if (m.Success)
            {
                s = m.Groups[1].Value.Trim();
            }

            if (string.IsNullOrEmpty(s) || ReservedIds.Contains(s) || s.Contains(".."))
            {
                return string.Empty;
            }

            return ValidIdRe.IsMatch(s) ? s : string.Empty;
        }

        public static string NormalizeTitle(string title)
        {
            if (string.IsNullOrWhiteSpace(title)) return string.Empty;
            return TitlePunctRe.Replace(title.Trim().ToLowerInvariant(), string.Empty);
        }

        private static int? ParseChineseNumeral(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            var s = raw.Trim();
            if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var num))
            {
                return num > 0 ? (int?)num : null;
            }

            if (s == "十") return 10;
            if (CnDigitMap.TryGetValue(s, out var single)) return single;
            var tenIdx = s.IndexOf('十');
            if (tenIdx >= 0)
            {
                var tens = 1;
                if (tenIdx > 0)
                {
                    if (!CnDigitMap.TryGetValue(s.Substring(0, tenIdx), out tens)) return null;
                }

                var ones = 0;
                if (tenIdx < s.Length - 1)
                {
                    if (!CnDigitMap.TryGetValue(s.Substring(tenIdx + 1), out ones)) return null;
                }

                var total = tens * 10 + ones;
                return total > 0 ? (int?)total : null;
            }

            return null;
        }

        public static (string BaseTitle, int? SeasonNumber) ParseSeasonFromTitle(string title)
        {
            if (string.IsNullOrWhiteSpace(title)) return (string.Empty, null);
            var trimmed = title.Trim();
            var m = SeasonSuffixRe.Match(trimmed);
            if (!m.Success) return (trimmed, null);

            var rawNum = !string.IsNullOrEmpty(m.Groups[1].Value)
                ? m.Groups[1].Value
                : (!string.IsNullOrEmpty(m.Groups[2].Value) ? m.Groups[2].Value : m.Groups[3].Value);
            var snum = ParseChineseNumeral(rawNum);
            if (!snum.HasValue)
            {
                // Do not strip an unparseable or zero season suffix (prevents Season 0 / invalid suffixes falling back to Season 1)
                return (trimmed, null);
            }

            var baseTitle = trimmed.Substring(0, m.Index).Trim();
            return string.IsNullOrEmpty(baseTitle) ? (trimmed, null) : (baseTitle, snum);
        }

        public static DateTime? ParseDoubanCreateTimeUtc(string createTime)
        {
            if (string.IsNullOrWhiteSpace(createTime)) return null;
            if (DateTime.TryParseExact(
                    createTime.Trim(),
                    "yyyy-MM-dd HH:mm:ss",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var cst))
            {
                return DateTime.SpecifyKind(cst.AddHours(-8), DateTimeKind.Utc);
            }

            return null;
        }

        public static async Task<DoubanVerifyResult> VerifyUserAsync(string rawDoubanId, CancellationToken cancellationToken)
        {
            var id = NormalizeDoubanId(rawDoubanId);
            if (string.IsNullOrEmpty(id))
            {
                return new DoubanVerifyResult { Success = false, Error = "豆瓣 ID 或主页链接格式无效" };
            }

            try
            {
                var (profileStatus, profileJson) = await GetJsonAsync(
                    $"https://m.douban.com/rexxar/api/v2/user/{Uri.EscapeDataString(id)}",
                    cancellationToken).ConfigureAwait(false);
                if (profileStatus == HttpStatusCode.NotFound)
                {
                    return new DoubanVerifyResult { Success = false, DoubanId = id, Error = "未找到该豆瓣用户" };
                }

                if ((int)profileStatus < 200 || (int)profileStatus >= 300 || string.IsNullOrWhiteSpace(profileJson))
                {
                    return new DoubanVerifyResult { Success = false, DoubanId = id, Error = $"豆瓣接口返回 {(int)profileStatus}" };
                }

                var profileObj = LlmCurator.MiniJson.Parse(profileJson) as Dictionary<string, object>;
                if (profileObj == null || string.IsNullOrWhiteSpace(GetStr(profileObj, "name")))
                {
                    var msg = GetStr(profileObj, "msg");
                    return new DoubanVerifyResult
                    {
                        Success = false,
                        DoubanId = id,
                        Error = string.IsNullOrWhiteSpace(msg) ? "豆瓣用户主页不可访问或不存在" : msg,
                    };
                }

                var nickname = GetStr(profileObj, "name");
                var doneTotal = 0;
                var wishTotal = 0;

                var (doneStatus, doneJson) = await GetJsonAsync(
                    $"https://m.douban.com/rexxar/api/v2/user/{Uri.EscapeDataString(id)}/interests?type=movie&status=done&count=1&start=0",
                    cancellationToken).ConfigureAwait(false);
                if ((int)doneStatus >= 200 && (int)doneStatus < 300 && !string.IsNullOrWhiteSpace(doneJson))
                {
                    var dObj = LlmCurator.MiniJson.Parse(doneJson) as Dictionary<string, object>;
                    doneTotal = GetInt(dObj, "total");
                }

                var (wishStatus, wishJson) = await GetJsonAsync(
                    $"https://m.douban.com/rexxar/api/v2/user/{Uri.EscapeDataString(id)}/interests?type=movie&status=mark&count=1&start=0",
                    cancellationToken).ConfigureAwait(false);
                if ((int)wishStatus >= 200 && (int)wishStatus < 300 && !string.IsNullOrWhiteSpace(wishJson))
                {
                    var wObj = LlmCurator.MiniJson.Parse(wishJson) as Dictionary<string, object>;
                    wishTotal = GetInt(wObj, "total");
                }

                return new DoubanVerifyResult
                {
                    Success = true,
                    DoubanId = id,
                    Nickname = nickname,
                    DoneTotal = doneTotal,
                    WishTotal = wishTotal,
                };
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new DoubanVerifyResult { Success = false, DoubanId = id, Error = ex.Message };
            }
        }

        public static async Task<DoubanCacheDocument> SyncAndLoadAsync(
            ExternalSignalsSettings settings,
            string cacheFilePath,
            IJsonSerializer jsonSerializer,
            ILogger logger,
            DateTime nowUtc,
            bool forceRefresh,
            CancellationToken cancellationToken)
        {
            if (settings == null || !settings.DoubanEnabled || settings.DoubanUsers == null || settings.DoubanUsers.Count == 0)
            {
                return null;
            }

            await SyncLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var doc = LoadCache(cacheFilePath, jsonSerializer);
                if (!forceRefresh && nowUtc < _circuitOpenUntilUtc)
                {
                    logger?.Debug("[DailyPicks] Douban circuit breaker open until {0:u}, using local cache.", _circuitOpenUntilUtc);
                    return doc;
                }

                var uniqueDoubanIds = new List<string>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var m in settings.DoubanUsers)
                {
                    if (m == null) continue;
                    var did = NormalizeDoubanId(m.DoubanId);
                    if (!string.IsNullOrEmpty(did) && seen.Add(did))
                    {
                        uniqueDoubanIds.Add(did);
                    }
                }

                if (uniqueDoubanIds.Count == 0) return doc;

                var dirty = false;
                var consecutiveErrors = 0;

                foreach (var did in uniqueDoubanIds)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!doc.Users.TryGetValue(did, out var ucache) || ucache == null)
                    {
                        ucache = new DoubanUserCache { DoubanId = did };
                        doc.Users[did] = ucache;
                    }

                    var needsSchemaUpgrade = ucache.CacheSchemaVersion < CurrentCacheSchemaVersion;
                    var lastSync = ParseIsoUtc(ucache.LastSyncUtc);
                    if (!forceRefresh &&
                        !needsSchemaUpgrade &&
                        ucache.FullDoneBackfill &&
                        ucache.FullWishBackfill &&
                        lastSync.HasValue &&
                        (nowUtc - lastSync.Value) < MinSyncInterval)
                    {
                        continue;
                    }

                    if (needsSchemaUpgrade)
                    {
                        ucache.FullDoneBackfill = false;
                        ucache.FullWishBackfill = false;
                    }

                    try
                    {
                        // Refresh nickname if missing
                        if (string.IsNullOrWhiteSpace(ucache.Nickname))
                        {
                            var (pStatus, pJson) = await GetJsonAsync(
                                $"https://m.douban.com/rexxar/api/v2/user/{Uri.EscapeDataString(did)}",
                                cancellationToken).ConfigureAwait(false);
                            if (IsRateLimited(pStatus))
                            {
                                TripCircuit(nowUtc, logger, $"HTTP {(int)pStatus}");
                                break;
                            }

                            if ((int)pStatus >= 200 && (int)pStatus < 300 && !string.IsNullOrWhiteSpace(pJson))
                            {
                                var pObj = LlmCurator.MiniJson.Parse(pJson) as Dictionary<string, object>;
                                var nick = GetStr(pObj, "name");
                                if (!string.IsNullOrWhiteSpace(nick)) ucache.Nickname = nick;
                            }
                        }

                        var doneOk = await SyncStatusListAsync(
                            did, "done", ucache.DoneItems, ucache.FullDoneBackfill, MaxInitialDonePages,
                            replaceWhenComplete: false, nowUtc, logger, cancellationToken).ConfigureAwait(false);
                        if (!doneOk.Ok)
                        {
                            if (doneOk.RateLimited) break;
                            consecutiveErrors++;
                            if (consecutiveErrors >= 2)
                            {
                                TripCircuit(nowUtc, logger, "consecutive fetch errors");
                                break;
                            }

                            continue;
                        }

                        // Mark backfill complete even if user exceeds MaxInitialDonePages cap (prevents infinite 30-page refetch loops!)
                        ucache.FullDoneBackfill = true;
                        dirty = true;

                        // Refresh wishlist (small, up to 6 pages): full replace when complete so removed wishes are pruned!
                        var wishOk = await SyncStatusListAsync(
                            did, "wish", ucache.WishItems, isIncremental: false, MaxInitialWishPages,
                            replaceWhenComplete: true, nowUtc, logger, cancellationToken).ConfigureAwait(false);
                        if (!wishOk.Ok)
                        {
                            if (wishOk.RateLimited) break;
                        }
                        else
                        {
                            ucache.FullWishBackfill = true;
                            ucache.CacheSchemaVersion = CurrentCacheSchemaVersion;
                            dirty = true;
                        }

                        ucache.LastSyncUtc = nowUtc.ToString("o", CultureInfo.InvariantCulture);
                        consecutiveErrors = 0;

                        // Persist after each completed user so initial backfill progress is never lost
                        SaveCache(cacheFilePath, doc, jsonSerializer);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        if (dirty) SaveCache(cacheFilePath, doc, jsonSerializer);
                        throw;
                    }
                    catch (Exception ex)
                    {
                        logger?.Warn("[DailyPicks] Douban sync failed for '{0}': {1}", did, ex.Message);
                        consecutiveErrors++;
                        if (consecutiveErrors >= 2)
                        {
                            TripCircuit(nowUtc, logger, ex.Message);
                            break;
                        }
                    }
                }

                if (dirty)
                {
                    SaveCache(cacheFilePath, doc, jsonSerializer);
                }

                return doc;
            }
            finally
            {
                SyncLock.Release();
            }
        }

        private static void TripCircuit(DateTime nowUtc, ILogger logger, string reason)
        {
            _circuitOpenUntilUtc = nowUtc.Add(CircuitBreakDuration);
            logger?.Warn("[DailyPicks] Douban circuit breaker tripped ({0}); falling back to cached data until {1:u}.", reason, _circuitOpenUntilUtc);
        }

        private static bool IsRateLimited(HttpStatusCode status)
        {
            var code = (int)status;
            return code == 403 || code == 429 || code == 418;
        }

        private static async Task<(bool Ok, bool RateLimited, bool ReachedEnd)> SyncStatusListAsync(
            string doubanId,
            string status,
            List<DoubanInterestItem> existingList,
            bool isIncremental,
            int maxInitialPages,
            bool replaceWhenComplete,
            DateTime nowUtc,
            ILogger logger,
            CancellationToken cancellationToken)
        {
            var existingBySid = new Dictionary<string, DoubanInterestItem>(StringComparer.OrdinalIgnoreCase);
            foreach (var it in existingList)
            {
                if (it != null && !string.IsNullOrEmpty(it.SubjectId))
                {
                    existingBySid[it.SubjectId] = it;
                }
            }

            var maxPages = isIncremental ? MaxIncrementalPages : maxInitialPages;
            var fetchedNew = new List<DoubanInterestItem>();
            var reachedEnd = false;
            var hitKnownStop = false;

            // Douban Rexxar API uses status=mark for wishlist ("想看"); passing status=wish returns ALL statuses mixed!
            var apiStatus = string.Equals(status, "wish", StringComparison.OrdinalIgnoreCase) ? "mark" : status;
            for (var page = 0; page < maxPages; page++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var start = page * PageSize;
                var url = $"https://m.douban.com/rexxar/api/v2/user/{Uri.EscapeDataString(doubanId)}/interests?type=movie&status={apiStatus}&count={PageSize}&start={start}";
                var (httpStatus, json) = await GetJsonAsync(url, cancellationToken).ConfigureAwait(false);
                if (IsRateLimited(httpStatus))
                {
                    TripCircuit(nowUtc, logger, $"HTTP {(int)httpStatus}");
                    return (false, true, false);
                }

                if ((int)httpStatus < 200 || (int)httpStatus >= 300 || string.IsNullOrWhiteSpace(json))
                {
                    return (false, false, false);
                }

                var root = LlmCurator.MiniJson.Parse(json) as Dictionary<string, object>;
                if (root == null) return (false, false, false);

                var total = GetInt(root, "total");
                var batch = root.TryGetValue("interests", out var arrObj) ? arrObj as List<object> : null;
                if (batch == null || batch.Count == 0)
                {
                    reachedEnd = true;
                    break;
                }

                foreach (var entryObj in batch)
                {
                    var item = ParseInterestEntry(entryObj as Dictionary<string, object>, status);
                    if (item == null || string.IsNullOrEmpty(item.SubjectId)) continue;

                    if (isIncremental &&
                        existingBySid.TryGetValue(item.SubjectId, out var prev) &&
                        string.Equals(prev.CreateTime, item.CreateTime, StringComparison.Ordinal) &&
                        prev.Rating == item.Rating &&
                        string.Equals(prev.Comment ?? string.Empty, item.Comment ?? string.Empty, StringComparison.Ordinal))
                    {
                        hitKnownStop = true;
                        break;
                    }

                    fetchedNew.Add(item);
                }

                // Douban Rexxar occasionally omits 1~2 hidden/deleted subjects from a 50-item page (e.g. returning 48~49 items)
                // even when total >> start + PageSize; only use batch.Count < PageSize as a fallback when total is absent.
                if (hitKnownStop || (total > 0 ? (start + PageSize >= total) : (batch.Count < PageSize)))
                {
                    reachedEnd = true;
                    break;
                }

                await Task.Delay(550, cancellationToken).ConfigureAwait(false);
            }

            // Merge fetched items (newest first, deduplicated by SubjectId)
            if (replaceWhenComplete && reachedEnd)
            {
                existingList.Clear();
                var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var it in fetchedNew)
                {
                    if (seenIds.Add(it.SubjectId)) existingList.Add(it);
                }
            }
            else if (fetchedNew.Count > 0)
            {
                var merged = new List<DoubanInterestItem>(fetchedNew.Count + existingList.Count);
                var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var it in fetchedNew)
                {
                    if (seenIds.Add(it.SubjectId)) merged.Add(it);
                }

                foreach (var it in existingList)
                {
                    if (it != null && !string.IsNullOrEmpty(it.SubjectId) && seenIds.Add(it.SubjectId))
                    {
                        merged.Add(it);
                    }
                }

                existingList.Clear();
                existingList.AddRange(merged);
            }

            return (true, false, reachedEnd);
        }

        internal static DoubanInterestItem ParseInterestEntry(Dictionary<string, object> raw, string status)
        {
            if (raw == null) return null;
            var rawStatus = GetStr(raw, "status").ToLowerInvariant();
            if (!string.IsNullOrEmpty(rawStatus))
            {
                var expectedRaw = string.Equals(status, "wish", StringComparison.OrdinalIgnoreCase) ? "mark" : status.ToLowerInvariant();
                if (!string.Equals(rawStatus, expectedRaw, StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }
            }

            var subj = raw.TryGetValue("subject", out var so) ? so as Dictionary<string, object> : null;
            if (subj == null) return null;

            var sid = GetStr(subj, "id");
            var title = GetStr(subj, "title");
            if (string.IsNullOrEmpty(sid) || string.IsNullOrEmpty(title)) return null;

            var stype = GetStr(subj, "type").ToLowerInvariant();
            if (stype != "movie" && stype != "tv") stype = "movie";

            var cardSub = GetStr(subj, "card_subtitle");
            var year = GetStr(subj, "year");
            if (string.IsNullOrEmpty(year) && !string.IsNullOrEmpty(cardSub))
            {
                var ym = YearPrefixRe.Match(cardSub);
                if (ym.Success) year = ym.Groups[1].Value;
            }

            var ratingVal = 0;
            if (raw.TryGetValue("rating", out var rObj) && rObj is Dictionary<string, object> rDict)
            {
                ratingVal = GetInt(rDict, "value");
                if (ratingVal < 0 || ratingVal > 5) ratingVal = 0;
            }

            var publicRating = 0.0;
            if (subj.TryGetValue("rating", out var srObj) && srObj is Dictionary<string, object> srDict)
            {
                publicRating = GetDouble(srDict, "value");
                if (publicRating < 0 || publicRating > 10.0) publicRating = 0.0;
            }

            var comment = SanitizeShortText(GetStr(raw, "comment"), 100);
            var userTags = new List<string>();
            if (raw.TryGetValue("tags", out var tObj) && tObj is List<object> tList)
            {
                foreach (var t in tList)
                {
                    var ts = SanitizeShortText(t?.ToString(), 20);
                    if (!string.IsNullOrEmpty(ts) && !userTags.Contains(ts))
                    {
                        userTags.Add(ts);
                        if (userTags.Count >= 6) break;
                    }
                }
            }

            var genres = new List<string>();
            if (subj.TryGetValue("genres", out var gObj) && gObj is List<object> gList)
            {
                foreach (var g in gList)
                {
                    var gs = g?.ToString()?.Trim();
                    if (!string.IsNullOrEmpty(gs) && !genres.Contains(gs)) genres.Add(gs);
                }
            }

            var region = string.Empty;
            if (!string.IsNullOrEmpty(cardSub))
            {
                // card_subtitle format: "2026 / 中国大陆 / 动作 动画 奇幻 / 导演 / 演员"
                var parts = cardSub.Split('/');
                if (parts.Length >= 2)
                {
                    var locs = parts[1].Trim().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    region = CalendarContext.NormalizeRegion(locs);
                }

                if (genres.Count == 0 && parts.Length >= 3)
                {
                    foreach (var tok in parts[2].Trim().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (!string.IsNullOrEmpty(tok) && !genres.Contains(tok)) genres.Add(tok);
                    }
                }
            }

            var directors = ExtractNameList(subj, "directors", 2);
            var actors = ExtractNameList(subj, "actors", 3);

            return new DoubanInterestItem
            {
                SubjectId = sid,
                Title = title,
                Year = year,
                Type = stype,
                Status = status,
                Rating = ratingVal,
                PublicRating = publicRating,
                CreateTime = GetStr(raw, "create_time"),
                Comment = comment,
                Tags = userTags,
                Genres = genres,
                Directors = directors,
                Actors = actors,
                Region = region,
            };
        }

        /// <summary>
        /// Strictly match a user's Douban interest items against local library CandidateItems
        /// (exact normalized title + matching media type + ±1y tolerance for movies; season-aware for series;
        /// rejects ambiguous multi-candidates and cross-type collisions).
        /// </summary>
        public static (List<DoubanMatchedRecord> Matched, ExternalUserProfileData OffLibraryProfile) MatchAndBuildProfile(
            DoubanUserCache userCache,
            IReadOnlyList<CandidateItem> libraryItems)
        {
            var matched = new List<DoubanMatchedRecord>();
            var extProfile = new ExternalUserProfileData();
            if (userCache == null) return (matched, extProfile);

            var movieByTitle = new Dictionary<string, List<CandidateItem>>(StringComparer.OrdinalIgnoreCase);
            var seriesByTitle = new Dictionary<string, List<CandidateItem>>(StringComparer.OrdinalIgnoreCase);

            if (libraryItems != null)
            {
                foreach (var c in libraryItems)
                {
                    if (c == null || c.InternalId <= 0) continue;
                    var isSeries = string.Equals(c.MediaType, "Series", StringComparison.OrdinalIgnoreCase);
                    var dict = isSeries ? seriesByTitle : movieByTitle;
                    var nt = NormalizeTitle(c.Name);
                    if (!string.IsNullOrEmpty(nt)) AddCandidateToMap(dict, nt, c);
                    if (isSeries)
                    {
                        var (bt, _) = ParseSeasonFromTitle(c.Name);
                        var nbt = NormalizeTitle(bt);
                        if (!string.IsNullOrEmpty(nbt) && !string.Equals(nbt, nt, StringComparison.OrdinalIgnoreCase))
                        {
                            AddCandidateToMap(dict, nbt, c);
                        }
                    }
                }
            }

            var doneSubjectIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var doneTitleTypeKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var offLibWishCount = 0;

            void ProcessList(List<DoubanInterestItem> list)
            {
                if (list == null || list.Count == 0) return;
                foreach (var it in list)
                {
                    if (it == null || string.IsNullOrWhiteSpace(it.Title)) continue;

                    var isDone = string.Equals(it.Status, "done", StringComparison.OrdinalIgnoreCase);
                    var isWish = string.Equals(it.Status, "wish", StringComparison.OrdinalIgnoreCase);
                    var isTv = string.Equals(it.Type, "tv", StringComparison.OrdinalIgnoreCase);
                    var (baseTitle, expSeason) = ParseSeasonFromTitle(it.Title);
                    var exactTitle = NormalizeTitle(it.Title);
                    var exactKey = !string.IsNullOrEmpty(exactTitle)
                        ? ((isTv ? "tv:" : "movie:") + exactTitle + ":" + (it.Year ?? string.Empty).Trim())
                        : string.Empty;

                    if (isDone)
                    {
                        if (!string.IsNullOrWhiteSpace(it.SubjectId)) doneSubjectIds.Add(it.SubjectId);
                        if (!string.IsNullOrEmpty(exactKey)) doneTitleTypeKeys.Add(exactKey);
                    }
                    else if (isWish)
                    {
                        // Guard against stale wish cache overlapping the exact same subject (preserves unwatched TV sequel seasons!)
                        var hasSid = !string.IsNullOrWhiteSpace(it.SubjectId);
                        if ((hasSid && doneSubjectIds.Contains(it.SubjectId)) ||
                            (!hasSid && !string.IsNullOrEmpty(exactKey) && doneTitleTypeKeys.Contains(exactKey)))
                        {
                            continue;
                        }
                    }

                    int? dYear = int.TryParse(it.Year, NumberStyles.Integer, CultureInfo.InvariantCulture, out var dy) ? (int?)dy : null;

                    CandidateItem hit = null;
                    if (!isTv)
                    {
                        var nt = NormalizeTitle(it.Title);
                        if (movieByTitle.TryGetValue(nt, out var cands))
                        {
                            var valid = cands.Where(o => dYear.HasValue && o.ProductionYear.HasValue && Math.Abs(dYear.Value - o.ProductionYear.Value) <= 1).ToList();
                            if (valid.Count == 1) hit = valid[0];
                        }
                    }
                    else
                    {
                        var cands = new List<CandidateItem>();
                        var seenIds = new HashSet<long>();
                        foreach (var tryKey in new[] { NormalizeTitle(it.Title), NormalizeTitle(baseTitle) })
                        {
                            if (!string.IsNullOrEmpty(tryKey) && seriesByTitle.TryGetValue(tryKey, out var listC))
                            {
                                foreach (var o in listC)
                                {
                                    if (seenIds.Add(o.InternalId)) cands.Add(o);
                                }
                            }
                        }

                        var valid = cands.Where(o =>
                        {
                            if (!o.ProductionYear.HasValue || !dYear.HasValue) return false;
                            if (expSeason.HasValue) return dYear.Value >= o.ProductionYear.Value - 1;
                            return Math.Abs(dYear.Value - o.ProductionYear.Value) <= 1;
                        }).ToList();

                        if (valid.Count == 1) hit = valid[0];
                    }

                    if (hit != null)
                    {
                        matched.Add(new DoubanMatchedRecord
                        {
                            CandidateInternalId = hit.InternalId,
                            CandidateMediaType = hit.MediaType,
                            TargetSeasonNumber = isTv ? (expSeason ?? 1) : (int?)null,
                            Interest = it,
                        });
                    }
                    else if (isDone)
                    {
                        // Out-of-library Douban watched item -> enrich user's off-library feature profile!
                        AccumulateOffLibraryItem(extProfile, it, countSample: true);
                    }
                    else if (isWish && offLibWishCount < 40)
                    {
                        // Cap off-library wish feature accumulation to 40 newest wishes & damp sample count so hoarded wishlists never drown out watched history
                        offLibWishCount++;
                        AccumulateOffLibraryItem(extProfile, it, countSample: (offLibWishCount % 4 == 1 && offLibWishCount <= 40));
                    }

                    // Collect high-signal 5★/4★ favorites, 1–2★ dislikes, and wishlist cravings (in-library & off-library) for LLM taste context & tools
                    if (isDone || isWish)
                    {
                        RecordTasteSample(extProfile, it, isInLibrary: hit != null);
                    }
                }
            }

            ProcessList(userCache.DoneItems);
            ProcessList(userCache.WishItems);
            ProcessList(userCache.DoingItems);

            FinalizeTasteSamples(extProfile);

            return (matched, extProfile);
        }

        private static void RecordTasteSample(ExternalUserProfileData profile, DoubanInterestItem it, bool isInLibrary)
        {
            if (profile == null || it == null || string.IsNullOrWhiteSpace(it.Title)) return;
            var isWish = string.Equals(it.Status, "wish", StringComparison.OrdinalIgnoreCase);
            if (!isWish && it.Rating != 5 && it.Rating != 4 && it.Rating != 1 && it.Rating != 2) return;

            var sample = new ExternalTasteSample
            {
                Title = SanitizeShortText(it.Title, 48),
                Year = it.Year ?? string.Empty,
                MediaType = string.Equals(it.Type, "tv", StringComparison.OrdinalIgnoreCase) ? "Series" : "Movie",
                Rating = isWish ? 0 : it.Rating,
                PublicRating = it.PublicRating,
                Comment = SanitizeShortText(it.Comment, 80),
                Tags = it.Tags != null ? it.Tags.Where(x => !string.IsNullOrWhiteSpace(x)).Take(4).ToList() : new List<string>(),
                Genres = it.Genres != null ? it.Genres.Where(x => !string.IsNullOrWhiteSpace(x)).Take(3).ToList() : new List<string>(),
                IsInLibrary = isInLibrary,
            };

            if (isWish)
            {
                if (profile.WishExamples.Count < 40) profile.WishExamples.Add(sample);
            }
            else if (it.Rating >= 4)
            {
                // Do not prematurely truncate before FinalizeTasteSamples prioritizes 5★ ahead of 4★
                profile.LovedExamples.Add(sample);
            }
            else
            {
                // Do not prematurely truncate before FinalizeTasteSamples prioritizes 1★ ahead of 2★
                profile.DislikedExamples.Add(sample);
            }
        }

        private static string SampleDedupKey(ExternalTasteSample s)
        {
            var nt = NormalizeTitle(s?.Title);
            return !string.IsNullOrEmpty(nt) ? nt : (s?.Title ?? string.Empty).Trim();
        }

        private static void FinalizeTasteSamples(ExternalUserProfileData profile)
        {
            if (profile == null) return;
            if (profile.LovedExamples.Count > 0)
            {
                // DoneItems is newest-first; prioritize 5★ (especially with comments) before 4★, deduplicated by title
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                profile.LovedExamples = profile.LovedExamples
                    .OrderByDescending(s => s.Rating)
                    .ThenByDescending(s => !string.IsNullOrEmpty(s.Comment) ? 1 : 0)
                    .Where(s => seen.Add(SampleDedupKey(s)))
                    .Take(20)
                    .ToList();
            }

            if (profile.DislikedExamples.Count > 0)
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                profile.DislikedExamples = profile.DislikedExamples
                    .OrderBy(s => s.Rating) // 1★ before 2★
                    .ThenByDescending(s => !string.IsNullOrEmpty(s.Comment) ? 1 : 0)
                    .Where(s => seen.Add(SampleDedupKey(s)))
                    .Take(12)
                    .ToList();
            }

            if (profile.WishExamples.Count > 0)
            {
                // WishItems is newest-first (most recent cravings first)
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                profile.WishExamples = profile.WishExamples
                    .Where(s => seen.Add(SampleDedupKey(s)))
                    .Take(16)
                    .ToList();
            }
        }

        internal static string SanitizeShortText(string raw, int maxLen)
        {
            if (string.IsNullOrWhiteSpace(raw) || maxLen <= 0) return string.Empty;
            var sb = new StringBuilder(Math.Min(raw.Length, maxLen + 8));
            var lastSpace = false;
            for (var i = 0; i < raw.Length; i++)
            {
                var ch = raw[i];
                if (char.IsHighSurrogate(ch))
                {
                    if (i + 1 < raw.Length && char.IsLowSurrogate(raw[i + 1]))
                    {
                        if (sb.Length + 2 > maxLen + 1) break;
                        sb.Append(ch);
                        sb.Append(raw[i + 1]);
                        i++;
                        lastSpace = false;
                    }

                    continue;
                }

                if (char.IsLowSurrogate(ch)) continue;
                var cat = CharUnicodeInfo.GetUnicodeCategory(ch);
                if (char.IsControl(ch) || cat == UnicodeCategory.Format || ch == '\r' || ch == '\n' || ch == '\t')
                {
                    if (!lastSpace && sb.Length > 0)
                    {
                        sb.Append(' ');
                        lastSpace = true;
                    }

                    continue;
                }

                if (char.IsWhiteSpace(ch))
                {
                    if (!lastSpace && sb.Length > 0)
                    {
                        sb.Append(' ');
                        lastSpace = true;
                    }

                    continue;
                }

                sb.Append(ch);
                lastSpace = false;
                if (sb.Length >= maxLen + 1) break;
            }

            var clean = sb.ToString().Trim();
            if (clean.Length > maxLen)
            {
                if (maxLen == 1) return clean.Substring(0, 1);
                var cut = maxLen - 1;
                if (cut > 0 && char.IsHighSurrogate(clean[cut - 1])) cut--;
                clean = (cut > 0 ? clean.Substring(0, cut).TrimEnd() : string.Empty) + "…";
            }

            return clean;
        }

        private static void AccumulateOffLibraryItem(ExternalUserProfileData profile, DoubanInterestItem it, bool countSample = true)
        {
            // Done: 5★ -> +1.8, 4★ -> +1.1, unrated/3★ -> +0.35; 2★ -> -0.75, 1★ -> -1.3
            // Wish: +0.40 (moderate active appetite signal, capped at 40 newest off-library wishes)
            double weight;
            bool isNegative = false;
            if (string.Equals(it.Status, "wish", StringComparison.OrdinalIgnoreCase))
            {
                weight = 0.40;
            }
            else
            {
                switch (it.Rating)
                {
                    case 5: weight = 1.8; break;
                    case 4: weight = 1.1; break;
                    case 2: weight = 0.75; isNegative = true; break;
                    case 1: weight = 1.3; isNegative = true; break;
                    default: weight = 0.35; break;
                }
            }

            var target = isNegative ? profile.NegativeFeatures : profile.PositiveFeatures;
            if (countSample)
            {
                if (isNegative) profile.NegativeSampleCount++;
                else profile.PositiveSampleCount++;
            }

            if (it.Genres != null)
            {
                foreach (var g in it.Genres)
                {
                    if (!string.IsNullOrWhiteSpace(g)) AddFeature(target, "g:" + g.Trim(), weight * 0.9);
                }
            }

            if (it.Directors != null)
            {
                foreach (var d in it.Directors.Take(2))
                {
                    if (!string.IsNullOrWhiteSpace(d)) AddFeature(target, "p:" + d.Trim(), weight * 1.25);
                }
            }

            if (it.Actors != null)
            {
                foreach (var a in it.Actors.Take(2))
                {
                    if (!string.IsNullOrWhiteSpace(a)) AddFeature(target, "p:" + a.Trim(), weight * 0.75);
                }
            }

            if (!string.IsNullOrWhiteSpace(it.Region))
            {
                AddFeature(target, "r:" + it.Region.Trim(), weight * 0.65);
            }

            if (int.TryParse(it.Year, NumberStyles.Integer, CultureInfo.InvariantCulture, out var yr) && yr >= 1920)
            {
                var dec = (yr / 10) * 10;
                AddFeature(target, "d:" + dec.ToString(CultureInfo.InvariantCulture), weight * 0.4);
            }
        }

        private static void AddFeature(Dictionary<string, double> dict, string key, double delta)
        {
            dict[key] = dict.TryGetValue(key, out var cur) ? cur + delta : delta;
        }

        private static void AddCandidateToMap(Dictionary<string, List<CandidateItem>> map, string key, CandidateItem c)
        {
            if (!map.TryGetValue(key, out var list))
            {
                list = new List<CandidateItem>();
                map[key] = list;
            }

            if (!list.Any(x => x.InternalId == c.InternalId))
            {
                list.Add(c);
            }
        }

        private static DoubanCacheDocument LoadCache(string path, IJsonSerializer serializer)
        {
            if (string.IsNullOrWhiteSpace(path) || serializer == null)
            {
                return new DoubanCacheDocument();
            }

            foreach (var candidatePath in new[] { path, path + ".bak" })
            {
                if (!File.Exists(candidatePath)) continue;
                try
                {
                    var text = File.ReadAllText(candidatePath, Encoding.UTF8);
                    if (string.IsNullOrWhiteSpace(text)) continue;
                    var parsed = serializer.DeserializeFromString<DoubanCacheDocument>(text);
                    if (parsed?.Users == null) continue;

                    var normalized = new DoubanCacheDocument();
                    foreach (var kv in parsed.Users)
                    {
                        if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value != null)
                        {
                            kv.Value.DoneItems = kv.Value.DoneItems ?? new List<DoubanInterestItem>();
                            kv.Value.WishItems = kv.Value.WishItems ?? new List<DoubanInterestItem>();
                            kv.Value.DoingItems = kv.Value.DoingItems ?? new List<DoubanInterestItem>();
                            normalized.Users[kv.Key] = kv.Value;
                        }
                    }

                    return normalized;
                }
                catch
                {
                    // Try backup file next
                }
            }

            return new DoubanCacheDocument();
        }

        private static void SaveCache(string path, DoubanCacheDocument doc, IJsonSerializer serializer)
        {
            if (string.IsNullOrWhiteSpace(path) || doc == null || serializer == null) return;
            var tmp = path + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp";
            try
            {
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                var json = serializer.SerializeToString(doc);
                var bytes = Encoding.UTF8.GetBytes(json);
                using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096))
                {
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush(flushToDisk: true);
                }

                if (File.Exists(path))
                {
                    File.Replace(tmp, path, path + ".bak", ignoreMetadataErrors: true);
                }
                else
                {
                    File.Move(tmp, path);
                }
            }
            catch
            {
                try
                {
                    if (File.Exists(tmp)) File.Delete(tmp);
                }
                catch
                {
                    // Ignore cleanup error
                }
            }
        }

        private static async Task<(HttpStatusCode Status, string Body)> GetJsonAsync(string url, CancellationToken cancellationToken)
        {
            using (var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
            {
                if ((int)resp.StatusCode < 200 || (int)resp.StatusCode >= 300)
                {
                    return (resp.StatusCode, string.Empty);
                }

                using (var stream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                using (var ms = new MemoryStream())
                {
                    var buf = new byte[8192];
                    int read;
                    while ((read = await stream.ReadAsync(buf, 0, buf.Length, cancellationToken).ConfigureAwait(false)) > 0)
                    {
                        if (ms.Length + read > MaxResponseBytes) break;
                        ms.Write(buf, 0, read);
                    }

                    return (resp.StatusCode, Encoding.UTF8.GetString(ms.ToArray()));
                }
            }
        }

        private static string GetStr(Dictionary<string, object> dict, string key)
        {
            if (dict == null || !dict.TryGetValue(key, out var v) || v == null) return string.Empty;
            return Convert.ToString(v, CultureInfo.InvariantCulture)?.Trim() ?? string.Empty;
        }

        private static int GetInt(Dictionary<string, object> dict, string key)
        {
            if (dict == null || !dict.TryGetValue(key, out var v) || v == null) return 0;
            if (v is long l) return (int)l;
            if (v is int i) return i;
            if (v is double d) return (int)Math.Round(d);
            return int.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
        }

        private static double GetDouble(Dictionary<string, object> dict, string key)
        {
            if (dict == null || !dict.TryGetValue(key, out var v) || v == null) return 0.0;
            double result;
            if (v is double d) result = d;
            else if (v is float f) result = f;
            else if (v is long l) result = l;
            else if (v is int i) result = i;
            else if (!double.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out result)) return 0.0;
            return (double.IsNaN(result) || double.IsInfinity(result)) ? 0.0 : result;
        }

        private static List<string> ExtractNameList(Dictionary<string, object> dict, string key, int max)
        {
            var list = new List<string>();
            if (dict == null || !dict.TryGetValue(key, out var v) || !(v is List<object> arr)) return list;
            foreach (var elem in arr)
            {
                string name = null;
                if (elem is Dictionary<string, object> obj) name = GetStr(obj, "name");
                else if (elem is string s) name = s.Trim();
                if (!string.IsNullOrEmpty(name) && !list.Contains(name))
                {
                    list.Add(name);
                    if (list.Count >= max) break;
                }
            }

            return list;
        }

        private static DateTime? ParseIsoUtc(string iso)
        {
            if (string.IsNullOrWhiteSpace(iso)) return null;
            if (DateTime.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dt))
            {
                return dt;
            }

            return null;
        }
    }
}
