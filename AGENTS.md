# AGENTS.md

面向 AI Coding Agent 与贡献者的工程协作指南。修改本仓库代码前请先通读本文件。

---

## 1. 项目概览

- **项目**：次元电台（Dimensional Radio），Windows 桌面端随曲联动动态壁纸与插件生态宿主。
- **技术栈**：C# / .NET 10（`net10.0-windows10.0.19041.0`）、WPF、`CommunityToolkit.Mvvm`、`SQLite`、`libmpv`、WinRT SMTC。
- **协议**：Apache-2.0（详见 `LICENSE` 与 `THIRD-PARTY-NOTICES.md`）。
- **配套插件仓**：`https://github.com/Gorden-86/DimensionalRadio-Plugins`（托管 `plugins.json`、官方插件 zip、SDK 文档与样式包指南）。

---

## 2. 目录与分层

```text
DimensionalRadio/
├── src/
│   ├── DimensionalRadio.Plugin.Abstractions/  # 插件 SDK 契约（独立版本号 1.4.1，契约 v1）
│   ├── DimensionalRadio.Core/                 # 无 UI 核心：SMTC、壁纸、曲库、插件加载、主题、更新器
│   ├── DimensionalRadio.App/                  # WPF 宿主界面、ViewModel、托盘、全局热键、样式资源
│   ├── DimensionalRadio.Plugins.Shared/       # 官方插件与主程序共享的纯逻辑（歌词自适应、频谱等）
│   └── DimensionalRadio.Plugins.*/            # 10 款官方插件源码（不随主程序打包内置）
├── tests/
│   └── DimensionalRadio.Core.Tests/           # xUnit 核心单元测试
├── installer/
│   ├── DimensionalRadio.iss                   # Inno Setup 6 安装脚本（UTF-8 BOM）
│   └── Languages/ChineseSimplified.isl        # 简体中文语言包（UTF-8 BOM）
├── scripts/pack-plugin.ps1                    # 插件打包与 MD5 清单辅助脚本
└── .github/workflows/release.yml              # Windows 构建、单测、安装包与 Release 发布流水线
```

---

## 3. 构建与测试

```powershell
# 本地开发构建（Debug）
dotnet build src/DimensionalRadio.App/DimensionalRadio.App.csproj -c Debug

# 运行核心单元测试
dotnet test tests/DimensionalRadio.Core.Tests/DimensionalRadio.Core.Tests.csproj -c Release
```

### 必看工程坑点（勿踩）
1. **禁止使用全局 `-p:Version=...` 发布主程序**：
   - `DimensionalRadio.Plugin.Abstractions.csproj` 使用独立的 SDK 版本号（当前 `1.4.1`），而主程序版本在 `DimensionalRadio.App.csproj`（如 `1.0.1`）。
   - 全局 `-p:Version` 会覆盖契约程序集的 `AssemblyVersion`，导致所有已发布插件无法加载。
   - 覆盖主程序版本时请使用 `-p:AppVersion=<ver>`。
2. **主程序不随包内置任何插件**：
   - 所有插件均由用户在「插件中心」按仓库 `plugins.json` 的 MD5 校验下载安装，避免本地/CI 构建出的 DLL 与仓库 MD5 冲突。
3. **本仓库使用 Git SHA-256 对象格式**：
   - `src/Directory.Build.props` 已关闭 `EnableSourceControlManagerQueries` / `EnableSourceLink`，勿重新开启（.NET 10 SDK 的 SourceLink 不支持 64 位 SHA-256 commit hash）。
   - GitHub Actions 检出步骤使用显式 `git init --object-format=sha256`，勿改回默认 `actions/checkout@v4`。
4. **Inno Setup 文件编码**：
   - `installer/DimensionalRadio.iss` 与 `installer/Languages/ChineseSimplified.isl` 必须保持 **UTF-8 with BOM**，否则英文系统 runner 编译会出现中文乱码。

---

## 4. 关键模块入口

| 模块 | 核心文件 |
| :--- | :--- |
| 启动流程 / 更新闭环 / 旧数据守卫 | `src/DimensionalRadio.App/App.xaml.cs`、`src/DimensionalRadio.Core/DataVersionGuard.cs` |
| 主程序检查更新与 SHA-256 校验 | `src/DimensionalRadio.Core/AppUpdateChecker.cs` |
| 桌面壁纸层挂载（WorkerW / Progman） | `src/DimensionalRadio.Core/Wallpaper/DesktopWallpaperWindow.cs` |
| libmpv 渲染与画质（VSR / HDR / NIS） | `src/DimensionalRadio.Core/Wallpaper/MpvWallpaperProvider.cs` |
| 全屏与锁屏自动暂停 | `src/DimensionalRadio.Core/Wallpaper/FullscreenDetector.cs` |
| 插件隔离加载（ALC）与 MD5 校验 | `src/DimensionalRadio.Core/Plugins/PluginLoader.cs` |
| 样式包与主题色广播 | `src/DimensionalRadio.Core/Themes/ThemePackageStore.cs`、`src/DimensionalRadio.App/App.xaml.cs` |
| 全局样式与控件模板 | `src/DimensionalRadio.App/Styles/Theme.xaml` |

---

## 5. 编码与 UI 文案规范

- **语言**：代码注释与面向用户的中文界面统一使用通俗、自然的中文，保留行业专业术语英文（如 SMTC、WPF、DWM、ALC、MD5、SHA-256、VSR）。
- **架构原则**：坚持第一性原理与单一真相，避免无意义的多层抽象与冗余兜底；提交前清理死代码、未使用 `using` 与过期注释。
- **UI 文案红线**：
  - 禁止在设置项或提示中写废话、免责套话或劝退式说明（如「普通用户不用碰」「仅供开发者」）。
  - 名称本身已自明的设置项不加解释行；确需说明时只写客观前提或实际效果。
- **桌面壁纸安全底线**：`DesktopWallpaperWindow` 若未能成功挂入 `WorkerW` 或 `Progman`，必须销毁窗口并返回失败，禁止将壁纸窗体作为顶层全屏窗口显示。
