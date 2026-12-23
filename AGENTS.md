# Emby.DailyPicks Development Guide

## Architecture & Build
- C# Emby Server 4.8–4.11 plugin (`netstandard2.0` against `MediaBrowser.Server.Core 4.8.11`; xUnit test suite on `net9.0`).
- Keep the plugin 100% generic and standalone: optional external signals (LLM, weather, TMDB trending, Douban, external discovery boost tags) must remain configurable, gracefully degraded offline, and never hardcode private user names or environments.
- Run Release tests and build before deploying:
  ```bash
  /usr/local/share/dotnet/dotnet test -c Release
  /usr/local/share/dotnet/dotnet build Emby.DailyPicks/Emby.DailyPicks.csproj -c Release
  ```

## Verified Emby 4.8–4.11 SDK Gotchas
- **ServiceStack Async HTTP 204 Bug**: Every async `IService` handler (`GET`/`POST`) **must** return `Task<object>`, never `Task<ConcreteDto>`, or Emby's `RestHandler` returns `204 No Content`.
- **BoxSet Overview Persistence**: Persist `BoxSet.Overview` to `collection.nfo` via `IProviderManager` *before* mutating collection membership, and call `_libraryManager.UpdateItem(..., ItemUpdateType.MetadataEdit)` so subsequent library scans do not wipe the curated overview.
- **CollectionManager & UserManager**: `ICollectionManager.AddToCollection(...)` returns `Task` (`await` it); `RemoveFromCollection(...)` returns `void`. Use `_userManager.GetUserList(new UserQuery())` instead of deprecated `.Users`.
- **BoxSet Query Episode Leakage**: Always filter `IncludeItemTypes=Movie,Series` (or use `CollectionIds` in `InternalItemsQuery`) when querying collections so child `Episode`s do not leak into candidate pools.
- **Missing `VoteCount` on `BaseItem`**: Read top-level `"vote_count"` from `IApplicationPaths.CachePath/tmdb-movies2/<tmdbId>/all-*.json` or `tmdb-tv/<tmdbId>/series-*.json` (never `season-*.json`) or adjacent `.nfo` `<votes>`; cap Bayesian prior mean `C <= 7.6`.
- **Emby 4.9/4.10/4.11+ `ActivityLog` Compatibility**: Inject `IActivityManager` (default `= null` for tests), filter `VideoPlayback`/`VideoPlaybackStopped` before regex parsing, support both 4.8 legacy and 4.9+ playback log formats, resolve `Episode.SeriesId` via cached `_libraryManager.GetItemById`, index all `" - "` prefixes, and clamp `WindowStartUtc = max(minDateUtc, oldestSeenUtc)`. Always propagate new `UserInteraction` fields through `SmartRecommender.SelectSmart` cloning.

## LLM, Scoring & External Signal Rules
- **LLM API & Reasoning Models**: In `auto` `ApiStyle`, prefer the **Responses API** (with `strict: false` for tool schemas) before falling back to Chat Completions; never send `temperature` to reasoning models; enforce short timeouts and offline fallback.
- **Douban Optional Data Source**:
  - Parse both `status=mark` (wishlist) and `collect` (watched) without letting one overwrite the other; preserve peer high-star endorsements, comments, and tags for LLM taste context.
  - Douban ratings are personal/small-group ratings — never filter them using public TMDB `VoteCount` thresholds.
  - Keep repeated-exposure decay lightweight so busy viewers who do not open Emby daily are not over-penalized.
- **External Discovery Tag Bridge**: Read `External.DiscoveryBoostTag` (default `"智能淘片"`), match exact or `:`/`：` prefix, exempt tagged items from 0–7d backlog penalty regardless of `DateCreatedUtc`, and forward the reason text into `LlmCurator`.
- **Copy & Config UI**: Keep configuration labels, collection descriptions, and READMEs in plain Chinese without emojis, ML/algorithm jargon, or internal metric names.
