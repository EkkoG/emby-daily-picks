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
            "v6.0 通用智能每日精选插件：支持电影、剧集与混合库多规则每日轮换，内置四族软饱和多维引擎、贝叶斯评分置信度、IMDb 公开票数、可选 LLM/向量语义策展与千人千面，支持 BoxSet / Playlist / VirtualOnly 输出。";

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
