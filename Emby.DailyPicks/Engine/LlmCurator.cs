using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Emby.DailyPicks.Configuration;

namespace Emby.DailyPicks.Engine
{
    public class LlmPickReason
    {
        public long InternalId { get; set; }
        public string Reason { get; set; } = string.Empty;
    }

    public class LlmCuratedOutcome
    {
        public bool UsedLlm { get; set; }
        public string Theme { get; set; } = string.Empty;
        public string Editorial { get; set; } = string.Empty;
        public List<CandidateItem> Selected { get; set; } = new List<CandidateItem>();
        public Dictionary<long, string> ReasonsById { get; set; } = new Dictionary<long, string>();
    }

    public static class LlmCurator
    {
        private static readonly Regex CodeFenceRe =
            new Regex(@"^```(?:json)?\s*|\s*```$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly string[] DayOfWeekZh = { "周日", "周一", "周二", "周三", "周四", "周五", "周六" };

        public static string SystemPrompt =>
            "你是一位品位出众、阅片无数的私人影视策展主编（类似豆瓣/Criterion 资深影评编辑）。\n" +
            "你的任务是从系统粗召回的真实媒体库候选列表中，结合今日历法/节日/影展季/本地天气/季节节奏、用户口味代表作、最近刚看完的作品以及策展指令，精选出指定数量的今日推荐，并撰写一段有质感的今日策展导语。\n\n" +
            "严格规则：\n" +
            "1. 你只能从候选列表 `candidates` 中挑选真实存在的 `id`，严禁编造或修改任何 `id`。\n" +
            "2. 严格遵守数量要求 `target_count`（若指定了 `movie_quota` 与 `series_quota`，务必严格满足电影与剧集的数量配比）。\n" +
            "3. 注重整体调性协调、地区与情绪调色盘搭配：兼顾硬核烧脑、轻松解压、视觉奇观与情感共鸣，避免一整屏沉重压抑或画风割裂（如无明确需求，勿把低龄少儿动画或剪辑水片混入严肃影单）；参考评分时请兼顾 `votes`（评分人数）与 `eff_rating`（贝叶斯加权分），不要把标有「小样本高分」的 10.0 冷门片误当成影史公认神作。\n" +
            "4. 善用全维度上下文彩蛋但克制自然：若 `calendar_context` 含节日/影展季或 `weather_context` 含雨雪天气，可点缀 15%~25% 应景片；若候选带有 `signals`（如系列续集追看、大师/常追影人补完、顶配洗版重温、反茧房拓圈盲盒、去年同月口味记忆、剧集回血续追、全网TMDB热播、周年纪念、主演/导演生日、友邻热看、高红心小众神作、吃灰遗珠、刚看完接档等），优先挑出最出彩的几部并在导语或入选理由中自然点出。\n" +
            "5. 【影迷双片联映 Double Feature】：当 `target_count >= 10` 时，请在所选片单中刻意安排 1~2 组有趣的「双片联映」搭配（如同一导演/主创的不同时期对照、主题镜像互文、或紧张悬疑+轻松喜剧的解腻组合），并在 `editorial` 导语中自然点出至少一组双片联映推荐，同时在对应两部影片的 `reason` 中标明联映呼应。\n" +
            "6. 必须严格遵守用户的 `curator_prompt`（策展指令）。\n" +
            "7. 仅输出一个合法的 JSON 对象，不要 markdown 代码块，不要多余解释，全部使用简体中文：\n" +
            "{\n" +
            "  \"theme\": \"4~12字今日微主题（简洁有质感，不带引号）\",\n" +
            "  \"editorial\": \"100~170字今日策展专栏导语（自然有温度，结合今天的节气/天气/影展氛围、1组双片联映与3~5部代表作亮点，不要机械报流水账）\",\n" +
            "  \"picks\": [\n" +
            "    {\"id\": 12345, \"reason\": \"10~22字入选理由\"}\n" +
            "  ]\n" +
            "}";

        public static string BuildUserPrompt(
            PickRule rule,
            IReadOnlyList<CandidateItem> recalledCandidates,
            IReadOnlyList<CandidateItem> tasteSeeds,
            DateTime todayLocal,
            int targetCount,
            IReadOnlyList<CandidateItem> recentFinished = null,
            ExternalContextInfo externalContext = null)
        {
            var isMixed = string.Equals(rule.MediaTypes, "Both", StringComparison.OrdinalIgnoreCase);
            var moviePct = Math.Max(0, Math.Min(100, rule.MovieRatioPercent));
            var movieQuota = (isMixed && moviePct > 0 && moviePct < 100)
                ? (int)Math.Round(targetCount * (moviePct / 100.0))
                : -1;
            var seriesQuota = movieQuota >= 0 ? Math.Max(0, targetCount - movieQuota) : -1;
            var cal = rule.EnableRichDimensions ? CalendarContext.Build(todayLocal) : null;

            var sb = new StringBuilder(6144);
            sb.Append("{\n");
            sb.Append($"  \"rule_name\": {JsonString(rule.Name)},\n");
            sb.Append($"  \"today\": {JsonString(todayLocal.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " " + DayOfWeekZh[(int)todayLocal.DayOfWeek])},\n");
            if (cal != null)
            {
                sb.Append("  \"calendar_context\": {");
                sb.Append($"\"lunar\":{JsonString(cal.LunarText)},");
                sb.Append($"\"season\":{JsonString(cal.Season)},");
                sb.Append($"\"rhythm\":{JsonString(cal.DayRhythm)}");
                if (!string.IsNullOrEmpty(cal.HolidayLabel))
                {
                    sb.Append($",\"holiday\":{JsonString(cal.HolidayLabel)}");
                }

                if (!string.IsNullOrEmpty(cal.FestivalLabel))
                {
                    sb.Append($",\"festival_season\":{JsonString(cal.FestivalLabel)}");
                }

                if (!string.IsNullOrEmpty(cal.MoodGuidance))
                {
                    sb.Append($",\"mood_hint\":{JsonString(cal.MoodGuidance)}");
                }

                sb.Append("},\n");
            }

            var weather = externalContext?.Weather;
            if (weather != null && !string.IsNullOrEmpty(weather.ConditionLabel))
            {
                sb.Append("  \"weather_context\": {");
                sb.Append($"\"location\":{JsonString(weather.LocationLabel)},");
                sb.Append($"\"condition\":{JsonString(weather.ConditionLabel)},");
                sb.Append($"\"mood_hint\":{JsonString(weather.MoodHint)}");
                sb.Append("},\n");
            }

            sb.Append($"  \"target_count\": {targetCount},\n");
            sb.Append($"  \"media_types\": {JsonString(rule.MediaTypes ?? "Movie")},\n");
            if (movieQuota >= 0)
            {
                sb.Append($"  \"movie_quota\": {movieQuota},\n");
                sb.Append($"  \"series_quota\": {seriesQuota},\n");
            }

            if (!string.IsNullOrWhiteSpace(rule.CuratorPrompt))
            {
                sb.Append($"  \"curator_prompt\": {JsonString(rule.CuratorPrompt.Trim())},\n");
            }

            if (recentFinished != null && recentFinished.Count > 0)
            {
                var rf = recentFinished.Take(4).Select(x => JsonString(x.Name)).ToList();
                sb.Append($"  \"recent_finished_14d\": [{string.Join(", ", rf)}],\n");
            }

            sb.Append("  \"taste_seeds\": [");
            if (tasteSeeds != null && tasteSeeds.Count > 0)
            {
                sb.Append('\n');
                var seeds = tasteSeeds.Take(12).ToList();
                for (var i = 0; i < seeds.Count; i++)
                {
                    var s = seeds[i];
                    var yr = s.ProductionYear.HasValue ? $"({s.ProductionYear.Value})" : "";
                    var gs = s.Genres != null && s.Genres.Count > 0 ? "/" + string.Join("·", s.Genres.Take(3)) : "";
                    var comma = i < seeds.Count - 1 ? "," : "";
                    sb.Append($"    {JsonString($"{s.Name}{yr}{gs}")}{comma}\n");
                }

                sb.Append("  ],\n");
            }
            else
            {
                sb.Append("],\n");
            }

            sb.Append("  \"candidates\": [\n");
            for (var i = 0; i < recalledCandidates.Count; i++)
            {
                var c = recalledCandidates[i];
                var comma = i < recalledCandidates.Count - 1 ? "," : "";
                var displayRating = (c.IsLowVoteOutlier && c.EffectiveRating.HasValue)
                    ? c.EffectiveRating
                    : c.CommunityRating;
                var ratingStr = displayRating.HasValue
                    ? displayRating.Value.ToString("0.0", CultureInfo.InvariantCulture)
                    : "null";
                var yearStr = c.ProductionYear.HasValue
                    ? c.ProductionYear.Value.ToString(CultureInfo.InvariantCulture)
                    : "null";
                var genresStr = c.Genres != null ? string.Join(",", c.Genres.Take(4)) : string.Empty;
                var castStr = c.People != null && c.People.Count > 0
                    ? string.Join(",", c.People.Take(3))
                    : (c.LeadPerson ?? string.Empty);
                var tagsStr = c.Tags != null ? string.Join(",", c.Tags.Take(4)) : string.Empty;
                var ov = TrimSnippet(c.OverviewSnippet, 80);

                sb.Append("    {");
                sb.Append($"\"id\":{c.InternalId},");
                sb.Append($"\"type\":{JsonString(c.MediaType)},");
                sb.Append($"\"title\":{JsonString(TrimSnippet(c.Name, 42))},");
                sb.Append($"\"year\":{yearStr},");
                sb.Append($"\"rating\":{ratingStr},");
                if (c.VoteCount.HasValue && c.VoteCount.Value > 0)
                {
                    sb.Append($"\"votes\":{c.VoteCount.Value},");
                }

                if (c.EffectiveRating.HasValue && c.CommunityRating.HasValue &&
                    !c.IsLowVoteOutlier &&
                    Math.Abs(c.EffectiveRating.Value - c.CommunityRating.Value) >= 0.25)
                {
                    sb.Append($"\"eff_rating\":{c.EffectiveRating.Value.ToString("0.0", CultureInfo.InvariantCulture)},");
                }
                if (c.RuntimeMinutes.HasValue && c.RuntimeMinutes.Value > 0)
                {
                    sb.Append($"\"min\":{c.RuntimeMinutes.Value},");
                }

                if (!string.IsNullOrEmpty(c.Region))
                {
                    sb.Append($"\"region\":{JsonString(c.Region)},");
                }

                if (!string.IsNullOrEmpty(c.QualityBadge))
                {
                    sb.Append($"\"spec\":{JsonString(c.QualityBadge)},");
                }

                sb.Append($"\"plays\":{c.GlobalPlayUsers},");
                sb.Append($"\"genres\":{JsonString(genresStr)},");
                sb.Append($"\"cast\":{JsonString(castStr)}");

                var signals = new List<string>();
                if (c.IsFranchiseNext) signals.Add($"系列续集追看({c.FranchiseName}第{c.FranchiseOrder}部)");
                if (!string.IsNullOrEmpty(c.FilmographyGapCreator)) signals.Add($"大师/常追影人补完({c.FilmographyGapCreator})");
                if (c.IsUpgradeRewatch) signals.Add(string.IsNullOrEmpty(c.QualityBadge) ? "顶配洗版重温" : $"顶配洗版重温({c.QualityBadge})");
                else if (c.IsNostalgiaRewatch) signals.Add("久违重温红心经典");
                if (c.IsSeriesCatchup) signals.Add(string.IsNullOrEmpty(c.SeriesCatchupNote) ? "高分剧集回血续追" : $"剧集续追({c.SeriesCatchupNote})");
                if (c.IsTmdbTrending) signals.Add("全网TMDB本周热播×库内已有");
                if (c.IsAntiBubbleWildcard) signals.Add(string.IsNullOrEmpty(c.WildcardReason) ? "反茧房拓圈盲盒" : $"反茧房拓圈({c.WildcardReason})");
                if (c.IsSeasonalMemoryMatch) signals.Add("去年同月口味记忆");
                if (!string.IsNullOrEmpty(c.AnniversaryNote)) signals.Add(c.AnniversaryNote);
                if (!string.IsNullOrEmpty(c.BirthdayPersonNote)) signals.Add(c.BirthdayPersonNote);
                if (c.RecentPeerPlayUsers >= 2) signals.Add($"友邻近14天热看({c.RecentPeerPlayUsers}人)");
                if (c.IsCultGem) signals.Add("高红心率小众神作");
                if (c.IsDustyGem) signals.Add("吃灰高分遗珠");
                if (c.IsPostBingeMatch) signals.Add("刚看完接档推荐");
                if (c.IsLowVoteOutlier) signals.Add("小样本虚高分已贝叶斯校准");
                if (signals.Count > 0)
                {
                    sb.Append($",\"signals\":{JsonString(string.Join(";", signals))}");
                }

                if (!string.IsNullOrEmpty(tagsStr))
                {
                    sb.Append($",\"tags\":{JsonString(tagsStr)}");
                }

                if (!string.IsNullOrEmpty(ov))
                {
                    sb.Append($",\"overview\":{JsonString(ov)}");
                }

                sb.Append($"}}{comma}\n");
            }

            sb.Append("  ]\n");
            sb.Append("}\n");
            return sb.ToString();
        }

        public static LlmCuratedOutcome ParseAndValidate(
            string rawResponse,
            PickRule rule,
            IReadOnlyList<CandidateItem> recalledCandidates,
            int targetCount)
        {
            if (string.IsNullOrWhiteSpace(rawResponse) || recalledCandidates == null || recalledCandidates.Count == 0)
            {
                return null;
            }

            var cleaned = CodeFenceRe.Replace(rawResponse.Trim(), string.Empty).Trim();
            var start = cleaned.IndexOf('{');
            var end = cleaned.LastIndexOf('}');
            if (start < 0 || end <= start)
            {
                return null;
            }

            var jsonSlice = cleaned.Substring(start, end - start + 1);
            var parsed = MiniJson.Parse(jsonSlice) as Dictionary<string, object>;
            if (parsed == null)
            {
                return null;
            }

            var theme = GetString(parsed, "theme");
            var editorial = GetString(parsed, "editorial");
            var byId = recalledCandidates.ToDictionary(c => c.InternalId);

            var rawPicks = new List<(long Id, string Reason)>();
            if (parsed.TryGetValue("picks", out var picksObj) && picksObj is List<object> pickList)
            {
                foreach (var entry in pickList)
                {
                    if (entry is Dictionary<string, object> dict)
                    {
                        if (TryGetLong(dict, "id", out var id) && byId.ContainsKey(id))
                        {
                            rawPicks.Add((id, GetString(dict, "reason")));
                        }
                    }
                    else if (TryConvertLong(entry, out var directId) && byId.ContainsKey(directId))
                    {
                        rawPicks.Add((directId, string.Empty));
                    }
                }
            }

            if (rawPicks.Count == 0)
            {
                return null;
            }

            // Enforce Movie/Series ratio & MaxPerLeadPerson strictly, backfilling from SmartTaste recall if needed
            var isMixed = string.Equals(rule.MediaTypes, "Both", StringComparison.OrdinalIgnoreCase);
            var moviePct = Math.Max(0, Math.Min(100, rule.MovieRatioPercent));
            var enforceMediaRatio = isMixed && moviePct > 0 && moviePct < 100;
            var movieQuota = enforceMediaRatio ? (int)Math.Round(targetCount * (moviePct / 100.0)) : targetCount;
            var seriesQuota = enforceMediaRatio ? Math.Max(0, targetCount - movieQuota) : targetCount;
            var maxPerLead = Math.Max(0, rule.MaxPerLeadPerson);

            var selected = new List<CandidateItem>(targetCount);
            var usedIds = new HashSet<long>();
            var leadCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var reasonsById = new Dictionary<long, string>();
            var pickedMovies = 0;
            var pickedSeries = 0;

            bool TryAdd(CandidateItem item, string reason, bool strictMedia, bool strictLead)
            {
                if (item == null || selected.Count >= targetCount || usedIds.Contains(item.InternalId))
                {
                    return false;
                }

                var isSeries = string.Equals(item.MediaType, "Series", StringComparison.OrdinalIgnoreCase);
                if (strictMedia && enforceMediaRatio)
                {
                    if (isSeries ? pickedSeries >= seriesQuota : pickedMovies >= movieQuota)
                    {
                        return false;
                    }
                }

                if (strictLead && maxPerLead > 0 && !string.IsNullOrWhiteSpace(item.LeadPerson))
                {
                    if (leadCounts.TryGetValue(item.LeadPerson, out var cnt) && cnt >= maxPerLead)
                    {
                        return false;
                    }
                }

                selected.Add(item);
                usedIds.Add(item.InternalId);
                if (!string.IsNullOrWhiteSpace(reason))
                {
                    reasonsById[item.InternalId] = reason.Trim();
                }

                if (isSeries) pickedSeries++;
                else pickedMovies++;

                if (!string.IsNullOrWhiteSpace(item.LeadPerson))
                {
                    leadCounts[item.LeadPerson] = leadCounts.TryGetValue(item.LeadPerson, out var c) ? c + 1 : 1;
                }

                return true;
            }

            // Pass 1: LLM picks respecting media ratio & lead cap
            foreach (var (id, reason) in rawPicks)
            {
                TryAdd(byId[id], reason, strictMedia: true, strictLead: true);
            }

            // Pass 2: backfill from SmartTaste recall respecting media ratio & lead cap
            foreach (var cand in recalledCandidates)
            {
                if (selected.Count >= targetCount) break;
                TryAdd(cand, string.Empty, strictMedia: true, strictLead: true);
            }

            // Pass 3: relax lead cap / media ratio only if still short
            foreach (var cand in recalledCandidates)
            {
                if (selected.Count >= targetCount) break;
                TryAdd(cand, string.Empty, strictMedia: true, strictLead: false);
            }

            foreach (var cand in recalledCandidates)
            {
                if (selected.Count >= targetCount) break;
                TryAdd(cand, string.Empty, strictMedia: false, strictLead: false);
            }

            return new LlmCuratedOutcome
            {
                UsedLlm = true,
                Theme = theme,
                Editorial = editorial,
                Selected = selected,
                ReasonsById = reasonsById,
            };
        }

        public static string FormatBoxSetOverview(
            DateTime todayLocal,
            string theme,
            string editorial,
            IReadOnlyList<CandidateItem> selected,
            Dictionary<long, string> reasonsById)
        {
            var sb = new StringBuilder();
            var dateStr = todayLocal.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (!string.IsNullOrWhiteSpace(theme))
            {
                sb.AppendLine($"📅 {dateStr} 今日策展 · 「{theme.Trim()}」");
            }
            else
            {
                sb.AppendLine($"📅 {dateStr} AI 每日策展");
            }

            if (!string.IsNullOrWhiteSpace(editorial))
            {
                sb.AppendLine();
                sb.AppendLine(editorial.Trim());
            }

            if (selected != null && reasonsById != null && reasonsById.Count > 0)
            {
                var highlights = selected
                    .Where(it => reasonsById.TryGetValue(it.InternalId, out var r) && !string.IsNullOrWhiteSpace(r))
                    .Take(6)
                    .ToList();
                if (highlights.Count > 0)
                {
                    sb.AppendLine();
                    sb.AppendLine("✨ 精选导读：");
                    foreach (var it in highlights)
                    {
                        sb.AppendLine($"• 《{TrimSnippet(it.Name, 32)}》— {reasonsById[it.InternalId]}");
                    }
                }
            }

            return sb.ToString().Trim();
        }

        private static string TrimSnippet(string s, int maxLen)
        {
            if (string.IsNullOrWhiteSpace(s))
            {
                return string.Empty;
            }

            var clean = Regex.Replace(s, @"\s+", " ").Trim();
            return clean.Length <= maxLen ? clean : clean.Substring(0, maxLen) + "…";
        }

        public static string JsonString(string s)
        {
            if (s == null) return "null";
            var sb = new StringBuilder(s.Length + 2);
            sb.Append('"');
            foreach (var ch in s)
            {
                switch (ch)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (ch < 0x20)
                        {
                            sb.AppendFormat(CultureInfo.InvariantCulture, "\\u{0:x4}", (int)ch);
                        }
                        else
                        {
                            sb.Append(ch);
                        }

                        break;
                }
            }

            sb.Append('"');
            return sb.ToString();
        }

        private static string GetString(Dictionary<string, object> dict, string key)
        {
            if (dict != null && dict.TryGetValue(key, out var val) && val != null)
            {
                return Convert.ToString(val, CultureInfo.InvariantCulture)?.Trim() ?? string.Empty;
            }

            return string.Empty;
        }

        private static bool TryGetLong(Dictionary<string, object> dict, string key, out long value)
        {
            value = 0;
            return dict != null && dict.TryGetValue(key, out var val) && TryConvertLong(val, out value);
        }

        private static bool TryConvertLong(object val, out long value)
        {
            value = 0;
            if (val == null) return false;
            if (val is long l) { value = l; return true; }
            if (val is int i) { value = i; return true; }
            if (val is double d) { value = (long)Math.Round(d); return true; }
            return long.TryParse(Convert.ToString(val, CultureInfo.InvariantCulture)?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        }

        /// <summary>
        /// Zero-dependency strict JSON parser for netstandard2.0 (supports objects, arrays, strings with \uXXXX escapes, numbers, booleans, null).
        /// </summary>
        internal static class MiniJson
        {
            public static object Parse(string json)
            {
                if (string.IsNullOrWhiteSpace(json)) return null;
                var idx = 0;
                try
                {
                    return ParseValue(json, ref idx);
                }
                catch
                {
                    return null;
                }
            }

            private static void SkipWs(string s, ref int i)
            {
                while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
            }

            private static object ParseValue(string s, ref int i)
            {
                SkipWs(s, ref i);
                if (i >= s.Length) return null;
                switch (s[i])
                {
                    case '{': return ParseObject(s, ref i);
                    case '[': return ParseArray(s, ref i);
                    case '"': return ParseString(s, ref i);
                    case 't': i += 4; return true;
                    case 'f': i += 5; return false;
                    case 'n': i += 4; return null;
                    default: return ParseNumber(s, ref i);
                }
            }

            private static Dictionary<string, object> ParseObject(string s, ref int i)
            {
                var dict = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                i++; // '{'
                SkipWs(s, ref i);
                if (i < s.Length && s[i] == '}') { i++; return dict; }
                while (i < s.Length)
                {
                    SkipWs(s, ref i);
                    var key = ParseString(s, ref i);
                    SkipWs(s, ref i);
                    if (i < s.Length && s[i] == ':') i++;
                    dict[key] = ParseValue(s, ref i);
                    SkipWs(s, ref i);
                    if (i < s.Length && s[i] == ',') { i++; continue; }
                    if (i < s.Length && s[i] == '}') { i++; break; }
                    break;
                }

                return dict;
            }

            private static List<object> ParseArray(string s, ref int i)
            {
                var list = new List<object>();
                i++; // '['
                SkipWs(s, ref i);
                if (i < s.Length && s[i] == ']') { i++; return list; }
                while (i < s.Length)
                {
                    list.Add(ParseValue(s, ref i));
                    SkipWs(s, ref i);
                    if (i < s.Length && s[i] == ',') { i++; continue; }
                    if (i < s.Length && s[i] == ']') { i++; break; }
                    break;
                }

                return list;
            }

            private static string ParseString(string s, ref int i)
            {
                var sb = new StringBuilder();
                if (i < s.Length && s[i] == '"') i++;
                while (i < s.Length)
                {
                    var ch = s[i++];
                    if (ch == '"') break;
                    if (ch == '\\' && i < s.Length)
                    {
                        var esc = s[i++];
                        switch (esc)
                        {
                            case '"': sb.Append('"'); break;
                            case '\\': sb.Append('\\'); break;
                            case '/': sb.Append('/'); break;
                            case 'b': sb.Append('\b'); break;
                            case 'f': sb.Append('\f'); break;
                            case 'n': sb.Append('\n'); break;
                            case 'r': sb.Append('\r'); break;
                            case 't': sb.Append('\t'); break;
                            case 'u':
                                if (i + 4 <= s.Length && int.TryParse(s.Substring(i, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var code))
                                {
                                    sb.Append((char)code);
                                    i += 4;
                                }

                                break;
                            default: sb.Append(esc); break;
                        }
                    }
                    else
                    {
                        sb.Append(ch);
                    }
                }

                return sb.ToString();
            }

            private static object ParseNumber(string s, ref int i)
            {
                var start = i;
                while (i < s.Length && (char.IsDigit(s[i]) || s[i] == '-' || s[i] == '+' || s[i] == '.' || s[i] == 'e' || s[i] == 'E'))
                {
                    i++;
                }

                var token = s.Substring(start, i - start);
                if (long.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l)) return l;
                if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
                return 0L;
            }
        }
    }
}
