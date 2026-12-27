using System;
using System.Collections.Generic;
using System.Linq;
using Emby.DailyPicks.Configuration;
using Emby.DailyPicks.Engine;
using Emby.DailyPicks.Services;
using Xunit;

namespace Emby.DailyPicks.Tests
{
    public class SelectionEngineTests
    {
        private static List<CandidateItem> BuildSampleCatalog()
        {
            var list = new List<CandidateItem>();
            var id = 1;
            // 40 Movies (some 4K/HDR boosted, various years/genres/actors)
            for (var i = 0; i < 40; i++)
            {
                list.Add(new CandidateItem
                {
                    InternalId = id++,
                    Name = $"Movie {i:D2}",
                    MediaType = "Movie",
                    CommunityRating = 6.5 + (i % 35) * 0.1,
                    ProductionYear = 1995 + (i % 30),
                    Genres = new List<string> { i % 2 == 0 ? "剧情" : "科幻", i % 5 == 0 ? "悬疑" : "动作" },
                    Tags = i % 4 == 0 ? new List<string> { "4K", "HDR" } : new List<string> { "1080p" },
                    LeadPerson = $"Actor {i % 15}",
                    DedupKey = $"Movie:Tmdb:{1000 + i}",
                    OverviewLength = 80,
                    IsPlayed = i % 7 == 0,
                });
            }

            // 25 TV Series
            for (var i = 0; i < 25; i++)
            {
                list.Add(new CandidateItem
                {
                    InternalId = id++,
                    Name = $"Series {i:D2}",
                    MediaType = "Series",
                    CommunityRating = 7.2 + (i % 25) * 0.1,
                    ProductionYear = 2010 + (i % 15),
                    Genres = new List<string> { i % 2 == 0 ? "悬疑" : "喜剧" },
                    Tags = i % 3 == 0 ? new List<string> { "杜比视界" } : new List<string>(),
                    LeadPerson = $"Cast {i % 12}",
                    DedupKey = $"Series:Tmdb:{2000 + i}",
                    OverviewLength = 120,
                    IsPlayed = i % 6 == 0,
                });
            }

            return list;
        }

        [Fact]
        public void Filters_Movies_Series_Rating_Year_Genres_Tags_And_Played()
        {
            var catalog = BuildSampleCatalog();
            var rule = new PickRule
            {
                Id = "r1",
                Name = "每日剧集精选",
                MediaTypes = "Series",
                MinRating = 8.0,
                MinYear = 2015,
                MaxYear = 2024,
                IncludeGenres = "悬疑",
                Count = 20,
                CooldownDays = 30,
                MaxPerLeadPerson = 0,
            };

            var res = SelectionEngine.SelectDailyItems(rule, catalog, null, new DateTime(2026, 12, 18), false, excludePlayedItems: true);

            Assert.True(res.Rotated);
            Assert.NotEmpty(res.Selected);
            Assert.All(res.Selected, it =>
            {
                Assert.Equal("Series", it.MediaType);
                Assert.True(it.CommunityRating >= 8.0);
                Assert.InRange(it.ProductionYear.Value, 2015, 2024);
                Assert.Contains("悬疑", it.Genres);
                Assert.False(it.IsPlayed);
            });
        }

        [Fact]
        public void SameDay_Is_Idempotent_Until_ForceRotate_Or_NextDay()
        {
            var catalog = BuildSampleCatalog();
            var rule = new PickRule
            {
                Id = "r2",
                Name = "每日电影精选",
                MediaTypes = "Movie",
                MinRating = 7.0,
                Count = 10,
                CooldownDays = 30,
                MaxPerLeadPerson = 1,
            };

            var day1 = new DateTime(2026, 12, 18);
            var first = SelectionEngine.SelectDailyItems(rule, catalog, null, day1, forceRotate: false);
            var repeatSameDay = SelectionEngine.SelectDailyItems(rule, catalog, first.UpdatedHistory, day1, forceRotate: false);

            Assert.True(first.Rotated);
            Assert.False(repeatSameDay.Rotated);
            Assert.Equal(first.Selected.Select(x => x.InternalId), repeatSameDay.Selected.Select(x => x.InternalId));

            // Next day should rotate and avoid repeating day 1's items (cooldown = 30 days)
            var day2 = day1.AddDays(1);
            var nextDay = SelectionEngine.SelectDailyItems(rule, catalog, first.UpdatedHistory, day2, forceRotate: false);
            Assert.True(nextDay.Rotated);
            var day1Ids = new HashSet<long>(first.Selected.Select(x => x.InternalId));
            Assert.DoesNotContain(nextDay.Selected, x => day1Ids.Contains(x.InternalId));

            // ForceRotate on the same day should rotate immediately
            var forced = SelectionEngine.SelectDailyItems(rule, catalog, nextDay.UpdatedHistory, day2, forceRotate: true, customSeed: 99999);
            Assert.True(forced.Rotated);
            Assert.Equal(10, forced.Selected.Count);
        }

        [Fact]
        public void DedupByWork_Prefers_Boosted_Version_And_Enforces_LeadPersonCap()
        {
            var items = new List<CandidateItem>
            {
                // Duplicate movie (1080p vs 4K boosted)
                new CandidateItem { InternalId = 1, Name = "Inception 1080p", MediaType = "Movie", CommunityRating = 8.8, Tags = new List<string> { "1080p" }, LeadPerson = "Leo", DedupKey = "Movie:Tmdb:27205" },
                new CandidateItem { InternalId = 2, Name = "Inception 4K", MediaType = "Movie", CommunityRating = 8.8, Tags = new List<string> { "4K" }, LeadPerson = "Leo", DedupKey = "Movie:Tmdb:27205" },
                // Another Leo movie (should be capped by MaxPerLeadPerson = 1)
                new CandidateItem { InternalId = 3, Name = "Shutter Island", MediaType = "Movie", CommunityRating = 8.4, Tags = new List<string> { "4K" }, LeadPerson = "Leo", DedupKey = "Movie:Tmdb:11324" },
                // Distinct actors
                new CandidateItem { InternalId = 4, Name = "Interstellar", MediaType = "Movie", CommunityRating = 8.7, LeadPerson = "Matthew", DedupKey = "Movie:Tmdb:157336" },
                new CandidateItem { InternalId = 5, Name = "Dune", MediaType = "Movie", CommunityRating = 8.3, LeadPerson = "Timothee", DedupKey = "Movie:Tmdb:438631" },
            };

            var rule = new PickRule
            {
                Id = "r3",
                Name = "Top Movies",
                MediaTypes = "Movie",
                MinRating = 8.0,
                BoostTags = "4K",
                Count = 3,
                CooldownDays = 0,
                MaxPerLeadPerson = 1,
                SelectionMode = "TopRated",
                DedupByWork = true,
            };

            var res = SelectionEngine.SelectDailyItems(rule, items, null, new DateTime(2026, 12, 18), false, customSeed: 42);

            Assert.Equal(3, res.Selected.Count);
            Assert.Contains(res.Selected, x => x.InternalId == 2); // 4K preferred over 1080p
            Assert.DoesNotContain(res.Selected, x => x.InternalId == 1);
            Assert.Equal(1, res.Selected.Count(x => x.LeadPerson == "Leo")); // Max 1 Leo movie
        }

        [Fact]
        public void SmartTaste_Enforces_Exact_Movie_Series_Ratio_And_MMR_Diversity()
        {
            var catalog = BuildSampleCatalog();
            var rule = new PickRule
            {
                Id = "st1",
                Name = "今日推荐",
                MediaTypes = "Both",
                MinRating = 7.5,
                Count = 20,
                CooldownDays = 20,
                MaxPerLeadPerson = 1,
                SelectionMode = "SmartTaste",
                MovieRatioPercent = 50,
                DiversityStrength = 0.40,
                ExplorationPercent = 25,
                DedupByWork = true,
            };

            var res = SelectionEngine.SelectDailyItems(
                rule,
                catalog,
                null,
                new DateTime(2026, 12, 18),
                forceRotate: false,
                customSeed: 1001);

            Assert.Equal(20, res.Selected.Count);
            Assert.Equal(10, res.Selected.Count(x => x.MediaType == "Movie"));
            Assert.Equal(10, res.Selected.Count(x => x.MediaType == "Series"));
            // Diversity: should cover multiple distinct genres
            var uniqueGenres = res.Selected.SelectMany(x => x.Genres).Distinct().Count();
            Assert.True(uniqueGenres >= 3, $"Expected >=3 genres, got {uniqueGenres}");
        }

        [Fact]
        public void SmartTaste_Learns_User_Taste_And_MultiUser_Collaborative_Filtering()
        {
            var today = new DateTime(2026, 12, 18);
            var items = new List<CandidateItem>
            {
                // User's watched/favorited Sci-Fi Nolan seed
                new CandidateItem { InternalId = 1, Name = "Inception", MediaType = "Movie", CommunityRating = 8.8, ProductionYear = 2010, Genres = new List<string> { "科幻", "悬疑" }, People = new List<string> { "DiCaprio", "Nolan" }, Studios = new List<string> { "Warner" }, LeadPerson = "DiCaprio", DedupKey = "m1", IsPlayed = true },
                // Unwatched strong TF-IDF taste match (same director + sci-fi)
                new CandidateItem { InternalId = 2, Name = "Interstellar", MediaType = "Movie", CommunityRating = 8.6, ProductionYear = 2014, Genres = new List<string> { "科幻", "悬疑" }, People = new List<string> { "McConaughey", "Nolan" }, Studios = new List<string> { "Warner" }, LeadPerson = "McConaughey", DedupKey = "m2" },
                // Unwatched CF match: zero genre/director overlap with Inception, but co-favorited by 3 peer users!
                new CandidateItem { InternalId = 3, Name = "Parasite", MediaType = "Movie", CommunityRating = 8.5, ProductionYear = 2019, Genres = new List<string> { "惊悚", "黑色幽默" }, People = new List<string> { "Song Kang-ho", "Bong" }, Studios = new List<string> { "CJ" }, LeadPerson = "Song Kang-ho", DedupKey = "m3" },
                // Unrelated filler items with identical ratings
                new CandidateItem { InternalId = 4, Name = "Generic Comedy 1", MediaType = "Movie", CommunityRating = 8.5, ProductionYear = 2005, Genres = new List<string> { "爱情" }, People = new List<string> { "CastA" }, Studios = new List<string> { "StudioA" }, LeadPerson = "CastA", DedupKey = "m4" },
                new CandidateItem { InternalId = 5, Name = "Generic Comedy 2", MediaType = "Movie", CommunityRating = 8.5, ProductionYear = 2006, Genres = new List<string> { "家庭" }, People = new List<string> { "CastB" }, Studios = new List<string> { "StudioB" }, LeadPerson = "CastB", DedupKey = "m5" },
                new CandidateItem { InternalId = 6, Name = "Generic Comedy 3", MediaType = "Movie", CommunityRating = 8.5, ProductionYear = 2007, Genres = new List<string> { "歌舞" }, People = new List<string> { "CastC" }, Studios = new List<string> { "StudioC" }, LeadPerson = "CastC", DedupKey = "m6" },
            };

            var interactions = new List<UserInteraction>
            {
                // Target user u1 loves Inception
                new UserInteraction { UserId = "u1", ItemInternalId = 1, IsFavorite = true, Played = true, PlayCount = 2, LastPlayedDateUtc = today.AddDays(-3) },
                // Peer users u2, u3, u4 all loved BOTH Inception (1) and Parasite (3)
                new UserInteraction { UserId = "u2", ItemInternalId = 1, IsFavorite = true, Played = true, PlayCount = 1 },
                new UserInteraction { UserId = "u2", ItemInternalId = 3, IsFavorite = true, Played = true, PlayCount = 1 },
                new UserInteraction { UserId = "u3", ItemInternalId = 1, IsFavorite = true, Played = true, PlayCount = 1 },
                new UserInteraction { UserId = "u3", ItemInternalId = 3, IsFavorite = true, Played = true, PlayCount = 2 },
                new UserInteraction { UserId = "u4", ItemInternalId = 1, Played = true, PlayCount = 1 },
                new UserInteraction { UserId = "u4", ItemInternalId = 3, IsFavorite = true, Played = true, PlayCount = 1 },
            };

            var rule = new PickRule
            {
                Id = "st2",
                Name = "Personal Smart",
                MediaTypes = "Movie",
                MinRating = 8.0,
                Count = 2,
                CooldownDays = 0,
                MaxPerLeadPerson = 1,
                SelectionMode = "SmartTaste",
                DiversityStrength = 0.30,
                ExplorationPercent = 0, // Pure Exploit + Freshness to test Taste + CF directly
                DedupByWork = true,
            };

            var res = SelectionEngine.SelectDailyItems(
                rule,
                items,
                null,
                today,
                forceRotate: false,
                customSeed: 7,
                profileContextItems: items,
                interactions: interactions,
                targetUserId: "u1",
                excludePlayedItems: true);

            Assert.Equal(2, res.Selected.Count);
            Assert.Contains(res.Selected, x => x.InternalId == 2); // Interstellar via TF-IDF taste
            Assert.Contains(res.Selected, x => x.InternalId == 3); // Parasite via multi-user CF!
        }

        [Fact]
        public void LlmCurator_Rejects_Hallucinated_Ids_And_Enforces_Ratio()
        {
            var recalled = new List<CandidateItem>
            {
                new CandidateItem { InternalId = 101, Name = "教父", MediaType = "Movie", CommunityRating = 9.2, ProductionYear = 1972, LeadPerson = "Brando" },
                new CandidateItem { InternalId = 102, Name = "蝙蝠侠：黑暗骑士", MediaType = "Movie", CommunityRating = 9.1, ProductionYear = 2008, LeadPerson = "Bale" },
                new CandidateItem { InternalId = 201, Name = "琅琊榜", MediaType = "Series", CommunityRating = 8.9, ProductionYear = 2015, LeadPerson = "胡歌" },
                new CandidateItem { InternalId = 202, Name = "是，大臣", MediaType = "Series", CommunityRating = 8.3, ProductionYear = 1980, LeadPerson = "Eddington" },
            };

            var rule = new PickRule
            {
                Name = "今日推荐",
                MediaTypes = "Both",
                MovieRatioPercent = 50,
                Count = 4,
                MaxPerLeadPerson = 1,
                UseLlm = true,
            };

            // LLM response wrapped in markdown fence + includes a hallucinated ID (999999) + misses 1 series
            var fakeLlmOutput = @"```json
{
  ""theme"": ""权谋与秩序的博弈"",
  ""editorial"": ""今日为你精选两部影史经典与两部高口碑神剧，在暗流涌动的权力与人性抉择中感受叙事张力。"",
  ""picks"": [
    {""id"": 999999, ""reason"": ""幻觉片名应当被丢弃""},
    {""id"": 101, ""reason"": ""黑帮史诗巅峰，沉稳叙事与配乐极具质感""},
    {""id"": 201, ""reason"": ""权谋群像标杆，伏笔克制而回味悠长""},
    {""id"": 102, ""reason"": ""暗黑英雄片天花板，正邪博弈张力拉满""}
  ]
}
```";

            var outcome = LlmCurator.ParseAndValidate(fakeLlmOutput, rule, recalled, targetCount: 4);

            Assert.NotNull(outcome);
            Assert.True(outcome.UsedLlm);
            Assert.Equal("权谋与秩序的博弈", outcome.Theme);
            Assert.Equal(4, outcome.Selected.Count);
            Assert.DoesNotContain(outcome.Selected, x => x.InternalId == 999999);
            Assert.Equal(2, outcome.Selected.Count(x => x.MediaType == "Movie"));
            Assert.Equal(2, outcome.Selected.Count(x => x.MediaType == "Series"));
            Assert.Contains(outcome.Selected, x => x.InternalId == 202); // Auto-backfilled from SmartTaste recall!
            Assert.True(outcome.ReasonsById.ContainsKey(101));
        }

        [Fact]
        public void CalendarContext_Computes_Exact_ChineseLunar_Holidays_Anniversary_And_Regions()
        {
            // 2026-02-16 is Chinese Lunar New Year's Eve (除夕), 2026-02-17 is Spring Festival (春节)
            var eve = CalendarContext.Build(new DateTime(2026, 2, 16));
            Assert.Equal("除夕", eve.HolidayLabel);
            Assert.True(eve.PreferLongRuntime);

            var cny = CalendarContext.Build(new DateTime(2026, 2, 17));
            Assert.Equal("春节假期", cny.HolidayLabel);

            // 2026-09-25 is Mid-Autumn Festival (农历八月十五)
            var midAutumn = CalendarContext.Build(new DateTime(2026, 9, 25));
            Assert.Equal("中秋节", midAutumn.HolidayLabel);
            Assert.Contains("八月十五", midAutumn.LunarText);

            // 2026-12-22 is 2 days before Christmas Eve -> warm-up label
            var preXmas = CalendarContext.Build(new DateTime(2026, 12, 22));
            Assert.Contains("平安夜", preXmas.HolidayLabel);
            Assert.Equal("冬季", preXmas.Season);

            // Anniversary check (20 years)
            var anniv = CalendarContext.ComputeAnniversaryNote(new DateTime(2006, 12, 19), 2006, new DateTime(2026, 12, 18));
            Assert.Contains("20周年", anniv);
            Assert.Contains("本周上映", anniv);

            // Region normalization
            Assert.Equal("华语", CalendarContext.NormalizeRegion(new[] { "Hong Kong" }));
            Assert.Equal("日韩", CalendarContext.NormalizeRegion(new[] { "Japan" }));
            Assert.Equal("北美", CalendarContext.NormalizeRegion(new[] { "United States of America" }));
        }

        [Fact]
        public void SmartTasteV4_Applies_Abandoned_Negative_Feedback_ServerBuzz_And_RewatchCap()
        {
            var today = new DateTime(2026, 12, 18);
            var items = new List<CandidateItem>
            {
                // Dropped/abandoned horror seed
                new CandidateItem { InternalId = 1, Name = "Dropped Horror", MediaType = "Movie", CommunityRating = 8.2, Genres = new List<string> { "恐怖", "血腥" }, LeadPerson = "H1", DedupKey = "k1" },
                // Similar horror candidate (should be penalized by abandoned negative vector!)
                new CandidateItem { InternalId = 2, Name = "Another Horror", MediaType = "Movie", CommunityRating = 8.5, Genres = new List<string> { "恐怖", "血腥" }, LeadPerson = "H2", DedupKey = "k2" },
                // High server-buzz & cult gem sci-fi candidate
                new CandidateItem { InternalId = 3, Name = "Buzz Cult SciFi", MediaType = "Movie", CommunityRating = 8.5, Genres = new List<string> { "科幻", "悬疑" }, LeadPerson = "S1", DedupKey = "k3" },
                // 3 nostalgia rewatch candidates (should be capped strictly <= 2!)
                new CandidateItem { InternalId = 4, Name = "Old Fav 1", MediaType = "Movie", CommunityRating = 9.0, Genres = new List<string> { "剧情" }, LeadPerson = "F1", DedupKey = "k4", IsNostalgiaRewatch = true },
                new CandidateItem { InternalId = 5, Name = "Old Fav 2", MediaType = "Movie", CommunityRating = 9.0, Genres = new List<string> { "喜剧" }, LeadPerson = "F2", DedupKey = "k5", IsNostalgiaRewatch = true },
                new CandidateItem { InternalId = 6, Name = "Old Fav 3", MediaType = "Movie", CommunityRating = 9.0, Genres = new List<string> { "动作" }, LeadPerson = "F3", DedupKey = "k6", IsNostalgiaRewatch = true },
                new CandidateItem { InternalId = 7, Name = "Fresh Drama", MediaType = "Movie", CommunityRating = 8.4, Genres = new List<string> { "历史" }, LeadPerson = "D1", DedupKey = "k7" },
            };

            var interactions = new List<UserInteraction>
            {
                // u1 abandoned Horror (1)
                new UserInteraction { UserId = "u1", ItemInternalId = 1, IsAbandoned = true, LastPlayedDateUtc = today.AddDays(-60) },
                // 3 peers watched & favorited Buzz Cult SciFi (3) in the last 7 days!
                new UserInteraction { UserId = "u2", ItemInternalId = 3, IsFavorite = true, Played = true, PlayCount = 1, LastPlayedDateUtc = today.AddDays(-3) },
                new UserInteraction { UserId = "u3", ItemInternalId = 3, IsFavorite = true, Played = true, PlayCount = 1, LastPlayedDateUtc = today.AddDays(-5) },
                new UserInteraction { UserId = "u4", ItemInternalId = 3, IsFavorite = true, Played = true, PlayCount = 1, LastPlayedDateUtc = today.AddDays(-2) },
            };

            var rule = new PickRule
            {
                Id = "v4test",
                Name = "V4 Test",
                MediaTypes = "Movie",
                MinRating = 8.0,
                Count = 3,
                CooldownDays = 0,
                MaxPerLeadPerson = 1,
                SelectionMode = "SmartTaste",
                EnableRichDimensions = true,
                AllowNostalgiaRewatch = true,
                ExplorationPercent = 0,
                DiversityStrength = 0.30,
            };

            var res = SelectionEngine.SelectDailyItems(
                rule,
                items.Where(x => x.InternalId != 1).ToList(),
                null,
                today,
                forceRotate: false,
                customSeed: 123,
                profileContextItems: items,
                interactions: interactions,
                targetUserId: "u1");

            Assert.Equal(3, res.Selected.Count);
            Assert.Contains(res.Selected, x => x.InternalId == 3); // Buzz + Cult SciFi wins!
            Assert.DoesNotContain(res.Selected, x => x.InternalId == 2); // Horror penalized by abandoned drop!
            Assert.True(res.Selected.Count(x => x.IsNostalgiaRewatch) <= 1); // For Count=3, maxRewatchSlots = 1
        }

        [Fact]
        public void SmartTasteV5_FranchiseContinuity_SpoilerGuard_And_FilmographyGap()
        {
            var today = new DateTime(2026, 12, 18);
            var items = new List<CandidateItem>
            {
                // Franchise A (user watched Part 1 -> Part 2 should be boosted, Part 3 spoiler-guarded!)
                new CandidateItem { InternalId = 1, Name = "Dune 1", MediaType = "Movie", CommunityRating = 8.4, ProductionYear = 2021, Genres = new List<string> { "科幻" }, People = new List<string> { "Villeneuve" }, LeadPerson = "Chalamet", FranchiseKey = "bs:10", FranchiseName = "沙丘系列", FranchiseOrder = 1, DedupKey = "f1" },
                new CandidateItem { InternalId = 2, Name = "Dune 2", MediaType = "Movie", CommunityRating = 8.4, ProductionYear = 2024, Genres = new List<string> { "科幻" }, People = new List<string> { "Villeneuve" }, LeadPerson = "Zendaya", FranchiseKey = "bs:10", FranchiseName = "沙丘系列", FranchiseOrder = 2, DedupKey = "f2" },
                new CandidateItem { InternalId = 3, Name = "Dune 3", MediaType = "Movie", CommunityRating = 8.6, ProductionYear = 2026, Genres = new List<string> { "科幻" }, People = new List<string> { "Villeneuve" }, LeadPerson = "Pugh", FranchiseKey = "bs:10", FranchiseName = "沙丘系列", FranchiseOrder = 3, DedupKey = "f3" },
                // Franchise B (user NEVER watched Part 1 -> Part 2 should be spoiler-guarded!)
                new CandidateItem { InternalId = 4, Name = "Matrix 1", MediaType = "Movie", CommunityRating = 8.5, ProductionYear = 1999, Genres = new List<string> { "动作" }, LeadPerson = "Keanu1", FranchiseKey = "bs:20", FranchiseName = "黑客帝国", FranchiseOrder = 1, DedupKey = "f4" },
                new CandidateItem { InternalId = 5, Name = "Matrix 2", MediaType = "Movie", CommunityRating = 8.9, ProductionYear = 2003, Genres = new List<string> { "动作" }, LeadPerson = "Keanu2", FranchiseKey = "bs:20", FranchiseName = "黑客帝国", FranchiseOrder = 2, DedupKey = "f5" },
                // Filmography gap: user favorited 2 Kore-eda films -> unwatched Kore-eda film (8) should be tagged & boosted!
                new CandidateItem { InternalId = 6, Name = "Kore-eda Old 1", MediaType = "Movie", CommunityRating = 8.4, ProductionYear = 2013, Genres = new List<string> { "家庭" }, People = new List<string> { "A1", "是枝裕和" }, LeadPerson = "A1", DedupKey = "f6" },
                new CandidateItem { InternalId = 7, Name = "Kore-eda Old 2", MediaType = "Movie", CommunityRating = 8.5, ProductionYear = 2018, Genres = new List<string> { "家庭" }, People = new List<string> { "A2", "是枝裕和" }, LeadPerson = "A2", DedupKey = "f7" },
                new CandidateItem { InternalId = 8, Name = "Kore-eda Unwatched", MediaType = "Movie", CommunityRating = 8.3, ProductionYear = 2015, Genres = new List<string> { "剧情" }, People = new List<string> { "A3", "是枝裕和" }, LeadPerson = "A3", DedupKey = "f8" },
                // Filler
                new CandidateItem { InternalId = 9, Name = "Plain Film", MediaType = "Movie", CommunityRating = 8.3, ProductionYear = 2016, Genres = new List<string> { "喜剧" }, LeadPerson = "X1", DedupKey = "f9" },
            };

            var interactions = new List<UserInteraction>
            {
                new UserInteraction { UserId = "u1", ItemInternalId = 1, Played = true, PlayCount = 1, LastPlayedDateUtc = today.AddDays(-20) },
                new UserInteraction { UserId = "u1", ItemInternalId = 6, IsFavorite = true, Played = true, PlayCount = 1, LastPlayedDateUtc = today.AddDays(-50) },
                new UserInteraction { UserId = "u1", ItemInternalId = 7, IsFavorite = true, Played = true, PlayCount = 1, LastPlayedDateUtc = today.AddDays(-40) },
            };

            var rule = new PickRule
            {
                Id = "v5_franchise",
                Name = "V5 Franchise",
                MediaTypes = "Movie",
                MinRating = 8.0,
                Count = 3,
                CooldownDays = 0,
                MaxPerLeadPerson = 1,
                SelectionMode = "SmartTaste",
                EnableRichDimensions = true,
                ExplorationPercent = 0,
                DiversityStrength = 0.25,
            };

            var unwatchedPool = items.Where(x => x.InternalId != 1 && x.InternalId != 6 && x.InternalId != 7).ToList();
            var res = SelectionEngine.SelectDailyItems(
                rule,
                unwatchedPool,
                null,
                today,
                forceRotate: false,
                customSeed: 77,
                profileContextItems: items,
                interactions: interactions,
                targetUserId: "u1");

            Assert.Equal(3, res.Selected.Count);
            var dune2 = res.Selected.FirstOrDefault(x => x.InternalId == 2);
            var koreeda = res.Selected.FirstOrDefault(x => x.InternalId == 8);
            Assert.NotNull(dune2);
            Assert.True(dune2.IsFranchiseNext);
            Assert.NotNull(koreeda);
            Assert.Equal("是枝裕和", koreeda.FilmographyGapCreator);
            // Spoiler guard keeps Dune 3 & Matrix 2 out when Part 2/Part 1 not yet watched!
            Assert.DoesNotContain(res.Selected, x => x.InternalId == 3);
            Assert.DoesNotContain(res.Selected, x => x.InternalId == 5);
        }

        [Fact]
        public void SmartTasteV5_AntiBubbleWildcard_SeasonalMemory_Weather_Tmdb_And_Festival()
        {
            // May = Cannes Film Festival Season
            var today = new DateTime(2026, 5, 15);
            var cal = CalendarContext.Build(today);
            Assert.Equal("戛纳电影节季", cal.FestivalLabel);

            var oscar = CalendarContext.Build(new DateTime(2026, 2, 20));
            Assert.Equal("奥斯卡颁奖季", oscar.FestivalLabel);

            var items = new List<CandidateItem>
            {
                // User only ever watched North American Sci-Fi & Action in 2010s
                new CandidateItem { InternalId = 1, Name = "Watched SciFi 1", MediaType = "Movie", CommunityRating = 8.2, ProductionYear = 2015, Region = "北美", Genres = new List<string> { "科幻", "动作" }, LeadPerson = "P1", DedupKey = "w1" },
                // Prior-year May memory: watched a Mystery Crime film in May 2025!
                new CandidateItem { InternalId = 2, Name = "May 2025 Noir", MediaType = "Movie", CommunityRating = 8.3, ProductionYear = 2017, Region = "北美", Genres = new List<string> { "悬疑", "犯罪" }, LeadPerson = "P2", DedupKey = "w2" },
                // Candidate matching prior-year May memory + Rainy Weather mood
                new CandidateItem { InternalId = 3, Name = "Rainy Noir Candidate", MediaType = "Movie", CommunityRating = 8.3, ProductionYear = 2018, Region = "北美", Genres = new List<string> { "悬疑", "犯罪" }, LeadPerson = "P3", DedupKey = "w3" },
                // Candidate matching TMDB Weekly Trending
                new CandidateItem { InternalId = 4, Name = "TMDB Trending Hit", MediaType = "Movie", CommunityRating = 8.3, ProductionYear = 2025, Region = "北美", Genres = new List<string> { "动作" }, LeadPerson = "P4", TmdbKey = "Movie:555001", DedupKey = "w4" },
                // Anti-Bubble Wildcard: Top-5% 9.4 masterpiece in unseen genre ("纪录片") & unseen region ("欧洲")!
                new CandidateItem { InternalId = 5, Name = "Unseen European Masterpiece", MediaType = "Movie", CommunityRating = 9.4, ProductionYear = 1994, Region = "欧洲", Genres = new List<string> { "纪录片" }, LeadPerson = "P5", DedupKey = "w5" },
                // Series Catch-up candidate
                new CandidateItem { InternalId = 6, Name = "Paused Great Series", MediaType = "Series", CommunityRating = 8.5, ProductionYear = 2022, Region = "北美", Genres = new List<string> { "科幻" }, LeadPerson = "P6", IsSeriesCatchup = true, SeriesCatchupNote = "已追 5 集，剧集有新季更新", DedupKey = "w6" },
                // Upgrade Rewatch candidate
                new CandidateItem { InternalId = 7, Name = "4K DV Remaster Classic", MediaType = "Movie", CommunityRating = 8.4, ProductionYear = 2008, Region = "北美", Genres = new List<string> { "动作" }, LeadPerson = "P7", QualitySpecScore = 0.85, QualityBadge = "4K/杜比视界", IsUpgradeRewatch = true, DedupKey = "w7" },
                // Fillers
                new CandidateItem { InternalId = 8, Name = "Filler 1", MediaType = "Movie", CommunityRating = 8.0, ProductionYear = 2016, Region = "北美", Genres = new List<string> { "动作" }, LeadPerson = "P8", DedupKey = "w8" },
                new CandidateItem { InternalId = 9, Name = "Filler 2", MediaType = "Movie", CommunityRating = 8.0, ProductionYear = 2017, Region = "北美", Genres = new List<string> { "科幻" }, LeadPerson = "P9", DedupKey = "w9" },
                new CandidateItem { InternalId = 10, Name = "Filler 3", MediaType = "Movie", CommunityRating = 8.0, ProductionYear = 2018, Region = "北美", Genres = new List<string> { "动作" }, LeadPerson = "P10", DedupKey = "w10" },
            };

            var interactions = new List<UserInteraction>
            {
                new UserInteraction { UserId = "u1", ItemInternalId = 1, Played = true, PlayCount = 1, LastPlayedDateUtc = today.AddDays(-60) },
                new UserInteraction { UserId = "u1", ItemInternalId = 2, IsFavorite = true, Played = true, PlayCount = 1, LastPlayedDateUtc = new DateTime(2025, 5, 18, 0, 0, 0, DateTimeKind.Utc) },
            };

            var weather = Emby.DailyPicks.Services.ExternalSignalsClient.ParseOpenMeteoWeather(
                "{\"current\":{\"weather_code\":61,\"temperature_2m\":15.2}}", "上海");
            Assert.NotNull(weather);
            Assert.Equal("雨天氛围", weather.CategoryLabel);

            var tmdbKeys = Emby.DailyPicks.Services.ExternalSignalsClient.ParseTmdbTrendingKeys(
                "{\"results\":[{\"id\":555001,\"media_type\":\"movie\"},{\"id\":999002,\"media_type\":\"tv\"}]}");
            Assert.Contains("Movie:555001", tmdbKeys);
            Assert.Contains("Series:999002", tmdbKeys);

            var extCtx = new ExternalContextInfo
            {
                Weather = weather,
                TmdbTrendingKeys = tmdbKeys,
            };

            var rule = new PickRule
            {
                Id = "v5_all",
                Name = "V5 All Signals",
                MediaTypes = "Both",
                MovieRatioPercent = 0,
                MinRating = 8.0,
                Count = 5,
                CooldownDays = 0,
                MaxPerLeadPerson = 1,
                SelectionMode = "SmartTaste",
                EnableRichDimensions = true,
                AllowNostalgiaRewatch = true,
                ExplorationPercent = 20,
                DiversityStrength = 0.30,
            };

            var pool = items.Where(x => x.InternalId >= 3).ToList();
            var res = SelectionEngine.SelectDailyItems(
                rule,
                pool,
                null,
                today,
                forceRotate: false,
                customSeed: 99,
                profileContextItems: items,
                interactions: interactions,
                externalContext: extCtx,
                targetUserId: "u1");

            Assert.Equal(5, res.Selected.Count);
            var wild = res.Selected.FirstOrDefault(x => x.InternalId == 5);
            Assert.NotNull(wild);
            Assert.True(wild.IsAntiBubbleWildcard);

            var tmdbHit = res.Selected.FirstOrDefault(x => x.InternalId == 4);
            Assert.NotNull(tmdbHit);
            Assert.True(tmdbHit.IsTmdbTrending);

            var noir = res.Selected.FirstOrDefault(x => x.InternalId == 3);
            Assert.NotNull(noir);
            Assert.True(noir.IsSeasonalMemoryMatch);

            // Verify LLM prompt includes weather, festival, double-feature rule & v5.0 signals
            var prompt = LlmCurator.BuildUserPrompt(rule, res.Selected, new List<CandidateItem> { items[1] }, today, 5, null, extCtx);
            Assert.Contains("戛纳电影节季", prompt);
            Assert.Contains("weather_context", prompt);
            Assert.Contains("全网TMDB本周热播", prompt);
            Assert.Contains("反茧房拓圈", prompt);
            Assert.Contains("双片联映", LlmCurator.SystemPrompt);
        }

        [Fact]
        public void BayesianRating_Shrinks_LowVote_And_Uncorroborated_10_Outliers()
        {
            // 1. Top-level TMDB cache JSON parser ignores nested similar item vote_count
            var tmdbJson = "{\"id\":1368337,\"vote_average\":8.015,\"vote_count\":5139,\"similar\":{\"results\":[{\"id\":99,\"vote_count\":1}]}}";
            Assert.Equal(5139, Emby.DailyPicks.Services.VoteCountResolver.ParseTopLevelTmdbVoteCount(tmdbJson));

            // 2. NFO <votes> parser handles comma-formatted vote counts
            Assert.Equal(12345, Emby.DailyPicks.Services.VoteCountResolver.ParseNfoVotes("<movie><rating>9.1</rating><votes>12,345</votes></movie>"));

            // 3. IMDB Bayesian shrinkage: 2-vote 10.0 movie MUST lose to 25000-vote 9.3 Shawshank
            var poolMean = 7.6;
            var lowVoteTen = new CandidateItem { InternalId = 1, Name = "2-Vote 10.0", CommunityRating = 10.0, VoteCount = 2, DedupKey = "b1" };
            var shawshank = new CandidateItem { InternalId = 2, Name = "肖申克的救赎", CommunityRating = 9.3, CriticRating = 89, VoteCount = 25000, DedupKey = "b2" };
            var unverifiedTen = new CandidateItem { InternalId = 3, Name = "Uncorroborated 10.0", CommunityRating = 10.0, DedupKey = "b3" };
            var verifiedGodfather = new CandidateItem { InternalId = 4, Name = "教父", CommunityRating = 9.2, CriticRating = 97, DedupKey = "b4" };

            var effLow = SmartRecommender.ComputeBayesianRating(lowVoteTen, poolMean, out var lowOutlier);
            var effShaw = SmartRecommender.ComputeBayesianRating(shawshank, poolMean, out var shawOutlier);
            var effUnver = SmartRecommender.ComputeBayesianRating(unverifiedTen, poolMean, out var unverOutlier);
            var effGod = SmartRecommender.ComputeBayesianRating(verifiedGodfather, poolMean, out var godOutlier);

            Assert.True(lowOutlier);
            Assert.False(shawOutlier);
            Assert.True(unverOutlier);
            Assert.False(godOutlier);
            Assert.True(effShaw > effLow + 1.0, $"Expected Shawshank ({effShaw:F2}) >> 2-vote 10.0 ({effLow:F2})");
            Assert.True(effGod > effUnver + 1.0, $"Expected Godfather ({effGod:F2}) >> unverified 10.0 ({effUnver:F2})");

            // 4. TopRated mode ranks Shawshank & Godfather ahead of 10.0 outliers
            var rule = new PickRule
            {
                Id = "bayes_top",
                Name = "Top Bayesian",
                MediaTypes = "Movie",
                MinRating = 7.0,
                Count = 2,
                CooldownDays = 0,
                MaxPerLeadPerson = 0,
                SelectionMode = "TopRated",
            };
            var topRes = SelectionEngine.SelectDailyItems(
                rule,
                new List<CandidateItem> { lowVoteTen, shawshank, unverifiedTen, verifiedGodfather },
                null,
                new DateTime(2026, 12, 19),
                forceRotate: false,
                customSeed: 42);

            Assert.Equal(2, topRes.Selected.Count);
            Assert.Contains(topRes.Selected, x => x.InternalId == 2);
            Assert.Contains(topRes.Selected, x => x.InternalId == 4);
            Assert.DoesNotContain(topRes.Selected, x => x.InternalId == 1);
            Assert.DoesNotContain(topRes.Selected, x => x.InternalId == 3);

            // 5. Exact 10.0 without VoteCount/CriticRating STILL shrinks even if HasReviewCorroboration=true,
            //    and LlmCurator displays the calibrated effective rating instead of raw 10.0!
            var tenWithFlag = new CandidateItem
            {
                InternalId = 5,
                Name = "Inflated 10.0",
                CommunityRating = 10.0,
                HasReviewCorroboration = true,
                DedupKey = "b5",
            };
            var effTen = SmartRecommender.ComputeBayesianRating(tenWithFlag, poolMean, out var tenOutlier);
            tenWithFlag.EffectiveRating = effTen;
            tenWithFlag.IsLowVoteOutlier = tenOutlier;
            Assert.True(tenOutlier);
            Assert.True(effTen < 8.0, $"Expected 10.0 ceiling artifact to shrink < 8.0, got {effTen:F2}");

            var llmPrompt = LlmCurator.BuildUserPrompt(rule, new List<CandidateItem> { tenWithFlag }, null, new DateTime(2026, 12, 19), 1);
            Assert.DoesNotContain("\"rating\":10.0", llmPrompt);
            Assert.Contains("小样本虚高分已贝叶斯校准", llmPrompt);
        }

        [Fact]
        public void MiniJson_And_LlmCurator_Handle_DeepNesting_TrailingCommas_EmojiSurrogates_And_Hallucinations()
        {
            // 1. Deep nesting (> 64) must return null safely without StackOverflowException
            var deepJson = new string('[', 5000) + new string(']', 5000);
            Assert.Null(LlmCurator.MiniJson.Parse(deepJson));

            // 2. Trailing commas in LLM objects & arrays must NOT drop subsequent picks!
            var recalled = new List<CandidateItem>
            {
                new CandidateItem { InternalId = 101, Name = "Movie A", MediaType = "Movie", CommunityRating = 8.5, LeadPerson = "A" },
                new CandidateItem { InternalId = 102, Name = "Movie B", MediaType = "Movie", CommunityRating = 8.4, LeadPerson = "B" },
                new CandidateItem { InternalId = 103, Name = "Movie C", MediaType = "Movie", CommunityRating = 8.3, LeadPerson = "C" },
            };
            var trailingCommaJson = @"{
              ""theme"": ""尾逗号测试"",
              ""editorial"": ""测试尾逗号容错"",
              ""picks"": [
                {""id"": 101, ""reason"": ""理由1"",},
                {""id"": 102, ""reason"": ""理由2"",},
                {""id"": 103, ""reason"": ""理由3"",},
              ],
            }";
            var rule = new PickRule { Name = "T", MediaTypes = "Movie", Count = 3, MaxPerLeadPerson = 1, UseLlm = true };
            var outcome = LlmCurator.ParseAndValidate(trailingCommaJson, rule, recalled, 3);
            Assert.NotNull(outcome);
            Assert.Equal(3, outcome.Selected.Count);
            Assert.Contains(outcome.Selected, x => x.InternalId == 102);
            Assert.Contains(outcome.Selected, x => x.InternalId == 103);

            // 3. Reject mostly-hallucinated responses (< 50% valid)
            var mostlyHallucinated = @"{""theme"":""假"",""editorial"":""假"",""picks"":[{""id"":101},{""id"":991},{""id"":992},{""id"":993}]}";
            Assert.Null(LlmCurator.ParseAndValidate(mostlyHallucinated, rule, recalled, 3));

            // 4. Surrogate-pair-safe TrimSnippet never splits an emoji into a lone high surrogate
            var withEmoji = "abc🎬def";
            var trimmed = LlmCurator.TrimSnippet(withEmoji, 4); // index 3 is high surrogate of 🎬
            Assert.False(trimmed.Any(char.IsSurrogate), "TrimSnippet must not leave lone surrogates");
        }

        [Fact]
        public void CollaborativeFiltering_MultiSeedUser_IsNotCrushed_BySelfCoOccurrence()
        {
            var today = new DateTime(2026, 12, 19);
            var items = new List<CandidateItem>();
            // u1 watched 6 Sci-Fi movies (IDs 1..6)
            for (var i = 1; i <= 6; i++)
            {
                items.Add(new CandidateItem { InternalId = i, Name = $"Seed {i}", MediaType = "Movie", CommunityRating = 8.4, Genres = new List<string> { "科幻" }, LeadPerson = $"S{i}", DedupKey = $"s{i}" });
            }

            // Candidate 7: zero genre/cast overlap with u1, but co-favorited by 2 peers who also loved Seeds 1 & 2!
            items.Add(new CandidateItem { InternalId = 7, Name = "Peer CF Gem", MediaType = "Movie", CommunityRating = 8.4, Genres = new List<string> { "纪录片" }, LeadPerson = "Doc", DedupKey = "s7" });
            // Fillers (8..10) with identical rating
            for (var i = 8; i <= 10; i++)
            {
                items.Add(new CandidateItem { InternalId = i, Name = $"Filler {i}", MediaType = "Movie", CommunityRating = 8.4, Genres = new List<string> { $"G{i}" }, LeadPerson = $"F{i}", DedupKey = $"s{i}" });
            }

            var interactions = new List<UserInteraction>();
            for (var i = 1; i <= 6; i++)
            {
                interactions.Add(new UserInteraction { UserId = "u1", ItemInternalId = i, IsFavorite = true, Played = true, PlayCount = 2, LastPlayedDateUtc = today.AddDays(-5) });
            }

            foreach (var peer in new[] { "u2", "u3" })
            {
                interactions.Add(new UserInteraction { UserId = peer, ItemInternalId = 1, IsFavorite = true, Played = true, PlayCount = 1 });
                interactions.Add(new UserInteraction { UserId = peer, ItemInternalId = 2, IsFavorite = true, Played = true, PlayCount = 1 });
                interactions.Add(new UserInteraction { UserId = peer, ItemInternalId = 7, IsFavorite = true, Played = true, PlayCount = 1 });
            }

            var rule = new PickRule
            {
                Id = "cf_multi",
                Name = "CF Multi",
                MediaTypes = "Movie",
                MinRating = 8.0,
                Count = 1,
                CooldownDays = 0,
                SelectionMode = "SmartTaste",
                ExplorationPercent = 0,
                DiversityStrength = 0.2,
            };

            var pool = items.Where(x => x.InternalId >= 7).ToList();
            var res = SelectionEngine.SelectDailyItems(rule, pool, null, today, false, customSeed: 11, profileContextItems: items, interactions: interactions, targetUserId: "u1");
            Assert.Single(res.Selected);
            Assert.Equal(7, res.Selected[0].InternalId);
        }

        [Fact]
        public void FranchiseOrder_MultiVersionDuplicate_And_ZeroCrossUserMutationLeak()
        {
            var today = new DateTime(2026, 12, 19);
            var items = new List<CandidateItem>
            {
                // Duplicate versions of Part 1 (both FranchiseOrder = 1)
                new CandidateItem { InternalId = 10, Name = "Dune 1 (1080p)", MediaType = "Movie", CommunityRating = 8.5, Genres = new List<string> { "科幻" }, LeadPerson = "L1", FranchiseKey = "bs:1", FranchiseName = "沙丘", FranchiseOrder = 1, DedupKey = "d1" },
                new CandidateItem { InternalId = 11, Name = "Dune 1 (4K)", MediaType = "Movie", CommunityRating = 8.5, Genres = new List<string> { "科幻" }, LeadPerson = "L1", FranchiseKey = "bs:1", FranchiseName = "沙丘", FranchiseOrder = 1, DedupKey = "d1" },
                new CandidateItem { InternalId = 12, Name = "Dune 2", MediaType = "Movie", CommunityRating = 8.6, Genres = new List<string> { "科幻" }, LeadPerson = "L2", FranchiseKey = "bs:1", FranchiseName = "沙丘", FranchiseOrder = 2, DedupKey = "d2" },
                new CandidateItem { InternalId = 13, Name = "Plain", MediaType = "Movie", CommunityRating = 8.4, Genres = new List<string> { "剧情" }, LeadPerson = "L3", DedupKey = "d3" },
            };

            var interactions = new List<UserInteraction>
            {
                // u1 watched Dune 1 1080p (id=10) -> Dune 2 (id=12) MUST be IsFranchiseNext, NOT spoiler!
                new UserInteraction { UserId = "u1", ItemInternalId = 10, Played = true, PlayCount = 1, LastPlayedDateUtc = today.AddDays(-2) },
            };

            var ruleU1 = new PickRule { Id = "fr1", Name = "U1", MediaTypes = "Movie", MinRating = 8.0, Count = 2, CooldownDays = 0, SelectionMode = "SmartTaste", ExplorationPercent = 0 };
            var unwatchedU1 = items.Where(x => x.InternalId >= 11).ToList();
            var resU1 = SelectionEngine.SelectDailyItems(ruleU1, unwatchedU1, null, today, false, customSeed: 5, profileContextItems: items, interactions: interactions, targetUserId: "u1");

            var dune2 = resU1.Selected.FirstOrDefault(x => x.InternalId == 12);
            Assert.NotNull(dune2);
            Assert.True(dune2.IsFranchiseNext);
            Assert.False(dune2.IsFranchiseSpoiler);

            // Original caller item (items[2]) MUST NOT have been mutated in-place!
            Assert.False(items[2].IsFranchiseNext);
            Assert.False(items[2].IsFranchiseSpoiler);
        }

        [Fact]
        public void SelectionEngine_Preserves_UserPicks_CooldownBoundary_And_FreshPool()
        {
            var catalog = BuildSampleCatalog().Where(x => x.MediaType == "Movie").Take(12).ToList();
            var prevHist = new RuleHistory
            {
                LastDate = "2026-12-18",
                RecentKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    [catalog[0].DedupKey] = "2026-12-17", // 2 days old -> expired when CooldownDays = 2 on 2026-12-19!
                    [catalog[1].DedupKey] = "2026-12-18", // 1 day old -> still in cooldown
                },
                UserPicks = new Dictionary<string, UserPickSlate>(StringComparer.OrdinalIgnoreCase)
                {
                    ["u1"] = new UserPickSlate { LastDate = "2026-12-18", ItemIds = new List<long> { 1, 2 } },
                },
            };

            var rule = new PickRule
            {
                Id = "cd1",
                Name = "Cooldown Check",
                MediaTypes = "Movie",
                MinRating = 0,
                Count = 5,
                CooldownDays = 2,
                MaxPerLeadPerson = 0,
                SelectionMode = "Random",
            };

            var res = SelectionEngine.SelectDailyItems(rule, catalog, prevHist, new DateTime(2026, 12, 19), false, customSeed: 12);
            Assert.True(res.Rotated);
            // UserPicks MUST be preserved on UpdatedHistory!
            Assert.True(res.UpdatedHistory.UserPicks.ContainsKey("u1"));
            // catalog[0] (2 days old, CooldownDays=2) is expired -> freshPoolCount == 11 (only catalog[1] blocked!)
            Assert.Equal(11, res.FreshPoolCount);
            Assert.DoesNotContain(res.Selected, x => x.InternalId == catalog[1].InternalId);
        }

        [Fact]
        public void Bayesian_CriticRatingLowPercent_CalendarBoundaries_And_SecurityChecks()
        {
            // 1. Rotten Tomatoes 9% (CriticRating=9) MUST be treated as 0.9, NOT 9.0!
            var panned = new CandidateItem { InternalId = 1, CommunityRating = 5.0, CriticRating = 9, VoteCount = 200 };
            var effPanned = SmartRecommender.ComputeBayesianRating(panned, 7.5);
            Assert.True(effPanned < 5.5, $"9% RT movie must not get boosted to 9.0! got {effPanned:F2}");

            // 2. VoteCount == 0 is treated as unknown, not literal 0 votes
            var zeroVc = new CandidateItem { InternalId = 2, CommunityRating = 8.8, CriticRating = 90, VoteCount = 0 };
            var effZero = SmartRecommender.ComputeBayesianRating(zeroVc, 7.5);
            Assert.True(effZero > 8.5, $"VoteCount=0 with CriticRating=90 should stay high, got {effZero:F2}");

            // 3. Calendar year-boundary & leap-year fixes + Region word boundary
            var dec28Anniv = CalendarContext.ComputeAnniversaryNote(new DateTime(2006, 1, 1), 2006, new DateTime(2026, 12, 28));
            Assert.DoesNotContain("20周年", dec28Anniv); // 2027-01-01 is 21st anniversary (not milestone)
            Assert.False(CalendarContext.IsBirthdayNear(new DateTime(1990, 1, 4), new DateTime(2024, 12, 31), windowDays: 3)); // 4 days away in leap year 2024!
            Assert.Equal("", CalendarContext.NormalizeRegion(new[] { "Jerusalem" })); // must NOT match "usa"!
            Assert.Equal("", CalendarContext.NormalizeRegion(new[] { "Fukuoka" }));   // must NOT match "uk"!
            Assert.Equal("北美", CalendarContext.NormalizeRegion(new[] { "USA" }));
            Assert.Equal("欧洲", CalendarContext.NormalizeRegion(new[] { "UK" }));
            Assert.NotEmpty(CalendarContext.LookupPrestigeAward("Movie:238")); // The Godfather

            // 4. LlmClient SSRF validation & secret scrubbing
            Assert.False(Emby.DailyPicks.Services.LlmClient.TryValidateBaseUrl("http://127.0.0.1:8096/emby/System/Restart?x=/chat/completions", out _, out _));
            Assert.False(Emby.DailyPicks.Services.LlmClient.TryValidateBaseUrl("http://169.254.169.254/latest/meta-data", out _, out _));
            Assert.True(Emby.DailyPicks.Services.LlmClient.TryValidateBaseUrl("http://127.0.0.1:11434", out _, out _));
            var scrubbed = Emby.DailyPicks.Services.LlmClient.SanitizeError("Failed https://api.themoviedb.org/3/x?api_key=SECRET123456", "SECRET123456");
            Assert.DoesNotContain("SECRET123456", scrubbed);
        }

        [Fact]
        public void V6_ImdbStream_TheatricalPrequel_WatchlistRss_And_PaletteCleanser()
        {
            // 1. IMDb TSV streaming filter retains ONLY local library IDs
            var tsv = "tconst\taverageRating\tnumVotes\ntt0111161\t9.3\t2900000\ntt9999999\t4.0\t12\ntt0068646\t9.2\t2000000\n";
            var needed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "tt0111161", "tt0068646" };
            var imdbMap = Emby.DailyPicks.Services.ImdbDatasetStore.ParseFilteredTsvStream(new System.IO.StringReader(tsv), needed);
            Assert.Equal(2, imdbMap.Count);
            Assert.Equal(2900000, imdbMap["tt0111161"].Votes);
            Assert.False(imdbMap.ContainsKey("tt9999999"));

            // 2. Local TMDB JSON extracts vote_count + belongs_to_collection + keywords without DOM bloat
            var tmdbJson = "{\"id\":27205,\"vote_count\":35000,\"belongs_to_collection\":{\"id\":99,\"name\":\"Dune Collection\"},\"keywords\":{\"keywords\":[{\"id\":1,\"name\":\"time loop\"},{\"id\":2,\"name\":\"heist\"}]}}";
            var meta = Emby.DailyPicks.Services.VoteCountResolver.ParseTmdbCacheJson(tmdbJson);
            Assert.NotNull(meta);
            Assert.Equal(35000, meta.VoteCount);
            Assert.Equal("99", meta.CollectionId);
            Assert.Contains("time loop", meta.Keywords);

            // 3. Theatrical now_playing prequel stem + Letterboxd RSS Watchlist
            var theatrical = new TheatricalContextInfo();
            Emby.DailyPicks.Services.ExternalSignalsClient.ParseTmdbTheatricalResults(
                "{\"results\":[{\"id\":99999,\"title\":\"疯狂动物城2\",\"original_title\":\"Zootopia 2\"}]}", theatrical);
            Assert.True(theatrical.NormalizedTitles.ContainsKey("疯狂动物城"));

            var wl = new WatchlistContextInfo();
            Emby.DailyPicks.Services.ExternalSignalsClient.ParseWatchlistRssXml(
                "<rss xmlns:tmdb=\"https://themoviedb.org\"><channel><item><title>想看 盗梦空间 (2010)</title><tmdb:movieId>27205</tmdb:movieId></item></channel></rss>", wl);
            Assert.Contains("Movie:27205", wl.TmdbKeys);
            Assert.Contains("盗梦空间", wl.NormalizedTitles);

            // 4. Binge-Fatigue Palette Cleanser for a single user who watched consecutive dark crime films
            var today = new DateTime(2026, 12, 19);
            var catalog = new List<CandidateItem>
            {
                new CandidateItem { InternalId = 1, Name = "Dark 1", MediaType = "Movie", CommunityRating = 8.4, Genres = new List<string> { "犯罪", "悬疑" }, LeadPerson = "D1", DedupKey = "c1" },
                new CandidateItem { InternalId = 2, Name = "Dark 2", MediaType = "Movie", CommunityRating = 8.4, Genres = new List<string> { "惊悚", "犯罪" }, LeadPerson = "D2", DedupKey = "c2" },
                new CandidateItem { InternalId = 3, Name = "SciFi Suspense", MediaType = "Movie", CommunityRating = 8.6, Genres = new List<string> { "科幻", "悬疑" }, LeadPerson = "D3", DedupKey = "c3" },
                new CandidateItem { InternalId = 5, Name = "Light Comedy", MediaType = "Movie", CommunityRating = 8.3, RuntimeMinutes = 92, Genres = new List<string> { "喜剧", "音乐" }, LeadPerson = "D5", DedupKey = "c5" },
            };
            for (var i = 6; i <= 14; i++)
            {
                catalog.Add(new CandidateItem { InternalId = i, Name = $"Filler {i}", MediaType = "Movie", CommunityRating = 8.0, RuntimeMinutes = 130, Genres = new List<string> { "历史" }, LeadPerson = $"F{i}", DedupKey = $"c{i}" });
            }

            var interactions = new List<UserInteraction>
            {
                new UserInteraction { UserId = "u1", ItemInternalId = 1, IsFavorite = true, Played = true, PlayCount = 1, LastPlayedDateUtc = today.AddDays(-2) },
                new UserInteraction { UserId = "u1", ItemInternalId = 2, IsFavorite = true, Played = true, PlayCount = 1, LastPlayedDateUtc = today.AddDays(-1) },
            };

            var rule = new PickRule
            {
                Id = "cleanser_v6",
                Name = "为你推荐",
                MediaTypes = "Movie",
                MinRating = 7.5,
                Count = 8,
                CooldownDays = 0,
                SelectionMode = "SmartTaste",
                EnableRichDimensions = true,
                ExplorationPercent = 20,
            };

            var unwatchedPool = catalog.Where(x => x.InternalId > 2).ToList();
            var res = SelectionEngine.SelectDailyItems(rule, unwatchedPool, null, today, false, customSeed: 21, profileContextItems: catalog, interactions: interactions, nowUtcOverride: today, targetUserId: "u1");
            Assert.Equal(8, res.Selected.Count);
            Assert.Contains(res.Selected, x => x.InternalId == 5); // Palette Cleanser included!
        }

        [Fact]
        public void Weekday_MixedRatio_PreservesExact5050_WithSpecialSlots()
        {
            var wednesday = new DateTime(2026, 12, 16); // Weekday -> triggers <=95m runtime budget slot
            var items = new List<CandidateItem>();
            for (var i = 1; i <= 12; i++)
            {
                items.Add(new CandidateItem
                {
                    InternalId = i,
                    Name = $"Movie {i}",
                    MediaType = "Movie",
                    CommunityRating = i == 1 ? 8.8 : 8.2,
                    CriticRating = i == 1 ? 55 : 85, // Movie 1 triggers divergence slot too
                    VoteCount = 5000,
                    RuntimeMinutes = i <= 4 ? 88 : 130, // Movies 1..4 trigger <=95m light-watch slot
                    Genres = new List<string> { i % 2 == 0 ? "喜剧" : "科幻" },
                    LeadPerson = $"MLead{i}",
                    DedupKey = $"wm{i}",
                });
            }

            for (var i = 101; i <= 112; i++)
            {
                items.Add(new CandidateItem
                {
                    InternalId = i,
                    Name = $"Series {i}",
                    MediaType = "Series",
                    CommunityRating = 8.4,
                    VoteCount = 4000,
                    Genres = new List<string> { "剧情" },
                    LeadPerson = $"SLead{i}",
                    DedupKey = $"ws{i}",
                });
            }

            var rule = new PickRule
            {
                Id = "weekday_mix",
                Name = "Weekday 50/50",
                MediaTypes = "Both",
                MovieRatioPercent = 50,
                MinRating = 7.5,
                Count = 12,
                CooldownDays = 0,
                SelectionMode = "SmartTaste",
                EnableRichDimensions = true,
                ExplorationPercent = 25,
            };

            var res = SelectionEngine.SelectDailyItems(rule, items, null, wednesday, false, customSeed: 77, nowUtcOverride: wednesday);
            Assert.Equal(12, res.Selected.Count);
            Assert.Equal(6, res.Selected.Count(x => x.MediaType == "Movie"));
            Assert.Equal(6, res.Selected.Count(x => x.MediaType == "Series"));
        }

        [Fact]
        public void BayesianRating_LowVoteLocalTen_DoesNotInheritHighImdbVotes()
        {
            var item = new CandidateItem
            {
                InternalId = 999,
                Name = "Skewed Local 10",
                CommunityRating = 10.0,
                VoteCount = 2,
                ImdbRating = 6.0,
                ImdbVotes = 50000,
            };

            var eff = SmartRecommender.ComputeBayesianRating(item, poolMeanRating: 7.5);
            Assert.True(eff < 7.0, $"2-vote local 10.0 must weight heavily toward 50k-vote IMDb 6.0 (~6.6), got {eff:F2}");
            Assert.True(eff > 6.2, $"Expected weighted rating near 6.6, got {eff:F2}");
        }

        [Fact]
        public void LlmCurator_RejectsSinglePick_ForLargeTargetCount()
        {
            var recalled = new List<CandidateItem>();
            for (var i = 1; i <= 15; i++)
            {
                recalled.Add(new CandidateItem { InternalId = i, Name = $"Film {i}", MediaType = "Movie", CommunityRating = 8.3, LeadPerson = $"L{i}" });
            }

            var rule = new PickRule { Name = "Big", MediaTypes = "Movie", Count = 10, MaxPerLeadPerson = 1, UseLlm = true };
            var singlePickJson = @"{""theme"":""偷懒"",""editorial"":""只选一部"",""picks"":[{""id"":1,""reason"":""唯一一部""}]}";
            Assert.Null(LlmCurator.ParseAndValidate(singlePickJson, rule, recalled, targetCount: 10));
        }

        [Fact]
        public void SameDayIdempotency_WorksWhenEligiblePoolSmallerThanRuleCount()
        {
            var today = new DateTime(2026, 12, 19);
            var catalog = new List<CandidateItem>();
            for (var i = 1; i <= 5; i++)
            {
                catalog.Add(new CandidateItem { InternalId = i, Name = $"Small {i}", MediaType = "Movie", CommunityRating = 8.5, LeadPerson = $"S{i}", DedupKey = $"sm{i}" });
            }

            var rule = new PickRule { Id = "small_pool", Name = "Small Pool", MediaTypes = "Movie", MinRating = 7.0, Count = 20, CooldownDays = 10, SelectionMode = "Random" };
            var first = SelectionEngine.SelectDailyItems(rule, catalog, null, today, forceRotate: false, customSeed: 1);
            Assert.True(first.Rotated);
            Assert.Equal(5, first.Selected.Count);

            var second = SelectionEngine.SelectDailyItems(rule, catalog, first.UpdatedHistory, today, forceRotate: false, customSeed: 999);
            Assert.False(second.Rotated);
            Assert.Equal(first.Selected.Select(x => x.InternalId), second.Selected.Select(x => x.InternalId));
        }

        [Fact]
        public void ExternalSignals_WatchlistRss_SkipsWatchedAndDtd_And_FranchiseStemCleansSuffixes()
        {
            // 1. Watchlist RSS skips Douban "看过" & Letterboxd <watchedDate>, retains unwatched "想看"
            var wl = new WatchlistContextInfo();
            var rssXml =
                "<rss xmlns:tmdb=\"https://themoviedb.org\" xmlns:letterboxd=\"https://letterboxd.com\">" +
                "<channel>" +
                "<item><title>看过 盗梦空间</title><tmdb:movieId>27205</tmdb:movieId></item>" +
                "<item><title>想看 星际穿越 (2014)</title><tmdb:movieId>157336</tmdb:movieId></item>" +
                "<item><title>Dune, 2021</title><letterboxd:watchedDate>2026-01-01</letterboxd:watchedDate><tmdb:movieId>438631</tmdb:movieId></item>" +
                "</channel></rss>";
            Emby.DailyPicks.Services.ExternalSignalsClient.ParseWatchlistRssXml(rssXml, wl);
            Assert.DoesNotContain("Movie:27205", wl.TmdbKeys);
            Assert.DoesNotContain("Movie:438631", wl.TmdbKeys);
            Assert.Contains("Movie:157336", wl.TmdbKeys);
            Assert.Contains("星际穿越", wl.NormalizedTitles);

            // 2. Rejects XML with DTD / entity expansion safely (XXE & Billion Laughs guard)
            var dtdWl = new WatchlistContextInfo();
            var dtdXml = "<!DOCTYPE lolz [<!ENTITY lol \"lol\">]><rss><channel><item><title>想看 &lol;</title></item></channel></rss>";
            Emby.DailyPicks.Services.ExternalSignalsClient.ParseWatchlistRssXml(dtdXml, dtdWl);
            Assert.Empty(dtdWl.NormalizedTitles);

            // 3. ExtractFranchiseStem strips "Collection" / "（系列）" and rejects short ASCII stopwords
            Assert.Equal("dune", Emby.DailyPicks.Services.ExternalSignalsClient.ExtractFranchiseStem("Dune Collection"));
            Assert.Equal("沙丘", Emby.DailyPicks.Services.ExternalSignalsClient.ExtractFranchiseStem("沙丘（系列）"));
            Assert.Equal(string.Empty, Emby.DailyPicks.Services.ExternalSignalsClient.ExtractFranchiseStem("The"));
            Assert.Equal(string.Empty, Emby.DailyPicks.Services.ExternalSignalsClient.ExtractFranchiseStem("Up"));
        }

        [Fact]
        public void EmbyNative_BacklogFreshnessCurve_RescuesForgottenHoardedItems()
        {
            var now = new DateTime(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);
            var justAdded = new CandidateItem { InternalId = 1, DateCreatedUtc = now.AddDays(-2) };
            var rampDay10 = new CandidateItem { InternalId = 2, DateCreatedUtc = now.AddDays(-10) };
            var backlogDay30 = new CandidateItem { InternalId = 3, DateCreatedUtc = now.AddDays(-30) };
            var oldDay240 = new CandidateItem { InternalId = 4, DateCreatedUtc = now.AddDays(-240) };

            var fJust = SmartRecommender.ComputeEmbyBacklogFreshness(justAdded, now);
            var fRamp = SmartRecommender.ComputeEmbyBacklogFreshness(rampDay10, now);
            var fBacklog = SmartRecommender.ComputeEmbyBacklogFreshness(backlogDay30, now);
            var fOld = SmartRecommender.ComputeEmbyBacklogFreshness(oldDay240, now);

            Assert.Equal(0.32, fJust, 3);
            Assert.True(fRamp > fJust && fRamp < fBacklog);
            Assert.True(fBacklog > 0.90 && fBacklog <= 1.0);
            Assert.True(fOld >= 0.20 && fOld < fBacklog);
        }

        [Fact]
        public void EmbyNative_DiscoveryBoostTag_ExemptsFreshPenaltyAndSurfacesInSmartTaste()
        {
            var now = new DateTime(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);
            var userDownload = new CandidateItem
            {
                InternalId = 10,
                Name = "用户自下新片",
                MediaType = "Movie",
                CommunityRating = 8.0,
                VoteCount = 1500,
                ProductionYear = 2025,
                DateCreatedUtc = now.AddDays(-1),
                Genres = new List<string> { "剧情" },
                Tags = new List<string>(),
            };
            var autoDiscovered = new CandidateItem
            {
                InternalId = 11,
                Name = "智能淘片新入库",
                MediaType = "Movie",
                CommunityRating = 8.0,
                VoteCount = 1500,
                ProductionYear = 2025,
                DateCreatedUtc = now.AddDays(-1),
                Genres = new List<string> { "剧情" },
                Tags = new List<string> { "智能淘片：5人常看《仙逆》关联高分" },
            };
            var expiredAutoDiscovered = new CandidateItem
            {
                InternalId = 12,
                Name = "超过14天的旧淘片",
                MediaType = "Movie",
                CommunityRating = 8.0,
                VoteCount = 1500,
                ProductionYear = 2025,
                DateCreatedUtc = now.AddDays(-20),
                Genres = new List<string> { "剧情" },
                Tags = new List<string> { "智能淘片" },
            };

            Assert.True(SmartRecommender.TryExtractDiscoveryBoost(autoDiscovered, "智能淘片", out var extractedReason));
            Assert.Equal("5人常看《仙逆》关联高分", extractedReason);
            Assert.True(SmartRecommender.TryExtractDiscoveryBoost(
                new CandidateItem { Tags = new List<string> { "智能淘片:已追完前作第2季开播" } },
                "智能淘片",
                out var asciiReason));
            Assert.Equal("已追完前作第2季开播", asciiReason);
            Assert.False(SmartRecommender.TryExtractDiscoveryBoost(
                new CandidateItem { Tags = new List<string> { "智能淘片加强版" } },
                "智能淘片",
                out _));

            Assert.Equal(0.32, SmartRecommender.ComputeEmbyBacklogFreshness(userDownload, now, "智能淘片"), 3);
            Assert.Equal(1.0, SmartRecommender.ComputeEmbyBacklogFreshness(autoDiscovered, now, "智能淘片"), 3);
            // Multi-season Series / old-mtime PT files carrying the active tag still get 1.0 until the tagger removes it
            Assert.Equal(1.0, SmartRecommender.ComputeEmbyBacklogFreshness(expiredAutoDiscovered, now, "智能淘片"), 3);
            // Disabled when tag is empty
            Assert.Equal(0.32, SmartRecommender.ComputeEmbyBacklogFreshness(autoDiscovered, now, string.Empty), 3);

            // End-to-end SmartTaste selection surfaces auto-discovered tagged item with reason carried in SignalHit.Label
            var rule = new PickRule
            {
                Name = "今日推荐",
                SelectionMode = "SmartTaste",
                Count = 1,
                CooldownDays = 0,
                EnableRichDimensions = true,
            };
            var ext = new ExternalContextInfo { DiscoveryBoostTag = "智能淘片" };
            var res = SelectionEngine.SelectDailyItems(
                rule,
                new List<CandidateItem> { userDownload, autoDiscovered },
                existingHistory: null,
                todayLocal: now.Date,
                forceRotate: true,
                customSeed: 42,
                externalContext: ext,
                nowUtcOverride: now);

            Assert.Single(res.Selected);
            Assert.Equal(11, res.Selected[0].InternalId);
            Assert.Contains(res.Selected[0].SignalHits, s => s.Code == "auto_discovered" && s.Label == "智能淘片新入库(5人常看《仙逆》关联高分)");
        }

        [Fact]
        public void ManualMarkedWatch_DistinguishedViaActivityLog_ExcludedFromPostBingeAndLowerWeight()
        {
            // 1. Verify CN / HK / TW / EN Emby 4.8–4.11+ ActivityLog parser
            Assert.True(Emby.DailyPicks.Services.DailyPicksService.TryParseActivityPlayback(
                "VideoPlaybackStopped",
                "alice 在 iPad 上停止播放 武林外传 - 邢捕头勇破杀鸡案",
                out var cnUser,
                out var cnTitle));
            Assert.Equal("alice", cnUser);
            Assert.Equal("武林外传 - 邢捕头勇破杀鸡案", cnTitle);

            Assert.True(Emby.DailyPicks.Services.DailyPicksService.TryParseActivityPlayback(
                "VideoPlayback",
                "Alice is playing Murder on the Orient Express on Apple TV",
                out var enUser,
                out var enTitle));
            Assert.Equal("Alice", enUser);
            Assert.Equal("Murder on the Orient Express", enTitle);

            Assert.True(Emby.DailyPicks.Services.DailyPicksService.TryParseActivityPlayback(
                "playback.start",
                "compat_tester 在 CompatTestTV 上开始播放 “骗骗”喜欢你",
                out var u410Start,
                out var t410Start));
            Assert.Equal("compat_tester", u410Start);
            Assert.Equal("“骗骗”喜欢你", t410Start);

            Assert.True(Emby.DailyPicks.Services.DailyPicksService.TryParseActivityPlayback(
                "playback.stop",
                "CompatTestTV 上 compat_tester 已停止播放 命运石之门 - S0, Ep1 - 横行跋扈的漫游廦",
                out var u410Stop,
                out var t410Stop));
            Assert.Equal("compat_tester", u410Stop);
            Assert.Equal("命运石之门 - S0, Ep1 - 横行跋扈的漫游廦", t410Stop);

            Assert.True(Emby.DailyPicks.Services.DailyPicksService.TryParseActivityPlayback(
                "playback.stop",
                "alice 已在 Apple TV 上完成播放 沙丘",
                out var uHk,
                out var tHk));
            Assert.Equal("alice", uHk);
            Assert.Equal("沙丘", tHk);

            Assert.True(Emby.DailyPicks.Services.DailyPicksService.TryParseActivityPlayback(
                "playback.stop",
                "bob 已經在 Infuse 停止播放 奧本海默",
                out var uTw,
                out var tTw));
            Assert.Equal("bob", uTw);
            Assert.Equal("奧本海默", tTw);

            Assert.False(Emby.DailyPicks.Services.DailyPicksService.TryParseActivityPlayback(
                "playback.start",
                "Apple TV 上 alice 已停止播放 沙丘",
                out _,
                out _));

            Assert.False(Emby.DailyPicks.Services.DailyPicksService.TryParseActivityPlayback(
                "AuthenticationSucceeded",
                "alice 已在 Emby 上被验证",
                out _,
                out _));

            // 2. Verify BOTH directions with identical seed to prove IsManualMarked truly flows through SelectSmart:
            //    whichever genre was genuinely watched beats the manually-marked one (and manual-marked never emits post_binge).
            var now = new DateTime(2026, 12, 19, 14, 0, 0, DateTimeKind.Utc);
            var itemA = new CandidateItem
            {
                InternalId = 100,
                Name = "科幻代表作",
                MediaType = "Movie",
                CommunityRating = 8.5,
                VoteCount = 2000,
                ProductionYear = 2024,
                DateCreatedUtc = now.AddDays(-60),
                Genres = new List<string> { "科幻", "硬科幻" },
                IsPlayed = true,
            };
            var itemB = new CandidateItem
            {
                InternalId = 101,
                Name = "爱在午夜降临前",
                MediaType = "Movie",
                CommunityRating = 8.5,
                VoteCount = 2000,
                ProductionYear = 2013,
                DateCreatedUtc = now.AddDays(-60),
                Genres = new List<string> { "爱情", "话痨文艺" },
                IsPlayed = true,
            };
            var scifiCand = new CandidateItem
            {
                InternalId = 201,
                Name = "库内未看科幻片",
                MediaType = "Movie",
                CommunityRating = 8.0,
                VoteCount = 1500,
                ProductionYear = 2023,
                DateCreatedUtc = now.AddDays(-40),
                Genres = new List<string> { "科幻", "硬科幻" },
            };
            var romanceCand = new CandidateItem
            {
                InternalId = 202,
                Name = "库内未看爱情片",
                MediaType = "Movie",
                CommunityRating = 8.0,
                VoteCount = 1500,
                ProductionYear = 2023,
                DateCreatedUtc = now.AddDays(-40),
                Genres = new List<string> { "爱情", "话痨文艺" },
            };

            var rule = new PickRule
            {
                Name = "为你推荐",
                SelectionMode = "SmartTaste",
                Count = 1,
                CooldownDays = 0,
                EnableRichDimensions = true,
            };

            // Case A: Sci-fi real watched 2d ago, Romance manual marked 10m ago -> Sci-fi (201) wins
            var resA = SelectionEngine.SelectDailyItems(
                rule,
                new List<CandidateItem> { itemB, scifiCand, romanceCand },
                existingHistory: null,
                todayLocal: now.Date,
                forceRotate: true,
                customSeed: 7,
                interactions: new List<UserInteraction>
                {
                    new UserInteraction { UserId = "u1", ItemInternalId = 100, Played = true, PlayCount = 1, IsManualMarked = false, LastPlayedDateUtc = now.AddDays(-2) },
                    new UserInteraction { UserId = "u1", ItemInternalId = 101, Played = true, PlayCount = 1, IsManualMarked = true, LastPlayedDateUtc = now.AddMinutes(-10) },
                },
                profileContextItems: new List<CandidateItem> { itemA, itemB, scifiCand, romanceCand },
                nowUtcOverride: now,
                targetUserId: "u1",
                excludePlayedItems: true);
            Assert.Single(resA.Selected);
            Assert.Equal(201, resA.Selected[0].InternalId);

            // Case B (swapped, SAME seed): Romance real watched 2d ago, Sci-fi manual marked 10m ago -> Romance (202) wins!
            var resB = SelectionEngine.SelectDailyItems(
                rule,
                new List<CandidateItem> { itemA, scifiCand, romanceCand },
                existingHistory: null,
                todayLocal: now.Date,
                forceRotate: true,
                customSeed: 7,
                interactions: new List<UserInteraction>
                {
                    new UserInteraction { UserId = "u1", ItemInternalId = 100, Played = true, PlayCount = 1, IsManualMarked = true, LastPlayedDateUtc = now.AddMinutes(-10) },
                    new UserInteraction { UserId = "u1", ItemInternalId = 101, Played = true, PlayCount = 1, IsManualMarked = false, LastPlayedDateUtc = now.AddDays(-2) },
                },
                profileContextItems: new List<CandidateItem> { itemA, itemB, scifiCand, romanceCand },
                nowUtcOverride: now,
                targetUserId: "u1",
                excludePlayedItems: true);
            Assert.Single(resB.Selected);
            Assert.Equal(202, resB.Selected[0].InternalId);
        }

        [Fact]
        public void LlmLibraryTools_EnforcesUserIsolation_AndEnablesExtraPoolPicks()
        {
            var now = new DateTime(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);
            var recalled = new CandidateItem
            {
                InternalId = 101,
                Name = "冰血暴",
                MediaType = "Movie",
                ProductionYear = 1996,
                CommunityRating = 8.1,
                VoteCount = 3000,
                Genres = new List<string> { "犯罪", "惊悚" },
                People = new List<string> { "乔尔·科恩", "弗兰西斯·麦克多蒙德" },
                Tags = new List<string> { "智能淘片：科恩兄弟招牌冬夜悲喜剧" },
                OverviewSnippet = "冰天雪地里的绑架案意外失控。",
                DedupKey = "tmdbm:275",
            };
            var hiddenGem = new CandidateItem
            {
                InternalId = 202,
                Name = "银翼杀手2049",
                MediaType = "Movie",
                ProductionYear = 2017,
                CommunityRating = 8.3,
                VoteCount = 12000,
                RuntimeMinutes = 164,
                Genres = new List<string> { "科幻", "悬疑" },
                People = new List<string> { "丹尼斯·维伦纽瓦", "瑞恩·高斯林" },
                Tags = new List<string> { "科幻经典" },
                OverviewSnippet = "复制人警探揭开尘封三十年的秘密。",
                DedupKey = "tmdbm:335984",
            };
            var forbiddenItem = new CandidateItem
            {
                InternalId = 999,
                Name = "其他用户专属片",
                MediaType = "Movie",
                ProductionYear = 2024,
                CommunityRating = 9.0,
                Genres = new List<string> { "科幻" },
                DedupKey = "tmdbm:999999",
            };
            var watchedReal = new CandidateItem
            {
                InternalId = 301,
                Name = "降临",
                MediaType = "Movie",
                ProductionYear = 2016,
                Genres = new List<string> { "科幻", "剧情" },
                DedupKey = "tmdbm:329865",
            };
            var watchedManual = new CandidateItem
            {
                InternalId = 302,
                Name = "爱在午夜降临前",
                MediaType = "Movie",
                ProductionYear = 2013,
                Genres = new List<string> { "爱情" },
                DedupKey = "tmdbm:132344",
            };
            var otherUserWatched = new CandidateItem
            {
                InternalId = 303,
                Name = "别人看过的秘密片",
                MediaType = "Movie",
                ProductionYear = 2020,
                Genres = new List<string> { "剧情" },
                DedupKey = "tmdbm:303",
            };

            var history = new RuleHistory
            {
                LastDate = "2026-12-18",
                RecentKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["tmdbm:329865"] = "2026-12-15",
                },
            };

            var session = new LlmLibraryToolSession(
                eligiblePool: new List<CandidateItem> { recalled, hiddenGem },
                recalledCandidates: new List<CandidateItem> { recalled },
                profileContextItems: new List<CandidateItem> { recalled, hiddenGem, watchedReal, watchedManual, otherUserWatched, forbiddenItem },
                interactions: new List<UserInteraction>
                {
                    new UserInteraction { UserId = "u1", ItemInternalId = 301, Played = true, IsManualMarked = false, IsFavorite = true, LastPlayedDateUtc = now.AddDays(-2) },
                    new UserInteraction { UserId = "u1", ItemInternalId = 302, Played = true, IsManualMarked = true, LastPlayedDateUtc = now.AddDays(-1) },
                    new UserInteraction { UserId = "u2", ItemInternalId = 303, Played = true, IsManualMarked = false, LastPlayedDateUtc = now.AddHours(-3) },
                },
                scopedUserIds: new[] { "u1" },
                prevHistory: history,
                todayLocal: now.Date,
                nowUtcOverride: now,
                previousTheme: "冬夜冷峻悬疑");

            // 1. search_library finds hiddenGem outside recalled shortlist, never exposes forbiddenItem
            var searchOut = session.Execute("search_library", "{\"query\":\"维伦纽瓦\",\"media_type\":\"Movie\"}");
            Assert.Contains("202", searchOut);
            Assert.Contains("银翼杀手2049", searchOut);
            Assert.DoesNotContain("999", searchOut);
            Assert.Equal(1, session.DiscoveredCount);

            // 2. get_item_detail returns full tags including SmartDiscover reason, blocks forbiddenItem
            var detailOk = session.Execute("get_item_detail", "{\"id\":101}");
            Assert.Contains("智能淘片：科恩兄弟招牌冬夜悲喜剧", detailOk);
            var detailBlocked = session.Execute("get_item_detail", "{\"id\":999}");
            Assert.Contains("error", detailBlocked);

            // 3. get_user_watch_history isolates strictly to u1 and separates real_watched vs manual_marked
            var realHist = session.Execute("get_user_watch_history", "{\"category\":\"real_watched\"}");
            Assert.Contains("降临", realHist);
            Assert.DoesNotContain("爱在午夜降临前", realHist);
            Assert.DoesNotContain("别人看过的秘密片", realHist);

            var manualHist = session.Execute("get_user_watch_history", "{\"category\":\"manual_marked\"}");
            Assert.Contains("爱在午夜降临前", manualHist);
            Assert.DoesNotContain("\"title\":\"降临\"", manualHist);

            // 4. get_recent_recommendations resolves title & last_theme
            var recOut = session.Execute("get_recent_recommendations", "{\"days\":14}");
            Assert.Contains("冬夜冷峻悬疑", recOut);
            Assert.Contains("降临", recOut);

            // 5. ParseAndValidate accepts tool-discovered hiddenGem (202) and rejects forbiddenItem (999)
            var rule = new PickRule { Name = "每日精选", MediaTypes = "Movie", Count = 2 };
            var curated = LlmCurator.ParseAndValidate(
                "{\"theme\":\"冬夜科幻与犯罪\",\"editorial\":\"今晚两部高分佳作。\",\"picks\":[{\"id\":202,\"reason\":\"维伦纽瓦科幻神作\"},{\"id\":101,\"reason\":\"冬夜必看\"},{\"id\":999,\"reason\":\"越权测试\"}]}",
                rule,
                new List<CandidateItem> { recalled },
                targetCount: 2,
                extraEligibleCandidates: session.EligiblePool);
            Assert.NotNull(curated);
            Assert.Equal(new long[] { 202, 101 }, curated.Selected.Select(x => x.InternalId).ToArray());
        }

        [Fact]
        public void LlmClient_ToolJsonSerialization_AndParsing_ChatAndResponses()
        {
            var session = new LlmLibraryToolSession(
                new List<CandidateItem>(),
                new List<CandidateItem>(),
                new List<CandidateItem>(),
                new List<UserInteraction>(),
                null,
                null,
                new DateTime(2026, 12, 19));

            var defs = session.GetToolDefinitions();
            Assert.Equal(7, defs.Count);

            var chatTools = LlmClient.BuildChatToolsJson(defs);
            var parsedChatTools = LlmCurator.MiniJson.Parse(chatTools) as List<object>;
            Assert.NotNull(parsedChatTools);
            Assert.Equal(7, parsedChatTools.Count);

            var respTools = LlmClient.BuildResponsesToolsJson(defs);
            Assert.Contains("\"strict\":false", respTools);
            var parsedRespTools = LlmCurator.MiniJson.Parse(respTools) as List<object>;
            Assert.NotNull(parsedRespTools);
            Assert.Equal(7, parsedRespTools.Count);

            // Reasoning model temperature guard
            Assert.False(LlmClient.SupportsCustomTemperature("gpt-6.3-astra"));
            Assert.False(LlmClient.SupportsCustomTemperature("o3-mini"));
            Assert.False(LlmClient.SupportsCustomTemperature("deepseek/deepseek-reasoner"));
            Assert.True(LlmClient.SupportsCustomTemperature("gpt-4o-mini"));

            // Chat Completions tool_calls extraction (including non-string object arguments from Ollama/vLLM)
            var chatJson = "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":null,\"tool_calls\":[{\"id\":\"call_1\",\"type\":\"function\",\"function\":{\"name\":\"search_library\",\"arguments\":{\"query\":\"科幻\"}}}]}}]}";
            var (cText, cCalls) = LlmClient.ExtractChatAssistantTurn(chatJson, round: 1);
            Assert.Equal(string.Empty, cText);
            Assert.Single(cCalls);
            Assert.Equal("call_1", cCalls[0].CallId);
            Assert.Equal("search_library", cCalls[0].Name);
            Assert.Contains("科幻", cCalls[0].ArgumentsJson);

            // Responses API skips reasoning/refusal items and parses function_call + message output_text cleanly
            var respJson = "{\"output\":[{\"type\":\"reasoning\",\"content\":[{\"type\":\"reasoning_text\",\"text\":\"{\\\"draft\\\":1}\"}]},{\"type\":\"function_call\",\"call_id\":\"fc_9\",\"name\":\"get_item_detail\",\"arguments\":\"{\\\"id\\\":101}\"},{\"type\":\"message\",\"content\":[{\"type\":\"output_text\",\"text\":\"{\\\"theme\\\":\\\"真正文\\\"}\"}]}]}";
            var (rText, rCalls) = LlmClient.ExtractResponsesAssistantTurn(respJson, round: 2);
            Assert.Equal("{\"theme\":\"真正文\"}", rText);
            Assert.Single(rCalls);
            Assert.Equal("fc_9", rCalls[0].CallId);
            Assert.Equal("get_item_detail", rCalls[0].Name);
        }

        [Fact]
        public async System.Threading.Tasks.Task LlmClient_CompleteWithToolsAsync_MultiTurn_AndFallback()
        {
            var listener = new System.Net.HttpListener();
            var port = 0;
            using (var sock = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
            {
                sock.Start();
                port = ((System.Net.IPEndPoint)sock.LocalEndpoint).Port;
            }

            var prefix = $"http://127.0.0.1:{port}/";
            listener.Prefixes.Add(prefix);
            listener.Start();

            var capturedBodies = new List<string>();
            var rejectToolsMode = false;
            var serverTask = System.Threading.Tasks.Task.Run(async () =>
            {
                var turn = 0;
                while (listener.IsListening)
                {
                    System.Net.HttpListenerContext ctx;
                    try
                    {
                        ctx = await listener.GetContextAsync().ConfigureAwait(false);
                    }
                    catch
                    {
                        break;
                    }

                    string reqBody;
                    using (var reader = new System.IO.StreamReader(ctx.Request.InputStream, System.Text.Encoding.UTF8))
                    {
                        reqBody = await reader.ReadToEndAsync().ConfigureAwait(false);
                    }

                    capturedBodies.Add(reqBody);
                    turn++;

                    string respJson;
                    var statusCode = 200;
                    if (rejectToolsMode && reqBody.Contains("\"tools\""))
                    {
                        statusCode = 400;
                        respJson = "{\"error\":\"tools not supported\"}";
                    }
                    else if (!rejectToolsMode && turn == 1)
                    {
                        respJson = "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":null,\"tool_calls\":[{\"id\":\"tc_1\",\"type\":\"function\",\"function\":{\"name\":\"search_library\",\"arguments\":\"{\\\"query\\\":\\\"科幻\\\"}\"}}]}}]}";
                    }
                    else
                    {
                        respJson = "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"{\\\"theme\\\":\\\"星际漫游\\\",\\\"editorial\\\":\\\"导语\\\",\\\"picks\\\":[{\\\"id\\\":101,\\\"reason\\\":\\\"好片\\\"}]}\"}}]}";
                    }

                    var bytes = System.Text.Encoding.UTF8.GetBytes(respJson);
                    ctx.Response.StatusCode = statusCode;
                    ctx.Response.ContentType = "application/json";
                    ctx.Response.ContentLength64 = bytes.Length;
                    await ctx.Response.OutputStream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
                    ctx.Response.Close();
                }
            });

            try
            {
                var settings = new LlmSettings
                {
                    Enabled = true,
                    ApiBaseUrl = prefix.TrimEnd('/'),
                    Model = "test-model",
                    ApiStyle = "chat",
                    TimeoutSeconds = 20,
                    EnableTools = true,
                };
                var defs = new List<LlmToolDefinition>
                {
                    new LlmToolDefinition { Name = "search_library", Description = "search", ParametersJson = "{\"type\":\"object\",\"properties\":{}}" },
                };

                // Case 1: 2-turn tool loop completes and keeps tools attached on final forced round (maxRounds=2)
                var toolCallsExecuted = 0;
                var res = await LlmClient.CompleteWithToolsAsync(
                    settings,
                    "sys",
                    "usr",
                    defs,
                    (name, args) => { toolCallsExecuted++; return "{\"items\":[{\"id\":101}]}"; },
                    System.Threading.CancellationToken.None,
                    maxRounds: 2);

                Assert.True(res.Success);
                Assert.True(res.UsedTools);
                Assert.Equal(2, res.ToolRounds);
                Assert.Equal(1, toolCallsExecuted);
                Assert.Contains("星际漫游", res.Content);
                Assert.Equal(2, capturedBodies.Count);
                // Verify round 2 (forced final) still includes "tools", sets tool_choice="none", and matches tool_call_id
                Assert.Contains("\"tools\"", capturedBodies[1]);
                Assert.Contains("\"tool_choice\":\"none\"", capturedBodies[1]);
                Assert.Contains("\"tool_call_id\":\"tc_1\"", capturedBodies[1]);

                // Case 2: Endpoint rejects tools with HTTP 400 on round 1 -> auto falls back to single-shot with fallbackSystemPrompt
                rejectToolsMode = true;
                capturedBodies.Clear();
                var resFallback = await LlmClient.CompleteWithToolsAsync(
                    settings,
                    "TOOL_SYS_PROMPT",
                    "TOOL_USR_PROMPT",
                    defs,
                    (name, args) => "{}",
                    System.Threading.CancellationToken.None,
                    maxRounds: 3,
                    fallbackSystemPrompt: "PLAIN_FALLBACK_SYS",
                    fallbackUserPrompt: "PLAIN_FALLBACK_USR");

                Assert.True(resFallback.Success);
                Assert.False(resFallback.UsedTools);
                Assert.Contains("星际漫游", resFallback.Content);
                Assert.Contains("PLAIN_FALLBACK_SYS", capturedBodies[capturedBodies.Count - 1]);
                Assert.DoesNotContain("TOOL_SYS_PROMPT", capturedBodies[capturedBodies.Count - 1]);
            }
            finally
            {
                listener.Stop();
                listener.Close();
                try { await serverTask; } catch { }
            }
        }

        [Fact]
        public void LlmLibraryTools_v61_NewTools_CoupleIsolation_BayesianRank_AndWhitelist()
        {
            var now = new DateTime(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);
            var anchorRecalled = new CandidateItem
            {
                InternalId = 10,
                Name = "沙丘",
                MediaType = "Movie",
                ProductionYear = 2021,
                CommunityRating = 8.0,
                VoteCount = 12000,
                EffectiveRating = 8.0,
                Genres = new List<string> { "科幻", "冒险" },
                People = new List<string> { "丹尼斯·维伦纽瓦" },
                TmdbKeywords = new List<string> { "desert", "prophecy" },
                Region = "美国",
                FranchiseKey = "dune",
                FranchiseName = "沙丘",
                FranchiseOrder = 1,
                SignalHits = new List<SignalHit> { new SignalHit { Code = "TASTE", Label = "高度契合科幻口味", Delta = 0.25 } },
            };
            var unscoredAnchorCopy = anchorRecalled.ShallowCloneForScoring();
            unscoredAnchorCopy.EffectiveRating = null;
            unscoredAnchorCopy.SignalHits = new List<SignalHit>();

            var dune2 = new CandidateItem
            {
                InternalId = 11,
                Name = "沙丘2",
                MediaType = "Movie",
                ProductionYear = 2024,
                CommunityRating = 8.5,
                VoteCount = 9000,
                Genres = new List<string> { "科幻", "冒险" },
                People = new List<string> { "丹尼斯·维伦纽瓦" },
                TmdbKeywords = new List<string> { "desert", "prophecy" },
                Region = "美国",
                FranchiseKey = "dune",
                FranchiseName = "沙丘",
                FranchiseOrder = 2,
                DateCreatedUtc = now.AddDays(-2),
                Tags = new List<string> { "智能淘片：史诗科幻续作" },
            };
            var oneVoteJunk = new CandidateItem
            {
                InternalId = 12,
                Name = "一票满分水片",
                MediaType = "Movie",
                ProductionYear = 2024,
                CommunityRating = 10.0,
                VoteCount = 1,
                Genres = new List<string> { "科幻" },
                Region = "美国",
            };
            var unseenByTools = new CandidateItem
            {
                InternalId = 99,
                Name = "未被工具查到的随机片",
                MediaType = "Movie",
                ProductionYear = 2020,
                CommunityRating = 7.2,
                VoteCount = 500,
                Genres = new List<string> { "恐怖" },
            };

            var corpus = SmartRecommender.BuildSharedCorpus(new List<CandidateItem> { anchorRecalled, dune2, oneVoteJunk, unseenByTools }, includeRegion: true);

            // LlmLibraryToolSession: fail-closed on empty non-null scope, preserves recalled SignalHits, Bayesian rank beats 1-vote junk
            var emptyScoped = new LlmLibraryToolSession(
                new List<CandidateItem> { unscoredAnchorCopy, dune2, oneVoteJunk, unseenByTools },
                new List<CandidateItem> { anchorRecalled },
                new List<CandidateItem> { anchorRecalled, dune2, oneVoteJunk },
                new List<UserInteraction> { new UserInteraction { UserId = "u1", ItemInternalId = 10, Played = true } },
                scopedUserIds: Array.Empty<string>(),
                prevHistory: null,
                todayLocal: now.Date,
                nowUtcOverride: now,
                sharedCorpus: corpus,
                discoveryBoostTag: "智能淘片");
            Assert.Contains("\"count\":0", emptyScoped.Execute("get_user_watch_history", "{\"category\":\"all\"}"));

            // get_item_detail preserves scored recalled SignalHits (not overwritten by unscored EligiblePool copy)
            var detail = emptyScoped.Execute("get_item_detail", "{\"id\":10}");
            Assert.Contains("高度契合科幻口味", detail);

            // search_library ranks 8.5/9000-vote dune2 ABOVE 10.0/1-vote junk via Bayesian calibration
            var search = emptyScoped.Execute("search_library", "{\"genre\":\"科幻\",\"limit\":5}");
            var idxDune2 = search.IndexOf("\"id\":11", StringComparison.Ordinal);
            var idxJunk = search.IndexOf("\"id\":12", StringComparison.Ordinal);
            Assert.True(idxDune2 >= 0 && idxJunk >= 0 && idxDune2 < idxJunk);

            // find_similar_in_library finds dune2 as top match for anchor 10
            var simOut = emptyScoped.Execute("find_similar_in_library", "{\"id\":10,\"limit\":3}");
            Assert.Contains("\"id\":11", simOut);
            Assert.Contains("丹尼斯·维伦纽瓦", simOut);

            // get_library_overview exposes genre/region counts and discovery_pick flag
            var ovOut = emptyScoped.Execute("get_library_overview", "{}");
            Assert.Contains("\"discovery_pick\":true", ovOut);
            Assert.Contains("\"科幻\"", ovOut);

            // get_franchise_status shows dune 1 & 2 ordered
            var frOut = emptyScoped.Execute("get_franchise_status", "{\"id\":10}");
            Assert.Contains("\"order\":1", frOut);
            Assert.Contains("\"order\":2", frOut);

            // GetDiscoveredCandidates whitelist contains tool-surfaced 11 & 12, NEVER unseen 99
            var discoveredIds = emptyScoped.GetDiscoveredCandidates().Select(x => x.InternalId).ToHashSet();
            Assert.Contains(11L, discoveredIds);
            Assert.DoesNotContain(99L, discoveredIds);

            // BuildUserPrompt(compactForTools: true) strips overview clutter
            var compactPrompt = LlmCurator.BuildUserPrompt(
                new PickRule { Name = "测试", MediaTypes = "Movie", Count = 1 },
                new List<CandidateItem> { new CandidateItem { InternalId = 1, Name = "测试片", OverviewSnippet = "这是一段很长的剧情简介" } },
                null,
                now.Date,
                1,
                compactForTools: true);
            Assert.DoesNotContain("这是一段很长的剧情简介", compactPrompt);
        }

        [Fact]
        public void LlmClient_AutoApiStyle_PrefersResponsesBeforeChatCompletions()
        {
            var baseUri = new Uri("http://192.0.2.10:8080");

            var autoAttempts = LlmClient.BuildEndpointAttempts(baseUri, "auto");
            Assert.Equal(2, autoAttempts.Count);
            Assert.Equal("responses", autoAttempts[0].Mode);
            Assert.EndsWith("/v1/responses", autoAttempts[0].Url);
            Assert.Equal("chat", autoAttempts[1].Mode);
            Assert.EndsWith("/v1/chat/completions", autoAttempts[1].Url);

            var chatAttempts = LlmClient.BuildEndpointAttempts(baseUri, "chat");
            Assert.Single(chatAttempts);
            Assert.Equal("chat", chatAttempts[0].Mode);

            var respAttempts = LlmClient.BuildEndpointAttempts(baseUri, "responses");
            Assert.Single(respAttempts);
            Assert.Equal("responses", respAttempts[0].Mode);
        }

        [Fact]
        public void DoubanSyncStore_NormalizeId_ParseInterest_StrictMatch_AndOffLibraryProfile()
        {
            // 1. URL & ID normalization + security rejection + season parser edge cases
            Assert.Equal("alice_db", DoubanSyncStore.NormalizeDoubanId("alice_db"));
            Assert.Equal("10000001", DoubanSyncStore.NormalizeDoubanId("https://www.douban.com/people/10000001/"));
            Assert.Equal("alice_db", DoubanSyncStore.NormalizeDoubanId("https://m.douban.com/people/alice_db/statuses"));
            Assert.Equal(string.Empty, DoubanSyncStore.NormalizeDoubanId("../etc/passwd"));
            Assert.Equal(string.Empty, DoubanSyncStore.NormalizeDoubanId("people"));
            Assert.Equal(("权力的游戏", 21), DoubanSyncStore.ParseSeasonFromTitle("权力的游戏 第二十一季"));
            Assert.Equal(("第0季测试 第0季", (int?)null), DoubanSyncStore.ParseSeasonFromTitle("第0季测试 第0季"));
            Assert.Equal(("Boys2", (int?)null), DoubanSyncStore.ParseSeasonFromTitle("Boys2"));
            Assert.Equal(("iOS17", (int?)null), DoubanSyncStore.ParseSeasonFromTitle("iOS17"));
            Assert.Equal(("黑镜", 2), DoubanSyncStore.ParseSeasonFromTitle("黑镜 S02"));

            // 2. Rexxar interest JSON parsing
            var rawJson = "{\"create_time\":\"2026-12-20 20:00:00\",\"rating\":{\"value\":5},\"subject\":{\"id\":\"1291831\",\"title\":\"灿烂人生\",\"type\":\"movie\",\"year\":\"2003\",\"genres\":[\"剧情\",\"家庭\"],\"card_subtitle\":\"2003 / 意大利 / 剧情 家庭\",\"directors\":[{\"name\":\"马可·图利奥·吉奥达纳\"}],\"actors\":[{\"name\":\"路易吉·洛·卡肖\"}]}}";
            var parsed = DoubanSyncStore.ParseInterestEntry(LlmCurator.MiniJson.Parse(rawJson) as Dictionary<string, object>, "done");
            Assert.NotNull(parsed);
            Assert.Equal("1291831", parsed.SubjectId);
            Assert.Equal(5, parsed.Rating);
            Assert.Contains("剧情", parsed.Genres);
            Assert.Contains("马可·图利奥·吉奥达纳", parsed.Directors);

            // 3. Strict matching: movie ±1y matches, cross-type Movie vs TV rejected, off-library feeds profile
            var cache = new DoubanUserCache
            {
                DoubanId = "alice_db",
                DoneItems = new List<DoubanInterestItem>
                {
                    new DoubanInterestItem { SubjectId = "1", Title = "消失的她", Year = "2022", Type = "movie", Status = "done", Rating = 4 },
                    new DoubanInterestItem { SubjectId = "2", Title = "长安的荔枝", Year = "2025", Type = "movie", Status = "done", Rating = 5 }, // Emby has TV, must NOT match
                    new DoubanInterestItem { SubjectId = "3", Title = "权力的游戏 第三季", Year = "2013", Type = "tv", Status = "done", Rating = 5 },
                    new DoubanInterestItem { SubjectId = "4", Title = "库外高分科幻", Year = "2020", Type = "movie", Status = "done", Rating = 5, Genres = new List<string> { "科幻" }, Directors = new List<string> { "诺兰" }, Region = "欧美" },
                    new DoubanInterestItem { SubjectId = "5", Title = "库外烂片恐怖", Year = "2021", Type = "movie", Status = "done", Rating = 1, Genres = new List<string> { "恐怖" } },
                },
            };

            var library = new List<CandidateItem>
            {
                new CandidateItem { InternalId = 101, Name = "消失的她", MediaType = "Movie", ProductionYear = 2023 },
                new CandidateItem { InternalId = 102, Name = "长安的荔枝", MediaType = "Series", ProductionYear = 2025 },
                new CandidateItem { InternalId = 103, Name = "权力的游戏", MediaType = "Series", ProductionYear = 2011 },
            };

            var (matched, offLib) = DoubanSyncStore.MatchAndBuildProfile(cache, library);
            Assert.Equal(2, matched.Count);
            Assert.Contains(matched, m => m.CandidateInternalId == 101 && m.TargetSeasonNumber == null);
            Assert.Contains(matched, m => m.CandidateInternalId == 103 && m.TargetSeasonNumber == 3);
            Assert.DoesNotContain(matched, m => m.CandidateInternalId == 102);

            Assert.True(offLib.PositiveFeatures.TryGetValue("g:科幻", out var sciW) && sciW > 0);
            Assert.True(offLib.PositiveFeatures.TryGetValue("p:诺兰", out var nolW) && nolW > 0);
            Assert.True(offLib.NegativeFeatures.TryGetValue("g:恐怖", out var horW) && horW > 0);
        }

        [Fact]
        public void SmartRecommender_DoubanOffLibraryColdStart_LowStarAvoid_AndPersonalWishIsolation()
        {
            var now = new DateTime(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);
            var sciFi = new CandidateItem { InternalId = 1, Name = "星际漫游", MediaType = "Movie", ProductionYear = 2020, CommunityRating = 8.0, VoteCount = 5000, Genres = new List<string> { "科幻" }, People = new List<string> { "克里斯托弗·诺兰" } };
            var horror = new CandidateItem { InternalId = 2, Name = "深夜惊魂", MediaType = "Movie", ProductionYear = 2020, CommunityRating = 8.0, VoteCount = 5000, Genres = new List<string> { "恐怖" }, People = new List<string> { "温子仁" } };
            var wishPick = new CandidateItem { InternalId = 3, Name = "心愿清单片", MediaType = "Movie", ProductionYear = 2020, CommunityRating = 7.9, VoteCount = 5000, Genres = new List<string> { "剧情" }, People = new List<string> { "导演丙" } };
            var pool = new List<CandidateItem> { sciFi, horror, wishPick };

            var extCtx = new ExternalContextInfo
            {
                ExternalUserProfiles = new Dictionary<string, ExternalUserProfileData>(StringComparer.OrdinalIgnoreCase)
                {
                    ["u1"] = new ExternalUserProfileData
                    {
                        PositiveSampleCount = 20,
                        NegativeSampleCount = 5,
                        PositiveFeatures = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { ["g:科幻"] = 10.0, ["p:克里斯托弗·诺兰"] = 8.0 },
                        NegativeFeatures = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { ["g:恐怖"] = 10.0 },
                    },
                },
                UserWishItemIds = new Dictionary<string, HashSet<long>>(StringComparer.OrdinalIgnoreCase)
                {
                    ["u1"] = new HashSet<long> { 3L },
                },
            };

            // Cold-start u1 (0 Emby interactions): prefers sciFi + wishPick over 1-star horror, and wishPick gets douban_wish_ready
            var ruleU1 = new PickRule { Name = "u1", MediaTypes = "Movie", Count = 2, SelectionMode = "SmartTaste", EnableRichDimensions = true, ExplorationPercent = 0 };
            var picksU1 = SmartRecommender.SelectSmartTaste(ruleU1, pool, pool, new List<UserInteraction>(), null, 2, 0, now, new Random(42), extCtx, now.Date, targetUserId: "u1");
            Assert.DoesNotContain(picksU1, p => p.InternalId == 2);
            var pickedWishU1 = picksU1.FirstOrDefault(p => p.InternalId == 3);
            Assert.NotNull(pickedWishU1);
            Assert.Contains(pickedWishU1.SignalHits, h => h.Code == "douban_wish_ready");

            // User u2 must NOT receive u1's personal douban_wish_ready signal
            var ruleU2 = new PickRule { Name = "u2", MediaTypes = "Movie", Count = 3, SelectionMode = "SmartTaste", EnableRichDimensions = true, ExplorationPercent = 0 };
            var picksU2 = SmartRecommender.SelectSmartTaste(ruleU2, pool, pool, new List<UserInteraction>(), null, 3, 0, now, new Random(42), extCtx, now.Date, targetUserId: "u2");
            var item3ForU2 = picksU2.First(p => p.InternalId == 3);
            Assert.DoesNotContain(item3ForU2.SignalHits, h => h.Code == "douban_wish_ready");
        }

        [Fact]
        public void DailyPicksService_ActiveImpressions_IgnoresIdleUser_AndAppliesGentleCappedPenalty()
        {
            var today = new DateTime(2026, 12, 23);
            var prevDateStr = "2026-12-20";
            var itemA = new CandidateItem { InternalId = 10, Name = "片A", DedupKey = "Movie:Tmdb:10", MediaType = "Movie", ProductionYear = 2022, CommunityRating = 8.0, VoteCount = 3000, Genres = new List<string> { "剧情" } };
            var itemB = new CandidateItem { InternalId = 11, Name = "片B", DedupKey = "Movie:Tmdb:11", MediaType = "Movie", ProductionYear = 2022, CommunityRating = 8.0, VoteCount = 3000, Genres = new List<string> { "剧情" } };
            var cands = new List<CandidateItem> { itemA, itemB };

            // Case 1: Busy user u1 had NO Emby activity after prevDateStr (last active Dec 10) -> ActiveCount MUST remain 0
            var idleIndex = new ActivityPlaybackIndex();
            idleIndex.RecordUserActive("u1", new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc));
            var afterIdle = DailyPicksService.UpdateActiveImpressions(null, new List<long> { 10L }, prevDateStr, cands, null, idleIndex, new[] { "u1" }, today);
            Assert.Empty(afterIdle);

            // Case 2: Active user u1 opened Emby on Dec 22 -> ActiveCount increments once, idempotent on same prevDateStr
            var activeIndex = new ActivityPlaybackIndex();
            activeIndex.RecordUserActive("u1", new DateTime(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc));
            var imp1 = DailyPicksService.UpdateActiveImpressions(null, new List<long> { 10L }, prevDateStr, cands, null, activeIndex, new[] { "u1" }, today);
            Assert.Equal(1, imp1["Movie:Tmdb:10"].ActiveCount);
            var imp1Repeat = DailyPicksService.UpdateActiveImpressions(imp1, new List<long> { 10L }, prevDateStr, cands, null, activeIndex, new[] { "u1" }, today);
            Assert.Equal(1, imp1Repeat["Movie:Tmdb:10"].ActiveCount);

            // Case 3: Threshold >= 3 required; below 3 produces empty penalty map
            Assert.Empty(DailyPicksService.BuildActiveImpressionCounts(imp1, today));

            // Case 4: >= 3 active exposures gently breaks tie in favor of fresh itemB
            imp1["Movie:Tmdb:10"].ActiveCount = 4;
            var counts = DailyPicksService.BuildActiveImpressionCounts(imp1, today);
            Assert.Equal(4, counts["Movie:Tmdb:10"]);

            var rule = new PickRule { Name = "r", MediaTypes = "Movie", Count = 1, SelectionMode = "SmartTaste", EnableRichDimensions = true, ExplorationPercent = 0 };
            var extCtx = new ExternalContextInfo { ActiveImpressionCounts = counts };
            var picked = SmartRecommender.SelectSmartTaste(rule, cands, cands, new List<UserInteraction>(), null, 1, 0, today, new Random(7), extCtx, today, targetUserId: "u1");
            Assert.Single(picked);
            Assert.Equal(11L, picked[0].InternalId);
        }

        [Fact]
        public void SmartRecommender_EpisodicWeekday_ChineseAudio_AndPeerRecentFavSignals()
        {
            // Wednesday non-holiday (weekday -> !PreferLongRuntime)
            var wednesday = new DateTime(2026, 11, 18, 12, 0, 0, DateTimeKind.Utc);
            Assert.True(DailyPicksService.DetectEpisodicSeries(new List<string> { "喜剧" }, null, null, 22));
            Assert.False(DailyPicksService.DetectEpisodicSeries(new List<string> { "犯罪", "剧情" }, null, new List<string> { "stalker" }, 55));

            var sitcom = new CandidateItem { InternalId = 1, Name = "下饭情景剧", MediaType = "Series", ProductionYear = 2022, CommunityRating = 8.2, VoteCount = 3000, Genres = new List<string> { "喜剧" }, IsEpisodicSeries = true };
            var dubMovie = new CandidateItem { InternalId = 2, Name = "国配动画", MediaType = "Movie", ProductionYear = 2022, CommunityRating = 8.0, VoteCount = 3000, Genres = new List<string> { "动画" }, HasChineseAudio = true };
            var peerFavMovie = new CandidateItem { InternalId = 3, Name = "友邻刚红心", MediaType = "Movie", ProductionYear = 2022, CommunityRating = 8.0, VoteCount = 3000, Genres = new List<string> { "悬疑" } };
            var pool = new List<CandidateItem> { sitcom, dubMovie, peerFavMovie };

            var interactions = new List<UserInteraction>
            {
                // Real Emby playback + Douban 5-star rating must STILL emit peer_recent_fav (regression guard for P0-1)
                new UserInteraction { UserId = "u2", ItemInternalId = 3, IsFavorite = true, Played = true, PlayCount = 1, ExternalRating = 5, LastPlayedDateUtc = wednesday.AddDays(-2) },
            };

            var rule = new PickRule
            {
                Name = "综合",
                MediaTypes = "Both",
                Count = 3,
                SelectionMode = "SmartTaste",
                EnableRichDimensions = true,
                PreferChineseAudio = true,
                MovieRatioPercent = 0,
                ExplorationPercent = 0,
            };

            var picked = SmartRecommender.SelectSmartTaste(rule, pool, pool, interactions, null, 3, 0, wednesday, new Random(1), null, wednesday.Date, targetUserId: "u1");
            Assert.Contains(picked.First(x => x.InternalId == 1).SignalHits, h => h.Code == "episodic_weekday");
            Assert.Contains(picked.First(x => x.InternalId == 2).SignalHits, h => h.Code == "chinese_audio");
            Assert.Contains(picked.First(x => x.InternalId == 3).SignalHits, h => h.Code == "peer_recent_fav");
        }

        [Fact]
        public void DoubanV630_CommentsWishProfile_PeerHighStar_AndLlmCuratorToolsIsolation()
        {
            // 1. ParseInterestEntry extracts subject.rating.value (PublicRating), sanitized Comment, Tags, and rejects cross-status mismatch
            var rawJson = "{\"status\":\"done\",\"create_time\":\"2026-12-20 20:00:00\",\"rating\":{\"value\":5},\"comment\":\"镜头克制\\n余韵很长\\t极爱\",\"tags\":[\"经典\",\"华语\"],\"subject\":{\"id\":\"9001\",\"title\":\"一一\",\"type\":\"movie\",\"year\":\"2000\",\"rating\":{\"value\":9.1},\"genres\":[\"剧情\",\"家庭\"],\"directors\":[{\"name\":\"杨德昌\"}]}}";
            var parsed = DoubanSyncStore.ParseInterestEntry(LlmCurator.MiniJson.Parse(rawJson) as Dictionary<string, object>, "done");
            Assert.NotNull(parsed);
            Assert.Equal(9.1, parsed.PublicRating, 1);
            Assert.Equal("镜头克制 余韵很长 极爱", parsed.Comment);
            Assert.Contains("经典", parsed.Tags);
            // Cross-status guard: a "done" record must be rejected when parsing "wish" (expects raw status="mark")
            Assert.Null(DoubanSyncStore.ParseInterestEntry(LlmCurator.MiniJson.Parse(rawJson) as Dictionary<string, object>, "wish"));

            // 2. MatchAndBuildProfile records LovedExamples, DislikedExamples, WishExamples + skips overlapping Done/Wish
            var cacheA = new DoubanUserCache
            {
                DoubanId = "alice_db",
                DoneItems = new List<DoubanInterestItem>
                {
                    parsed,
                    new DoubanInterestItem { SubjectId = "9002", Title = "某烂片", Year = "2024", Type = "movie", Status = "done", Rating = 1, Comment = "强行煽情受不了", Genres = new List<string> { "喜剧" } },
                    new DoubanInterestItem { SubjectId = "9010", Title = "怪奇物语 第一季", Year = "2016", Type = "tv", Status = "done", Rating = 5, Genres = new List<string> { "科幻" } },
                },
                WishItems = new List<DoubanInterestItem>
                {
                    new DoubanInterestItem { SubjectId = "9002", Title = "某烂片", Year = "2024", Type = "movie", Status = "wish", Genres = new List<string> { "喜剧" } }, // overlaps done -> must be skipped!
                    new DoubanInterestItem { SubjectId = "9015", Title = "怪奇物语 第五季", Year = "2025", Type = "tv", Status = "wish", Genres = new List<string> { "科幻" } }, // sequel season -> MUST be preserved!
                    new DoubanInterestItem { SubjectId = "9003", Title = "牯岭街少年杀人事件", Year = "1991", Type = "movie", Status = "wish", Comment = "周末想补", Genres = new List<string> { "剧情" }, Directors = new List<string> { "杨德昌" } },
                },
            };
            var (_, profileA) = DoubanSyncStore.MatchAndBuildProfile(cacheA, new List<CandidateItem>());
            Assert.Equal(2, profileA.LovedExamples.Count);
            Assert.Single(profileA.DislikedExamples);
            Assert.Equal(2, profileA.WishExamples.Count);
            Assert.Contains(profileA.WishExamples, w => w.Title == "怪奇物语 第五季");
            Assert.Contains(profileA.WishExamples, w => w.Title == "牯岭街少年杀人事件");
            Assert.True(profileA.PositiveFeatures.TryGetValue("p:杨德昌", out var dirW) && dirW > 2.0); // both 5★ done and wish contributed

            var profileB = new ExternalUserProfileData
            {
                LovedExamples = new List<ExternalTasteSample>
                {
                    new ExternalTasteSample { Title = "用户B私密最爱", Year = "2022", Rating = 5, Comment = "用户B私人评论绝不能泄露", Tags = new List<string> { "私密标签B" } },
                },
            };

            // 3. LlmCurator.BuildUserPrompt: single-user includes comments; couple hides comments/tags even when only 1 partner has Douban; collective omits personal profiles completely
            var extCtx = new ExternalContextInfo();
            extCtx.ExternalUserProfiles["uA"] = profileA;
            extCtx.ExternalUserProfiles["uB"] = profileB;
            var rule = new PickRule { Name = "r", MediaTypes = "Movie", Count = 1, SelectionMode = "SmartTaste", EnableRichDimensions = true };
            var cand1 = new CandidateItem { InternalId = 1, Name = "候选甲", MediaType = "Movie", ProductionYear = 2021, CommunityRating = 8.0, VoteCount = 2000 };
            var cand2 = new CandidateItem { InternalId = 2, Name = "候选乙", MediaType = "Movie", ProductionYear = 2021, CommunityRating = 8.0, VoteCount = 2000 };

            var promptA = LlmCurator.BuildUserPrompt(rule, new[] { cand1 }, null, new DateTime(2026, 12, 23), 1, null, extCtx, compactForTools: true, scopedUserIds: new[] { "uA" });
            Assert.Contains("douban_5star_favorites", promptA);
            Assert.Contains("镜头克制 余韵很长 极爱", promptA);
            Assert.Contains("douban_disliked_avoid", promptA);
            Assert.Contains("强行煽情受不了", promptA);
            Assert.Contains("douban_wishlist_craving", promptA);
            Assert.Contains("牯岭街少年杀人事件", promptA);
            Assert.DoesNotContain("用户B私密最爱", promptA);
            Assert.DoesNotContain("用户B私人评论绝不能泄露", promptA);

            // Couple mode where partner uC has NO Douban mapping -> must STILL suppress uA's personal comments/tags!
            var promptCouple = LlmCurator.BuildUserPrompt(rule, new[] { cand1 }, null, new DateTime(2026, 12, 23), 1, null, extCtx, compactForTools: true, scopedUserIds: new[] { "uA", "uC" });
            Assert.Contains("一一", promptCouple);
            Assert.DoesNotContain("镜头克制 余韵很长 极爱", promptCouple);
            Assert.DoesNotContain("周末想补", promptCouple);

            // Collective shared BoxSet (scopedUserIds == null) must NOT leak individual personal profiles
            var promptCollective = LlmCurator.BuildUserPrompt(rule, new[] { cand1 }, null, new DateTime(2026, 12, 23), 1, null, extCtx, compactForTools: true, scopedUserIds: null);
            Assert.DoesNotContain("douban_5star_favorites", promptCollective);
            Assert.DoesNotContain("douban_disliked_avoid", promptCollective);
            Assert.DoesNotContain("douban_wishlist_craving", promptCollective);
            Assert.DoesNotContain("用户B私人评论绝不能泄露", promptCollective);

            // 4. LlmLibraryToolSession get_user_watch_history supports douban_loved / douban_wish / douban_disliked and fails closed on empty scope
            var toolSession = new LlmLibraryToolSession(
                new[] { cand1 }, new[] { cand1 }, new[] { cand1 }, new List<UserInteraction>(),
                new[] { "uA" }, null, new DateTime(2026, 12, 23), new DateTime(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc),
                scopedExternalProfiles: new[] { profileA });
            var lovedOut = toolSession.Execute("get_user_watch_history", "{\"category\":\"douban_loved\"}");
            Assert.Contains("一一", lovedOut);
            Assert.Contains("镜头克制 余韵很长 极爱", lovedOut);
            var wishOut = toolSession.Execute("get_user_watch_history", "{\"category\":\"douban_wish\",\"genre\":\"剧情\"}");
            Assert.Contains("牯岭街少年杀人事件", wishOut);
            var dislikedOut = toolSession.Execute("get_user_watch_history", "{\"category\":\"douban_disliked\"}");
            Assert.Contains("某烂片", dislikedOut);

            var emptyScopeTools = new LlmLibraryToolSession(
                new[] { cand1 }, new[] { cand1 }, new[] { cand1 }, new List<UserInteraction>(),
                Array.Empty<string>(), null, new DateTime(2026, 12, 23), new DateTime(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc),
                scopedExternalProfiles: new[] { profileA });
            Assert.Contains("\"count\":0", emptyScopeTools.Execute("get_user_watch_history", "{\"category\":\"douban_loved\"}"));

            // 5. SmartRecommender peer Douban high-star endorsement (boosts clean 2-peer 4.5★; suppresses if self or peer gave 1★!)
            var peerInteractions = new List<UserInteraction>
            {
                new UserInteraction { UserId = "u2", ItemInternalId = 1, IsExternalWatched = true, ExternalRating = 5 },
                new UserInteraction { UserId = "u3", ItemInternalId = 1, IsExternalWatched = true, ExternalRating = 4 },
                new UserInteraction { UserId = "u2", ItemInternalId = 2, IsExternalWatched = true, ExternalRating = 5 },
                new UserInteraction { UserId = "uA", ItemInternalId = 2, IsExternalWatched = false, ExternalRating = 1 }, // self disliked!
            };
            var picked = SmartRecommender.SelectSmartTaste(
                new PickRule { Name = "r", MediaTypes = "Movie", Count = 2, SelectionMode = "SmartTaste", EnableRichDimensions = true, ExplorationPercent = 0 },
                new[] { cand1, cand2 }, new[] { cand1, cand2 }, peerInteractions, null, 2, 0,
                new DateTime(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc), new Random(3), null, new DateTime(2026, 12, 23), targetUserId: "uA");
            Assert.Contains(picked.First(x => x.InternalId == 1).SignalHits, h => h.Code == "peer_douban_high_star");
            Assert.DoesNotContain(picked.First(x => x.InternalId == 2).SignalHits, h => h.Code == "peer_douban_high_star");
        }

        [Fact]
        public void V7_BackwardCompatible_XmlConfig_And_ExplicitTargetUserIsolation()
        {
            // 1. Existing v6.x PickRule XML with removed shared-pool fields must deserialize cleanly without data loss
            var legacyRuleXml = @"<?xml version=""1.0"" encoding=""utf-8""?>
<PickRule xmlns:xsi=""http://www.w3.org/2001/XMLSchema-instance"" xmlns:xsd=""http://www.w3.org/2001/XMLSchema"">
  <Id>today001</Id>
  <Enabled>true</Enabled>
  <Name>今日推荐</Name>
  <OutputType>VirtualOnly</OutputType>
  <PlaylistUserId>admin1</PlaylistUserId>
  <MediaTypes>Both</MediaTypes>
  <MinRating>7.5</MinRating>
  <ExcludePlayedForUserId>u1</ExcludePlayedForUserId>
  <Count>30</Count>
  <CooldownDays>20</CooldownDays>
  <SelectionMode>SmartTaste</SelectionMode>
  <ProfileUserId>u1</ProfileUserId>
  <CoupleUserIds>u1,u2</CoupleUserIds>
  <UseLlm>true</UseLlm>
  <CuratorPrompt>偏高口碑悬疑与科幻</CuratorPrompt>
  <WriteBoxSetOverview>true</WriteBoxSetOverview>
  <EnablePerUserPicks>true</EnablePerUserPicks>
  <EnablePerUserLlm>true</EnablePerUserLlm>
  <EnableRichDimensions>true</EnableRichDimensions>
</PickRule>";

            var serializer = new System.Xml.Serialization.XmlSerializer(typeof(PickRule));
            using var reader = new System.IO.StringReader(legacyRuleXml);
            var migratedRule = serializer.Deserialize(reader) as PickRule;
            Assert.NotNull(migratedRule);
            Assert.Equal("today001", migratedRule.Id);
            Assert.Equal("今日推荐", migratedRule.Name);
            Assert.True(migratedRule.UseLlm);
            Assert.Equal("偏高口碑悬疑与科幻", migratedRule.CuratorPrompt);
            Assert.Equal(30, migratedRule.Count);

            // 2. Same PickRule produces isolated personalized picks for u1 vs u2 via explicit targetUserId without mutating rule
            var today = new DateTime(2026, 12, 27);
            var items = new List<CandidateItem>
            {
                new CandidateItem { InternalId = 1, Name = "星际穿越", MediaType = "Movie", CommunityRating = 9.0, VoteCount = 20000, Genres = new List<string> { "科幻", "太空" }, LeadPerson = "Nolan1", DedupKey = "v7-1" },
                new CandidateItem { InternalId = 2, Name = "降临", MediaType = "Movie", CommunityRating = 8.4, VoteCount = 15000, Genres = new List<string> { "科幻", "太空" }, LeadPerson = "Villeneuve", DedupKey = "v7-2" },
                new CandidateItem { InternalId = 3, Name = "爱在黎明破晓前", MediaType = "Movie", CommunityRating = 8.8, VoteCount = 12000, Genres = new List<string> { "爱情", "文艺" }, LeadPerson = "Linklater1", DedupKey = "v7-3" },
                new CandidateItem { InternalId = 4, Name = "爱在日落黄昏时", MediaType = "Movie", CommunityRating = 8.7, VoteCount = 11000, Genres = new List<string> { "爱情", "文艺" }, LeadPerson = "Linklater2", DedupKey = "v7-4" },
            };
            var interactions = new List<UserInteraction>
            {
                new UserInteraction { UserId = "u1", ItemInternalId = 1, IsFavorite = true, Played = true, PlayCount = 2, LastPlayedDateUtc = today.AddDays(-5) },
                new UserInteraction { UserId = "u2", ItemInternalId = 3, IsFavorite = true, Played = true, PlayCount = 2, LastPlayedDateUtc = today.AddDays(-5) },
            };
            var rule = new PickRule
            {
                Id = "today001",
                Name = "为你推荐",
                MediaTypes = "Movie",
                MinRating = 7.5,
                Count = 1,
                CooldownDays = 0,
                SelectionMode = "SmartTaste",
                ExplorationPercent = 0,
            };

            var poolU1 = items.Where(x => x.InternalId != 1).ToList();
            var poolU2 = items.Where(x => x.InternalId != 3).ToList();
            var pickU1 = SelectionEngine.SelectDailyItems(rule, poolU1, null, today, forceRotate: false, customSeed: 19, profileContextItems: items, interactions: interactions, targetUserId: "u1");
            var pickU2 = SelectionEngine.SelectDailyItems(rule, poolU2, null, today, forceRotate: false, customSeed: 19, profileContextItems: items, interactions: interactions, targetUserId: "u2");

            Assert.Single(pickU1.Selected);
            Assert.Single(pickU2.Selected);
            Assert.Equal(2, pickU1.Selected[0].InternalId); // u1 gets Sci-Fi (降临)
            Assert.Equal(4, pickU2.Selected[0].InternalId); // u2 gets Romance (爱在日落黄昏时)

            // 3. Config fingerprint reflects surviving rule fields
            var fp1 = SelectionEngine.ComputeRuleConfigFingerprint(rule);
            rule.UseLlm = true;
            var fp2 = SelectionEngine.ComputeRuleConfigFingerprint(rule);
            Assert.NotEqual(fp1, fp2);

            // 4. Existing v6.x Emby.DailyPicks.history.json with legacy BoxSet/global fields deserializes cleanly without losing UserPicks or RecentKeys
            var legacyHistoryJson = @"{
  ""LastDate"": ""2026-12-26"",
  ""LastUpdatedUtc"": ""2026-12-26T20:00:00Z"",
  ""LastTargetId"": ""71344"",
  ""ConfigFingerprint"": ""OLD12345"",
  ""LastTheme"": ""旧版全服主题"",
  ""LastEditorial"": ""旧版合集导语"",
  ""ManagedOverviewWritten"": true,
  ""TodayItemIds"": [101, 102],
  ""RecentKeys"": { ""Movie:Tmdb:101"": ""2026-12-26"" },
  ""UserPicks"": {
    ""u1"": {
      ""LastDate"": ""2026-12-26"",
      ""ConfigFingerprint"": ""OLD12345"",
      ""UsedLlm"": true,
      ""Theme"": ""个人冬夜悬疑"",
      ""ItemIds"": [201, 202],
      ""RecentKeys"": { ""Movie:Tmdb:201"": ""2026-12-26"" }
    }
  }
}";
            var deserializedHist = System.Text.Json.JsonSerializer.Deserialize<RuleHistory>(legacyHistoryJson);
            Assert.NotNull(deserializedHist);
            Assert.Equal("2026-12-26", deserializedHist.LastDate);
            Assert.Equal(2, deserializedHist.TodayItemIds.Count);
            Assert.True(deserializedHist.RecentKeys.ContainsKey("Movie:Tmdb:101"));
            Assert.True(deserializedHist.UserPicks.ContainsKey("u1"));
            Assert.Equal("个人冬夜悬疑", deserializedHist.UserPicks["u1"].Theme);
            Assert.Equal(2, deserializedHist.UserPicks["u1"].ItemIds.Count);
        }
    }
}
