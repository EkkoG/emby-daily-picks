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
    }
}
