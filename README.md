# Emby.DailyPicks

[![Build & Test](https://github.com/EkkoG/emby-daily-picks/actions/workflows/build.yml/badge.svg)](https://github.com/EkkoG/emby-daily-picks/actions/workflows/build.yml)
[![Release](https://img.shields.io/github/v/release/EkkoG/emby-daily-picks?color=52b54b)](https://github.com/EkkoG/emby-daily-picks/releases)
[![Emby](https://img.shields.io/badge/Emby%20Server-4.8%2B-52b54b)](https://emby.media/)
[![Target](https://img.shields.io/badge/.NET-netstandard2.0-512bd4)](https://dotnet.microsoft.com/)
[![Zero Dependencies](https://img.shields.io/badge/NuGet%20Deps-Emby%20SDK%20Only-blue)](Emby.DailyPicks/Emby.DailyPicks.csproj)

面向 **Emby Server 4.8+** 的通用多规则「每日精选 & AI 策展」原生插件。  
无需任何外部定时脚本或中间数据库，单文件 DLL 放入插件目录重启即用，为**电影、电视剧、动漫、纪录片、4K 影音库及个人收藏库**每日自动轮换片单。

---

## ✨ 它能为你做什么

- **每天自动换血，绝不单调**：支持多条独立规则、影剧精确配比、冷却期防重与同主演/导演上限，自动控制画面与题材多样性，告别千篇一律的高分榜单。
- **真正读懂你的观影习惯**：综合你的红心收藏、近期播放、追剧进度与同服友邻口碑，自动避开未看前作的续集剧透；也支持**勾选 2 位以上家人/伴侣**，挑出「双方都没看过但都可能喜欢」的共同片单。
- **告别 10 分虚高冷门片**：内置免费免 Key 的 IMDb 官方票数库与本地评分票数校准，自动压制只有 1~3 人打出的虚高满分，把真正经得起检验的佳作推到前面。
- **懂氛围的小巧思**：自动感知季节、中国农历与公历节日、四大影展季、影片周年与主创生日；支持接入免费的本地实时天气、TMDB 院线前作联动与 Letterboxd / 豆瓣想看清单；连看暗黑悬疑片后会自动塞入一部轻松解腻片，工作日晚上会留出 95 分钟内能看完的轻享电影。
- **自动适配不同媒体库**：自动识别影剧库、动漫库、纪录片库、4K 杜比视界试机库与个人收藏库（收藏库会自动关闭影展、节日、天气等无关干扰）。
- **三种输出方式，原生融入 Emby**：
  - **`BoxSet`（推荐）**：自动创建/更新 Emby 合集，全员可见，并可把每日导语写入合集简介。
  - **`Playlist`**：按推荐优先级排序生成 Emby 播放列表。
  - **`VirtualOnly`（千人千面）**：不在 Emby 内建实体合集，零污染为每位活跃用户缓存专属片单，直接对接 `emby-virtual-lib` 首页「为你推荐」。
- **可选 AI 影评主编（LLM）**：支持任意 OpenAI 兼容接口及**本地无 Key Ollama**，自动给每日片单定主题、安排「双片联映」、撰写专栏导语；也支持可选的剧情语义向量搜索，让你用一句话（如*“适合雨夜的反转悬疑片”*）指挥全库选片。未开启、断网或超时自动无感回退纯本地算法。

> **真实线上生成的合集导语示例**：  
> 📅 今日微主题 · **「冬夜的双重身份」**  
> *冬至将近，周六的长夜，正好留给那些藏着另一重身份的人。刚看完《小姐》，不妨循着朴赞郁的镜头走进《共同警备区》，再与《无间道》双片联映，看立场与情义如何彼此撕扯。若想把整个周末交给谜团，《暗黑》的森林与《雷普利》的黑白意大利都值得迷路。夜深了，就让《海街日记》里的一桌家常饭，慢慢暖回人间。*

---

## 📦 安装与快速开始

### 1. 下载并安装 DLL

1. 前往 [GitHub Releases](https://github.com/EkkoG/emby-daily-picks/releases) 下载最新版 `Emby.DailyPicks.dll`（可选下载 `.sha256` 校验完整性）：
   ```bash
   sha256sum -c Emby.DailyPicks.dll.sha256
   ```
2. 将 `Emby.DailyPicks.dll` 放入 Emby Server 的 `plugins/` 目录（Docker 常见路径为 `/config/plugins/`）：
   > **Linux 更新建议**：切勿在 Emby 运行时直接覆盖正在加载的 `.dll`，建议上传至 `/tmp` 后原子替换，并确认无正在播放会话再重启：
   ```bash
   cp /tmp/Emby.DailyPicks.dll /path/to/emby/plugins/Emby.DailyPicks.dll.new
   mv -f /path/to/emby/plugins/Emby.DailyPicks.dll.new /path/to/emby/plugins/Emby.DailyPicks.dll
   ```
3. 重启 Emby Server。

### 2. 配置第一条规则

1. 打开 Emby 后台 → **插件 → Daily Picks**。
2. 点击顶部快捷预设（如 **「+ 今日混合推荐(影+剧)」**、**「+ 每日电影精选」** 或 **「+ 每日剧集精选」**）。
3. 按需勾选来源媒体库、最低评分、每批数量、冷却天数等参数。
4. 点击 **「保存配置」** → **「立即刷新全部」** 即可立即生效。
5. 插件会自动注册 Emby 原生计划任务 **「Daily Picks - 刷新每日精选」**（默认每天 `04:00` 轮换），可在 Emby 后台 **计划任务** 中自由调整时间。

---

## ⚙️ 常用配置一览

### 全局可选增强（全部可留空，离线安全降级）

| 功能 | 是否需要 Key | 说明 |
|---|---|---|
| **IMDb 官方票数库** | 免 Key（默认开启） | 每周自动流式下载并仅保留你本地片库命中的条目，大幅提升评分可信度 |
| **本地实时天气氛围** | 免 Key | 填入城市名与经纬度（Open-Meteo），雨夜/寒冬/晴夏自动贴合片单气氛 |
| **TMDB 热播 & 院线前作联动** | 需要 TMDB Key | 支持 v3 API Key 或 v4 Bearer Token；热映续集自动联动库内前作重温 |
| **外部想看清单 RSS** | 无需 Key | 填写公开 RSS 地址（Letterboxd / 豆瓣，逗号分隔），库内已有时优先提醒 |
| **LLM 语义精排 & 每日导语** | 视服务商而定 | 兼容 OpenAI / DeepSeek / 中转站及本地无 Key Ollama；含一键连通性测试 |
| **剧情语义向量** | 依赖全局 LLM | 开启 `/v1/embeddings` 后，自然语言「策展指令」可穿透全库语义直召 |

### 单规则常用选项

- **输出载体**：`BoxSet`（全员合集）/ `Playlist`（播放列表）/ `VirtualOnly`（仅千人千面接口）
- **媒体类型与配比**：`Movie` / `Series` / `Both`，混合模式下可设 `电影占比 %`（如 `50` 表示影剧各半）
- **场景预设**：默认 `Auto` 自动识别，也可手动指定 `Cinema` / `Anime` / `Documentary` / `4KShowcase` / `AdultCollector`
- **口味来源**：默认全站聚合推荐，可切换为单个用户，或在 **家庭/双人观影黄金交集** 中勾选 2 位以上用户
- **千人千面**：开启后为每位有观看/红心记录的用户生成独立推荐缓存（支持个人级 LLM 精排）

---

## 🔌 REST API（供 `emby-virtual-lib` 与自动化调用）

| 方法与路径 | 鉴权要求 | 用途 |
|---|---|---|
| `GET /emby/DailyPicks/Status` | `Admin` | 查看媒体库、用户及各规则最近刷新状态、主题与导语 |
| `POST /emby/DailyPicks/Run` | `Admin` | 手动触发同步，请求体 `{"RuleId": "", "ForceRotate": true}` |
| `POST /emby/DailyPicks/TestLlm` | `Admin` | 测试 LLM 接口连通性 |
| `POST /emby/DailyPicks/TestExternal` | `Admin` | 测试天气 / TMDB / 想看 RSS 连通性 |
| `GET /emby/DailyPicks/UserPicks` | `Authenticated` | 获取某用户的千人千面片单 `ItemIds`（普通用户仅可查本人并受 Emby 媒体库可见性限制） |

#### 拉取千人千面片单示例

```bash
curl -s "http://<emby-host>:8096/emby/DailyPicks/UserPicks?RuleId=今日推荐&UserId=<user-id>&api_key=<token>"
```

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

## 📁 数据文件与本地构建

插件运行期文件均存放在 Emby 的 `plugins/configurations/` 下（Plugin GUID：`8b4d7e2a-3f1c-4a9e-b62d-9c5f0e81a4b2`）：

- `Emby.DailyPicks.xml` — 插件与规则配置
- `Emby.DailyPicks.history.json`（及 `.bak` 备份） — 每日片单、冷却历史、导语与千人千面缓存
- `Emby.DailyPicks.imdb.tsv` — 本地库命中的 IMDb 评分票数精简表
- `Emby.DailyPicks.embeddings.tsv` — 可选增量剧情向量缓存

从源码本地编译与测试（需 `.NET SDK 8.0+` / `9.0+`）：

```bash
git clone https://github.com/EkkoG/emby-daily-picks.git
cd emby-daily-picks
dotnet test Emby.DailyPicks.Tests/Emby.DailyPicks.Tests.csproj -c Release
dotnet build Emby.DailyPicks/Emby.DailyPicks.csproj -c Release
```

---

## 📚 延伸阅读

- 想深入了解 SmartTaste v6.0 的**四族正交软饱和打分公式、三层贝叶斯评分校准、去自共现协同过滤、增量 MMR、LLM 防幻觉机制与安全/并发架构**？请阅读 **[算法与架构设计文档（docs/ALGORITHM.md）](docs/ALGORITHM.md)**。
