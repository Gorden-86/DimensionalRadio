# 架构与模块说明

这份文档对应 0.3.0 的实际代码，不是设想。

## 一、分了几层，边界在哪

```
┌────────────────────────────────────────────────────┐
│ DimensionalRadio.App（WPF）                         │
│   Views / ViewModels / Shell                        │
│   PluginHost / LyricsBoard / 托盘 / 桌面歌词        │
│   只做两件事：显示状态、把用户操作转成调用            │
└───────────────────────┬────────────────────────────┘
                        │ RadioRuntime 的公开方法 + StateChanged 事件
┌───────────────────────▼────────────────────────────┐
│ DimensionalRadio.Core（不引用 WPF）                 │
│                                                    │
│   Media      SMTC 监听、标题清洗、繁简归一、内存补充  │
│   Context    作品匹配、场景调度                      │
│   Wallpaper  libmpv 壁纸后端、桌面窗口、显示器       │
│   Plugins    清单、下载、索引、加载                  │
│   Storage    SQLite 曲库、设置文件                   │
│   Themes     样式包解析、安装                        │
│   RadioRuntime（编排）                              │
└───────────────────────┬────────────────────────────┘
                        │ 契约
┌───────────────────────▼────────────────────────────┐
│ DimensionalRadio.Plugin.Abstractions（契约 v1）     │
│   IRadioPlugin + 能力接口 + 宿主服务 + 数据模型      │
└───────────────────────┬────────────────────────────┘
                        │ 官方插件按需引用
┌───────────────────────▼────────────────────────────┐
│ DimensionalRadio.Plugins.*                         │
│   Bilibili / Lyrics / LyricsOffset / LyricsPanel    │
│   Spectrum / NixieClock                            │
└────────────────────────────────────────────────────┘
```

Core 不引用 `PresentationFramework`，所以匹配、调度、进度、插件清单这些逻辑能单独测试。
界面拿不到数据库连接，也拿不到 SMTC 会话，只能看 `RadioState`。

## 二、一次播放的完整链路

```
系统媒体事件（WinRT 线程）
        │
        ▼
SmtcMediaMonitor.Changed ──► RadioRuntime.RequestRefresh（多次事件合并成一轮）
        │
        ▼  Task.Run
1. ReadAsync()                     读当前会话，3 秒超时；没有会话就发布“没有在播放”
2. BuildIdentity()                 标题 → SongTitleNormalizer.Key，歌手 → ArtistKey
3. LibraryStore.EnsureTrack()      同一首歌只存一行，顺手拿回 trackId
4. WorkMatcher.Match()             手动 → 精确 → 别名 → 同名不同歌手
5. SceneDispatcher.Decide()        播放中？识别够准？有场景吗？已经是了吗？冷却过了吗？
6. MpvWallpaperProvider.SetSceneAsync()   进程内切场景，5 秒超时
7. LibraryStore.RecordPlay()       只在换歌时记一条
        │
        ▼
RadioState 发布 ──► MainViewModel（封送到 UI 线程）──► 各页面 ApplyState
                                      │
                                      └──► LyricsBoard 跟当前歌切歌词、推进度
```

换歌才重新匹配；同一首歌只是播放/暂停变化时，复用上次的匹配结果，只重新判断该不该切。

## 三、模块清单

一个接口一个实现，没有为“将来可能”预留的抽象。

| 文件 | 职责 | 对外 |
|---|---|---|
| `Media/SmtcMediaMonitor.cs` | 包住 `Dubya.WindowsMediaController`，挑当前该看的会话，读成自己的模型（含时间轴） | `Changed` 事件、`ReadAsync()`、`Start()` |
| `Media/SongTitleNormalizer.cs` | 标题/歌手清洗，产出比较键 | `Key()`、`ArtistKey()`、`SplitArtists()`、`WarmUp()` |
| `Media/ChineseText.cs` | 繁转简，只作用于比较键 | `ToSimplified()`、`WarmUp()` |
| `Context/WorkMatcher.cs` | 一首歌对到哪个作品 | `Match(TrackIdentity)` |
| `Context/SceneDispatcher.cs` | 该不该切、切哪个 | `Decide(SceneRequest)` |
| `Wallpaper/IWallpaperProvider.cs` | 壁纸后端能力边界 | `IsAvailable`、`SetSceneAsync`、`Play/Pause`、`Seek` |
| `Wallpaper/MpvWallpaperProvider.cs` | 进程内渲染到桌面 WorkerW 层 | 同上 |
| `Wallpaper/MpvInterop.cs` / `MpvLibrary.cs` | libmpv C API 封装、DLL 路径查找 | 内部使用 |
| `Wallpaper/DesktopWallpaperWindow.cs` | 桌面窗口与多显示器铺放 | 内部使用 |
| `Storage/LibraryStore.cs` | 作品/歌曲/场景/关系的读写，含键迁移 | 见下节 |
| `Storage/SettingsStore.cs` | 设置读写，原子替换 | `Load()`、`Save()` |
| `Models/PlaybackClock.cs` | 按上报时刻推算播放位置 | `EstimatePosition()`、`Fraction()` |
| `Media/Playback/IPlaybackSupplement.cs` | 进度补充来源的接口 | `Matches()`、`TryRead()` |
| `Media/Playback/NetEase/*` | 网易云内存读取（移植自 AF） | `GetPlayerInfo()` |
| `Media/Playback/KuGou/*` | 酷狗内存读取（移植自 AF） | `TryReadPlayback()` |
| `Plugins/PluginCatalog.cs` | 拉插件清单、按镜像拼地址、分类 | `FetchAsync()`、`BuildUrl()` |
| `Plugins/PluginInstaller.cs` | 下载插件包并校验 MD5 | `DownloadAsync()` |
| `Plugins/PluginLoader.cs` | 校验 MD5 / 契约后加载 DLL | `LoadAll()` |
| `Plugins/PluginIndexCache.cs` | 本地文件名 → MD5 信任表 | `Load()`、`Merge()` |
| `Themes/ThemePackage.cs` / `ThemePackageStore.cs` | 样式包模型、安装和扫描 | `Load()`、`Install()`、`Remove()` |
| `RadioRuntime.cs` | 串链路、发布状态、手动操作 | `StartMonitoring()`、`ApplySceneAsync()`、`LinkCurrentTrackToWork()`、`UpdateSettings()`、`StateChanged` |

界面侧：

| 文件 | 职责 |
|---|---|
| `MainWindow` / `Shell` | 导航、窗口外观、底部状态条 |
| `PluginHost.cs` | 加载插件、装/卸/更新、设置、窗口注册、歌词与面板分发 |
| `LyricsBoard.cs` | 歌词状态、来源切换、导入、偏移、向面板推帧 |
| `DesktopLyricsWindow.xaml` | 内置桌面歌词条，悬停展开/收起 |
| `TrayIcon.cs` / `TaskbarThumbnail.cs` | 托盘、任务栏缩略图歌曲信息 |
| `ViewModels/MainViewModel.cs` | 导航、底部状态条、把 `RadioState` 分发给各页面 |
| `ViewModels/DashboardViewModel.cs` | 首页：场景卡、当前语境、最近播放 |
| `ViewModels/NowPlayingViewModel.cs` | 正在播放：完整信息、手动关联、歌词入口 |
| `ViewModels/LibraryViewModel.cs` | 作品库：作品/歌曲/别名的增删改 |
| `ViewModels/ScenesViewModel.cs` | 场景管理：作品 → 场景 → 编辑 + 应用到桌面 |
| `ViewModels/PluginCenterViewModel.cs` | 插件中心：筛选、下载、安装、更新、开发者模式 |
| `ViewModels/SettingsViewModel.cs` | 设置：壁纸、歌词、插件、系统、日志、关于 |
| `Styles/Theme.xaml` / `Palette.*.xaml` | 控件模板和配色字典 |

## 四、数据库

`%LocalAppData%\DimensionalRadio\radio.db`，SQLite，外键开启。

| 表 | 说明 |
|---|---|
| `works` | 作品。`name_key` 是清洗后的名字，用于查重 |
| `work_aliases` | 作品别名（原名、民间译名） |
| `tracks` | 歌曲。唯一键 `(title_key, artist_key)`，同一首歌只有一行 |
| `track_aliases` | 歌曲别名，用户补的另一种写法 |
| `track_work_relations` | 歌 → 作品。`relation_type` 区分 `manual` / `auto` |
| `scenes` | 场景。`is_default` 保证一个作品只有一个默认场景 |
| `scene_track_relations` | 哪些歌进哪个场景，带 priority |
| `play_history` | 最近播放，同一首歌只留一条，最多 50 条 |

**键迁移**：清洗规则会改（比如加了繁简归一）。规则一变，库里所有 `*_key` 就都过期了，
`PRAGMA user_version` 记版本，启动时发现版本低就重算所有键，并把重算后重复的歌合并成一首
（合并关系、别名、场景关联，删掉多余行）。不合并的话旧行占着唯一键，新键写不进去，匹配永远差一口气。

## 五、匹配规则

按顺序，命中就停：

| 顺序 | 规则 | 置信度 | 类型 |
|---|---|---|---|
| 1 | 这首歌以前被手动关联过 | 1.0 | Manual |
| 2 | 标题键 + 主歌手键都命中 | 1.0 | Exact |
| 3 | 标题键命中某首歌的别名 | 0.9 | Alias |
| 4 | 标题键命中但歌手对不上 | 0.55 | Exact |
| 5 | 都没有 | — | None |

0.55 这一档低于默认阈值 0.7，不会触发切换，只是让界面能说“认出来了但不敢确定”。

## 六、场景调度

按顺序判断，第一条卡住的就是提示语里写的原因：

1. 没在播放 → 保持桌面（暂停不动壁纸）
2. 没识别出作品 → 保持
3. 置信度低于阈值 → 保持
4. 作品名下没有可用场景 → 保持
5. 自动切换被关掉 → 保持
6. 目标场景就是当前场景 → 保持
7. 距上次切换不足冷却时间 → 保持，提示还剩几秒
8. 通过 → 切换

目标场景的选法：这首歌有专属场景就用它，否则用作品的默认场景。

## 七、播放进度怎么来的

播放器不会每秒发一条“现在是第几秒”，它只在切歌、暂停、拖动时把时间轴报一次
（`GetTimelineProperties`：位置、起止时间、上报时刻）。所以进度是**算**出来的：

```
此刻位置 = 上报位置 + (现在 - 上报时刻)        // 只在播放中累加
再夹到 [0, 总时长]
```

- 暂停时停止累加，位置停在最后一次上报的地方。
- 上报时刻超过 30 分钟就当作数据陈旧，不再往前推，免得暂停后进度条自己爬到结尾。
- 播放器没报总时长（`DurationSeconds == 0`）就整个不显示进度。
- 这个计算是 `PlaybackClock` 里的纯函数，有单元测试；界面每半秒问它一次。
- 插值只是补平滑，真值仍然来自播放器：每 1.5 秒读一次 SMTC 时间轴做校准。
  有内存补充器的播放器跳过校准，免得两边打架。

### 网易云 / 酷狗的补充

这两家经由 SMTC 报的时间轴可能不准或者干脆不报，进度靠读进程内存补。

- **SMTC 永远是主通道**：谁在播、歌名、歌手、封面、播放状态都从那里来，读内存只拿位置和时长。
- 运行时每 500 毫秒问一次补充器，读到就替换 `PlaybackSnapshot` 里的位置和时长，不触发状态事件。
- 读取失败是常态，实现一律返回 null，退回 SMTC 的值；失败后退避 20 秒再试。
- 读到的歌名要和 SMTC 对得上才采用，防止切歌瞬间把上一首的进度盖到新歌上。
- 设置里可以整个关掉。

内存读取的实现移植自 AF Media Bar（MIT），只保留进度这条路径。

## 八、歌词链路

歌词不在 Core 里，是一条独立的 UI 侧链路：

```
RadioState 换歌 / 暂停
        │
        ▼
LyricsBoard（App）
   ├─ 选启用中的 ILyricsPlugin，发请求
   ├─ 插件搜索、解析、提交 LyricDocument
   ├─ 本地导入（LRC / SRT / ASS）走 ILyricsImporter
   ├─ LyricsOffset 插件修正时间轴
   ├─ 当前行、翻译、罗马音、逐字 Words
   ├─ 内置桌面歌词条：DesktopLyricsWindow
   └─ ILyricsPanelPlugin：每帧提交 LyricsPanelFrame
```

- 在线源插件 `DimensionalRadio.Plugins.Lyrics` 用 `Lyricify.Lyrics.Helper` 做搜索和解析，
  当前支持 Apple TTML、网易云、QQ 音乐、酷狗、LRCLIB；QQ 连续空手会冷却，避免把配额打死。
- 解析器 `LyricParser` 统一处理 LRC、增强 LRC、QRC、KRC、Apple TTML；有真实 `<mm:ss.xx>` 字级时间就优先用。
- 普通 LRC 没有字级标签，面板和桌面歌词按中文/日文单字、英文单词、标点切块，在整行时长内均分；
  有真实 `Words` 的源不走均分。
- 面板动效参考 `am-lyrics` 的时序和弹簧手感，按 WPF 重写；详细边界见 `docs/af-media-bar-reuse.md`
  和 `docs/reference-projects.md`。
- 自动反色由屏幕取色决定：亮底切深字，暗底用白字；两条歌词链路共用 `AdaptiveLyrics`。

## 九、插件系统

插件清单放在独立仓库：`Gorden-86/DimensionalRadio-Plugins` 的 `plugins.json`（当前 `version: 3`）。

```json
{
  "version": 3,
  "plugins": [
    {
      "id": "demo-theme",
      "name": "示例样式包",
      "description": "一句话说明，显示在卡片上。",
      "author": "作者",
      "version": "0.1.0",
      "kind": "theme",
      "license": "MIT",
      "homepage": "https://github.com/作者/仓库",
      "downloadUrl": "https://github.com/作者/仓库/releases/download/v0.1.0/demo-theme.zip",
      "md5": "57bb911b477a7be7315c6378ab93dc9f"
    }
  ]
}
```

### 分类

界面筛选：`全部 / 壁纸源 / 作品源 / 歌词源 / 样式包 / 扩展功能`。
`tool`、`runtime` 是依赖包，装到独立目录，不参与插件 DLL 加载；卡片归到「扩展功能」。
`work`（作品源）目前只有分类标签，还没有能力接口。

### 安装和加载

1. `PluginCatalog` 拉清单，按设置里的镜像拼下载地址。
2. 带 `downloadUrl` 的插件必须带 `md5`；下载后先算 MD5，对不上丢弃，不覆盖已有文件。
3. 安装时校验 zip 路径不越界；DLL 本体和 `deps` 里的依赖逐个登记到本地信任表。
4. 启动时 `PluginLoader.LoadAll` 对每个文件和依赖再核一次 MD5，并检查程序集上的契约声明；
   契约不匹配在实例化前拒绝。
5. `PluginHost` 创建实例、注入 `IPluginContext`、收 `Shutdown`、维护窗口和设置；
   用户卸载/更新时先把 DLL 标记为待删，下次启动再清，避免文件占用。
6. 开发模式下可以跳过 MD5 校验，加载本地插件目录里的 DLL；正式模式必须走清单。

### 能力接口

契约在 `DimensionalRadio.Plugin.Abstractions`，当前契约版本 1，SDK 包 1.3.4：

- 必须实现 `IRadioPlugin`。
- 按需实现 `IVideoSourcePlugin`、`IVideoPanelPlugin`、`ILoginPlugin`、`ILyricsPlugin`、
  `ILyricsTimingPlugin`、`ILyricsImporter`、`IDesktopPanelPlugin`、`ILockablePanelPlugin`、
  `ILyricsPanelPlugin`、`IOpenSourcePlugin`。
- 桌面面板实现 `IManagedPanelWindow` 后进宿主窗口注册表；「锁定全部/解锁全部」逐窗下发。
- 桌面挂件共用 `PanelClickThrough` 做锁定命中测试。
- 官方插件在 `IOpenSourcePlugin` 里声明自己用的第三方库，宿主「开源许可」按插件分组展示。

完整签名、触发时机和示例见插件仓库的 [`sdk/API.md`](https://github.com/Gorden-86/DimensionalRadio-Plugins/blob/main/sdk/API.md)。

## 十、桌面挂件

桌面挂件都不是主窗口的子控件，而是独立 WPF 窗口，由插件宿主注册和收尾：

- 歌词面板：多行、逐字、和声、间奏呼吸，背景可跟随封面或自定义纯色。
- 桌面频谱：NAudio 回环采集，多种配色来源，锁定后点击穿透。
- 辉光管时钟：世界线探测器彩蛋，锁钮悬停显隐。

共同约束：锁定时点击穿透但仍能命中锁钮；拖动/缩放/关闭都走窗口服务；插件禁用时由
`RefreshPanel` 收窗口，卸载时由 `Shutdown` 收干净。

## 十一、线程与错误处理

- **SMTC 事件在 WinRT 线程**。`RadioRuntime` 不假设自己在哪个线程，`StateChanged` 可能从后台线程发出，
  `MainViewModel` 统一 `Dispatcher.InvokeAsync` 封送。
- **事件合并**：切歌瞬间会连发好几个事件，用计数器合并成一轮，避免排队切好几次壁纸。
- **串行化**：`SemaphoreSlim` 保证同时只有一次刷新在跑，状态不会被半路改坏。
- **SMTC 读取超时 3 秒**。播放器卡住时这一轮直接跳过，下一轮再试，不阻塞界面。
- **mpv 切场景超时 5 秒**。超时按失败处理，不把 UI 卡在调用上；失败信息进 `RadioState.WallpaperError`。
- **mpv 渲染在独立线程**。桌面窗口、事件循环和 UI 线程分开，窗口消息不互相拖死。
- **失败不外抛**：SMTC 读不到当没会话、封面读不到给占位、壁纸切换失败只改状态和日志，
  当前场景保持不变。
- **SQLite 每次操作独立连接**，用完即关，写入涉及多表的一律走事务。

## 十二、界面为什么这么摆

- **导航 + 内容 + 底部条**：底部条只显示“现在在放什么”，不做播放控制——控制权在播放器手里。
- **场景管理三列**：作品 → 场景 → 细节。用户找场景的顺序就是“先想作品再想场景”。
- **识别结果可改**：正在播放页直接给下拉框和“关联”按钮。认错比认不出更难受。
- **预览 ≠ 桌面**：首页的场景卡只是资源预览，真正的桌面状态由壁纸后端决定。
- **六个页面**：首页、正在播放、作品库、场景管理、插件中心、设置；插件中心独立成页，
  不和设置里的插件开关混在一起。

### 配色和样式包

颜色不写在控件模板里，全部放在 `Styles/Palette.*.xaml`，模板只引用 `DynamicResource`。
换主题就是替换合并字典的第 0 项：

```csharp
Application.Current.Resources.MergedDictionaries[0] = new ResourceDictionary { Source = ... };
```

四套内置：暗夜靛蓝（默认）、暗夜深青、暗夜紫罗兰、晨光（浅色）。窗口标题栏也跟着切。

样式包放在 `%LocalAppData%\DimensionalRadio\themes\{id}\`，一个 `theme.json` 加资源文件：

```json
{
  "name": "海盐",
  "author": "作者",
  "colors": { "BgBrush": "#0F1420", "AccentBrush": "#7FD1FF" },
  "background": "assets/bg.png",
  "icons": { "home": "assets/home.png" }
}
```

- `colors` 只覆盖写了的那几个键，缺的从默认配色补。
- `background` 铺满窗口，上面压一层 62% 的底色，保证卡片和文字可读。
- `icons` 只解析不使用：导航是字体图标，换图片要改模板和命中区域，属于下一步。
- 包里的相对路径会做越界检查，解压时逐项校验落点。
- 场景预览卡片固定深色底，不跟主题走。
