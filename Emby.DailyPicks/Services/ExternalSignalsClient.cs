using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using Emby.DailyPicks.Configuration;
using Emby.DailyPicks.Engine;

namespace Emby.DailyPicks.Services
{
    public class ExternalSignalsTestResult
    {
        public bool WeatherConfigured { get; set; }
        public bool WeatherSuccess { get; set; }
        public string WeatherSummary { get; set; } = string.Empty;
        public string WeatherError { get; set; } = string.Empty;

        public bool TmdbConfigured { get; set; }
        public bool TmdbSuccess { get; set; }
        public int TmdbTrendingCount { get; set; }
        public int TmdbTheatricalCount { get; set; }
        public string TmdbError { get; set; } = string.Empty;

        public bool WatchlistConfigured { get; set; }
        public bool WatchlistSuccess { get; set; }
        public int WatchlistItemCount { get; set; }
        public string WatchlistError { get; set; } = string.Empty;
    }

    /// <summary>
    /// Optional, daily-cached external ambient signals:
    /// - Local live weather mood via Open-Meteo (free, no API key required)
    /// - Global weekly trending Movies &amp; TV via TMDB API (optional API key)
    /// - Theatrical now_playing &amp; upcoming movies via TMDB API (links prequels in local library)
    /// - External Watchlist RSS (Letterboxd / Douban public RSS via built-in XDocument)
    /// Always enforces short timeouts, failure backoff, secret scrubbing, and 100% graceful offline fallback.
    /// </summary>
    public static class ExternalSignalsClient
    {
        private const int MaxResponseBytes = 2 * 1024 * 1024;
        private static readonly TimeSpan FailureBackoff = TimeSpan.FromMinutes(15);

        private static readonly HttpClient Http = new HttpClient(
            new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(8),
        };

        private static readonly HashSet<string> AsciiStemStopwords = new HashSet<string>(
            new[] { "the", "a", "an", "and", "of", "in", "on", "to", "for", "my", "our", "new", "big", "red", "one", "two", "man", "men", "war", "day", "night", "love", "life", "dark", "dead", "last", "star", "city", "king", "girl", "boy" },
            StringComparer.OrdinalIgnoreCase);

        private static readonly Regex FranchiseSuffixRe = new Regex(
            @"(?:\s*[\(（]系列[\)）]|\s*(?:系列|合集|三部曲)|\s+(?:collection|trilogy|saga|series|anthology))$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly object CacheLock = new object();
        private static string _weatherCacheKey = string.Empty;
        private static WeatherContextInfo _weatherCache;
        private static DateTime _weatherFailUntilUtc = DateTime.MinValue;

        private static string _tmdbCacheKey = string.Empty;
        private static HashSet<string> _tmdbCache;
        private static DateTime _tmdbFailUntilUtc = DateTime.MinValue;

        private static string _theatricalCacheKey = string.Empty;
        private static TheatricalContextInfo _theatricalCache;
        private static DateTime _theatricalFailUntilUtc = DateTime.MinValue;

        private static string _watchlistCacheKey = string.Empty;
        private static WatchlistContextInfo _watchlistCache;
        private static DateTime _watchlistFailUntilUtc = DateTime.MinValue;

        private static readonly Regex YearSuffixRe =
            new Regex(@"\s*[,(\（\[]?\s*(?:19|20)\d{2}\s*[)\）\]]?\s*$", RegexOptions.Compiled);
        private static readonly Regex TrailingRatingRe =
            new Regex(@"\s*-\s*[★☆½]+.*$", RegexOptions.Compiled);
        private static readonly Regex DoubanPrefixRe =
            new Regex(@"^(?:想看|看过|在看)\s*", RegexOptions.Compiled);

        static ExternalSignalsClient()
        {
            var ver = typeof(ExternalSignalsClient).Assembly.GetName().Version?.ToString(2) ?? "6.0";
            Http.DefaultRequestHeaders.UserAgent.ParseAdd($"Emby.DailyPicks/{ver}");
        }

        public static async Task<ExternalContextInfo> FetchDailyContextAsync(
            ExternalSignalsSettings settings,
            DateTime todayLocal,
            CancellationToken cancellationToken)
        {
            var ctx = new ExternalContextInfo();
            if (settings == null)
            {
                return ctx;
            }

            var dateKey = todayLocal.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            if (settings.WeatherEnabled &&
                TryParseCoordinate(settings.WeatherLatitude, -90, 90, out var lat) &&
                TryParseCoordinate(settings.WeatherLongitude, -180, 180, out var lon))
            {
                var (weather, _) = await FetchWeatherAsync(
                    lat,
                    lon,
                    settings.WeatherLocationName,
                    dateKey,
                    bypassCache: false,
                    writeCache: true,
                    cancellationToken).ConfigureAwait(false);
                ctx.Weather = weather;
            }

            if (!string.IsNullOrWhiteSpace(settings.TmdbApiKey))
            {
                var trimmedKey = settings.TmdbApiKey.Trim();
                var (ids, _) = await FetchTmdbTrendingAsync(
                    trimmedKey,
                    dateKey,
                    bypassCache: false,
                    writeCache: true,
                    cancellationToken).ConfigureAwait(false);
                if (ids != null && ids.Count > 0)
                {
                    ctx.TmdbTrendingKeys = ids;
                }

                if (settings.EnableTheatricalLinks)
                {
                    var (theatrical, _) = await FetchTmdbTheatricalAsync(
                        trimmedKey,
                        dateKey,
                        bypassCache: false,
                        writeCache: true,
                        cancellationToken).ConfigureAwait(false);
                    ctx.Theatrical = theatrical;
                }
            }

            if (!string.IsNullOrWhiteSpace(settings.WatchlistRssUrls))
            {
                var (watchlist, _) = await FetchWatchlistRssAsync(
                    settings.WatchlistRssUrls,
                    dateKey,
                    bypassCache: false,
                    writeCache: true,
                    cancellationToken).ConfigureAwait(false);
                ctx.Watchlist = watchlist;
            }

            return ctx;
        }

        public static async Task<ExternalSignalsTestResult> TestAsync(
            ExternalSignalsSettings settings,
            CancellationToken cancellationToken)
        {
            var result = new ExternalSignalsTestResult();
            if (settings == null)
            {
                return result;
            }

            var dateKey = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            if (settings.WeatherEnabled ||
                (!string.IsNullOrWhiteSpace(settings.WeatherLatitude) && !string.IsNullOrWhiteSpace(settings.WeatherLongitude)))
            {
                result.WeatherConfigured = true;
                if (TryParseCoordinate(settings.WeatherLatitude, -90, 90, out var lat) &&
                    TryParseCoordinate(settings.WeatherLongitude, -180, 180, out var lon))
                {
                    var (weather, err) = await FetchWeatherAsync(
                        lat,
                        lon,
                        settings.WeatherLocationName,
                        dateKey,
                        bypassCache: true,
                        writeCache: false,
                        cancellationToken).ConfigureAwait(false);
                    if (weather != null)
                    {
                        result.WeatherSuccess = true;
                        result.WeatherSummary = $"{weather.LocationLabel}：{weather.ConditionLabel}（{weather.CategoryLabel}）";
                    }
                    else
                    {
                        result.WeatherError = err ?? "无法获取天气数据";
                    }
                }
                else
                {
                    result.WeatherError = "经纬度格式无效（示例：纬度 31.23，经度 121.47）";
                }
            }

            if (!string.IsNullOrWhiteSpace(settings.TmdbApiKey))
            {
                result.TmdbConfigured = true;
                var trimmedKey = settings.TmdbApiKey.Trim();
                var (ids, err) = await FetchTmdbTrendingAsync(
                    trimmedKey,
                    dateKey,
                    bypassCache: true,
                    writeCache: false,
                    cancellationToken).ConfigureAwait(false);
                if (ids != null && ids.Count > 0)
                {
                    result.TmdbSuccess = true;
                    result.TmdbTrendingCount = ids.Count;
                    if (settings.EnableTheatricalLinks)
                    {
                        var (th, _) = await FetchTmdbTheatricalAsync(trimmedKey, dateKey, bypassCache: true, writeCache: false, cancellationToken).ConfigureAwait(false);
                        result.TmdbTheatricalCount = th?.NormalizedTitles?.Count ?? 0;
                    }
                }
                else
                {
                    result.TmdbError = err ?? "未获取到 TMDB 热播榜单";
                }
            }

            if (!string.IsNullOrWhiteSpace(settings.WatchlistRssUrls))
            {
                result.WatchlistConfigured = true;
                var (wl, err) = await FetchWatchlistRssAsync(
                    settings.WatchlistRssUrls,
                    dateKey,
                    bypassCache: true,
                    writeCache: false,
                    cancellationToken).ConfigureAwait(false);
                if (wl != null && (wl.TmdbKeys.Count > 0 || wl.NormalizedTitles.Count > 0))
                {
                    result.WatchlistSuccess = true;
                    result.WatchlistItemCount = Math.Max(wl.TmdbKeys.Count, wl.NormalizedTitles.Count);
                }
                else
                {
                    result.WatchlistError = err ?? "未解析到有效的想看清单条目";
                }
            }

            return result;
        }

        private static async Task<(WeatherContextInfo Info, string Error)> FetchWeatherAsync(
            double lat,
            double lon,
            string locationName,
            string dateKey,
            bool bypassCache,
            bool writeCache,
            CancellationToken cancellationToken)
        {
            var loc = string.IsNullOrWhiteSpace(locationName) ? "本地" : locationName.Trim();
            var cacheKey = $"{dateKey}|{lat:0.###}|{lon:0.###}|{loc}";

            if (!bypassCache)
            {
                lock (CacheLock)
                {
                    if (string.Equals(_weatherCacheKey, cacheKey, StringComparison.Ordinal) && _weatherCache != null)
                    {
                        return (_weatherCache, null);
                    }

                    if (DateTime.UtcNow < _weatherFailUntilUtc)
                    {
                        return (null, "天气接口冷却中");
                    }
                }
            }

            try
            {
                var url = string.Format(
                    CultureInfo.InvariantCulture,
                    "https://api.open-meteo.com/v1/forecast?latitude={0:0.####}&longitude={1:0.####}&current=weather_code,temperature_2m&timezone=auto",
                    lat,
                    lon);

                using (var req = new HttpRequestMessage(HttpMethod.Get, url))
                {
                    req.Headers.ConnectionClose = true;
                    using (var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
                    {
                        if (!resp.IsSuccessStatusCode)
                        {
                            if (writeCache) lock (CacheLock) _weatherFailUntilUtc = DateTime.UtcNow.Add(FailureBackoff);
                            return (null, $"HTTP {(int)resp.StatusCode}");
                        }

                        var body = await LlmClient.ReadBoundedStringAsync(resp.Content, MaxResponseBytes, cancellationToken).ConfigureAwait(false);
                        var info = ParseOpenMeteoWeather(body, loc);
                        if (info != null)
                        {
                            if (writeCache)
                            {
                                lock (CacheLock)
                                {
                                    _weatherCacheKey = cacheKey;
                                    _weatherCache = info;
                                    _weatherFailUntilUtc = DateTime.MinValue;
                                }
                            }

                            return (info, null);
                        }

                        return (null, "天气 JSON 解析失败");
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (writeCache) lock (CacheLock) _weatherFailUntilUtc = DateTime.UtcNow.Add(FailureBackoff);
                return (null, LlmClient.SanitizeError(ex.Message));
            }
        }

        public static WeatherContextInfo ParseOpenMeteoWeather(string json, string locationLabel)
        {
            var root = LlmCurator.MiniJson.Parse(json) as Dictionary<string, object>;
            if (root == null || !root.TryGetValue("current", out var curObj) || !(curObj is Dictionary<string, object> cur))
            {
                return null;
            }

            var code = 0;
            if (cur.TryGetValue("weather_code", out var wcObj) && wcObj != null)
            {
                int.TryParse(Convert.ToString(wcObj, CultureInfo.InvariantCulture), NumberStyles.Any, CultureInfo.InvariantCulture, out code);
            }

            double? tempC = null;
            if (cur.TryGetValue("temperature_2m", out var tObj) && tObj != null &&
                double.TryParse(Convert.ToString(tObj, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedT))
            {
                tempC = parsedT;
            }

            return BuildWeatherContext(code, tempC, locationLabel);
        }

        public static WeatherContextInfo BuildWeatherContext(int wmoCode, double? tempC, string locationLabel)
        {
            var loc = string.IsNullOrWhiteSpace(locationLabel) ? "本地" : locationLabel.Trim();
            var tempSuffix = tempC.HasValue ? $" {Math.Round(tempC.Value):0}°C" : string.Empty;

            if ((wmoCode >= 51 && wmoCode <= 67) || (wmoCode >= 80 && wmoCode <= 82) || wmoCode >= 95)
            {
                var desc = wmoCode >= 95 ? "雷雨" : ((wmoCode >= 63 && wmoCode <= 67) || wmoCode >= 81 ? "中大雨" : "小雨/阵雨");
                return new WeatherContextInfo
                {
                    LocationLabel = loc,
                    ConditionLabel = desc + tempSuffix,
                    CategoryLabel = "雨天氛围",
                    MoodHint = $"{loc}今日{desc}{tempSuffix}，雨声与微凉感非常适合悬疑、犯罪、黑色电影或细腻文艺片",
                    MoodKeywords = new HashSet<string>(
                        new[] { "悬疑", "犯罪", "文艺", "惊悚", "Mystery", "Crime", "Thriller", "Film-Noir" },
                        StringComparer.OrdinalIgnoreCase),
                };
            }

            if ((wmoCode >= 71 && wmoCode <= 77) || wmoCode == 85 || wmoCode == 86 || (tempC.HasValue && tempC.Value <= 4.0))
            {
                var desc = (wmoCode >= 71 && wmoCode <= 77) || wmoCode == 85 || wmoCode == 86 ? "降雪" : "严寒";
                return new WeatherContextInfo
                {
                    LocationLabel = loc,
                    ConditionLabel = desc + tempSuffix,
                    CategoryLabel = "冬寒/雪夜氛围",
                    MoodHint = $"{loc}今日{desc}{tempSuffix}，适合窝在室内看温暖治愈、家庭奇幻或壁炉推理长片",
                    MoodKeywords = new HashSet<string>(
                        new[] { "家庭", "奇幻", "温暖", "悬疑", "动画", "Family", "Fantasy", "Mystery", "Animation" },
                        StringComparer.OrdinalIgnoreCase),
                };
            }

            if (wmoCode == 45 || wmoCode == 48)
            {
                return new WeatherContextInfo
                {
                    LocationLabel = loc,
                    ConditionLabel = "大雾" + tempSuffix,
                    CategoryLabel = "迷雾氛围",
                    MoodHint = $"{loc}今日有雾{tempSuffix}，自带迷雾与疏离感，契合悬疑推理、科幻与意识流佳作",
                    MoodKeywords = new HashSet<string>(
                        new[] { "悬疑", "科幻", "惊悚", "文艺", "奇幻", "Mystery", "Sci-Fi", "Science Fiction", "Thriller" },
                        StringComparer.OrdinalIgnoreCase),
                };
            }

            if (tempC.HasValue && tempC.Value >= 27.0)
            {
                return new WeatherContextInfo
                {
                    LocationLabel = loc,
                    ConditionLabel = (wmoCode <= 1 ? "晴热" : "炎热") + tempSuffix,
                    CategoryLabel = "炎夏氛围",
                    MoodHint = $"{loc}今日气温偏高{tempSuffix}，适合节奏畅快的冒险大片、动作科幻、喜剧或清爽动画",
                    MoodKeywords = new HashSet<string>(
                        new[] { "冒险", "动作", "科幻", "喜剧", "动画", "Adventure", "Action", "Comedy", "Sci-Fi", "Animation" },
                        StringComparer.OrdinalIgnoreCase),
                };
            }

            var calmDesc = wmoCode == 0 ? "晴朗" : (wmoCode <= 2 ? "多云转晴" : "阴天");
            return new WeatherContextInfo
            {
                LocationLabel = loc,
                ConditionLabel = calmDesc + tempSuffix,
                CategoryLabel = wmoCode <= 2 ? "晴朗舒爽" : "微阴沉静",
                MoodHint = wmoCode <= 2
                    ? $"{loc}今日{calmDesc}{tempSuffix}，天朗气清适合轻快冒险、治愈喜剧、公路或动画佳作"
                    : $"{loc}今日{calmDesc}{tempSuffix}，微阴沉静适合余味悠长的口碑剧情、历史或推理佳作",
                MoodKeywords = wmoCode <= 2
                    ? new HashSet<string>(new[] { "喜剧", "冒险", "动画", "音乐", "Comedy", "Adventure", "Animation", "Music" }, StringComparer.OrdinalIgnoreCase)
                    : new HashSet<string>(new[] { "悬疑", "历史", "传记", "犯罪", "History", "Biography", "Mystery", "Crime" }, StringComparer.OrdinalIgnoreCase),
            };
        }

        private static async Task<(HashSet<string> Keys, string Error)> FetchTmdbTrendingAsync(
            string apiKey,
            string dateKey,
            bool bypassCache,
            bool writeCache,
            CancellationToken cancellationToken)
        {
            var keyHash = ShortHash(apiKey);
            var cacheKey = $"{dateKey}|{keyHash}";

            if (!bypassCache)
            {
                lock (CacheLock)
                {
                    if (string.Equals(_tmdbCacheKey, cacheKey, StringComparison.Ordinal) && _tmdbCache != null)
                    {
                        return (new HashSet<string>(_tmdbCache, StringComparer.OrdinalIgnoreCase), null);
                    }

                    if (DateTime.UtcNow < _tmdbFailUntilUtc)
                    {
                        return (null, "TMDB 热播接口冷却中");
                    }
                }
            }

            var (body, err) = await SendTmdbGetAsync("https://api.themoviedb.org/3/trending/all/week?language=zh-CN", apiKey, cancellationToken).ConfigureAwait(false);
            if (body == null)
            {
                if (writeCache) lock (CacheLock) _tmdbFailUntilUtc = DateTime.UtcNow.Add(FailureBackoff);
                return (null, err);
            }

            var keys = ParseTmdbTrendingKeys(body);
            if (writeCache)
            {
                lock (CacheLock)
                {
                    _tmdbCacheKey = cacheKey;
                    _tmdbCache = new HashSet<string>(keys, StringComparer.OrdinalIgnoreCase);
                    _tmdbFailUntilUtc = DateTime.MinValue;
                }
            }

            return (keys, null);
        }

        private static async Task<(TheatricalContextInfo Info, string Error)> FetchTmdbTheatricalAsync(
            string apiKey,
            string dateKey,
            bool bypassCache,
            bool writeCache,
            CancellationToken cancellationToken)
        {
            var cacheKey = $"{dateKey}|{ShortHash(apiKey)}";
            if (!bypassCache)
            {
                lock (CacheLock)
                {
                    if (string.Equals(_theatricalCacheKey, cacheKey, StringComparison.Ordinal) && _theatricalCache != null)
                    {
                        return (_theatricalCache, null);
                    }

                    if (DateTime.UtcNow < _theatricalFailUntilUtc)
                    {
                        return (null, "TMDB 院线接口冷却中");
                    }
                }
            }

            var info = new TheatricalContextInfo();
            var anyOk = false;
            foreach (var endpoint in new[]
            {
                "https://api.themoviedb.org/3/movie/now_playing?language=zh-CN&page=1",
                "https://api.themoviedb.org/3/movie/upcoming?language=zh-CN&page=1",
            })
            {
                var (body, _) = await SendTmdbGetAsync(endpoint, apiKey, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(body))
                {
                    anyOk = true;
                    ParseTmdbTheatricalResults(body, info);
                }
            }

            if (!anyOk)
            {
                if (writeCache) lock (CacheLock) _theatricalFailUntilUtc = DateTime.UtcNow.Add(FailureBackoff);
                return (null, "TMDB 院线热映获取失败");
            }

            if (writeCache)
            {
                lock (CacheLock)
                {
                    _theatricalCacheKey = cacheKey;
                    _theatricalCache = info;
                    _theatricalFailUntilUtc = DateTime.MinValue;
                }
            }

            return (info, null);
        }

        public static void ParseTmdbTheatricalResults(string json, TheatricalContextInfo target)
        {
            if (target == null || string.IsNullOrWhiteSpace(json)) return;
            var root = LlmCurator.MiniJson.Parse(json) as Dictionary<string, object>;
            if (root == null || !root.TryGetValue("results", out var resObj) || !(resObj is List<object> list)) return;

            foreach (var entry in list)
            {
                if (!(entry is Dictionary<string, object> dict)) continue;
                var idStr = dict.TryGetValue("id", out var idObj) && idObj != null
                    ? Convert.ToString(idObj, CultureInfo.InvariantCulture)?.Trim()
                    : string.Empty;
                if (!string.IsNullOrEmpty(idStr))
                {
                    target.TmdbMovieIds.Add(idStr);
                }

                foreach (var field in new[] { "title", "original_title" })
                {
                    if (dict.TryGetValue(field, out var tObj) && tObj is string title && !string.IsNullOrWhiteSpace(title))
                    {
                        var stem = ExtractFranchiseStem(title);
                        if (!string.IsNullOrEmpty(stem) && stem.Length >= 2)
                        {
                            target.NormalizedTitles[stem] = title.Trim();
                        }
                    }
                }
            }
        }

        public static string ExtractFranchiseStem(string title)
        {
            if (string.IsNullOrWhiteSpace(title)) return string.Empty;
            var s = title.Trim();
            s = FranchiseSuffixRe.Replace(s, string.Empty).Trim();
            var colonIdx = s.IndexOfAny(new[] { ':', '：', '—' });
            if (colonIdx >= 2) s = s.Substring(0, colonIdx).Trim();
            s = Regex.Replace(s, @"[\s\-]+(?:part|chapter|vol\.?|episode)?\s*(?:1\d|[2-9]|[ivx]{2,4})\s*$", "", RegexOptions.IgnoreCase).Trim();
            s = Regex.Replace(s, @"(?<=\p{IsCJKUnifiedIdeographs})(?:1\d|[2-9])$", "").Trim();
            s = FranchiseSuffixRe.Replace(s, string.Empty).Trim();
            if (s.Length < 2) return string.Empty;
            var isPureAscii = s.All(ch => ch < 128);
            if (isPureAscii && (s.Length < 4 || AsciiStemStopwords.Contains(s))) return string.Empty;
            return s.ToLowerInvariant();
        }

        private static async Task<(WatchlistContextInfo Info, string Error)> FetchWatchlistRssAsync(
            string urlsRaw,
            string dateKey,
            bool bypassCache,
            bool writeCache,
            CancellationToken cancellationToken)
        {
            var urls = (urlsRaw ?? string.Empty)
                .Split(new[] { '\r', '\n', ',', ';', '，', '；' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(u => u.Trim())
                .Where(u => !string.IsNullOrEmpty(u))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(6)
                .ToList();

            if (urls.Count == 0) return (null, "未配置想看 RSS 地址");
            var cacheKey = $"{dateKey}|{ShortHash(string.Join("|", urls))}";

            if (!bypassCache)
            {
                lock (CacheLock)
                {
                    if (string.Equals(_watchlistCacheKey, cacheKey, StringComparison.Ordinal) && _watchlistCache != null)
                    {
                        return (_watchlistCache, null);
                    }

                    if (DateTime.UtcNow < _watchlistFailUntilUtc)
                    {
                        return (null, "想看 RSS 接口冷却中");
                    }
                }
            }

            var info = new WatchlistContextInfo();
            string lastErr = null;
            var anyOk = false;

            foreach (var rawUrl in urls)
            {
                try
                {
                    var xml = await FetchPublicRssWithSafeRedirectsAsync(rawUrl, cancellationToken).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(xml))
                    {
                        ParseWatchlistRssXml(xml, info);
                        anyOk = true;
                    }
                    else
                    {
                        lastErr = "RSS 返回为空或目标地址被安全策略拦截";
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastErr = LlmClient.SanitizeError(ex.Message);
                }
            }

            if (!anyOk)
            {
                if (writeCache) lock (CacheLock) _watchlistFailUntilUtc = DateTime.UtcNow.Add(FailureBackoff);
                return (null, lastErr ?? "RSS 获取失败");
            }

            if (writeCache)
            {
                lock (CacheLock)
                {
                    _watchlistCacheKey = cacheKey;
                    _watchlistCache = info;
                    _watchlistFailUntilUtc = DateTime.MinValue;
                }
            }

            return (info, null);
        }

        private static async Task<string> FetchPublicRssWithSafeRedirectsAsync(string rawUrl, CancellationToken cancellationToken)
        {
            if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var currentUri)) return null;
            for (var hop = 0; hop <= 3; hop++)
            {
                if (!string.Equals(currentUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(currentUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                if (!string.IsNullOrEmpty(currentUri.UserInfo)) return null;
                if (!await LlmClient.ValidateResolvedHostAsync(currentUri.Host, blockPrivateAndLoopback: true).ConfigureAwait(false))
                {
                    return null;
                }

                using (var req = new HttpRequestMessage(HttpMethod.Get, currentUri))
                {
                    req.Headers.ConnectionClose = true;
                    using (var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
                    {
                        var code = (int)resp.StatusCode;
                        if (code >= 300 && code < 400 && resp.Headers.Location != null)
                        {
                            currentUri = resp.Headers.Location.IsAbsoluteUri
                                ? resp.Headers.Location
                                : new Uri(currentUri, resp.Headers.Location);
                            continue;
                        }

                        if (!resp.IsSuccessStatusCode) return null;
                        return await LlmClient.ReadBoundedStringAsync(resp.Content, MaxResponseBytes, cancellationToken).ConfigureAwait(false);
                    }
                }
            }

            return null;
        }

        public static void ParseWatchlistRssXml(string xml, WatchlistContextInfo target)
        {
            if (target == null || string.IsNullOrWhiteSpace(xml)) return;
            try
            {
                // Harden against XXE & Billion Laughs XML DTD expansion DoS
                var readerSettings = new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null,
                    MaxCharactersInDocument = MaxResponseBytes,
                    MaxCharactersFromEntities = 1024,
                };
                XDocument doc;
                using (var sr = new StringReader(xml))
                using (var xr = XmlReader.Create(sr, readerSettings))
                {
                    doc = XDocument.Load(xr, LoadOptions.None);
                }

                var items = doc.Descendants().Where(e => e.Name.LocalName == "item" || e.Name.LocalName == "entry");
                foreach (var item in items)
                {
                    // Skip already-watched diary entries (Douban "看过..." & Letterboxd <watchedDate>)
                    var watchedDate = item.Elements().FirstOrDefault(e => e.Name.LocalName == "watchedDate")?.Value?.Trim();
                    if (!string.IsNullOrEmpty(watchedDate)) continue;

                    var rawTitle = item.Elements().FirstOrDefault(e => e.Name.LocalName == "title")?.Value?.Trim() ?? string.Empty;
                    if (rawTitle.StartsWith("看过", StringComparison.Ordinal)) continue;

                    var tmdbMovie = item.Elements().FirstOrDefault(e => e.Name.LocalName == "movieId")?.Value?.Trim();
                    if (!string.IsNullOrEmpty(tmdbMovie)) target.TmdbKeys.Add("Movie:" + tmdbMovie);

                    var tmdbTv = item.Elements().FirstOrDefault(e => e.Name.LocalName == "tvId")?.Value?.Trim();
                    if (!string.IsNullOrEmpty(tmdbTv)) target.TmdbKeys.Add("Series:" + tmdbTv);

                    var filmTitle = item.Elements().FirstOrDefault(e => e.Name.LocalName == "filmTitle")?.Value?.Trim();
                    if (!string.IsNullOrEmpty(filmTitle))
                    {
                        target.NormalizedTitles.Add(NormalizeWatchlistTitle(filmTitle));
                        continue;
                    }

                    if (!string.IsNullOrEmpty(rawTitle))
                    {
                        var norm = NormalizeWatchlistTitle(rawTitle);
                        if (!string.IsNullOrEmpty(norm)) target.NormalizedTitles.Add(norm);
                    }
                }
            }
            catch
            {
                // Ignore malformed or prohibited-DTD RSS XML
            }
        }

        public static string NormalizeWatchlistTitle(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            var s = DoubanPrefixRe.Replace(raw.Trim(), string.Empty);
            s = TrailingRatingRe.Replace(s, string.Empty);
            s = YearSuffixRe.Replace(s, string.Empty).Trim();
            return s.ToLowerInvariant();
        }

        private static async Task<(string Body, string Error)> SendTmdbGetAsync(
            string baseEndpoint,
            string apiKey,
            CancellationToken cancellationToken)
        {
            try
            {
                var isBearer = apiKey.Length > 40 && apiKey.Contains(".");
                var url = isBearer
                    ? baseEndpoint
                    : $"{baseEndpoint}&api_key={Uri.EscapeDataString(apiKey)}";

                using (var req = new HttpRequestMessage(HttpMethod.Get, url))
                {
                    req.Headers.ConnectionClose = true;
                    if (isBearer)
                    {
                        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                    }

                    using (var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
                    {
                        if (!resp.IsSuccessStatusCode)
                        {
                            return (null, $"HTTP {(int)resp.StatusCode}");
                        }

                        var body = await LlmClient.ReadBoundedStringAsync(resp.Content, MaxResponseBytes, cancellationToken).ConfigureAwait(false);
                        return (body, null);
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return (null, LlmClient.SanitizeError(ex.Message, apiKey));
            }
        }

        public static HashSet<string> ParseTmdbTrendingKeys(string json)
        {
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var root = LlmCurator.MiniJson.Parse(json) as Dictionary<string, object>;
            if (root == null || !root.TryGetValue("results", out var resObj) || !(resObj is List<object> list))
            {
                return keys;
            }

            foreach (var entry in list)
            {
                if (!(entry is Dictionary<string, object> dict)) continue;
                if (!dict.TryGetValue("id", out var idObj) || idObj == null) continue;
                var idStr = Convert.ToString(idObj, CultureInfo.InvariantCulture)?.Trim();
                if (string.IsNullOrEmpty(idStr)) continue;

                var mt = dict.TryGetValue("media_type", out var mtObj) && mtObj != null
                    ? Convert.ToString(mtObj, CultureInfo.InvariantCulture)?.Trim().ToLowerInvariant()
                    : string.Empty;

                if (mt == "movie")
                {
                    keys.Add("Movie:" + idStr);
                }
                else if (mt == "tv")
                {
                    keys.Add("Series:" + idStr);
                }
            }

            return keys;
        }

        private static bool TryParseCoordinate(string raw, double min, double max, out double value)
        {
            value = 0;
            if (string.IsNullOrWhiteSpace(raw)) return false;
            return double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value)
                   && value >= min && value <= max;
        }

        private static string ShortHash(string s)
        {
            using (var sha = SHA256.Create())
            {
                var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(s ?? string.Empty));
                return BitConverter.ToString(bytes, 0, 6).Replace("-", string.Empty);
            }
        }
    }
}
