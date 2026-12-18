# Emby.DailyPicks（Emby 通用智能每日精选插件）

面向 **Emby Server 4.8+** 的通用多规则「每日精选」插件，支持**电影、电视剧、动漫、纪录片与个人收藏库**，内置 Emby 原生计划任务与配置页，零外部定时脚本即可实现每日自动轮换精选合集（`BoxSet`）、播放列表（`Playlist`）或零污染千人千面接口（`VirtualOnly`，供 `emby-virtual-lib` 首页调用）。

## 核心特性（v6.0 四族软饱和全维度策展引擎）

- **四族正交软饱和架构 + `LibraryArchetype` 场景预设**：
  - **Affinity（口味底盘）**：P5–P95 稳健归一化 TF-IDF 口味画像 + 去自共现多用户协同过滤（CF）+ **口味双生子（Taste Twin）** + **家庭/双人观影黄金交集（`CoupleUserIds` 纳什社会福利）** + 可选 **`/v1/embeddings` 剧情语义向量与全库策展指令直召** + 带 `n/(n+3)` 贝叶斯收缩的弃看负反馈；
  - **Continuity（连续性与补完，软上限 `[-0.55, +0.28]`）**：按 `FranchiseOrder` 精准防剧透与追续 + **剧集临门一脚收官（已看 72%~95%）** + 剧集停追回血 + **全集收集里程碑（仅差 1~2 部集齐库内全集）** + 大师补完 + 刚看完接档 + 去年同月记忆 + 顶配洗版/久违重温 + **外部想看清单 RSS（Letterboxd / 豆瓣）库内就绪命中**；
  - **Context（时令与全网热点，软上限 `[-0.08, +0.22]`）**：**TMDB 院线热映/将映前作联动** + TMDB 本周热播 + Open-Meteo 本地实时天气（免费免 Key）+ 公历/中国农历节日（中英双语关键词）+ 四大影展季与**内置权威大奖离线表** + 周年纪念 + 主创生日 + **个人作息时段片长指纹** + **周末可一气呵成的完结短剧** + **真 `MediaStream` 杜比视界/HDR10+/全景声与中文字幕就绪度**；
  - **Discovery（探索与巧思槽位）**：反茧房拓圈盲盒 + **连看暗黑片后的情绪解腻槽** + **工作日 ≤95 分钟轻享槽** + **「双厨狂喜」桥接片（同时命中 ≥2 位喜爱主创/配乐/编剧）** + **影评人 vs 观众口碑两极槽** + **IMDb 官方免费公开票数库（`title.ratings.tsv.gz` 零 Key 流式过滤）与认证小众遗珠** + 吃灰遗珠 / 高红心小众神作。
- **三层贝叶斯加权评分与防虚高**：优先使用 IMDb 官方票数与 Emby 本地 TMDB 缓存 / `.nfo` `<votes>` 的真实投票数，自动压制 1~3 人打出的 `10.0` 分小样本噪声，杜绝冷门片碾压公认神作。
- **高性能与企业级健壮性**：
  - 增量 $O(N \cdot K \cdot d)$ MMR 多样性重排 + 跨用户共享只读 TF-IDF 语料字典 + 跨规则复用生日/系列缓存；
  - 静态路径级读写锁 + 原子 `File.Replace`（带 `.bak` 回退）的 `HistoryStore`；
  - `/DailyPicks/UserPicks` 严格跨用户鉴权与 `IsVisible(user)` 权限过滤；`LlmClient` SSRF 防护、密钥脱敏与无 Key 本地 Ollama 支持；`MiniJson` 深度防栈溢出与尾逗号容错。

## 安装方法

1. 从 [GitHub Releases](https://github.com/EkkoG/emby-daily-picks/releases) 下载 `Emby.DailyPicks.dll`（或本地编译）：
   ```bash
   dotnet test -c Release
   dotnet build Emby.DailyPicks/Emby.DailyPicks.csproj -c Release
   ```
   输出路径：`Emby.DailyPicks/bin/Release/netstandard2.0/Emby.DailyPicks.dll`
2. 将 `Emby.DailyPicks.dll` 放入 Emby Server 的 `plugins/` 目录（Linux 更新建议上传至 `/tmp` 后 `mv -f` 原子替换）。
3. 重启 Emby Server，在后台 **插件 → Daily Picks** 中新建并启用规则，点击「立即刷新全部」即可生效。
