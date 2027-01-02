<div align="center">

<img src="ClipFlow/ClipFlow/Assets/ClipFlow.256.png" width="104" height="104" alt="ClipFlow 标志">

# ClipFlow

**原生、轻量、完全本地化的 Windows 剪贴板历史工具**

<p align="center">
  <a href="https://apps.microsoft.com/detail/9PL1LGM11WGM?hl=zh-cn&gl=CN&ocid=pdpshare">
    <img src="https://get.microsoft.com/images/zh-cn%20dark.svg" height="44" alt="从 Microsoft Store 下载">
  </a>
</p>

[![当前版本](https://img.shields.io/badge/%E7%89%88%E6%9C%AC-27.0.0.0-2f80ed)](https://github.com/OpticsValleyMC/ClipFlow/releases)
[![平台](https://img.shields.io/badge/%E5%B9%B3%E5%8F%B0-Windows%2010%20%2F%2011%20(x64)-0078D4)](#-系统要求)
[![技术栈](https://img.shields.io/badge/WinUI%203-%20.NET%208%20%C2%B7%20SQLite-512BD4)](#-技术栈与致谢)
[![零联网](https://img.shields.io/badge/%E9%9A%90%E7%A7%81-%E7%BA%AF%E6%9C%AC%E5%9C%B0%20%C2%B7%20%E9%9B%B6%E8%81%94%E7%BD%91-2ea44f)](#-隐私与本地存储)
[![许可证](https://img.shields.io/badge/%E8%AE%B8%E5%8F%AF%E8%AF%81-MIT-blue)](LICENSE)

[特性](#-特性) · [下载与安装](#-下载与安装) · [隐私与本地存储](#-隐私与本地存储) · [快捷键](#-快捷键) · [从源码构建](#-从源码构建) · [文档](#-文档) · [反馈与联系](#-反馈与联系)

</div>

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/recent-Dark.png">
  <img src="docs/screenshots/recent-Light.png" alt="ClipFlow 主窗口，支持按类型筛选、排序、切换卡片/紧凑/网格视图并快速搜索与复制历史记录">
</picture>

<br>

ClipFlow 基于 C#、WinUI 3 与 Windows 原生 SQLite（`winsqlite3.dll`）构建，自动记录你复制过的纯文本、网页链接、图片以及文件/文件夹路径。它专注本地速度与隐私：数据始终留在你的电脑上，无账号、无云同步、无遥测，关闭窗口后在系统托盘静默运行。

## ✨ 特性

<table>
<tr>
<td width="50%" valign="top">
  <img src="docs/screenshots/long-text-detail.png" alt="长文本详情预览窗口，支持连续滚动到文末并保留原文格式"><br>
  <b>全文与搜索</b>：实时搜索文字、文件名或网址，高亮所有匹配片段；文字预览自动跳过开头空行与缩进，展开后可流畅滚动浏览超大文本并保留原文复制。
</td>
<td width="50%" valign="top">
  <img src="docs/screenshots/image-detail-fit.png" alt="图片详情预览窗口，支持等比居中、缩放平移与独立窗口查看"><br>
  <b>图片浏览与独立窗口</b>：保存图片本地副本与缩略图，支持等比居中、缩放、鼠标平移及双击复位，也可按实际像素尺寸在独立窗口中打开原图。
</td>
</tr>
<tr>
<td width="50%" valign="top">
  <img src="docs/screenshots/settings.png" alt="设置页支持外观主题、云母材质档位、快捷键、记录上限与三语切换"><br>
  <b>原生 Fluent 设计</b>：浅色、深色或跟随系统主题即时切换；Windows 11 支持轻柔、标准、明显三档云母材质与纯色模式，设置页采用渐进模糊顶栏并自动适配高对比度。
</td>
<td width="50%" valign="top">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/mica-native-Dark.png">
    <img src="docs/screenshots/mica-native-Light.png" alt="原生 Mica Alt 背景与明暗主题层次">
  </picture><br>
  <b>多视图与灵活排序</b>：在「最近记录」和「收藏夹」中自由切换卡片、紧凑列表与缩略图网格，支持按类型筛选及最新复制、最早复制、内容 A–Z 独立记忆排序。
</td>
</tr>
</table>

<table>
<tr>
<td width="50%" valign="top">
  <b>快捷浮窗与自动粘贴</b><br>
  按 <kbd>Alt</kbd>+<kbd>V</kbd>（可自定义）在任意应用上方呼出快捷历史浮窗，支持独立搜索、收藏筛选、分页滚动，选择条目后自动还原焦点并粘贴。
</td>
<td width="50%" valign="top">
  <b>收藏、置顶与链接直达</b><br>
  一键收藏常用片段并在收藏夹内自由置顶；单独复制的 <code>http://</code> 或 <code>https://</code> 网址可直接预览完整地址并按需在浏览器中打开。
</td>
</tr>
<tr>
<td width="50%" valign="top">
  <b>系统托盘与后台记录</b><br>
  关闭主窗口后自动驻留系统托盘继续记录，支持右键 Fluent 菜单快速打开、暂停/继续记录、跳转设置、切换开机自启动或彻底退出。
</td>
<td width="50%" valign="top">
  <b>高性能本地引擎（SQLite v6）</b><br>
  基于 Windows 原生 <code>winsqlite3.dll</code>（WAL + <code>synchronous=FULL</code> + <code>secure_delete=ON</code>），满额写入、大列表加载与搜索均经过深度优化，支持三语（简体中文 / 繁體中文 / English）即时切换。
</td>
</tr>
</table>

## 📦 下载与安装

| 渠道 | 说明 | 获取方式 |
| --- | --- | --- |
| **Microsoft Store（推荐）** | 自动更新、原生 Windows `StartupTask` 开机自启动管理 | [前往 Microsoft Store 下载「ClipFlow - 剪贴板工具」](https://apps.microsoft.com/detail/9PL1LGM11WGM?hl=zh-cn&gl=CN&ocid=pdpshare) |
| **便携版（GitHub Releases）** | 自包含运行环境，解压即用，支持便携版开机自启动 | [前往 GitHub Releases 下载最新 ZIP](https://github.com/OpticsValleyMC/ClipFlow/releases) |

> [!NOTE]
> 软件运行后才开始记录复制内容；启动前和暂停期间复制的内容不会事后补存。新用户首次启动时会通过 4 步引导协助完成开机启动与快捷键配置（可随时跳过）。

## 🔒 隐私与本地存储

- **纯本地、零联网**：所有剪贴板历史、图片副本与偏好设置均仅保存在你的电脑本地，不上传、不做云端同步、不包含遥测或广告追踪。
- **保留上限与安全擦除**：默认保留最近 **500 条**普通记录（可在设置中按 10–10,000 调整），超出上限后自动淘汰最旧普通记录并触发 SQLite `secure_delete` 擦除；收藏与置顶记录额外保留。
- **随时暂停**：复制密码、验证码等敏感内容前，可在主窗口右上角、设置页或托盘菜单一键暂停记录。
- 详细说明请参阅 [隐私政策](PRIVACY.md)。

## 💻 系统要求

- **操作系统**：Windows 10（2004 / 内部版本 `10.0.19041.0` 及以上）或 Windows 11（x64）
- **视觉材质**：Windows 11 支持可调 Mica Alt 云母背景；Windows 10 自动使用与主题一致的纯色背景与主题化窗口按钮

## 🔑 快捷键与托盘操作

| 操作 | 方式 |
| --- | --- |
| 打开 / 关闭快捷剪贴板浮窗（全局） | 默认 <kbd>Alt</kbd>+<kbd>V</kbd>（可在设置中自定义，不拦截系统 <kbd>Ctrl</kbd>+<kbd>V</kbd>） |
| 在浮窗中选择并自动粘贴 | <kbd>↑</kbd> / <kbd>↓</kbd> 移动选中项，<kbd>Enter</kbd> 粘贴到原窗口光标处 |
| 关闭浮窗 | <kbd>Esc</kbd> 或切换至其他窗口 |
| 后台运行与恢复窗口 | 关闭主窗口后最小化至系统托盘；单击托盘图标恢复窗口，右键打开 Fluent 菜单或彻底退出 |

> [!TIP]
> 开机自启动默认关闭，可在应用设置、托盘菜单或任务管理器「启动应用」中随时开关。移动便携版目录后，只需在设置中重新开启一次开机自启动即可更新路径。

## 🔧 从源码构建

开发环境需要 **Windows 10 / 11** 与 **.NET 8 SDK 或更新版本**（打包 MSIX 商店包另需安装 Visual Studio WinUI / 单项目 MSIX 与 C++ 构建工具）。

```powershell
# 构建并运行 Debug x64（首次构建需联网还原依赖）
.\scripts\Build.ps1 -Run

# 运行核心自动化测试与脚本自检
.\scripts\Test.ps1

# 运行无窗口 WinUI 控件与生命周期回归
.\scripts\Test-PreviewControls.ps1

# 运行发布源码与多语言资源一致性检查
.\scripts\Test-ReleaseReadiness.ps1
```

## 📚 文档

| 文档 | 说明 |
| --- | --- |
| [隐私政策](PRIVACY.md) | 本地存储位置、保留策略、权限说明与隐私承诺 |
| [贡献与测试指南](CONTRIBUTING.md) | 开发规范、各类测试脚本说明及对桌面的影响 |
| [核心测试说明](ClipFlow/ClipFlow.Tests/README.md) | 核心存储与逻辑验收测试环境及运行方式 |
| [商店发布指南](docs/STORE-RELEASE.md) | MSIX 商店包构建、签名、验包与 GitHub 便携版发布流程 |
| [27.0.0.0 验收记录](docs/VALIDATION.md) | 当前版本核心、无窗口控件与桌面交互的完整验收记录 |
| [开发归档](docs/archive/README.md) | 历史版本的功能演进与问题修复记录 |
| [第三方组件说明](THIRD_PARTY_NOTICES.md) | 所使用开源组件清单与完整许可声明 |
| [仓库协作约定](AGENTS.md) | 项目架构不变量、编码风格与工程防退化准则 |

## 💬 反馈与联系

遇到问题或有功能建议，欢迎在 [GitHub Issues](https://github.com/OpticsValleyMC/ClipFlow/issues) 提交反馈，并附上你的 Windows 版本、ClipFlow 版本（可在「设置 → 关于」一键复制）以及复现步骤。

- 作者：**OpticsValley**
- 邮箱：[opticsvalley@qq.com](mailto:opticsvalley@qq.com)

## 🙏 技术栈与致谢

| 组件 | 用途 |
| --- | --- |
| [WinUI 3 & Windows App SDK](https://github.com/microsoft/WindowsAppSDK)（2.2.0） | 原生 Fluent 界面、Mica 材质与窗口生命周期 |
| [.NET 8](https://github.com/dotnet/runtime) | 应用运行时与核心逻辑 |
| Windows 原生 `winsqlite3.dll` | 零第三方依赖的本地 SQLite WAL 存储与全文检索 |
| [Win2D](https://github.com/microsoft/Win2D) | 设置页渐进模糊视觉效果 |

完整依赖清单及许可文本见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)。

## 📄 开源许可

ClipFlow 基于 [MIT 许可证](LICENSE)开源。欢迎使用、修改与分发，请保留原有版权与许可声明。

<div align="center">
<br>
<sub>ClipFlow 27.0.0.0 · 原生 Windows 剪贴板历史工具 · © 2027 OpticsValley</sub>
</div>
