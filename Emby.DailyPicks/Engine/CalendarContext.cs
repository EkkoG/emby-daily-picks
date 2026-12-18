using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace Emby.DailyPicks.Engine
{
    public class CalendarContextInfo
    {
        public string DateText { get; set; } = string.Empty;
        public string LunarText { get; set; } = string.Empty;
        public string Season { get; set; } = string.Empty;
        public string DayRhythm { get; set; } = string.Empty;
        public bool PreferLongRuntime { get; set; }
        public string HolidayLabel { get; set; } = string.Empty;
        public string FestivalLabel { get; set; } = string.Empty;
        public string FestivalHint { get; set; } = string.Empty;
        public HashSet<string> FestivalRegions { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> FestivalGenres { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public string MoodGuidance { get; set; } = string.Empty;
        public HashSet<string> SeasonalMoodKeywords { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Pure offline calendar, Chinese lunisolar holiday, seasonal atmosphere, festival season,
    /// weekend pacing, prestige award table, and exact anniversary/birthday helper.
    /// Zero external dependencies (uses System.Globalization.ChineseLunisolarCalendar).
    /// </summary>
    public static class CalendarContext
    {
        private static readonly string[] DayOfWeekZh = { "周日", "周一", "周二", "周三", "周四", "周五", "周六" };
        private static readonly string[] LunarMonthNames =
            { "", "正月", "二月", "三月", "四月", "五月", "六月", "七月", "八月", "九月", "十月", "冬月", "腊月" };
        private static readonly string[] LunarDayNames =
        {
            "", "初一", "初二", "初三", "初四", "初五", "初六", "初七", "初八", "初九", "初十",
            "十一", "十二", "十三", "十四", "十五", "十六", "十七", "十八", "十九", "二十",
            "廿一", "廿二", "廿三", "廿四", "廿五", "廿六", "廿七", "廿八", "廿九", "三十",
        };

        private static readonly int[] MilestoneAnniversaries = { 10, 15, 20, 25, 30, 35, 40, 45, 50, 60, 70, 75, 80, 90, 100 };

        private static readonly Regex WordUsaRe = new Regex(@"\b(?:usa|u\.s\.a\.|us)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex WordUkRe = new Regex(@"\b(?:uk|u\.k\.)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>
        /// Curated offline TMDB Movie IDs of iconic Oscar Best Picture, Cannes Palme d'Or,
        /// Venice Golden Lion, Berlin Golden Bear, and Golden Horse masterpieces.
        /// </summary>
        private static readonly Dictionary<string, string> PrestigeAwardMovies =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Movie:238"] = "奥斯卡最佳影片",      // The Godfather
                ["Movie:240"] = "奥斯卡最佳影片",      // The Godfather Part II
                ["Movie:424"] = "奥斯卡最佳影片",      // Schindler's List
                ["Movie:122"] = "奥斯卡最佳影片",      // LOTR: Return of the King
                ["Movie:496243"] = "奥斯卡&戛纳金棕榈双料", // Parasite
                ["Movie:545611"] = "奥斯卡最佳影片",   // Everything Everywhere All at Once
                ["Movie:872585"] = "奥斯卡最佳影片",   // Oppenheimer
                ["Movie:1422"] = "奥斯卡最佳影片",     // The Departed
                ["Movie:6977"] = "奥斯卡最佳影片",     // No Country for Old Men
                ["Movie:274"] = "奥斯卡最佳影片",      // Silence of the Lambs
                ["Movie:13"] = "奥斯卡最佳影片",       // Forrest Gump
                ["Movie:98"] = "奥斯卡最佳影片",       // Gladiator
                ["Movie:194662"] = "奥斯卡最佳影片",   // Birdman
                ["Movie:376867"] = "奥斯卡最佳影片",   // Moonlight
                ["Movie:490132"] = "奥斯卡最佳影片",   // Green Book
                ["Movie:680"] = "戛纳金棕榈",          // Pulp Fiction
                ["Movie:103"] = "戛纳金棕榈",          // Taxi Driver
                ["Movie:28"] = "戛纳金棕榈",           // Apocalypse Now
                ["Movie:505192"] = "戛纳金棕榈",       // Shoplifters
                ["Movie:915935"] = "戛纳金棕榈",       // Anatomy of a Fall
                ["Movie:1064213"] = "戛纳金棕榈&奥斯卡", // Anora
                ["Movie:10997"] = "戛纳金棕榈",        // Farewell My Concubine
                ["Movie:129"] = "柏林金熊&奥斯卡",     // Spirited Away
                ["Movie:548"] = "威尼斯金狮",          // Rashomon
                ["Movie:475557"] = "威尼斯金狮",       // Joker
                ["Movie:792307"] = "威尼斯金狮",       // Poor Things
                ["Movie:15"] = "影史 Sight & Sound 殿堂", // Citizen Kane
                ["Movie:843"] = "影史 Sight & Sound 殿堂", // In the Mood for Love
                ["Movie:25538"] = "金马最佳剧情片",    // Yi Yi
                ["Movie:11216"] = "戛纳评委会大奖",    // Cinema Paradiso
                ["Movie:539"] = "影史殿堂经典",        // Psycho
            };

        public static string LookupPrestigeAward(string tmdbKey)
        {
            if (string.IsNullOrWhiteSpace(tmdbKey)) return string.Empty;
            return PrestigeAwardMovies.TryGetValue(tmdbKey.Trim(), out var label) ? label : string.Empty;
        }

        public static CalendarContextInfo Build(DateTime dateLocal)
        {
            var d = dateLocal.Date;
            var dow = d.DayOfWeek;
            var dateText = $"{d:yyyy-MM-dd} {DayOfWeekZh[(int)dow]}";

            var (_, _, _, _, lunarText) = GetLunarDate(d);
            var (season, seasonKeywords, seasonHint) = GetSeasonInfo(d.Month);
            var (holidayLabel, holidayKeywords, holidayHint, isHolidayLeisure) = DetectHolidayOrUpcoming(d);
            var (festivalLabel, festivalRegions, festivalGenres, festivalHint) = GetFestivalSeason(d);

            var isWeekendLike = dow == DayOfWeek.Friday || dow == DayOfWeek.Saturday || dow == DayOfWeek.Sunday || isHolidayLeisure;
            var dayRhythm = dow == DayOfWeek.Friday
                ? "周五晚（周末前夜，适合沉浸感强、带点释放感或适合连刷的高能作品）"
                : (dow == DayOfWeek.Saturday || dow == DayOfWeek.Sunday || isHolidayLeisure
                    ? "周末/假日（时间充裕，可放开 2.5 小时+ 史诗长片与沉浸式口碑剧集）"
                    : "工作日夜晚（适合节奏明快、90~125 分钟电影或轻松下饭剧集）");

            var moodKeywords = new HashSet<string>(seasonKeywords, StringComparer.OrdinalIgnoreCase);
            foreach (var k in holidayKeywords)
            {
                moodKeywords.Add(k);
            }

            var hints = new List<string>();
            if (!string.IsNullOrEmpty(holidayHint)) hints.Add(holidayHint);
            if (!string.IsNullOrEmpty(festivalHint)) hints.Add(festivalHint);
            if (!string.IsNullOrEmpty(seasonHint)) hints.Add(seasonHint);

            return new CalendarContextInfo
            {
                DateText = dateText,
                LunarText = lunarText,
                Season = season,
                DayRhythm = dayRhythm,
                PreferLongRuntime = isWeekendLike,
                HolidayLabel = holidayLabel,
                FestivalLabel = festivalLabel,
                FestivalHint = festivalHint,
                FestivalRegions = new HashSet<string>(festivalRegions, StringComparer.OrdinalIgnoreCase),
                FestivalGenres = new HashSet<string>(festivalGenres, StringComparer.OrdinalIgnoreCase),
                MoodGuidance = string.Join("；", hints),
                SeasonalMoodKeywords = moodKeywords,
            };
        }

        /// <summary>
        /// Computes exact nearest-year anniversary across {year-1, year, year+1} so Dec 28 / Jan 1
        /// and leap-year boundaries never misfire. Milestone notes are scoped to a 30-day window
        /// (not 365-day year-round spam).
        /// </summary>
        public static string ComputeAnniversaryNote(DateTime? premiereDateUtc, int? productionYear, DateTime todayLocal)
        {
            var releaseYear = premiereDateUtc?.Year ?? productionYear;
            if (!releaseYear.HasValue || releaseYear.Value < 1920)
            {
                return string.Empty;
            }

            var today = todayLocal.Date;
            if (premiereDateUtc.HasValue)
            {
                var p = premiereDateUtc.Value;
                var (nearestDate, dayDelta) = FindNearestAnnualDate(p.Month, p.Day, today);
                var diff = nearestDate.Year - releaseYear.Value;
                if (diff < 10) return string.Empty;

                var isMilestone = MilestoneAnniversaries.Contains(diff);
                if (isMilestone && dayDelta <= 7)
                {
                    return $"历史上的本周上映 · {diff}周年纪念({releaseYear.Value})";
                }

                if (isMilestone && dayDelta <= 30)
                {
                    return $"上映{diff}周年纪念月({releaseYear.Value})";
                }

                if (dayDelta <= 7 && diff >= 15)
                {
                    return $"历史上的本周上映({releaseYear.Value})";
                }

                return string.Empty;
            }

            // No exact PremiereDate: only show milestone note during Jan/Dec cinema retrospective windows
            var fallbackDiff = today.Year - releaseYear.Value;
            if (fallbackDiff >= 20 && MilestoneAnniversaries.Contains(fallbackDiff) && (today.Month == 1 || today.Month == 12))
            {
                return $"上映{fallbackDiff}周年纪念({releaseYear.Value})";
            }

            return string.Empty;
        }

        public static bool IsBirthdayNear(DateTime? birthDate, DateTime todayLocal, int windowDays = 3)
        {
            if (!birthDate.HasValue)
            {
                return false;
            }

            var b = birthDate.Value;
            var (_, dayDelta) = FindNearestAnnualDate(b.Month, b.Day, todayLocal.Date);
            return dayDelta <= Math.Max(0, windowDays);
        }

        private static (DateTime NearestDate, int DayDelta) FindNearestAnnualDate(int month, int day, DateTime today)
        {
            DateTime bestDate = today;
            var bestDelta = int.MaxValue;
            for (var y = today.Year - 1; y <= today.Year + 1; y++)
            {
                if (y < 1 || y > 9999) continue;
                var clampedMonth = Math.Max(1, Math.Min(12, month));
                var clampedDay = Math.Max(1, Math.Min(day, DateTime.DaysInMonth(y, clampedMonth)));
                var candidate = new DateTime(y, clampedMonth, clampedDay);
                var delta = Math.Abs((candidate - today).Days);
                if (delta < bestDelta)
                {
                    bestDelta = delta;
                    bestDate = candidate;
                }
            }

            return (bestDate, bestDelta);
        }

        public static string NormalizeRegion(IEnumerable<string> productionLocations)
        {
            if (productionLocations == null)
            {
                return string.Empty;
            }

            foreach (var raw in productionLocations)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                var s = raw.Trim().ToLowerInvariant();
                if (s.Contains("china") || s.Contains("hong kong") || s.Contains("taiwan") ||
                    s.Contains("中国") || s.Contains("香港") || s.Contains("台湾"))
                {
                    return "华语";
                }

                if (s.Contains("japan") || s.Contains("korea") || s.Contains("日本") || s.Contains("韩国"))
                {
                    return "日韩";
                }

                if (s.Contains("united states") || WordUsaRe.IsMatch(s) || s.Contains("canada") ||
                    s.Contains("australia") || s.Contains("new zealand") || s.Contains("美国") || s.Contains("加拿大"))
                {
                    return "北美";
                }

                if (s.Contains("united kingdom") || WordUkRe.IsMatch(s) || s.Contains("france") || s.Contains("germany") ||
                    s.Contains("italy") || s.Contains("spain") || s.Contains("sweden") || s.Contains("denmark") ||
                    s.Contains("norway") || s.Contains("poland") || s.Contains("russia") || s.Contains("ireland") ||
                    s.Contains("英国") || s.Contains("法国") || s.Contains("德国") || s.Contains("意大利") || s.Contains("西班牙"))
                {
                    return "欧洲";
                }

                if (s.Contains("india") || s.Contains("thailand") || s.Contains("iran") || s.Contains("argentina") ||
                    s.Contains("mexico") || s.Contains("brazil") || s.Contains("israel") ||
                    s.Contains("印度") || s.Contains("泰国") || s.Contains("阿根廷"))
                {
                    return "其他国际";
                }
            }

            return string.Empty;
        }

        private static (string Label, string[] Regions, string[] Genres, string Hint) GetFestivalSeason(DateTime d)
        {
            var m = d.Month;
            var day = d.Day;

            if (m == 2 || (m == 3 && day <= 20))
            {
                return (
                    "奥斯卡颁奖季",
                    new[] { "北美", "欧洲" },
                    new[] { "传记", "历史", "战争", "犯罪", "Biography", "History", "War", "Crime" },
                    "正值奥斯卡颁奖季，可适当点缀欧美高分传记、历史与影史颁奖季力作");
            }

            if (m == 5)
            {
                return (
                    "戛纳电影节季",
                    new[] { "欧洲", "日韩", "华语", "其他国际" },
                    new[] { "文艺", "犯罪", "悬疑", "Mystery", "Crime", "Art" },
                    "五月戛纳影展季，可适当点缀作者导演与欧洲/亚洲艺术口碑佳作");
            }

            if (m == 9)
            {
                return (
                    "威尼斯/多伦多影展季",
                    new[] { "欧洲", "北美", "其他国际" },
                    new[] { "悬疑", "惊悚", "科幻", "传记", "Mystery", "Thriller", "Sci-Fi", "Biography" },
                    "秋季威尼斯与多伦多影展季，适合点缀国际视野高分风格化佳作");
            }

            if (m == 11)
            {
                return (
                    "金马/金鸡华语影展季",
                    new[] { "华语" },
                    new[] { "犯罪", "历史", "家庭", "爱情", "Crime", "History", "Family", "Romance" },
                    "十一月华语影展季，可适当点缀华语高口碑、港台经典与年代力作");
            }

            return (string.Empty, Array.Empty<string>(), Array.Empty<string>(), string.Empty);
        }

        private static (string Season, string[] Keywords, string Hint) GetSeasonInfo(int month)
        {
            if (month >= 3 && month <= 5)
                return ("春季", new[] { "爱情", "青春", "文艺", "音乐", "Romance", "Music" }, "春日气息，可适当点缀温柔治愈或青春成长佳作");
            if (month >= 6 && month <= 8)
                return ("夏季", new[] { "冒险", "科幻", "动作", "动画", "惊悚", "Adventure", "Sci-Fi", "Action", "Animation", "Thriller" }, "盛夏时节，适合节奏畅快、公路冒险或清凉惊悚题材");
            if (month >= 9 && month <= 11)
                return ("秋季", new[] { "悬疑", "历史", "犯罪", "传记", "Mystery", "History", "Crime", "Biography" }, "秋意渐浓，适合余味悠长的悬疑推理与年代佳作");
            return ("冬季", new[] { "家庭", "奇幻", "悬疑", "温暖", "Family", "Fantasy", "Mystery" }, "冬日氛围，可适当点缀温暖治愈、壁炉悬疑或厚重质感长片");
        }

        private static (string Label, string[] Keywords, string Hint, bool IsLeisure) DetectHolidayOrUpcoming(DateTime date)
        {
            for (var offset = 0; offset <= 3; offset++)
            {
                var probe = date.AddDays(offset);
                var hit = MatchExactHoliday(probe);
                if (hit.HasValue)
                {
                    var (name, keywords, hint, isLeisure) = hit.Value;
                    if (offset == 0)
                    {
                        return (name, keywords, $"今天是{name}，{hint}（仅点缀约20%应景片，保持整体多元化）", isLeisure);
                    }

                    return ($"临近{name}（还有{offset}天）", keywords, $"临近{name}，可轻度预热点缀1~3部应景佳作（{hint}）", false);
                }
            }

            return (string.Empty, Array.Empty<string>(), string.Empty, false);
        }

        private static (string Name, string[] Keywords, string Hint, bool IsLeisure)? MatchExactHoliday(DateTime d)
        {
            var (lMonth, lDay, isLeap, isEve, _) = GetLunarDate(d);
            if (isEve)
                return ("除夕", new[] { "喜剧", "家庭", "动画", "Comedy", "Family", "Animation" }, "团圆守岁适合合家欢喜剧与温暖经典", true);
            if (!isLeap)
            {
                if (lMonth == 1 && lDay >= 1 && lDay <= 5)
                    return ("春节假期", new[] { "喜剧", "家庭", "动作", "奇幻", "冒险", "Comedy", "Family", "Action", "Fantasy", "Adventure" }, "新春长假适合热闹喜剧、大片与一口气刷好剧", true);
                if (lMonth == 1 && lDay == 15)
                    return ("元宵节", new[] { "家庭", "喜剧", "古装", "奇幻", "Family", "Comedy", "Fantasy" }, "花灯佳节适合温暖或华语古韵题材", false);
                if (lMonth == 5 && lDay == 5)
                    return ("端午节", new[] { "历史", "动作", "冒险", "History", "Action", "Adventure" }, "端午小长假适合历史质感与高能剧集", true);
                if (lMonth == 7 && lDay == 7)
                    return ("七夕节", new[] { "爱情", "浪漫", "音乐", "Romance", "Music" }, "七夕可点缀高口碑爱情与细腻情感片", false);
                if (lMonth == 8 && lDay == 15)
                    return ("中秋节", new[] { "家庭", "温暖", "动画", "Family", "Animation" }, "中秋团圆夜适合温情家庭、月亮意象或经典华语片", true);
                if (lMonth == 9 && lDay == 9)
                    return ("重阳节", new[] { "家庭", "历史", "Family", "History" }, "秋高气爽适合年代与亲情佳作", false);
                if (lMonth == 12 && lDay == 8)
                    return ("腊八节", new[] { "家庭", "温暖", "Family" }, "寒冬腊八适合温暖烟火气题材", false);
            }

            var m = d.Month;
            var day = d.Day;
            if (m == 1 && day == 1)
                return ("元旦", new[] { "喜剧", "冒险", "科幻", "Comedy", "Adventure", "Sci-Fi" }, "新年伊始适合振奋人心或经典必看之作", true);
            if (m == 2 && day == 14)
                return ("情人节", new[] { "爱情", "浪漫", "音乐", "喜剧", "Romance", "Music", "Comedy" }, "情人节适合点缀经典爱情与浪漫喜剧", false);
            if (m == 4 && (day == 4 || day == 5))
                return ("清明假期", new[] { "历史", "文艺", "家庭", "History", "Family" }, "清明小长假适合深沉余韵或人间温情佳作", true);
            if (m == 5 && day >= 1 && day <= 3)
                return ("五一假期", new[] { "冒险", "动作", "科幻", "喜剧", "Adventure", "Action", "Sci-Fi", "Comedy" }, "五一长假适合爽片大片与连刷高分剧", true);
            if (m == 6 && day == 1)
                return ("儿童节", new[] { "动画", "奇幻", "冒险", "Animation", "Fantasy", "Adventure" }, "可点缀宫崎骏/皮克斯等全年龄高分动画神作", false);
            if (m == 10 && day >= 1 && day <= 7)
                return ("国庆长假", new[] { "历史", "动作", "科幻", "战争", "History", "Action", "Sci-Fi", "War" }, "黄金周时间充裕，适合史诗长片与高分长剧", true);
            if (m == 10 && day == 31)
                return ("万圣节", new[] { "恐怖", "惊悚", "悬疑", "奇幻", "Horror", "Thriller", "Mystery" }, "万圣夜可点缀高口碑悬疑惊悚或暗黑奇幻佳作", false);
            if (m == 12 && (day == 24 || day == 25))
                return (day == 24 ? "平安夜" : "圣诞节", new[] { "家庭", "爱情", "奇幻", "喜剧", "动画", "Family", "Romance", "Fantasy", "Comedy", "Animation" }, "圣诞氛围适合温暖治愈、冬日奇幻或浪漫经典", false);
            if (m == 12 && day == 31)
                return ("跨年夜", new[] { "音乐", "喜剧", "冒险", "Music", "Comedy", "Adventure" }, "辞旧迎新之夜适合情绪饱满的年度级经典", true);

            return null;
        }

        internal static (int Month, int Day, bool IsLeapMonth, bool IsNewYearsEve, string DisplayText) GetLunarDate(DateTime date)
        {
            try
            {
                var cal = new ChineseLunisolarCalendar();
                if (date < cal.MinSupportedDateTime || date > cal.MaxSupportedDateTime)
                {
                    return (0, 0, false, false, string.Empty);
                }

                var ly = cal.GetYear(date);
                var rawMonth = cal.GetMonth(date);
                var day = cal.GetDayOfMonth(date);
                var leapMonth = cal.GetLeapMonth(ly);

                var isLeap = false;
                var month = rawMonth;
                if (leapMonth > 0)
                {
                    if (rawMonth == leapMonth)
                    {
                        isLeap = true;
                        month = rawMonth - 1;
                    }
                    else if (rawMonth > leapMonth)
                    {
                        month = rawMonth - 1;
                    }
                }

                var tomorrow = date.AddDays(1);
                var isEve = tomorrow <= cal.MaxSupportedDateTime &&
                            cal.GetMonth(tomorrow) == 1 &&
                            cal.GetDayOfMonth(tomorrow) == 1;

                var mName = (month >= 1 && month <= 12) ? LunarMonthNames[month] : $"{month}月";
                var dName = (day >= 1 && day <= 30) ? LunarDayNames[day] : $"{day}日";
                var text = $"农历{(isLeap ? "闰" : "")}{mName}{dName}";
                return (month, day, isLeap, isEve, text);
            }
            catch
            {
                return (0, 0, false, false, string.Empty);
            }
        }
    }
}
