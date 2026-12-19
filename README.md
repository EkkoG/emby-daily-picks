# Emby.DailyPicks

[![Build & Test](https://github.com/EkkoG/emby-daily-picks/actions/workflows/build.yml/badge.svg)](https://github.com/EkkoG/emby-daily-picks/actions/workflows/build.yml)
[![Release](https://img.shields.io/github/v/release/EkkoG/emby-daily-picks?color=52b54b)](https://github.com/EkkoG/emby-daily-picks/releases)
[![Emby](https://img.shields.io/badge/Emby%20Server-4.8%2B-52b54b)](https://emby.media/)
[![Target](https://img.shields.io/badge/.NET-netstandard2.0-512bd4)](https://dotnet.microsoft.com/)

给 **Emby Server 4.8+** 用的每日精选插件。单个 DLL 放进 `plugins/` 目录重启即可，不需要额外部署脚本或数据库。

支持电影、剧集、动漫、纪录片、4K 库和个人收藏库，每天按规则自动换一批片子，输出成 Emby 合集（`BoxSet`）、播放列表（`Playlist`），或者走接口给 `emby-virtual-lib` 做首页千人千面推荐。

---

## 主要功能

- **多规则自动轮换**：可以同时建多条规则（比如一条“今日影剧混合推荐”，一条“每日动漫”），每条规则单独配评分门槛、年份、流派/标签、影剧比例、冷却天数和同主创上限，每天定时自动换新。
- **按观看记录推荐**：根据红心收藏、已看记录、追剧进度和同服其他用户的观看记录做推荐。支持三种口味模式：全站聚合、指定单人、或者勾选 2 位以上家人/伴侣算“双方都没看过且都可能喜欢”的共同片单。
- **处理 10 分虚高问题**：自动拉取免费的 IMDb 公开票数表（只保留你片库里有的片），并结合 Emby 本地的 TMDB 缓存和 `.nfo` 票数做加权，防止只有一两个人打出来的 10 分冷门片排到前面。
- **防剧透与实用细节**：
  - 按系列顺序推下一部，不会把没看前作的续集推上来；
  - 追到 70% 以上快看完的剧会提醒收官，停追一段时间的剧也会挑出来续看；
  - 结合季节、节日、影展季、影片周年和主创生日做微调；
  - 连看几部暗黑/犯罪/恐怖片后，会顺手插一部轻松点的喜剧或音乐片换换口味；工作日晚上会留一个 95 分钟以内能看完的片子。
- **自动区分媒体库类型**：默认自动判断影剧、动漫、纪录片、4K 影音库和个人收藏库。个人收藏库会自动关掉节日、影展、天气这些用不上的信号。
- **三种输出方式**：
  - `BoxSet`：自动建一个 Emby 合集并每天更新，所有用户都能看到；如果开了 LLM，会把当天的主题和导语写进合集简介。
  - `Playlist`：按推荐顺序更新播放列表。
  - `VirtualOnly`：不建合集也不建播放列表，只在后台按用户算好各自的片单缓存，给 `emby-virtual-lib` 首页调用。
- **可选接 LLM 和向量搜索**：支持任意 OpenAI 兼容接口和本地免 Key 的 Ollama。开了以后可以做二次精排、写每天的推荐导语，也可以开启 `/v1/embeddings` 用自然语言指令搜全库。不开、断网或超时会自动退回本地算法，不影响正常刷新。

下面是开启 LLM 后实际写入合集简介的效果：

> 2026-12-19 今日策展 · 「冬夜的双重身份」
>
> 冬至将近，周六的长夜，正好留给那些藏着另一重身份的人。刚看完《小姐》，不妨循着朴赞郁的镜头走进《共同警备区》，再与《无间道》双片联映，看立场与情义如何彼此撕扯。若想把整个周末交给谜团，《暗黑》的森林与《雷普利》的黑白意大利都值得迷路。夜深了，就让《海街日记》里的一桌家常饭，慢慢暖回人间。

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
4. 在后台 **插件 -> Daily Picks** 里点顶部预设（如“今日混合推荐(影+剧)”）建一条规则，按需勾选媒体库和参数，点 **保存配置** -> **立即刷新全部** 就能看到结果。

插件会自带一个 Emby 计划任务 **Daily Picks - 刷新每日精选**，默认每天凌晨 `04:00` 跑一次，可以在 Emby 后台的 **计划任务** 里改时间。

---

## 配置项说明

### 全局可选功能（不填也能正常运行）

| 选项 | 需要 Key 吗 | 作用 |
|---|---|---|
| IMDb 公开票数库 | 不需要（默认开） | 每周流式下载官方票数表，只保存本地片库命中的记录，用来校准评分 |
| 本地天气 | 不需要 | 填城市名和经纬度（走 Open-Meteo），按当天天气调整片单氛围 |
| TMDB 热播与院线联动 | 需要 TMDB Key | 支持 v3 API Key 或 v4 Token；院线放续集时会联动推荐库里的前作 |
| 外部想看清单 RSS | 不需要 | 填 Letterboxd 或豆瓣公开 RSS（逗号分隔），库里已经有的片会优先推，自动跳过“看过” |
| LLM 精排与导语 | 看接口要求 | 兼容 OpenAI / DeepSeek / 中转站以及本地无 Key 的 Ollama，页面自带连通性测试 |
| 剧情语义向量 | 依赖全局 LLM | 开启 `/v1/embeddings` 后，规则里的“策展指令”可以直接按剧情语义从全库捞片 |

### 单规则常用参数

- **输出载体**：`BoxSet` / `Playlist` / `VirtualOnly`
- **媒体类型与比例**：`Movie` / `Series` / `Both`，混合模式下可设电影占比（如 `50` 就是影剧各一半）
- **场景预设**：默认 `Auto` 自动判断，也可以手动选 `Cinema` / `Anime` / `Documentary` / `4KShowcase` / `AdultCollector`
- **口味来源**：默认全站聚合；可选单用户，或在 **家庭/双人观影黄金交集** 里勾选 2 个及以上用户
- **防重与多样性**：可调冷却天数、同主演/导演上限、多样性强度（`0~0.8`）和探索比例（`0~60%`）
- **千人千面**：开启后会给每个有观看记录的用户单独缓存一份片单，支持同时开启个人级 LLM 精排

---

## HTTP API

插件提供了一组原生 Emby 接口，可用于 `emby-virtual-lib` 或自定义脚本：

| 接口 | 权限 | 说明 |
|---|---|---|
| `GET /emby/DailyPicks/Status` | Admin | 获取媒体库、用户列表以及各规则上次刷新状态和导语 |
| `POST /emby/DailyPicks/Run` | Admin | 触发刷新，请求体 `{"RuleId": "", "ForceRotate": true}`（`RuleId` 留空表示跑全部已启用规则） |
| `POST /emby/DailyPicks/TestLlm` | Admin | 测试 LLM 配置是否通 |
| `POST /emby/DailyPicks/TestExternal` | Admin | 测试天气、TMDB 和想看 RSS |
| `GET /emby/DailyPicks/UserPicks` | 已登录用户 | 获取指定用户的千人千面片单 `ItemIds`（普通用户只能查自己，且受 Emby 媒体库权限过滤） |

调用示例：

```bash
curl -s "http://<emby-host>:8096/emby/DailyPicks/UserPicks?RuleId=今日推荐&UserId=<user-id>&api_key=<token>"
```

返回示例：

```json
{
  "RuleId": "a1b2c3d4",
  "RuleName": "今日推荐",
  "UserId": "50298c...",
  "Personalized": true,
  "UsedLlm": true,
  "Theme": "冬夜的双重身份",
  "LastDate": "2026-12-19",
  "ItemIds": ["12045", "18902", "24110"]
}
```

---

## 本地文件与源码构建

插件生成的文件都在 Emby 的 `plugins/configurations/` 目录下（Plugin GUID：`8b4d7e2a-3f1c-4a9e-b62d-9c5f0e81a4b2`）：

- `Emby.DailyPicks.xml`：插件与规则配置
- `Emby.DailyPicks.history.json`（及 `.bak`）：每日结果、冷却记录、主题导语、千人千面缓存
- `Emby.DailyPicks.imdb.tsv`：过滤后的本地 IMDb 票数缓存
- `Emby.DailyPicks.embeddings.tsv`：开启向量后的剧情向量缓存

本地编译与跑单测需要 `.NET SDK 8.0+` 或 `9.0+`：

```bash
git clone https://github.com/EkkoG/emby-daily-picks.git
cd emby-daily-picks
dotnet test Emby.DailyPicks.Tests/Emby.DailyPicks.Tests.csproj -c Release
dotnet build Emby.DailyPicks/Emby.DailyPicks.csproj -c Release
```

产物在 `Emby.DailyPicks/bin/Release/netstandard2.0/Emby.DailyPicks.dll`。

---

## 算法实现说明

关于推荐打分公式、贝叶斯评分校准、协同过滤、增量 MMR、LLM 防幻觉校验和安全/并发细节，见 [docs/ALGORITHM.md](docs/ALGORITHM.md)。
