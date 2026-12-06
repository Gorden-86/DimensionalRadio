# 参与贡献 · Contributing to Dimensional Radio

感谢你对 **次元电台（Dimensional Radio）** 的兴趣！无论是反馈 Bug、提出建议、提交代码，还是制作插件与样式包，都非常欢迎。

---

## 1. 参与方式

- **报告 Bug / 提出建议**：前往 [Issues](https://github.com/Gorden-86/DimensionalRadio/issues) 选择对应模板提交。报告 Bug 时请尽量附上 `%LocalAppData%\DimensionalRadio\logs\` 下当天的脱敏日志。
- **提交主程序代码（PR）**：修复问题或新增功能前，建议先开 Issue 讨论方案，避免重复开发或方向偏差。
- **开发第三方插件 / 制作样式包**：
  - 请前往插件与主题仓库 [DimensionalRadio-Plugins](https://github.com/Gorden-86/DimensionalRadio-Plugins) 查看：
    - 插件开发指南：`sdk/README.md` 与 `sdk/API.md`
    - 样式包制作指南：`themes/README.md`
- **报告安全漏洞**：请勿公开提 Issue，参阅 [SECURITY.md](SECURITY.md) 通过私密通道提交。

---

## 2. 本地开发环境

### 环境要求
- Windows 10（19041+）或 Windows 11（x64）
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- Git 2.40+（本仓库使用 SHA-256 对象格式）

### 获取与构建
```powershell
git clone https://github.com/Gorden-86/DimensionalRadio.git
cd DimensionalRadio

# 编译主程序
dotnet build src/DimensionalRadio.App/DimensionalRadio.App.csproj -c Debug

# 运行单元测试
dotnet test tests/DimensionalRadio.Core.Tests/DimensionalRadio.Core.Tests.csproj -c Release
```

> 调试自编译插件时，可在主程序「设置 → 关于」底部连续点击版权信息 5 次进入开发者选项，临时关闭插件来源 MD5 校验。

---

## 3. 提交 PR 规范

1. **小步聚焦**：一个 PR 只解决一个明确的问题或实现一个独立特性，避免无关格式化改动混入 diff。
2. **通过构建与测试**：提交前确保主程序编译 **0 警告 0 错误**，且 `DimensionalRadio.Core.Tests` 全部通过；核心逻辑改动请补充对应的单元测试。
3. **遵循项目约定**：
   - 代码注释与 UI 文案使用简洁自然的中文（详见 [AGENTS.md](AGENTS.md)）。
   - 不提交个人隐私、本地凭据（Cookie/Token）或未获授权的第三方版权素材。
4. **Commit 信息**：推荐使用简洁的 Conventional Commits 风格，例如：
   - `feat: support custom accent follow cover`
   - `fix: resolve scrollbar track direction in Theme.xaml`
   - `docs: update plugin development guide`

---

## 4. 开源协议

向本仓库提交的代码贡献将默认遵循本项目的 [Apache-2.0](LICENSE) 协议发布。
