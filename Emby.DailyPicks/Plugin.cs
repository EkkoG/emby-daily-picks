using System;
using System.Collections.Generic;
using System.IO;
using Emby.DailyPicks.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Emby.DailyPicks
{
    public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages, IHasThumbImage
    {
        public static Plugin Instance { get; private set; }

        public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
            : base(applicationPaths, xmlSerializer)
        {
            Instance = this;
        }

        public override string Name => "Daily Picks";

        public override string Description =>
            "v7.0 每日个性推荐插件：每天按规则为每位 Emby 成员独立生成首页「为你推荐」，自动排除个人已看内容，结合评分票数校准、续集防剧透、追剧续看与可选豆瓣/AI 选片，通过 /DailyPicks/UserPicks 接口直接输出，不创建多余合集或播放列表。";

        public override Guid Id => new Guid("8b4d7e2a-3f1c-4a9e-b62d-9c5f0e81a4b2");

        public string HistoryFilePath =>
            Path.Combine(ApplicationPaths.PluginConfigurationsPath, "Emby.DailyPicks.history.json");

        public string ImdbCacheFilePath =>
            Path.Combine(ApplicationPaths.PluginConfigurationsPath, "Emby.DailyPicks.imdb.tsv");

        public string EmbeddingsFilePath =>
            Path.Combine(ApplicationPaths.PluginConfigurationsPath, "Emby.DailyPicks.embeddings.tsv");

        public string DoubanCacheFilePath =>
            Path.Combine(ApplicationPaths.PluginConfigurationsPath, "Emby.DailyPicks.douban.json");

        public string EmbyCachePath =>
            ApplicationPaths?.CachePath ?? string.Empty;

        public Stream GetThumbImage()
        {
            var type = GetType();
            return type.Assembly.GetManifestResourceStream(type.Namespace + ".thumb.png");
        }

        public ImageFormat ThumbImageFormat => ImageFormat.Png;

        public IEnumerable<PluginPageInfo> GetPages()
        {
            return new[]
            {
                new PluginPageInfo
                {
                    Name = "DailyPicksConfigPage",
                    EmbeddedResourcePath = GetType().Namespace + ".Configuration.configPage.html",
                    EnableInMainMenu = false,
                },
                new PluginPageInfo
                {
                    Name = "DailyPicksConfigPageJs",
                    EmbeddedResourcePath = GetType().Namespace + ".Configuration.configPage.js",
                },
            };
        }
    }
}
