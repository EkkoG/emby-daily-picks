using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Emby.DailyPicks.Configuration;
using Emby.DailyPicks.Services;
using MediaBrowser.Controller.Collections;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Querying;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Services;

namespace Emby.DailyPicks.Api
{
    [Route("/DailyPicks/Status", "GET", Summary = "Get Daily Picks plugin status, libraries, users, and rule history")]
    [Authenticated(Roles = "Admin")]
    public class GetDailyPicksStatusRequest : IReturn<DailyPicksStatusResponse>
    {
    }

    [Route("/DailyPicks/Run", "POST", Summary = "Run Daily Picks sync for one rule or all enabled rules")]
    [Authenticated(Roles = "Admin")]
    public class RunDailyPicksRequest : IReturn<RunDailyPicksResponse>
    {
        public string RuleId { get; set; }
        public bool ForceRotate { get; set; }
    }

    [Route("/DailyPicks/TestLlm", "POST", Summary = "Test OpenAI-compatible LLM endpoint connectivity")]
    [Authenticated(Roles = "Admin")]
    public class TestLlmRequest : IReturn<TestLlmResponse>
    {
        public string ApiBaseUrl { get; set; }
        public string ApiKey { get; set; }
        public string Model { get; set; }
        public string ApiStyle { get; set; }
        public int TimeoutSeconds { get; set; }
    }

    [Route("/DailyPicks/TestExternal", "POST", Summary = "Test optional Open-Meteo weather and TMDB trending external signals")]
    [Authenticated(Roles = "Admin")]
    public class TestExternalSignalsRequest : IReturn<ExternalSignalsTestResult>
    {
        public bool WeatherEnabled { get; set; }
        public string WeatherLocationName { get; set; }
        public string WeatherLatitude { get; set; }
        public string WeatherLongitude { get; set; }
        public string TmdbApiKey { get; set; }
    }

    [Route("/DailyPicks/UserPicks", "GET", Summary = "Get personalized daily pick ItemIds for a user (falls back to shared rule picks)")]
    [Authenticated]
    public class GetUserPicksRequest : IReturn<UserPicksLookupResult>
    {
        public string RuleId { get; set; }
        public string UserId { get; set; }
    }

    public class TestLlmResponse
    {
        public bool Success { get; set; }
        public string EndpointUsed { get; set; }
        public string Reply { get; set; }
        public string Error { get; set; }
    }

    public class LibraryOptionDto
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string CollectionType { get; set; }
    }

    public class UserOptionDto
    {
        public string Id { get; set; }
        public string Name { get; set; }
    }

    public class RuleStatusDto
    {
        public string RuleId { get; set; }
        public string LastDate { get; set; }
        public string LastUpdatedUtc { get; set; }
        public string LastTargetId { get; set; }
        public string LastTheme { get; set; }
        public string LastEditorial { get; set; }
        public int CurrentCount { get; set; }
        public int CooldownTrackedCount { get; set; }
        public int PerUserCount { get; set; }
    }

    public class DailyPicksStatusResponse
    {
        public List<LibraryOptionDto> Libraries { get; set; } = new List<LibraryOptionDto>();
        public List<UserOptionDto> Users { get; set; } = new List<UserOptionDto>();
        public List<RuleStatusDto> RuleStatuses { get; set; } = new List<RuleStatusDto>();
    }

    public class RunDailyPicksResponse
    {
        public List<RuleSyncResult> Results { get; set; } = new List<RuleSyncResult>();
    }

    public class DailyPicksApiService : IService
    {
        private readonly ILibraryManager _libraryManager;
        private readonly IUserManager _userManager;
        private readonly DailyPicksService _service;

        public DailyPicksApiService(
            ILibraryManager libraryManager,
            ICollectionManager collectionManager,
            IPlaylistManager playlistManager,
            IUserManager userManager,
            IUserDataManager userDataManager,
            IJsonSerializer jsonSerializer,
            ILogManager logManager)
        {
            _libraryManager = libraryManager;
            _userManager = userManager;
            _service = new DailyPicksService(
                libraryManager,
                collectionManager,
                playlistManager,
                userManager,
                userDataManager,
                jsonSerializer,
                logManager);
        }

        public DailyPicksStatusResponse Get(GetDailyPicksStatusRequest request)
        {
            var resp = new DailyPicksStatusResponse();

            var folders = _libraryManager.GetVirtualFolders() ?? new List<MediaBrowser.Model.Entities.VirtualFolderInfo>();
            foreach (var vf in folders)
            {
                if (vf == null || string.IsNullOrWhiteSpace(vf.ItemId))
                {
                    continue;
                }

                // Skip boxsets / playlists virtual containers from source library options
                var ct = vf.CollectionType ?? string.Empty;
                if (string.Equals(ct, "boxsets", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(ct, "playlists", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                resp.Libraries.Add(new LibraryOptionDto
                {
                    Id = vf.ItemId,
                    Name = vf.Name ?? vf.ItemId,
                    CollectionType = ct,
                });
            }

            var users = _userManager.GetUserList(new UserQuery());
            if (users != null)
            {
                foreach (var u in users.Where(x => x != null))
                {
                    resp.Users.Add(new UserOptionDto
                    {
                        Id = u.Id.ToString("N"),
                        Name = u.Name ?? u.Id.ToString("N"),
                    });
                }
            }

            var history = _service.GetHistorySnapshot();
            foreach (var kv in history.Rules)
            {
                var h = kv.Value;
                resp.RuleStatuses.Add(new RuleStatusDto
                {
                    RuleId = kv.Key,
                    LastDate = h?.LastDate ?? string.Empty,
                    LastUpdatedUtc = h?.LastUpdatedUtc ?? string.Empty,
                    LastTargetId = h?.LastTargetId ?? string.Empty,
                    LastTheme = h?.LastTheme ?? string.Empty,
                    LastEditorial = h?.LastEditorial ?? string.Empty,
                    CurrentCount = h?.TodayItemIds?.Count ?? 0,
                    CooldownTrackedCount = h?.RecentKeys?.Count ?? 0,
                    PerUserCount = h?.UserPicks?.Count ?? 0,
                });
            }

            return resp;
        }

        public UserPicksLookupResult Get(GetUserPicksRequest request)
        {
            return _service.GetUserPicks(request?.RuleId, request?.UserId);
        }

        public Task<object> Post(RunDailyPicksRequest request)
        {
            return RunInternalAsync(request);
        }

        public Task<object> Post(TestLlmRequest request)
        {
            return TestLlmInternalAsync(request);
        }

        public Task<object> Post(TestExternalSignalsRequest request)
        {
            return TestExternalInternalAsync(request);
        }

        private async Task<object> TestExternalInternalAsync(TestExternalSignalsRequest request)
        {
            var settings = new ExternalSignalsSettings
            {
                WeatherEnabled = request?.WeatherEnabled ?? false,
                WeatherLocationName = request?.WeatherLocationName ?? string.Empty,
                WeatherLatitude = request?.WeatherLatitude ?? string.Empty,
                WeatherLongitude = request?.WeatherLongitude ?? string.Empty,
                TmdbApiKey = request?.TmdbApiKey ?? string.Empty,
            };
            return await _service.TestExternalSignalsAsync(settings, CancellationToken.None).ConfigureAwait(false);
        }

        private async Task<object> TestLlmInternalAsync(TestLlmRequest request)
        {
            var settings = new LlmSettings
            {
                Enabled = true,
                ApiBaseUrl = request?.ApiBaseUrl ?? string.Empty,
                ApiKey = request?.ApiKey ?? string.Empty,
                Model = request?.Model ?? string.Empty,
                ApiStyle = string.IsNullOrWhiteSpace(request?.ApiStyle) ? "auto" : request.ApiStyle,
                TimeoutSeconds = request != null && request.TimeoutSeconds > 0 ? request.TimeoutSeconds : 30,
            };
            var res = await _service.TestLlmAsync(settings, CancellationToken.None).ConfigureAwait(false);
            return new TestLlmResponse
            {
                Success = res.Success,
                EndpointUsed = res.EndpointUsed,
                Reply = res.Content,
                Error = res.Error,
            };
        }

        private async Task<object> RunInternalAsync(RunDailyPicksRequest request)
        {
            var results = await _service.RunRulesAsync(
                request?.RuleId,
                request?.ForceRotate ?? false,
                CancellationToken.None).ConfigureAwait(false);

            return new RunDailyPicksResponse
            {
                Results = results,
            };
        }
    }
}
