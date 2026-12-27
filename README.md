# Emby.DailyPicks

[![Build & Test](https://github.com/EkkoG/emby-daily-picks/actions/workflows/build.yml/badge.svg)](https://github.com/EkkoG/emby-daily-picks/actions/workflows/build.yml)
[![Release](https://img.shields.io/github/v/release/EkkoG/emby-daily-picks?color=52b54b)](https://github.com/EkkoG/emby-daily-picks/releases)
[![Emby](https://img.shields.io/badge/Emby%20Server-4.8%2B-52b54b)](https://emby.media/)
[![Target](https://img.shields.io/badge/.NET-netstandard2.0-512bd4)](https://dotnet.microsoft.com/)

给 **Emby Server 4.8+** 用的每日个性推荐插件。单个 DLL 放进 `plugins/` 目录重启即可，不需要额外部署脚本或数据库。

支持电影、剧集、动漫、纪录片、4K 库和个人收藏库，每天按规则为每位 Emby 成员独立生成首页「为你推荐」片单，直接通过 `/DailyPicks/UserPicks` 接口供 `emby-virtual-lib` 或自定义客户端读取，**不创建多余的 Emby 公共合集或播放列表**。

---

## 主要功能

- **每人独立推荐**：每个账号按自己的观看记录、红心收藏、追剧进度与可选豆瓣记录单独生成片单，自动排除本人已看过的内容（开启红心老片重温时例外），并严格遵循 Emby 媒体库可见性权限；暂无观看记录的新账号自动使用轻量兜底片单。
- **多规则自动轮换**：可以同时建多条规则（例如一条「影剧混合推荐」，一条「每日动漫」），每条规则单独配评分门槛、年份、流派/标签、影剧比例、冷却天数和同主创上限，每天凌晨自动换新。
- **处理 10 分虚高问题**：自动拉取免费的 IMDb 公开票数表（只保留你片库里有的片），并结合 Emby 本地的 TMDB 缓存和 `.nfo` 票数做校准，防止只有一两个人打出来的 10 分冷门片排到前面。
- **防剧透与实用细节**：
  - 按系列顺序推下一部，不会把没看前作的续集推上来；
  - 追到 70% 以上快看完的剧会提醒收官，停追一段时间的剧也会挑出来续看；
  - 结合季节、节日、影展季、影片周年和主创生日做微调；
  - 连看几部暗黑/犯罪/恐怖片后，会顺手插一部轻松点的喜剧或音乐片换换口味；工作日晚上会留一个 95 分钟以内能看完的片子。
- **自动区分媒体库类型**：默认自动判断影剧、动漫、纪录片、4K 影音库和个人收藏库。个人收藏库会自动关掉节日、影展、天气这些用不上的信号。
- **可选接 AI 与豆瓣**：
  - 支持任意 OpenAI 兼容接口和本地免 Key 的 Ollama，开启后为每位活跃成员独立做 AI 精选（支持调用库内只读检索工具与可选 `/v1/embeddings` 剧情搜索）；不开、断网或超时会自动退回本地算法。
  - 支持内置免 Cookie 豆瓣数据源，按成员映射读取公开看过/想看与 1~5 星评分，自动补充口味、定向推送想看并跳过站外已看。

---

## 安装

1. 到 [Releases](https://github.com/EkkoG/emby-daily-picks/releases) 下载 `Emby.DailyPicks.dll`（可选核对 `.sha256`）：
   ```bash
   sha256sum -c Emby.DailyPicks.dll.sha256
   ```
2. 把 `Emby.DailyPicks.dll` 放到 Emby 的 `plugins/` 目录（Docker 一般是 `/config/plugins/`）。  
   Linux 下更新已有 DLL 时，不要直接覆盖正在运行的文件，建议先传到 `/tmp` 再 `mv -f` 替换：
   ```bash
   cp /tmp/Emby.DailyPicks.dll /path/to/emby/plugins/Emby.DailyPicks.dll.new
   mv -f /path/to/emby/plugins/Emby.DailyPicks.dll.new /path/to/emby/plugins/Emby.DailyPicks.dll
   ```
3. 重启 Emby。
4. 在后台 **插件 -> Daily Picks** 里点「+ 新建规则」，按需勾选媒体库和参数，点 **保存规则** -> **立即刷新全部** 即可生成各成员专属推荐。

插件自带 Emby 计划任务 **Daily Picks - Refresh Daily Picks**，默认每天凌晨 `04:00` 运行一次，可在 Emby 后台 **计划任务** 中调整时间。

---

## 配置项说明

### 全局可选功能（不填也能正常运行）

| 选项 | 需要 Key 吗 | 作用 |
|---|---|---|
| IMDb 公开票数库 | 不需要（默认开） | 每周流式下载官方票数表，只保存本地片库命中的记录，用来校准评分 |
| 本地天气 | 不需要 | 填城市名和经纬度（走 Open-Meteo），按当天天气调整推荐氛围 |
| TMDB 热播与院线联动 | 需要 TMDB Key | 支持 v3 API Key 或 v4 Token；院线放续集时会联动推荐库里的前作 |
| 豆瓣数据源 | 不需要（免 Cookie） | 按成员映射拉取公开看过/想看与 1~5 星评分，自动补充口味、跳过站外已看 |
| 外部想看清单 RSS | 不需要 | 填 Letterboxd 或豆瓣公开 RSS（逗号分隔），库里已经有的片会优先推，自动跳过看过 |
| 外部淘片优先标签 | 不需要（默认 `智能淘片`） | 带此标签的未看新片会跳过新片避让并优先进入成员推荐 |
| AI 精选 | 看接口要求 | 兼容 OpenAI / DeepSeek / 中转站以及本地无 Key 的 Ollama，页面自带连接测试 |
| 剧情语义搜索 | 依赖全局 AI | 开启 `/v1/embeddings` 后，规则里的选片要求可以直接按剧情搜遍全库 |

### 单规则常用参数

- **媒体类型与比例**：`Movie` / `Series` / `Both`，混合模式下可设电影占比（如 `50` 表示影剧各半）
- **片库类型**：默认 `Auto` 自动判断，也可以手动选 `Cinema` / `Anime` / `Documentary` / `4KShowcase` / `AdultCollector`
- **防重与多样性**：可调每人每次推荐数量、冷却天数、同主演/导演上限、题材分散度（`0~0.8`）和冷门发现占比（`0~60%`）
- **AI 选片**：勾选后为每位活跃成员独立排片，可配合自然语言选片要求使用

---

## HTTP API

插件提供一组原生 Emby 接口，可直接对接 `emby-virtual-lib` 或自定义脚本：

| 接口 | 权限 | 说明 |
|---|---|---|
| `GET /emby/DailyPicks/Status` | Admin | 获取媒体库、用户列表以及各规则上次刷新状态 |
| `POST /emby/DailyPicks/Run` | Admin | 触发刷新，请求体 `{"RuleId": "", "ForceRotate": true}`（`RuleId` 留空表示跑全部已启用规则） |
| `POST /emby/DailyPicks/TestLlm` | Admin | 测试 AI 接口连通性 |
| `POST /emby/DailyPicks/TestExternal` | Admin | 测试天气、TMDB 和想看 RSS |
| `POST /emby/DailyPicks/VerifyDouban` | Admin | 校验豆瓣 ID 或主页链接 |
| `GET /emby/DailyPicks/UserPicks` | 已登录用户 | 获取指定用户的专属推荐 `ItemIds`（普通用户只能查自己，且受 Emby 媒体库权限过滤） |

调用示例：

```bash
curl -s "http://<emby-host>:8096/emby/DailyPicks/UserPicks?RuleId=today001&UserId=<user-id>&api_key=<token>"
```

返回示例：

```json
{
  "RuleId": "today001",
  "RuleName": "为你推荐",
  "UserId": "50298c...",
  "Personalized": true,
  "UsedLlm": true,
  "Theme": "冬夜的双重身份",
  "LastDate": "2026-12-27",
  "ItemIds": ["12045", "18902", "24110"]
}
```

---

## 本地文件与源码构建

插件生成的文件都在 Emby 的 `plugins/configurations/` 目录下（Plugin GUID：`8b4d7e2a-3f1c-4a9e-b62d-9c5f0e81a4b2`）：

- `Emby.DailyPicks.xml`：插件与规则配置（v7.0 自动兼容并忽略旧版合集/播放列表字段）
- `Emby.DailyPicks.history.json`（及 `.bak`）：各成员专属推荐缓存、冷却记录与新用户兜底片单
- `Emby.DailyPicks.imdb.tsv`：过滤后的本地 IMDb 票数缓存
- `Emby.DailyPicks.embeddings.tsv`：开启剧情搜索后的向量缓存
- `Emby.DailyPicks.douban.json`：开启豆瓣数据源后的本地增量缓存

本地编译与跑单测需要 `.NET SDK 8.0+` 或 `9.0+`：

```bash
git clone https://github.com/EkkoG/emby-daily-picks.git
cd emby-daily-picks
dotnet test Emby.DailyPicks.Tests/Emby.DailyPicks.Tests.csproj -c Release
dotnet build Emby.DailyPicks/Emby.DailyPicks.csproj -c Release
```

产物在 `Emby.DailyPicks/bin/Release/netstandard2.0/Emby.DailyPicks.dll`。

---

## 代码结构与算法说明

- `Services/DailyPicksService.cs`：规则编排、并发锁与 `/DailyPicks/UserPicks` 读取入口
- `Services/CandidateCatalogLoader.cs`：媒体库候选加载、去重键、媒体流规格、IMDb 票数、生日与系列顺序标注
- `Services/UserActivityAggregator.cs`：Emby 播放与追剧进度、ActivityLog 真实播放识别、豆瓣同步与活跃曝光记录
- `Services/PerUserCurator.cs`：个人专属片单计算（含可选个人级 AI 精选与工具深查）及新用户轻量兜底片单
- `Engine/`：推荐打分、冷却与去重、历法上下文、AI 策展与库内只读检索工具

关于推荐打分公式、贝叶斯评分校准、协同过滤、增量 MMR、LLM 防幻觉校验和安全/并发细节，见 [docs/ALGORITHM.md](docs/ALGORITHM.md)。
