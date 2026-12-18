using System;
using System.Collections.Generic;
using System.Linq;
using Emby.DailyPicks.Configuration;
using Emby.DailyPicks.Engine;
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
                ExcludePlayedForUserId = "user-1",
                Count = 20,
                CooldownDays = 30,
                MaxPerLeadPerson = 0,
            };

            var res = SelectionEngine.SelectDailyItems(rule, catalog, null, new DateTime(2026, 12, 18), false);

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
                ProfileUserId = "u1",
                ExcludePlayedForUserId = "u1",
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
                interactions: interactions);

            Assert.Equal(2, res.Selected.Count);
            Assert.Contains(res.Selected, x => x.InternalId == 2); // Interstellar via TF-IDF taste
            Assert.Contains(res.Selected, x => x.InternalId == 3); // Parasite via multi-user CF!
        }

        [Fact]
        public void LlmCurator_Rejects_Hallucinated_Ids_Enforces_Ratio_And_Formats_Overview()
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

            var ov = LlmCurator.FormatBoxSetOverview(new DateTime(2026, 12, 18), outcome.Theme, outcome.Editorial, outcome.Selected, outcome.ReasonsById);
            Assert.Contains("权谋与秩序的博弈", ov);
            Assert.Contains("《教父》", ov);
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
                ProfileUserId = "u1",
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
                interactions: interactions);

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
                ProfileUserId = "u1",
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
                interactions: interactions);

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
                ProfileUserId = "u1",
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
                externalContext: extCtx);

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
    }
}
