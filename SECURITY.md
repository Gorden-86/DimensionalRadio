# Security Policy · 安全政策

## Supported Versions · 受支持的版本

当前仅对最新正式版本提供安全更新与漏洞修复：

| Version / 版本 | Supported / 是否支持 |
| :--- | :--- |
| `1.0.x` | :white_check_mark: Supported（提供安全更新） |
| `< 1.0.0` | :x: Unsupported（不再维护） |

---

## Reporting a Vulnerability · 报告安全漏洞

如果你在 **次元电台（Dimensional Radio）** 主程序、内置更新器、插件加载/校验机制或官方插件中发现了安全漏洞，**请勿在公开 Issue 或讨论区直接披露细节**。

请通过以下方式私密报告：

1. 前往本仓库的 **Security** 标签页 → **Advisories** → 点击 **Report a vulnerability**（GitHub Private Vulnerability Reporting）提交私密安全报告：
   `https://github.com/Gorden-86/DimensionalRadio/security/advisories/new`

提交时建议包含以下信息，便于快速复现与定位：
- 受影响的软件版本与 Windows 系统版本
- 漏洞类型与影响范围（如任意代码执行、路径穿越、校验绕过、凭据泄露等）
- 清晰的复现步骤或最小 PoC
- 如有修复建议也欢迎一并提供

### 响应周期
- **初步响应**：通常在收到报告后的 **72 小时内** 确认受理。
- **修复与披露**：确认漏洞后会尽快发布修复版本，并在补丁发布后与报告者协商公开致谢。

---

## Security Model & Scope · 安全边界说明

- **插件来源校验**：默认模式下，插件加载器仅加载在官方仓库 `plugins.json` 中登记且 MD5 完全一致的插件及依赖文件。
- **更新包完整性校验**：内置更新器下载安装程序后会自动核对 GitHub Release 的 SHA-256 校验值，校验不通过会立即删除临时文件并中止安装。
- **本地运行与隐私**：程序无自有后端账号体系；第三方登录凭据（如 B 站插件 Cookie）仅保存在本机。
- **不在漏洞范围内的情形**：
  - 用户主动开启「开发者模式（跳过插件来源校验）」后加载了未验证或恶意 DLL；
  - 从非官方渠道下载并运行了被篡改的第三方插件、样式包或安装包。
