# AF Media Bar 复用情况

规格要求"先查 AF Media Bar 的真实代码，能复用就复用，不要另造一套媒体监听"。这是实际的审查结果。

## 一、审查对象

- 仓库：本机 clone `.tmp/AF-Media-Bar`，`src/AFMediaBar` 共 814 个 `.cs` 文件
- 版本：1.7.1，MIT
- 重点看了这些文件

| 文件 | 看它干什么 |
|---|---|
| `AFMediaBar.csproj` | 目标框架、依赖清单、许可证声明 |
| `Classes/Models/MediaSnapshot.cs` | 媒体快照的字段设计 |
| `Classes/Abstractions/IMediaSourceProvider.cs` 等四个接口 | 来源适配与仲裁的抽象方式 |
| `Classes/Services/Media/MediaSessionService.cs`（897 行） | 会话编排的主体，判断能不能整体复用 |
| `Classes/Services/Media/Smtc/MediaSessionCatalog.cs`（378 行） | SMTC 会话管理、第三方库失效时的重建 |
| `Classes/Services/Media/Smtc/MediaSnapshotBuilder.cs`（524 行） | 读媒体属性的具体写法 |
| `Classes/Services/Media/Smtc/MediaSessionGuard.cs` | 会话关闭竞态的处理 |
| `Classes/Services/Lyrics/Providers/LyricsSearchQueryPolicy.cs` | 标题清洗规则（译名后缀、版本词） |
| `Classes/Services/Lyrics/Providers/LyricsArtistPolicy.cs` | 多歌手拆分 |
| `Classes/Services/Lyrics/Presentation/LyricsChineseConverter.cs` | 繁简转换的用法 |
| `THIRD-PARTY-NOTICES.md` | 依赖与许可证 |

## 二、复用了什么

### 1. SMTC 接入方式：同一个底层库

AF 的 SMTC 监听不是自己封的 WinRT，它用的是 NuGet 包 **`Dubya.WindowsMediaController` 2.5.6**（MIT）。
次元电台用同一个包、同一个版本，`SmtcMediaMonitor` 只是在这层之上做了三件事：

- 从多个会话里挑当前该看的（优先正在播放的，其次任意可用会话）
- 把 `GlobalSystemMediaTransportControlsSessionMediaProperties` 读成自己的模型
- 把"可能有变化"通知出去

没有重新写一套 SMTC 封装，也没有 P/Invoke 系统接口。

### 2. 标题清洗规则

`SongTitleNormalizer` 的两条核心规则来自 `LyricsSearchQueryPolicy`：

- 去掉末尾「（中文译名）」，但括号里出现 现场 / 伴奏 / 翻唱 / 混音 / 重制 / live / remix / cover 这些版本词时保留
- 末尾括号里至少要有一个汉字才算译名

`SplitArtists` 的"从左到右吃最长分隔符"也来自 `LyricsArtistPolicy`——避免 `/` 抢先截断 `" / "`。

代码是重写的，不是复制：AF 的正则直接作用在歌词请求上，次元电台要产出的是数据库比较键，
额外做了全角转半角、去标点、转小写、去掉括号外的 feat.。

### 3. 繁简转换的做法

AF 用 `OpenccNetLib` 的 `OpenccConfig.T2S` 做繁转简，并记下一个坑：含日文假名的文本不能按字面转，
OpenCC 会把日文汉字写成中文繁体字形。次元电台同样用 `OpenccNetLib` 1.7.0，但因为转换结果只用于比较、
不用于显示，所以不做假名判断——两边都转，一致性就够。

## 三、没有复用什么，为什么

### 1. `MediaSessionService`（897 行）没有搬

它是为"任务栏媒体条"这个产品长出来的，里面大半和次元电台无关：

- 浏览器会话缺元数据时的占位状态与定时器
- 播放进度的跨帧记忆（判断"这首到底报不报进度"）
- 网易云 / 酷狗的进程内存读取通道，以及它们的激活与失效处理
- 来源切换时的通知（系统通知、Toast）
- 内存剪枝、诊断去重

次元电台需要的只是"当前在放什么"，把这一整套搬过来等于把任务栏的复杂度引进一个桌面小组件。
规格里也明确禁止把 AF 的 UI 和任务栏交互整体搬进来。

### 2. `MediaSnapshot` 没有复用

它带 `ImageSource`（WPF 类型）和歌词结果。次元电台的 Core 不引用 WPF，封面用 `byte[]`，
UI 自己转 `BitmapImage`。模型也小了：没有进度、没有循环模式、没有控制能力标记。

### 3. 歌词管线没有照搬，后来按插件重做

`LyricsService`、多来源仲裁、缓存与失败重试是一整套（目录下 40 多个文件）。当时主线还在验证播放和场景，
没有把这一整套引进 Core。后来歌词按插件契约单独做成 `DimensionalRadio.Plugins.Lyrics`：
搜索和解析用 `Lyricify.Lyrics.Helper`，面板动效参考 `am-lyrics`，代码按 WPF 和现有契约重写。
AF 的 `LyricsService` 仍然没有复制，也没有把 WPF 依赖带进 Core。

### 4. 进程内存读取（网易云 / 酷狗）：后来接了，但只接了一半

第一次评估时没接，理由是先确认 SMTC 够不够用。后来按需求把读取层移植过来了，
但**只保留进度这条路径**：歌词、封面、"来源仲裁"那些 AF 自己的部分没带。

具体见下一节。

## 四、许可证

- AF Media Bar 主仓库 MIT。次元电台借用了它的**思路和规则**，没有复制源文件；即便如此，
  仍在 `THIRD-PARTY-NOTICES.md` 里写明规则来源，保留作者署名。
- `Dubya.WindowsMediaController` MIT，作为 NuGet 依赖引入。
- `OpenccNetLib` MIT，作为 NuGet 依赖引入（词典内嵌在程序集里，用 `ExcludeAssets="contentFiles"`
  挡掉包里那份重复的散装词典）。
- Lively Wallpaper 的后端已经移除，当前壁纸由进程内 libmpv 渲染，不再通过命令行调用 Lively。
  libmpv 的 LGPL 义务见 `THIRD-PARTY-NOTICES.md`。

## 五、内存读取的移植范围

### 搬了什么

| 文件 | 行数 | 说明 |
|---|---|---|
| `Win32/Memory.cs` → `ProcessMemory.cs` | 191 | 只读进程句柄与基础类型读取 |
| `Media/Readers/MemoryPatternScanner.cs` | 165 | 特征码扫描（带通配符） |
| `Media/Readers/PeBuildFingerprint.cs` | 64 | 用 PE 时间戳 + 镜像大小识别客户端构建 |
| `Media/Readers/ProcessIdentity.cs` | 67 | 进程发现与映像核对 |
| `Sources/NetEase/NetEase.cs` | 364 | 网易云读取器（特征码 + 指针解析 + 双读校验） |
| `Sources/NetEase/NetEaseTrackMetadataReader.cs` | 230 | 从客户端本地 JSON 解析曲目元数据（用于确认读的是同一首） |
| `Sources/KuGou/KuGou.cs` | 322 | 酷狗读取器（DirectShow 播放图校验） |
| `Sources/KuGou/KuGouBuildProfile.cs` | 91 | 按客户端构建查表的内存布局 |
| `Sources/KuGou/KuGouMetadataProbe.cs` | 233 | 取曲目时长 |

### 改了什么

- 命名空间统一到 `DimensionalRadio.Core.Media.Playback`。
- `AppLogService` / `MediaReadDiagnostics` 换成 `RadioLog`（AF 的诊断类只做日志，替身 20 行）。
- `AFMediaBar.Classes.Interop.NativeMethods` 换成自带的 `NativeWindow`（只留 4 个窗口查询调用）。
- `PlayerInfo` 去掉 `Url` 字段（次元电台不用）。
- 没有搬 Provider 层：AF 的 `NetEaseMediaProvider`（464 行）和 `KuGouMediaProvider`（251 行）依赖
  WPF `Dispatcher`、歌词服务、LRU 缓存、来源仲裁策略。次元电台用 40 行的 `IPlaybackSupplement` 包一层就够。

### 没带什么

AF 的歌词请求与缓存、封面加载、播放列表 UI 推送、来源选择与仲裁、内存剪枝。
歌词后来由独立插件用 `Lyricify.Lyrics.Helper` 做，不在这次内存移植的范围里。

### 验证情况

本机没装网易云和酷狗，**读取路径没有在真实客户端上跑过**。能验证的是：代码编译通过、
在没有这两个客户端时每半秒的轮询会立刻返回 null 并退避 20 秒，不影响 SMTC 的进度显示。

## 六、如果继续复用，下一步做什么

按价值排序：

1. **会话选择策略对齐**。AF 处理过“多个播放器同时开着”的各种边角（浏览器标签、后台播放器），
   次元电台现在的规则很朴素（优先正在播放的）。等真实用户反馈有误选再抄它的策略，
   不要提前把复杂度引进来。
2. **元数据补全的失败缓存**。AF 对“这首歌查不到”有失败缓存，避免反复请求。次元电台的主匹配仍只走本地库，
   在线歌词插件已有 QQ 限流冷却和曲目短缓存；等主链路接入在线数据再补统一缓存。
3. **来源仲裁不照搬**。AF 的播放器来源选择是一整套 UI 和状态机，次元电台现在按 SMTC 来源分流清洗，
   够用就先停。

## 七、内存读取这条线的上游

AF 的 `Memory.cs` 和 `NetEase.cs` 头部注明改自 [Kxnrl/NetEase-Cloud-Music-DiscordRPC](https://github.com/Kxnrl/NetEase-Cloud-Music-DiscordRPC)，
该项目是 MIT。整条链是 MIT → MIT → MIT，保留声明即可，没有额外的分发义务。
