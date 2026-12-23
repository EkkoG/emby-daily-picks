using System;
using System.Collections.Generic;
using MediaBrowser.Model.Plugins;

namespace Emby.DailyPicks.Configuration
{
    public class PluginConfiguration : BasePluginConfiguration
    {
        public LlmSettings Llm { get; set; } = new LlmSettings();

        public ExternalSignalsSettings External { get; set; } = new ExternalSignalsSettings();

        public List<PickRule> Rules { get; set; } = new List<PickRule>();
    }

    public class ExternalSignalsSettings
    {
        /// <summary>
        /// Enable optional daily local weather mood curation via Open-Meteo (free, no API key required).
        /// </summary>
        public bool WeatherEnabled { get; set; } = false;

        /// <summary>
        /// Display name of the location (e.g. "上海", "北京", "Tokyo").
        /// </summary>
        public string WeatherLocationName { get; set; } = string.Empty;

        /// <summary>
        /// Latitude in decimal degrees (e.g. "31.23").
        /// </summary>
        public string WeatherLatitude { get; set; } = string.Empty;

        /// <summary>
        /// Longitude in decimal degrees (e.g. "121.47").
        /// </summary>
        public string WeatherLongitude { get; set; } = string.Empty;

        /// <summary>
        /// Optional TMDB API Key (v3 API key or v4 Read Access Token) to match weekly global trending
        /// and theatrical now_playing/upcoming prequels against local library.
        /// Leave empty to disable cleanly with zero external calls.
        /// </summary>
        public string TmdbApiKey { get; set; } = string.Empty;

        /// <summary>
        /// Enable weekly free IMDb public ratings dataset (datasets.imdbws.com/title.ratings.tsv.gz, zero API key)
        /// filtered strictly to local library IMDb IDs for 100% real vote counts &amp; certified hidden gems.
        /// </summary>
        public bool EnableImdbDataset { get; set; } = true;

        /// <summary>
        /// When TmdbApiKey is configured, also fetch theatrical now_playing &amp; upcoming movies once per day
        /// to surface prequels / earlier entries already in the local library.
        /// </summary>
        public bool EnableTheatricalLinks { get; set; } = true;

        /// <summary>
        /// Optional comma or newline-separated public Watchlist RSS URLs (e.g. Letterboxd / Douban RSS)
        /// to boost unwatched watchlist items already sitting in the local library.
        /// </summary>
        public string WatchlistRssUrls { get; set; } = string.Empty;

        /// <summary>
        /// Optional Emby tag written by external auto-discovery tools (e.g. MoviePilot SmartDiscover).
        /// Newly added items (within 14 days) carrying this tag bypass the 0-7d "Latest" shelf penalty
        /// and receive a Discovery boost so users immediately see auto-acquired picks in Daily Picks.
        /// Leave empty to disable.
        /// </summary>
        public string DiscoveryBoostTag { get; set; } = "智能淘片";

        /// <summary>
        /// Enable optional built-in Douban public data source (zero cookie, incremental cache).
        /// </summary>
        public bool DoubanEnabled { get; set; } = false;

        /// <summary>
        /// Emby UserId <-> Douban ID mapping table for per-user 1-5 star taste, wishlist &amp; watched dedup.
        /// </summary>
        public List<DoubanUserMapping> DoubanUsers { get; set; } = new List<DoubanUserMapping>();

        /// <summary>
        /// Optional: automatically mark newly matched Douban "watched" movies/seasons as played in Emby
        /// (default OFF; never overwrites in-progress playback).
        /// </summary>
        public bool DoubanSyncWatchedToEmby { get; set; } = false;
    }

    public class DoubanUserMapping
    {
        public string EmbyUserId { get; set; } = string.Empty;
        public string DoubanId { get; set; } = string.Empty;
        public string DoubanNickname { get; set; } = string.Empty;
    }

    public class LlmSettings
    {
        public bool Enabled { get; set; } = false;

        /// <summary>
        /// OpenAI-compatible base URL, e.g. "https://api.openai.com", "https://api.deepseek.com",
        /// "http://10.10.0.11:8080", or "http://127.0.0.1:11434" (Ollama).
        /// </summary>
        public string ApiBaseUrl { get; set; } = string.Empty;

        /// <summary>
        /// Optional for keyless local Ollama / vLLM gateways; required for hosted APIs.
        /// </summary>
        public string ApiKey { get; set; } = string.Empty;

        public string Model { get; set; } = "gpt-4o-mini";

        /// <summary>
        /// "auto" (prefers Responses API, falls back to Chat Completions), "responses", or "chat".
        /// </summary>
        public string ApiStyle { get; set; } = "auto";

        public int TimeoutSeconds { get; set; } = 90;

        /// <summary>
        /// SmartTaste recall multiplier before LLM reranking (e.g. 3 -> recall up to 90 candidates for 30 picks).
        /// </summary>
        public int RecallMultiplier { get; set; } = 3;

        /// <summary>
        /// Allow LLM to invoke read-only in-memory Emby library tools during curation (search_library, get_item_detail, get_user_watch_history, get_recent_recommendations).
        /// </summary>
        public bool EnableTools { get; set; } = true;

        /// <summary>
        /// Enable incremental /v1/embeddings semantic vectors for plot/vibe similarity and full-library CuratorPrompt recall.
        /// </summary>
        public bool EnableEmbeddings { get; set; } = false;

        /// <summary>
        /// Optional embedding model name (e.g. "text-embedding-3-small" or Ollama "bge-m3").
        /// </summary>
        public string EmbeddingModel { get; set; } = string.Empty;
    }

    public class PickRule
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N").Substring(0, 8);

        public bool Enabled { get; set; } = true;

        /// <summary>
        /// Display name and target BoxSet / Playlist name in Emby.
        /// </summary>
        public string Name { get; set; } = "每日精选";

        /// <summary>
        /// "BoxSet", "Playlist", or "VirtualOnly" (no Emby container created; serves /DailyPicks/UserPicks).
        /// </summary>
        public string OutputType { get; set; } = "BoxSet";

        /// <summary>
        /// Optional Emby User ID owning the playlist (empty = first admin user).
        /// </summary>
        public string PlaylistUserId { get; set; } = string.Empty;

        /// <summary>
        /// "Movie", "Series", or "Both".
        /// </summary>
        public string MediaTypes { get; set; } = "Movie";

        /// <summary>
        /// Comma-separated Emby Library (VirtualFolder) IDs. Empty = all libraries.
        /// </summary>
        public string LibraryIds { get; set; } = string.Empty;

        /// <summary>
        /// Library archetype preset: "Auto", "Cinema", "Anime", "Documentary", "AdultCollector", or "4KShowcase".
        /// Automatically adapts feature weights and disables irrelevant signals (e.g. Oscars for AdultCollector).
        /// </summary>
        public string LibraryArchetype { get; set; } = "Auto";

        /// <summary>
        /// Minimum CommunityRating (0-10 scale). 0 = no limit.
        /// </summary>
        public double MinRating { get; set; } = 7.5;

        /// <summary>
        /// Minimum production year (inclusive). 0 = no limit.
        /// </summary>
        public int MinYear { get; set; } = 0;

        /// <summary>
        /// Maximum production year (inclusive). 0 = no limit.
        /// </summary>
        public int MaxYear { get; set; } = 0;

        /// <summary>
        /// Comma-separated genres; if non-empty, item must match at least one.
        /// </summary>
        public string IncludeGenres { get; set; } = string.Empty;

        /// <summary>
        /// Comma-separated genres; item is excluded if it matches any.
        /// </summary>
        public string ExcludeGenres { get; set; } = string.Empty;

        /// <summary>
        /// Comma-separated tags; if non-empty, item must match at least one.
        /// </summary>
        public string IncludeTags { get; set; } = string.Empty;

        /// <summary>
        /// Comma-separated tags; item is excluded if it matches any.
        /// </summary>
        public string ExcludeTags { get; set; } = string.Empty;

        /// <summary>
        /// Optional comma-separated priority tags for balanced bucket boosting
        /// (e.g. "4K,HDR,杜比视界" for general media, or "LTX-中字,精修字幕,LTX").
        /// </summary>
        public string BoostTags { get; set; } = string.Empty;

        /// <summary>
        /// Optional Emby User ID to exclude already-played items. Empty = shared/no played filter.
        /// </summary>
        public string ExcludePlayedForUserId { get; set; } = string.Empty;

        /// <summary>
        /// Number of items to pick per batch.
        /// </summary>
        public int Count { get; set; } = 30;

        /// <summary>
        /// Days before an already-picked item can be picked again. 0 = no cooldown.
        /// </summary>
        public int CooldownDays { get; set; } = 30;

        /// <summary>
        /// Max items sharing the same lead actor/director in one batch. 0 = unlimited.
        /// </summary>
        public int MaxPerLeadPerson { get; set; } = 1;

        /// <summary>
        /// "SmartTaste", "Balanced", "Random", or "TopRated".
        /// </summary>
        public string SelectionMode { get; set; } = "SmartTaste";

        /// <summary>
        /// Optional Emby User ID whose personal watch/favorite history drives SmartTaste profile.
        /// Empty = aggregate collective taste across all users on the server.
        /// </summary>
        public string ProfileUserId { get; set; } = string.Empty;

        /// <summary>
        /// Optional comma-separated Emby User IDs (2+ users) for Couple / Family Golden Overlap mode:
        /// scores unwatched items by Nash social welfare sqrt(u1 * u2) across all listed users.
        /// </summary>
        public string CoupleUserIds { get; set; } = string.Empty;

        /// <summary>
        /// Target percentage of Movies (0-100) when MediaTypes == "Both".
        /// 50 = balanced 50% Movies / 50% Series; 0 = natural pool ratio.
        /// </summary>
        public int MovieRatioPercent { get; set; } = 50;

        /// <summary>
        /// MMR diversity weight (1 - lambda), range 0.0 to 0.8. Higher = more diverse genres/cast/studios/decades.
        /// </summary>
        public double DiversityStrength { get; set; } = 0.35;

        /// <summary>
        /// Percentage of slots (0-60) reserved for high-rated low-play / novel hidden gem exploration.
        /// </summary>
        public int ExplorationPercent { get; set; } = 25;

        /// <summary>
        /// Enable LLM semantic reranking and daily editorial blurb for this rule (requires global LLM settings).
        /// </summary>
        public bool UseLlm { get; set; } = false;

        /// <summary>
        /// Optional natural-language curation instruction for LLM (and full-library embedding recall when enabled).
        /// </summary>
        public string CuratorPrompt { get; set; } = string.Empty;

        /// <summary>
        /// When OutputType == BoxSet and UseLlm == true, write today's LLM theme &amp; editorial blurb into BoxSet.Overview.
        /// </summary>
        public bool WriteBoxSetOverview { get; set; } = true;

        /// <summary>
        /// Compute zero-pollution per-user personalized SmartTaste picks (stored in plugin cache and served via /DailyPicks/UserPicks).
        /// </summary>
        public bool EnablePerUserPicks { get; set; } = false;

        /// <summary>
        /// Also apply LLM semantic reranking to each active user's personalized picks when UseLlm &amp; EnablePerUserPicks are enabled.
        /// </summary>
        public bool EnablePerUserLlm { get; set; } = true;

        /// <summary>
        /// Enable v6.0 rich curation dimensions (4-family soft-saturated scoring, holidays/festivals/weather/TMDB/IMDb,
        /// franchise guard, finale push, binge-fatigue palette cleanser, runtime budget, bridge films, taste twin, etc.).
        /// </summary>
        public bool EnableRichDimensions { get; set; } = true;

        /// <summary>
        /// Allow 1-2 long-unwatched or AV-upgraded favorited classics back into personalized picks as rewatch slots.
        /// </summary>
        public bool AllowNostalgiaRewatch { get; set; } = true;

        /// <summary>
        /// Deduplicate multiple versions of the same movie/series by ProviderId or normalized title.
        /// </summary>
        public bool DedupByWork { get; set; } = true;

        /// <summary>
        /// Optional: boost items that contain Mandarin/Cantonese Chinese audio dubs (useful for elder/family profiles).
        /// </summary>
        public bool PreferChineseAudio { get; set; } = false;
    }
}
