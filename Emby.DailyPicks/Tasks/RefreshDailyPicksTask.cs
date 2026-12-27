using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Emby.DailyPicks.Services;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Activity;
using MediaBrowser.Model.Logging;
using MediaBrowser.Model.Serialization;
using MediaBrowser.Model.Tasks;

namespace Emby.DailyPicks.Tasks
{
    public class RefreshDailyPicksTask : IScheduledTask
    {
        private readonly DailyPicksService _service;

        public RefreshDailyPicksTask(
            ILibraryManager libraryManager,
            IUserManager userManager,
            IUserDataManager userDataManager,
            IJsonSerializer jsonSerializer,
            ILogManager logManager,
            IActivityManager activityManager)
        {
            _service = new DailyPicksService(
                libraryManager,
                userManager,
                userDataManager,
                jsonSerializer,
                logManager,
                activityManager);
        }

        public string Name => "Refresh Daily Picks";

        public string Key => "EmbyDailyPicksRefresh";

        public string Description =>
            "按每日推荐规则为每位成员自动生成首页「为你推荐」（当日已刷新过的规则会自动跳过，保留防重冷却记录）。";

        public string Category => "Daily Picks";

        public Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            return _service.RunRulesAsync(null, forceRotate: false, cancellationToken, progress);
        }

        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
        {
            return new[]
            {
                new TaskTriggerInfo
                {
                    Type = TaskTriggerInfo.TriggerDaily,
                    TimeOfDayTicks = TimeSpan.FromHours(4).Ticks,
                },
            };
        }
    }

    public class ForceRotateDailyPicksTask : IScheduledTask
    {
        private readonly DailyPicksService _service;

        public ForceRotateDailyPicksTask(
            ILibraryManager libraryManager,
            IUserManager userManager,
            IUserDataManager userDataManager,
            IJsonSerializer jsonSerializer,
            ILogManager logManager,
            IActivityManager activityManager)
        {
            _service = new DailyPicksService(
                libraryManager,
                userManager,
                userDataManager,
                jsonSerializer,
                logManager,
                activityManager);
        }

        public string Name => "Force Rotate Daily Picks";

        public string Key => "EmbyDailyPicksForceRotate";

        public string Description =>
            "忽略当日已刷新状态，立即为所有已启用的推荐规则重新生成新一批片单。";

        public string Category => "Daily Picks";

        public Task Execute(CancellationToken cancellationToken, IProgress<double> progress)
        {
            return _service.RunRulesAsync(null, forceRotate: true, cancellationToken, progress);
        }

        public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
        {
            return Array.Empty<TaskTriggerInfo>();
        }
    }
}
