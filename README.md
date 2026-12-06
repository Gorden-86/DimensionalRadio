<div align="center">

<img src="src/DimensionalRadio.App/Assets/app-logo.png" width="108" height="108" alt="次元电台 Logo" />

# 次元电台 · Dimensional Radio

**音乐不只是被播放，它也可以是一个空间。**

一款面向 Windows 10 / 11 的桌面音乐联动工具——当你用喜爱的播放器听歌时，桌面壁纸自动切换至对应作品场景，桌面歌词、音频频谱与多款挂件随之同步律动。

[![Release](https://img.shields.io/badge/version-v1.0.0-6E78FF?style=flat-square)](https://github.com/Gorden-86/DimensionalRadio/releases)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11-5AB8FF?style=flat-square)](https://github.com/Gorden-86/DimensionalRadio)
[![.NET](https://img.shields.io/badge/.NET-10-8B5CF6?style=flat-square)](https://dotnet.microsoft.com/)
[![License](https://img.shields.io/badge/license-Apache--2.0-34D399?style=flat-square)](LICENSE)

[更新日志](CHANGELOG.md) · [插件仓库与制作指南](https://github.com/Gorden-86/DimensionalRadio-Plugins) · [隐私政策](PRIVACY.md) · [开源许可](THIRD-PARTY-NOTICES.md)

</div>

---

## ✨ 核心特性

- **听歌自动换桌面场景**
  自动监听 QQ 音乐、网易云音乐、Apple Music、Spotify、酷狗等主流播放器（基于 Windows SMTC），识别正在播放的曲目所属作品，由内置 **libmpv** 流畅渲染视频 / 图片动态壁纸，支持多显示器、全屏游戏自动暂停、画质增强与进度同步。
- **沉浸式「正在播放」与切歌灵动岛**
  整窗封面高斯模糊氛围底、底部实时音频频谱、逐字/逐行歌词与手动关联作品/场景；切歌时屏幕顶部弹出灵动岛气泡，鼠标悬停即可丝滑切换上一首 / 播放暂停 / 下一首。
- **丰富的桌面挂件与插件生态**
  内置「插件中心」一键发现、安装与更新扩展，所有插件均经过 MD5 与契约校验。官方现已提供：
  - **歌词生态**：在线歌词（Apple 逐字 / 网易云 / QQ 音乐 / 酷狗 / LRCLIB）、本地歌词（LRC / ASS / SRT）、多行歌词面板、歌词时间轴偏移
  - **桌面美学**：桌面音频频谱（6 种样式）、媒体卡片、动态天气（实时天气粒子 + 音乐节拍联动）、性能监视器、辉光管时钟
  - **视频壁纸源**：哔哩哔哩视频搜索、分 P 预览下载与清晰度重下
- **统一外观与封面动态配色**
  支持内置配色方案、可导入 `.zip` 样式包（含自定义配色、窗口背景图与左侧导航图标），以及**强调色跟随当前歌曲封面主色**——主程序与开启「跟随程序主题」的桌面挂件实时同步换装。
- **作品库与分享口令**
  内置经典 ACGN 曲目识别包，支持作品/歌曲/场景本地管理、拖放本地视频一键配壁纸，以及通过短口令或 `.drpack` 分享包与同好互换作品配置。

---

## 🚀 快速上手

1. 前往 [Releases](https://github.com/Gorden-86/DimensionalRadio/releases) 下载最新安装包并运行（需 Windows 10 2004 及以上）。
2. 首次启动会经过 4 步欢迎引导，可即时预览深浅配色、选择插件仓库镜像并了解各页面入口。
3. 打开 **「插件中心」**，安装 **libmpv 运行时**（用于视频动态壁纸）以及你喜欢的歌词、频谱或桌面挂件插件。
4. 打开你平时用的音乐播放器放一首歌——次元电台会自动识别曲目并切换桌面场景，也可以把任意本地视频/图片直接拖进主窗口，立即设为当前作品壁纸。

---

## 🎨 插件与样式包生态

次元电台的插件仓库独立维护在 **[DimensionalRadio-Plugins](https://github.com/Gorden-86/DimensionalRadio-Plugins)**：

- **开发自己的插件**：查看 [插件开发 SDK 指南](https://github.com/Gorden-86/DimensionalRadio-Plugins/blob/main/sdk/README.md) 与 [API 接口参考](https://github.com/Gorden-86/DimensionalRadio-Plugins/blob/main/sdk/API.md)
- **制作自己的样式包**：无需写代码，配好 `theme.json` 打成 `.zip` 即可导入，查看 [样式包制作指南](https://github.com/Gorden-86/DimensionalRadio-Plugins/blob/main/themes/README.md)

---

## 🛠️ 从源码构建

环境要求：Windows 10 2004+、[.NET 10 SDK](https://dotnet.microsoft.com/)。

```powershell
# 编译并运行主程序
dotnet build DimensionalRadio.slnx
dotnet run --project src/DimensionalRadio.App

# 运行核心单元测试
dotnet test tests/DimensionalRadio.Core.Tests
```

更多模块分层说明见 [docs/architecture.md](docs/architecture.md)。

---

## 📄 隐私与许可证

- **隐私政策**：见 [PRIVACY.md](PRIVACY.md)。本软件无需登录账号，曲库与配置均保存在本机；匿名版本启动统计可在「设置 → 常规」随时关闭。
- **开源协议**：本项目以 **[Apache-2.0](LICENSE)** 协议开源（版权归 Gorden-86 所有，协议不授予“次元电台”商标与名称的使用权）。第三方开源组件与授权声明见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。
