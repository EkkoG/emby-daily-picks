using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Emby.DailyPicks.Configuration;
using Emby.DailyPicks.Services;
using MediaBrowser.Common.Extensions;
using MediaBrowser.Controller.Collections;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Net;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Activity;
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

    [Route("/DailyPicks/TestExternal", "POST", Summary = "Test optional Open-Meteo weather, TMDB trending/theatrical, and Watchlist RSS signals")]
    [Authenticated(Roles = "Admin")]
    public class TestExternalSignalsRequest : IReturn<ExternalSignalsTestResult>
    {
        public bool WeatherEnabled { get; set; }
        public string WeatherLocationName { get; set; }
        public string WeatherLatitude { get; set; }
        public string WeatherLongitude { get; set; }
        public string TmdbApiKey { get; set; }
        public bool EnableTheatricalLinks { get; set; } = true;
        public string WatchlistRssUrls { get; set; }
    }

    [Route("/DailyPicks/VerifyDouban", "POST", Summary = "Verify a Douban ID or profile URL and return nickname and interest counts")]
    [Authenticated(Roles = "Admin")]
    public class VerifyDoubanRequest : IReturn<DoubanVerifyResult>
    {
        public string DoubanId { get; set; }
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

    public class DailyPicksApiService : IService, IRequiresRequest
    {
        private readonly ILibraryManager _libraryManager;
        private readonly IUserManager _userManager;
        private readonly IAuthorizationContext _authContext;
        private readonly DailyPicksService _service;

        public IRequest Request { get; set; }

        public DailyPicksApiService(
            ILibraryManager libraryManager,
            ICollectionManager collectionManager,
            IPlaylistManager playlistManager,
            IUserManager userManager,
            IUserDataManager userDataManager,
            IAuthorizationContext authContext,
            IJsonSerializer jsonSerializer,
            ILogManager logManager,
            IActivityManager activityManager,
            IProviderManager providerManager)
        {
            _libraryManager = libraryManager;
            _userManager = userManager;
            _authContext = authContext;
            _service = new DailyPicksService(
                libraryManager,
                collectionManager,
                playlistManager,
                userManager,
                userDataManager,
                jsonSerializer,
                logManager,
                activityManager,
                providerManager);
        }

        public DailyPicksStatusResponse Get(GetDailyPicksStatusRequest request)
        {
            var resp = new DailyPicksStatusResponse();

            var folders = _libraryManager.GetVirtualFolders() ?? new List<MediaBrowser.Model.Entities.VirtualFolderInfo>();
            foreach (var vf in folders)
            {
                if (vf == null || string.IsNullOrWhiteSpace(vf.ItemId)) continue;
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
            if (_authContext == null || Request == null)
            {
                throw new SecurityException("无法验证请求身份。");
            }

            var auth = _authContext.GetAuthorizationInfo(Request);
            if (auth == null || (auth.User == null && string.IsNullOrWhiteSpace(auth.Token)))
            {
                throw new SecurityException("未认证请求。");
            }

            // Fail-closed: Admin is either an Administrator user OR a server-level API key (User == null, Token present)
            var isAdmin = (auth.User != null && auth.User.Policy?.IsAdministrator == true)
                          || (auth.User == null && auth.UserId <= 0 && !string.IsNullOrWhiteSpace(auth.Token));
            var effectiveUserId = request?.UserId ?? string.Empty;

            if (!isAdmin)
            {
                if (auth.User == null)
                {
                    throw new SecurityException("无权访问用户推荐。");
                }

                var callerUid = DailyPicksService.NormalizeUserId(auth.User.Id.ToString("N"));
                var reqUid = DailyPicksService.NormalizeUserId(request?.UserId);
                if (!string.IsNullOrEmpty(reqUid) && !string.Equals(reqUid, callerUid, StringComparison.OrdinalIgnoreCase))
                {
                    throw new SecurityException("无权访问其他用户的个人推荐。");
                }

                effectiveUserId = callerUid;
            }

            return _service.GetUserPicks(request?.RuleId, effectiveUserId, isAdmin);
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

        public Task<object> Post(VerifyDoubanRequest request)
        {
            return VerifyDoubanInternalAsync(request);
        }

        private async Task<object> VerifyDoubanInternalAsync(VerifyDoubanRequest request)
        {
            using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
            {
                try
                {
                    return await _service.VerifyDoubanUserAsync(request?.DoubanId ?? string.Empty, cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return new DoubanVerifyResult { Success = false, Error = "校验超时，请稍后重试" };
                }
            }
        }

        private async Task<object> TestExternalInternalAsync(TestExternalSignalsRequest request)
        {
            var saved = Plugin.Instance?.Configuration?.External;
            var settings = new ExternalSignalsSettings
            {
                WeatherEnabled = request?.WeatherEnabled ?? false,
                WeatherLocationName = request?.WeatherLocationName ?? string.Empty,
                WeatherLatitude = request?.WeatherLatitude ?? string.Empty,
                WeatherLongitude = request?.WeatherLongitude ?? string.Empty,
                TmdbApiKey = request != null && request.TmdbApiKey != null ? request.TmdbApiKey : (saved?.TmdbApiKey ?? string.Empty),
                EnableTheatricalLinks = request?.EnableTheatricalLinks ?? true,
                WatchlistRssUrls = request?.WatchlistRssUrls ?? string.Empty,
            };

            using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25)))
            {
                try
                {
                    return await _service.TestExternalSignalsAsync(settings, cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return new ExternalSignalsTestResult
                    {
                        WeatherConfigured = settings.WeatherEnabled,
                        WeatherError = settings.WeatherEnabled ? "检测超时" : string.Empty,
                        TmdbConfigured = !string.IsNullOrWhiteSpace(settings.TmdbApiKey),
                        TmdbError = !string.IsNullOrWhiteSpace(settings.TmdbApiKey) ? "检测超时" : string.Empty,
                    };
                }
            }
        }

        private async Task<object> TestLlmInternalAsync(TestLlmRequest request)
        {
            var saved = Plugin.Instance?.Configuration?.Llm;
            var targetUrl = request?.ApiBaseUrl ?? string.Empty;
            var apiKey = request?.ApiKey;
            if (apiKey == null && SameOrigin(targetUrl, saved?.ApiBaseUrl))
            {
                apiKey = saved?.ApiKey ?? string.Empty;
            }

            var settings = new LlmSettings
            {
                Enabled = true,
                ApiBaseUrl = targetUrl,
                ApiKey = apiKey ?? string.Empty,
                Model = request?.Model ?? string.Empty,
                ApiStyle = string.IsNullOrWhiteSpace(request?.ApiStyle) ? "auto" : request.ApiStyle,
                TimeoutSeconds = Math.Max(10, Math.Min(30, request != null && request.TimeoutSeconds > 0 ? request.TimeoutSeconds : 25)),
            };

            using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(35)))
            {
                try
                {
                    var res = await _service.TestLlmAsync(settings, cts.Token).ConfigureAwait(false);
                    return new TestLlmResponse
                    {
                        Success = res.Success,
                        EndpointUsed = res.EndpointUsed,
                        Reply = res.Content,
                        Error = res.Error,
                    };
                }
                catch (OperationCanceledException)
                {
                    return new TestLlmResponse { Success = false, Error = "LLM 连通性测试超时" };
                }
            }
        }

        private static bool SameOrigin(string urlA, string urlB)
        {
            if (string.IsNullOrWhiteSpace(urlA) || string.IsNullOrWhiteSpace(urlB)) return false;
            if (!Uri.TryCreate(urlA.Trim(), UriKind.Absolute, out var a) ||
                !Uri.TryCreate(urlB.Trim(), UriKind.Absolute, out var b))
            {
                return false;
            }

            return string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase) &&
                   a.Port == b.Port;
        }

        private async Task<object> RunInternalAsync(RunDailyPicksRequest request)
        {
            using (var cts = new CancellationTokenSource(TimeSpan.FromMinutes(10)))
            {
                var results = await _service.RunRulesAsync(
                    request?.RuleId,
                    request?.ForceRotate ?? false,
                    cts.Token,
                    progress: null,
                    lockTimeout: TimeSpan.FromSeconds(3)).ConfigureAwait(false);

                return new RunDailyPicksResponse
                {
                    Results = results,
                };
            }
        }
    }
}
