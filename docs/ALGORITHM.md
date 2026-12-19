# Emby.DailyPicks 算法与架构设计文档（v6.0）

本文档面向对推荐系统原理、数学建模、LLM 编排与系统健壮性感兴趣的开发者，详细说明 **Emby.DailyPicks v6.0** 的内部实现机制。普通安装与使用请参见 [README.md](../README.md)。

---

## 1. 全链路数据流

```mermaid
flowchart LR
    A["Emby 媒体库 & UserData"] --> B["候选过滤 & 作品去重<br/>SelectionEngine"]
    B --> C["零污染本地富化<br/>IMDb 流式票数 / TMDB JSON / MediaStream / 剧集进度"]
    D["可选外部信号<br/>Open-Meteo / TMDB 热播&院线 / Watchlist RSS / Embeddings"] --> E["SmartTaste v6.0 四族软饱和引擎<br/>SmartRecommender"]
    C --> E
    E --> F["增量 O(N·K·d) MMR 重排<br/>+ 冷却期 / 影剧配比 / 探索槽位"]
    F --> G{"启用 LLM 精排?"}
    G -- "是 (2x~4x 粗召回, 上限 90)" --> H["LlmCurator<br/>隐藏微主题聚类 + 双片联映 + 防幻觉校验"]
    G -- "否" --> I["输出同步"]
    H -- "校验通过 / 失败自动回退" --> I
    I --> J["BoxSet / Playlist / VirtualOnly (千人千面缓存)"]
```

---

## 2. SmartTaste v6.0 四族正交软饱和架构

在多维推荐系统中，最常见的陷阱是「信号通胀」——当十几个加分项线性累加时，上下文彩蛋总分可能盖过核心口味相似度，并破坏 MMR 多样性重排中相关性与相似度惩罚项的相对尺度。

v6.0 将全部 20+ 维度划分为**四个正交信号族**，并对辅助信号族使用指数软饱和函数：

$$\text{SoftCap}(x, M) = M \cdot \left(1 - e^{-x / M}\right)$$

### 2.1 Family 1 · Affinity（口味底盘）

1. **多源特征 TF-IDF 向量（L2 归一化）**：
   - 特征空间涵盖：流派（`g:`）、前 6 位主创（主演 + 导演 + 配乐 + 编剧，按位次加权 `1.45 / 1.1 / 0.85`）、制片厂/发行商（`s:`）、Emby 标签（`t:`）、Emby 本地缓存提取的 TMDB Keywords（`k:`）、标准化地区（`r:`，在 `AdultCollector` 下自动关闭）、上映年代（`d:`）。
   - 单条规则内构建一次只读共享语料 `TfIdfCorpus`，在全局推荐与所有千人千面子任务之间零拷贝复用。
2. **时间衰减交互权重 & P5–P95 稳健归一化**：
   - 红心收藏基础权重 `5.0`、重刷（`PlayCount >= 2`）`3.2`、普通看完 `1.8`，叠加 90 天指数半衰衰减。
   - 多用户聚合时按每用户总权重的 $1/\sqrt{W_u}$ 缩放，避免高频重度用户淹没其他成员口味。
   - 候选池内余弦相似度通过 `[P5, P95]` 分位数线性拉伸至 `[0, 1]`，保证跨库规模下的分布一致性。
3. **家庭/双人观影黄金交集（Couple Mode）**：
   - 勾选 $\ge 2$ 位用户后，所有涉及 `targetUids` 的链路统一对齐：
     - **先过滤已看**：在计算 CF 与分位数前直接剔除任一方已看作品（Top-Up 阶段同样严格禁止回填已看片）；
     - **纳什社会福利融合**：对各位成员的口味相似度取几何平均 $\left(\prod_u \max(0.01, s_{i,u})\right)^{1/|U|}$，天然偏好「双方都较高」而非「一方极高、一方极低」的折中片；
     - **系列防剧透交集**：仅当所有成员均看完前作时，才解锁下一部续集推荐。
4. **去自共现 Item-Item 协同过滤（CF）**：
   - 在共现累加循环中严格排除 `targetUids` 自身交互，避免单用户多部种子片之间的自共现冲淡同服友邻的真实协同信号；
   - 归一化分母严格取当前 `activePoolIds` 内的最高原始分，确保 CF 分数有效铺满 `[0, 1]`。
5. **口味双生子（Taste Twin）**：
   - 在单用户模式下计算 User-User 余弦重合度，选取 Top-2 高重合友邻（重合度 $\ge 15\%$ 且共同片 $\ge 2$）的未交互红心私藏给予加权与显式解释标签。
6. **可选 `/v1/embeddings` 剧情语义向量**：
   - 与文本 TF-IDF 正交互补：优先预热有交互记录的种子片，计算用户剧情质心余弦；当规则填写 `CuratorPrompt` 时，直接计算全库候选与策展指令向量的余弦相似度，实现自然语言穿透全库直召（与 Taste Twin 独立设限，互不挤占）。
7. **带贝叶斯收缩的弃看负反馈**：
   - 对停播 $\ge 30$ 天且未看完、未红心、非多集追剧的作品构建负向画像，惩罚系数乘以样本收缩因子 $0.65 + 0.35 \cdot \frac{n}{n+2}$，防止偶发误点误杀整个流派。

### 2.2 Family 2 · Continuity（连续性与补完，软上限 `[-0.55, +0.28]`）

- **系列顺序防剧透（`FranchiseOrder`）**：合并 Emby `BoxSet`（优先级最高，无条件覆盖避免分裂）与 Emby 本地 TMDB 缓存中的 `belongs_to_collection`，按发行日期排序并为同一作品的多版本（如 1080p 与 4K）分配相同的 `FranchiseOrder`；已看至第 $k$ 部时提升第 $k+1$ 部，重罚未看前作的跳级续集。
- **剧集临门一脚收官 & 停追回血**：通过 SQLite 级 `OrderBy DateCreated DESC LIMIT 1` 与 `Limit = 0` 总集数查询识别已追 72%~95% 即将完结的剧集（`finale_push`）、有新集更新的追剧或停追 15~120 天的回血剧。
- **全集收集里程碑 & 大师补完**：按去重后作品数统计喜爱主创（含导演/演员/编剧/配乐）的库内全集，当库内 $\ge 4$ 部且仅差 1~2 部时触发里程碑强提醒。
- **刚看完接档（14d）**、**去年同月口味记忆（$\pm 20$ 天循环日差）**、**4K/杜比洗版重温 & 久违红心重温**、**外部想看清单 RSS 库内就绪命中**。

### 2.3 Family 3 · Context（时令与环境，软上限 `[-0.08, +0.22]`）

- **TMDB 院线前作联动**：每日缓存 TMDB `now_playing` / `upcoming` 影片并清洗词干（去除 `Collection`、`（系列）` 及英文短停用词），精准命中库内同系列前作（同时排除院线片本体）。
- **历法/节日/影展季/权威大奖**：支持公历与中国农历（`ChineseLunisolarCalendar`）中英双语情绪关键词、四大影展季、内置经典获奖片离线映射表（TMDB ID 索引）、整五/整十周年纪念与跨规则缓存的主创本周生日。
- **个人作息片长指纹 & 周末完结短剧**：分别统计用户工作日与周末观影片长中位数；周末/节假日额外加权 `Ended` 且 $3 \le \text{TotalEpisodeCount} \le 10$ 的完结短剧。
- **真 `MediaStream` 音画规格与中文字幕就绪度**：非剧集富维度场景下读取 Emby `GetMediaStreams()`（识别 4K / Dolby Vision / HDR10 / HDR10+ / HLG / Atmos / DTS:X），通过精确 ISO 语言码 + 词边界正则判断中字/国语就绪度，外语片无中字温和降权 `-0.08`。

### 2.4 Family 4 · Discovery（探索与巧思槽位，软上限 `+0.26`）

- 评分内探索信号：IMDb 认证小众遗珠（5k~45k 票且 $\ge 7.8$ 分）、吃灰高分遗珠（入库 $\ge 180$ 天 0 播）、高红心率小众神作（1~5 播且红心率 $\ge 60\%$）、「双厨狂喜」桥接片（同时命中 $\ge 2$ 位喜爱主创/编剧/配乐）。
- 独立尾部专槽（按配额从主 MMR 后追加，且**全程严格保持 `strictMedia: true` 不破坏影剧配比**）：
  1. **情绪解腻槽（Palette Cleanser）**：近 7 天最近 3 次观影中最近 1 部且至少 2 部为暗黑/悬疑/恐怖/犯罪时触发，选取轻松/喜剧/音乐佳作并仅对实际入选者贴标；
  2. **工作日 $\le 95$ 分钟轻享槽（Runtime Budget）**；
  3. **口碑两极反差槽（Critic vs Audience Divergence）**：观众高分爽片 vs 影评人私藏实验作；
  4. **反茧房拓圈盲盒（Anti-Bubble Wildcard）**：从未涉猎的流派/地区/年代里的前 8% 贝叶斯高分佳作。

---

## 3. 三层贝叶斯评分校准

为彻底消除 1~3 人打出的 `10.0` 分小样本噪声，所有评分均经过 `SmartRecommender.ComputeBayesianRating` 校准：

$$R_{\text{eff}} = \frac{v}{v + m} \cdot R_{\text{raw}} + \frac{m}{v + m} \cdot C, \quad C = \min(\bar{R}_{\text{pool}}, 7.6), \quad m = 50$$

1. **数据源优先级与低样本混合保护**：
   - 优先读取每周流式更新的 IMDb 公开票数库（`datasets.imdbws.com/title.ratings.tsv.gz`）与 Emby 本地 TMDB JSON / `.nfo` `<votes>`；
   - 若 IMDb 票数 $\ge 200$ 且本地 `VoteCount` 缺失或 $< 30$，采用 **15% 本地 + 85% IMDb** 融合，防止 2 票 `10.0` 借用 5 万 IMDb 票数抬分；否则采用 55% / 45% 融合。
2. **影评人百分制严格折算**：Emby `CriticRating` 为 `0..100` 百分制，统一除以 `10.0` 后以 20% 权重融合，杜绝烂番茄 `9%` 被误当 `9.0` 分。
3. **无票数虚高兜底收缩**：缺乏 `VoteCount` 与 `CriticRating` 佐证的 `10.0` 满分按虚拟票数 $v = 5$ 强收缩（`>= 9.6` 按 $v = 18$ 收缩），标记 `IsLowVoteOutlier = true`，并在发往 LLM 的 JSON 中直接展示校准后的 `EffectiveRating`。

---

## 4. 增量 MMR 多样性重排与配比保护

- **时间复杂度优化**：传统 MMR 每轮重算候选与已选集合的最大相似度为 $O(N \cdot K^2 \cdot d)$；v6.0 维护 `maxSimToSelected[N]` 缓存数组，每次选出新条目后仅与最新入选向量做一次增量更新，将复杂度降至 **$O(N \cdot K \cdot d)$**。
- **尺度对齐**：相关性得分在进入 MMR 前按 $\min(1.0, \text{rel} / 1.15)$ 对齐到与 `[0, 1]` 余弦相似度匹配的尺度，同时完整保留负向惩罚（剧透/弃看）的区分度。
- **冷却期与影剧配比协同**：在混合媒体（`Both`）开启冷却期时，若 `freshPool` 中某一种媒体类型耗尽，仅按「最久未选」顺序精准补充稀缺类型，既保护冷却期又维持精确的 `MovieRatioPercent`。

---

## 5. LLM 语义策展与防幻觉机制

1. **召回与提示词构建**：
   - 开启 LLM 时自动扩大 2x~4x 粗召回池（最多 90 条），附带历法、天气、最近看完（14d）、口味代表作、候选 `signals`（按 `SignalHit.Delta` 绝对值取 Top-3）及**隐藏微主题聚类**（从 TMDB Keywords 中过滤通用样板停用词后，若 $\ge 3$ 部候选共享具体关键词则提示 LLM 围绕其组织双片联映）。
2. **解析与防幻觉校验（`LlmCurator.ParseAndValidate`）**：
   - 内置零依赖 `MiniJson`：强制最大嵌套深度 64（防栈溢出）、容忍 LLM 常见的对象/数组尾逗号、严格 `\uXXXX` 十六进制校验、代理对安全的 Emoji 截断（防 HTTP 400）。
   - **双重拒绝阈值**：合法入选数必须同时满足 $\ge 50\%$ 的 `Math.Min(targetCount, byId.Count)` 且占 LLM 返回总数 $\ge 50\%$，防止幻觉 ID 或「单片偷懒」响应污染导语；校验失败自动无感回退 SmartTaste 纯算法结果。
   - 补位阶段遵循 `strictMedia` 优先于 `strictLead` 的四级降级策略。
3. **千人千面并发熔断**：每用户 LLM 精排以 `SemaphoreSlim(3)` 并发执行，连续出现 2 次鉴权失败（`401`/`403`）或网络超时/连接失败时自动熔断跳过剩余 LLM 请求，快速回退至 SmartTaste 个性化片单。

---

## 6. 并发、存储与安全边界

| 维度 | 实现细节 |
|---|---|
| **原子落盘 & 并发锁** | `HistoryStore` 使用按规范路径隔离的静态 `ReaderWriterLockSlim`，`ImdbDatasetStore` 使用 `SemaphoreSlim`，`EmbeddingStore` 使用全流程 `SyncLock`；写盘均采用 `.tmp` + `Flush(true)` + 原子 `File.Replace` + `.bak` 自动回退与 `.tmp` 清理；0 字节损坏主文件自动触发 `.bak` 恢复。 |
| **API 鉴权与隔离** | `/DailyPicks/UserPicks` 采用 fail-closed 鉴权：无法解析认证上下文或非管理员查询他人 `UserId` 直接抛 `SecurityException`；结果集强制经 `BaseItem.IsVisible(targetUser)` 过滤；`/DailyPicks/TestLlm` 仅在请求未传 Key 且目标 URL 与已保存端点严格同源（scheme/host/port 一致）时才复用已保存密钥。 |
| **SSRF / XXE 防护** | `LlmClient` 与 `ExternalSignalsClient` 均关闭 `AllowAutoRedirect`；`LlmClient` 异步解析 DNS 阻断云元数据（`169.254.169.254` 等）并脱敏异常中的密钥；外部 RSS 抓取最多追踪 3 跳且**每一跳**均拦截回环、RFC1918 私网、CGNAT、链路本地与 ULA 地址；XML 解析禁用 DTD 与外部实体（`DtdProcessing.Prohibit`、`XmlResolver = null`）并限制文档字符数。 |
| **内存与 I/O 控制** | IMDb 8.8 MB 压缩包采用流式 `GZipStream` 逐行过滤（仅驻留本地库命中的几百条）；Emby `.nfo` 采用 4 KB 缓冲分块读取（上限 64 KB，遇到 `</votes>` 提前终止，避免 128 KB 大对象堆 LOH 分配）；Embedding 响应硬限 8 MB，普通 LLM 响应硬限 2 MB；所有流读取均注册 `CancellationToken` 回调及时中止挂起连接。 |
