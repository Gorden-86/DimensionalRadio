# 参考工程与复用边界

这里记的是开发时实际看过、对照过的项目。参考工程只用于核对协议、时序和交互，不参与构建，
也不随发布包分发。真正引入的依赖以 `THIRD-PARTY-NOTICES.md` 和插件自己的 `IOpenSourcePlugin` 声明为准。

## 一览

| 项目 | 许可证 | 在次元电台里的角色 | 复用方式 |
|---|---|---|---|
| [AF Media Bar](https://github.com/af-desktop/AF-Media-Bar) | MIT | SMTC 会话、标题清洗、繁简转换、进度内存读取、频谱算法 | 清洗和目录结构参考；网易云/酷狗内存读取是直接移植，详见 `docs/af-media-bar-reuse.md` |
| [am-lyrics](https://github.com/binimum/am-lyrics) | MPL-2.0 | 歌词面板的逐字推进、弹簧、间奏呼吸和行间布局 | 只参考时序和手感，按 WPF 重写；没有复制源文件 |
| [Lyricify-Lyrics-Helper](https://github.com/WXRIW/Lyricify-Lyrics-Helper) | Apache-2.0 | 歌词搜索、LRC/QRC/KRC/TTML 解析、KRC 解密 | 作为 NuGet 依赖引入歌词插件，属于运行时依赖 |
| [nons-adapter-bilibili](https://github.com/Miaoyww/nons-adapter-bilibili) | MIT | B 站搜索、WBI 签名、播放地址和下载协议 | 对照 `src/api.rs`、`src/wbi.rs` 重写，只保留壁纸需要的最小接口 |
| [Kxnrl/NetEase-Cloud-Music-DiscordRPC](https://github.com/Kxnrl/NetEase-Cloud-Music-DiscordRPC) | MIT | AF 内存读取的上游 | 随 AF 移植链路一起保留声明，没有额外引入 |

## 本地参考目录

参考工程放在项目根目录的 `.tmp/` 下，不属于主仓跟踪范围，也不应该提交：

| 目录 | 当前 HEAD | 状态 |
|---|---|---|
| `.tmp/AF-Media-Bar` | `5f97bf7` | 工作区有 `docs/assets/readme/演示.gif` 的删除，拉代码前先确认是否要保留 |
| `.tmp/am-lyrics` | `7973747` | 干净 |
| `.tmp/Lyricify-Helper` | `3fc579b` | 干净 |

更新参考代码时直接拉对应远端，不要把这些目录移进 `src/`，也不要把它们的资源文件拷进发布包。
需要复用代码时先确认许可证，再按当前项目的接口和分层重写；不要为了“像参考工程”把对方的 UI 框架、
状态机或依赖树整块搬进来。

## 明确没有复用的部分

- AF 的 `MediaSessionService`、任务栏媒体条 UI、来源仲裁、播放列表和通知系统。
- AF 的歌词服务；歌词后来按插件契约重做，搜索解析用 Lyricify，面板动效参考 am-lyrics。
- am-lyrics 的 Web 组件和样式表；次元电台面板是 WPF 窗口，只保留动效参数和行间节奏的对应关系。
- Lively Wallpaper 后端已经移除，不再通过命令行调用 Lively；当前壁纸由进程内 libmpv 渲染。

## 新参考工程的准入

1. 先确认许可证允许当前的分发方式；GPL/AGPL 代码不直接并入主程序。
2. 先写清楚要解决的具体问题，避免“看起来不错”就引整套框架。
3. 能用一个接口或一段算法解决的，不引入第二个抽象层。
4. 引入运行时依赖时，同步更新 `THIRD-PARTY-NOTICES.md`；插件依赖写进插件的 `IOpenSourcePlugin`。
