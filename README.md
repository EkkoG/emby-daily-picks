# Emby.DailyPicks（Emby 通用每日精选插件）

面向 **Emby Server 4.8+** 的通用多规则「每日精选」插件，支持**电影、电视剧、混合媒体库**，内置 Emby 原生计划任务与配置页，零外部定时脚本即可实现每日自动轮换精选合集或播放列表。

## 核心特性（v2.0）

- **工业级本地推荐算法 `SmartTaste`（零外部依赖）**：
  - **TF-IDF 时间衰减口味画像**：聚合指定用户或全站多用户的红心收藏、重刷次数与近期播放（90 天半衰期衰减），提取流派、主演/导演、厂牌、标签与年代段特征，计算余弦相似度；
  - **多用户 Item-Item 协同过滤**：利用全站用户共现行为（带流行度与活跃度平滑）实现跨题材挖宝；
  - **探索与利用三通道混排（Explore-Exploit）**：自动配比精准口味投喂（~51%）+ 新入库/高口碑（~24%）+ 压箱底冷门高分遗珠探索（默认 25%，可调）；
  - **MMR 最大边际相关性多样性重排**：动态抑制同流派/同主演/同导演/同厂牌/同年代扎堆；
  - **影剧混合精确配比**：`Movie + Series` 混合模式下支持自定义电影占比（默认 50%/50%）。
- **完全通用**：动态读取当前 Emby 服务器的媒体库与用户列表，适用于普通电影/剧集库、动漫库、纪录片库或自定义标签库。
- **多规则引擎**：支持自由创建多条独立规则（如「每日电影精选」「每日剧集精选」「高分 4K 每日盲盒」），互不干扰。
- **丰富筛选与去重**：
  - 来源媒体库多选（留空 = 全部媒体库）
  - 媒体类型：`Movie` / `Series` / `Both`（混合）
  - 最低评分（`CommunityRating`）、年代范围（`MinYear` ~ `MaxYear`）
  - 流派（`Genres`）包含/排除、标签（`Tags`）包含/排除
  - 可选**优先加权标签**（如 `4K,HDR,杜比视界`）参与均衡分桶
  - **按作品自动去重**：基于 `Tmdb` / `Imdb` / `Tvdb` / `MetaTube` ID 或规范标题去重，多版本（如 4K + 1080p）仅保留最优版
  - **防重冷却窗口**：默认 30 天内不重复推荐（小库自动平滑降级，永不抽空）
  - **多样性约束**：可限制同一批中同一主演/导演的最多出现次数
  - 可选按指定用户排除已看影片（留空 = 多用户共享推荐）
- **双输出载体**：
  - **Emby 合集（BoxSet）**：全员可见，同步时保留原 BoxSet ID（与 `emby-virtual-lib` 首页虚拟库无缝配合）
  - **Emby 播放列表（Playlist）**：支持指定归属用户或公共播放列表
- **原生计划任务 + 页面一键换新**：
  - Emby 计划任务「Daily Picks → Refresh Daily Picks」（默认每天 04:00 运行，当日已刷新自动跳过）
  - Emby 计划任务「Daily Picks → Force Rotate Daily Picks」（随时一键强制换新）
  - 插件设置页支持单条或全部规则点击「换一批」立即刷新

## 安装方法

1. 从 Release 下载或本地编译得到 `Emby.DailyPicks.dll`：
   ```bash
   dotnet build Emby.DailyPicks/Emby.DailyPicks.csproj -c Release
   ```
   输出路径：`Emby.DailyPicks/bin/Release/netstandard2.0/Emby.DailyPicks.dll`
2. 将 `Emby.DailyPicks.dll` 放入 Emby Server 的 `plugins/` 目录（例如 Docker 中的 `/config/plugins/`）。
3. 重启 Emby Server，在后台 **插件 → Daily Picks** 中新建并启用规则，点击「立即刷新全部」即可生效。
