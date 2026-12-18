using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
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
        public string TmdbError { get; set; } = string.Empty;
    }

    /// <summary>
    /// Optional, daily-cached external ambient signals:
    /// - Local live weather mood via Open-Meteo (free, no API key required)
    /// - Global weekly trending Movies &amp; TV via TMDB API (optional API key)
    /// Always enforces short timeouts and 100% graceful offline fallback.
    /// </summary>
    public static class ExternalSignalsClient
    {
        private static readonly HttpClient Http = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(8),
        };

        private static readonly object CacheLock = new object();
        private static string _weatherCacheKey = string.Empty;
        private static WeatherContextInfo _weatherCache;
        private static string _tmdbCacheKey = string.Empty;
        private static HashSet<string> _tmdbCache;

        static ExternalSignalsClient()
        {
            Http.DefaultRequestHeaders.UserAgent.ParseAdd("Emby.DailyPicks/5.0");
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
                    cancellationToken).ConfigureAwait(false);
                ctx.Weather = weather;
            }

            if (!string.IsNullOrWhiteSpace(settings.TmdbApiKey))
            {
                var (ids, _) = await FetchTmdbTrendingAsync(
                    settings.TmdbApiKey.Trim(),
                    dateKey,
                    bypassCache: false,
                    cancellationToken).ConfigureAwait(false);
                if (ids != null && ids.Count > 0)
                {
                    ctx.TmdbTrendingKeys = ids;
                }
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
                var (ids, err) = await FetchTmdbTrendingAsync(
                    settings.TmdbApiKey.Trim(),
                    dateKey,
                    bypassCache: true,
                    cancellationToken).ConfigureAwait(false);
                if (ids != null && ids.Count > 0)
                {
                    result.TmdbSuccess = true;
                    result.TmdbTrendingCount = ids.Count;
                }
                else
                {
                    result.TmdbError = err ?? "未获取到 TMDB 热播榜单";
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
                using (var resp = await Http.SendAsync(req, cancellationToken).ConfigureAwait(false))
                {
                    if (!resp.IsSuccessStatusCode)
                    {
                        return (null, $"HTTP {(int)resp.StatusCode}");
                    }

                    var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    var info = ParseOpenMeteoWeather(body, loc);
                    if (info != null)
                    {
                        lock (CacheLock)
                        {
                            _weatherCacheKey = cacheKey;
                            _weatherCache = info;
                        }

                        return (info, null);
                    }

                    return (null, "天气 JSON 解析失败");
                }
            }
            catch (Exception ex)
            {
                return (null, ex.Message);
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

            // WMO weather interpretation codes
            if ((wmoCode >= 51 && wmoCode <= 67) || (wmoCode >= 80 && wmoCode <= 82) || wmoCode >= 95)
            {
                var desc = wmoCode >= 95 ? "雷雨" : (wmoCode >= 63 || wmoCode >= 81 ? "中大雨" : "小雨/毛毛雨");
                return new WeatherContextInfo
                {
                    LocationLabel = loc,
                    ConditionLabel = desc + tempSuffix,
                    CategoryLabel = "雨天氛围",
                    MoodHint = $"{loc}今日{desc}{tempSuffix}，雨声与微凉感非常适合悬疑、犯罪、黑色电影或细腻文艺片",
                    MoodKeywords = new HashSet<string>(new[] { "悬疑", "犯罪", "文艺", "剧情", "爱情", "惊悚" }, StringComparer.OrdinalIgnoreCase),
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
                    MoodKeywords = new HashSet<string>(new[] { "家庭", "奇幻", "温暖", "悬疑", "剧情", "动画" }, StringComparer.OrdinalIgnoreCase),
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
                    MoodKeywords = new HashSet<string>(new[] { "悬疑", "科幻", "惊悚", "文艺", "奇幻" }, StringComparer.OrdinalIgnoreCase),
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
                    MoodKeywords = new HashSet<string>(new[] { "冒险", "动作", "科幻", "喜剧", "动画" }, StringComparer.OrdinalIgnoreCase),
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
                    ? new HashSet<string>(new[] { "喜剧", "冒险", "动画", "爱情", "音乐" }, StringComparer.OrdinalIgnoreCase)
                    : new HashSet<string>(new[] { "剧情", "悬疑", "历史", "传记", "犯罪" }, StringComparer.OrdinalIgnoreCase),
            };
        }

        private static async Task<(HashSet<string> Keys, string Error)> FetchTmdbTrendingAsync(
            string apiKey,
            string dateKey,
            bool bypassCache,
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
                }
            }

            try
            {
                var isBearer = apiKey.Length > 40 && apiKey.Contains(".");
                var url = isBearer
                    ? "https://api.themoviedb.org/3/trending/all/week?language=zh-CN"
                    : $"https://api.themoviedb.org/3/trending/all/week?language=zh-CN&api_key={Uri.EscapeDataString(apiKey)}";

                using (var req = new HttpRequestMessage(HttpMethod.Get, url))
                {
                    if (isBearer)
                    {
                        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                    }

                    using (var resp = await Http.SendAsync(req, cancellationToken).ConfigureAwait(false))
                    {
                        if (!resp.IsSuccessStatusCode)
                        {
                            return (null, $"HTTP {(int)resp.StatusCode}");
                        }

                        var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                        var keys = ParseTmdbTrendingKeys(body);
                        lock (CacheLock)
                        {
                            _tmdbCacheKey = cacheKey;
                            _tmdbCache = new HashSet<string>(keys, StringComparer.OrdinalIgnoreCase);
                        }

                        return (keys, null);
                    }
                }
            }
            catch (Exception ex)
            {
                return (null, ex.Message);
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
