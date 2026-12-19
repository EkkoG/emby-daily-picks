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
                ProfileUserId = "u1",
                ExplorationPercent = 0,
                DiversityStrength = 0.2,
            };

            var pool = items.Where(x => x.InternalId >= 7).ToList();
            var res = SelectionEngine.SelectDailyItems(rule, pool, null, today, false, customSeed: 11, profileContextItems: items, interactions: interactions);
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

            var ruleU1 = new PickRule { Id = "fr1", Name = "U1", MediaTypes = "Movie", MinRating = 8.0, Count = 2, CooldownDays = 0, SelectionMode = "SmartTaste", ProfileUserId = "u1", ExplorationPercent = 0 };
            var unwatchedU1 = items.Where(x => x.InternalId >= 11).ToList();
            var resU1 = SelectionEngine.SelectDailyItems(ruleU1, unwatchedU1, null, today, false, customSeed: 5, profileContextItems: items, interactions: interactions);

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
        public void V6_ImdbStream_TheatricalPrequel_WatchlistRss_CoupleOverlap_And_PaletteCleanser()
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

            // 4. Couple Golden Overlap + Binge-Fatigue Palette Cleanser
            var today = new DateTime(2026, 12, 19);
            var catalog = new List<CandidateItem>
            {
                // u1 watched dark crime 1 & 2 recently (triggers Binge Fatigue!)
                new CandidateItem { InternalId = 1, Name = "Dark 1", MediaType = "Movie", CommunityRating = 8.4, Genres = new List<string> { "犯罪", "悬疑" }, LeadPerson = "D1", DedupKey = "c1" },
                new CandidateItem { InternalId = 2, Name = "Dark 2", MediaType = "Movie", CommunityRating = 8.4, Genres = new List<string> { "惊悚", "犯罪" }, LeadPerson = "D2", DedupKey = "c2" },
                // u2 loves Sci-Fi & Comedy
                new CandidateItem { InternalId = 3, Name = "U2 Fav", MediaType = "Movie", CommunityRating = 8.5, Genres = new List<string> { "科幻", "喜剧" }, LeadPerson = "D3", DedupKey = "c3" },
                // Overlap gem: Sci-Fi + Suspense (appeals to BOTH u1 & u2, neither watched!)
                new CandidateItem { InternalId = 4, Name = "Couple Overlap Gem", MediaType = "Movie", CommunityRating = 8.6, Genres = new List<string> { "科幻", "悬疑" }, LeadPerson = "D4", DedupKey = "c4" },
                // Upbeat light comedy (Palette Cleanser!)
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
                new UserInteraction { UserId = "u2", ItemInternalId = 3, IsFavorite = true, Played = true, PlayCount = 1, LastPlayedDateUtc = today.AddDays(-3) },
            };

            var rule = new PickRule
            {
                Id = "couple_v6",
                Name = "Couple Night",
                MediaTypes = "Movie",
                MinRating = 7.5,
                Count = 8,
                CooldownDays = 0,
                SelectionMode = "SmartTaste",
                CoupleUserIds = "u1,u2",
                EnableRichDimensions = true,
                ExplorationPercent = 20,
            };

            var res = SelectionEngine.SelectDailyItems(rule, catalog, null, today, false, customSeed: 21, profileContextItems: catalog, interactions: interactions, nowUtcOverride: today);
            Assert.Equal(8, res.Selected.Count);
            // Neither u1's nor u2's already-watched movies appear in couple picks!
            Assert.DoesNotContain(res.Selected, x => x.InternalId == 1 || x.InternalId == 2 || x.InternalId == 3);
            Assert.Contains(res.Selected, x => x.InternalId == 4); // Couple Overlap Gem wins!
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
        public void CoupleMode_NarrowUnwatchedPool_NeverReinjectsWatchedItemsInTopUp()
        {
            var today = new DateTime(2026, 12, 19);
            var catalog = new List<CandidateItem>();
            for (var i = 1; i <= 10; i++)
            {
                catalog.Add(new CandidateItem
                {
                    InternalId = i,
                    Name = $"Film {i}",
                    MediaType = "Movie",
                    CommunityRating = 8.5,
                    Genres = new List<string> { "科幻" },
                    LeadPerson = $"P{i}",
                    DedupKey = $"cp{i}",
                });
            }

            // 4 items already watched by u1 or u2 -> only 6 unwatched remain while rule.Count == 8!
            var interactions = new List<UserInteraction>
            {
                new UserInteraction { UserId = "u1", ItemInternalId = 1, IsFavorite = true, Played = true, PlayCount = 1, LastPlayedDateUtc = today.AddDays(-5) },
                new UserInteraction { UserId = "u1", ItemInternalId = 2, IsFavorite = true, Played = true, PlayCount = 1, LastPlayedDateUtc = today.AddDays(-4) },
                new UserInteraction { UserId = "u2", ItemInternalId = 3, IsFavorite = true, Played = true, PlayCount = 1, LastPlayedDateUtc = today.AddDays(-3) },
                new UserInteraction { UserId = "u2", ItemInternalId = 4, IsFavorite = true, Played = true, PlayCount = 1, LastPlayedDateUtc = today.AddDays(-2) },
            };

            var rule = new PickRule
            {
                Id = "couple_narrow",
                Name = "Couple Narrow",
                MediaTypes = "Movie",
                MinRating = 7.0,
                Count = 8,
                CooldownDays = 0,
                SelectionMode = "SmartTaste",
                CoupleUserIds = "u1,u2",
                EnableRichDimensions = true,
            };

            var res = SelectionEngine.SelectDailyItems(rule, catalog, null, today, false, customSeed: 31, profileContextItems: catalog, interactions: interactions, nowUtcOverride: today);
            Assert.Equal(6, res.Selected.Count);
            Assert.DoesNotContain(res.Selected, x => x.InternalId <= 4);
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
            // 1. Verify CN & EN Emby ActivityLog parser
            Assert.True(Emby.DailyPicks.Services.DailyPicksService.TryParseActivityPlayback(
                "VideoPlaybackStopped",
                "ciel 在 iPad 上停止播放 武林外传 - 邢捕头勇破杀鸡案",
                out var cnUser,
                out var cnTitle));
            Assert.Equal("ciel", cnUser);
            Assert.Equal("武林外传 - 邢捕头勇破杀鸡案", cnTitle);

            Assert.True(Emby.DailyPicks.Services.DailyPicksService.TryParseActivityPlayback(
                "VideoPlayback",
                "Alice is playing Murder on the Orient Express on Apple TV",
                out var enUser,
                out var enTitle));
            Assert.Equal("Alice", enUser);
            Assert.Equal("Murder on the Orient Express", enTitle);

            Assert.False(Emby.DailyPicks.Services.DailyPicksService.TryParseActivityPlayback(
                "AuthenticationSucceeded",
                "ciel 已在 Emby 上被验证",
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
                ProfileUserId = "u1",
                ExcludePlayedForUserId = "u1",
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
                nowUtcOverride: now);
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
                nowUtcOverride: now);
            Assert.Single(resB.Selected);
            Assert.Equal(202, resB.Selected[0].InternalId);
        }
    }
}
