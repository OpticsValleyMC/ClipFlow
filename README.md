# ClipFlow

[![从 Microsoft Store 下载](https://get.microsoft.com/images/zh-cn%20dark.svg)](https://apps.microsoft.com/detail/9PL1LGM11WGM?hl=zh-cn&gl=CN&ocid=pdpshare)

[![Windows 10 / 11](https://img.shields.io/badge/Windows-10%20%2F%2011-0078D4)](#支持的系统)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)

ClipFlow 会在电脑上记录你复制过的纯文本、网页链接、图片，以及文件和文件夹的路径。

打开软件后，像平时一样复制即可。你可以收藏常用内容、放大查看图片。关闭窗口后，软件还会在后台记录。

**本仓库版本 1.3.2.0 · 作者 OpticsValley**

## 能做什么

- **筛选和排序**　在「最近记录」和「收藏夹」里，可以同时搜索、按类型筛选，并选择最新复制、最早复制或按内容 A–Z 排序。两个页面会分别记住排序方式
- **切换视图**　在记录数旁切换卡片、紧凑列表和缩略图网格。网格列数会随窗口宽度调整
- **收藏常用内容**　点一下星标，下次去「收藏夹」就能找到。置顶只影响收藏夹里的顺序
- **快速查找和再复制**：搜文字、文件名或网址。点记录上的复制按钮，或者用默认快捷键 `Alt+V` 选择要粘贴的记录。历史记录会保存原应用提供的纯文本
- **打开网页链接**：点开单独复制的 `http://` 或 `https://` 地址，选择「在浏览器中打开」
- **看完整文字和原图片**　文字预览会跳过开头的空行和缩进。展开后可以连续滚动到文末，复制时保留原文格式。图片在固定比例的窗口内等比居中，双击可恢复适应窗口。也可点「在独立窗口打开」，窗口按图片像素尺寸打开，最大尺寸以屏幕工作区为准
- **随时暂停**：不想记录时，在主窗口、设置或托盘菜单里暂停，之后再继续
- **选择喜欢的外观**：浅色、深色，或跟随系统，切换后立即生效
- **调整背景效果**：云母支持轻柔、标准、明显三档，也可以关掉材质，使用纯色背景
- **开机自动运行**：Microsoft Store 版和便携版都可在设置页或托盘菜单里开启，登录 Windows 后在后台运行
- **切换显示语言**：跟随系统，或选择简体中文、繁體中文、English，选择后立即切换

## 支持的系统

Windows 10（2004 及以上版本）和 Windows 11

Windows 11 支持云母背景，Windows 10 使用与主题一致的普通背景

## 下载和打开

ClipFlow 已上架 Microsoft Store：[点击下载「ClipFlow - 剪贴板工具」](https://apps.microsoft.com/detail/9PL1LGM11WGM?hl=zh-cn&gl=CN&ocid=pdpshare)

也可以打开 Microsoft Store，搜索「ClipFlow - 剪贴板工具」下载

软件运行后才开始记录复制的内容。启动前和暂停期间复制的内容，之后不会自动补存。


## 关掉窗口后，还会记录吗？

会

点击窗口右上角的关闭按钮后，ClipFlow 会留在系统托盘（任务栏右侧的图标区域），并在后台继续运行。

- 点击托盘里的 ClipFlow 图标，可以重新打开窗口。鼠标停在图标上可查看版本和记录状态
- 右键托盘图标，点「设置」可直接打开设置页
- 右键图标，可以打开软件、暂停或继续记录，也能设置开机自启动；菜单使用亚克力背景，不支持时自动使用纯色
- 想彻底关闭软件，右键图标，选择**退出**

如果系统托盘不可用，关闭窗口会直接退出

开机自启动默认关闭，也可以在任务管理器的「启动应用」中调整。便携版的启动项指向当前可执行文件，移动便携版后可以在设置中重新开启自启动

## 内容存在哪里？

**只存在你的电脑上，不上传，也不做云端同步。** 保存过的图片会保留自己的副本

默认保留最近 **500 条**普通记录，你可以在设置里调整数量。超过上限后，最旧的普通记录会被删除，收藏和置顶的记录会额外保留。

复制密码、验证码等不想留存的内容前，建议先暂停记录。详细说明见 [隐私政策](PRIVACY.md)。

## 反馈和联系作者

遇到问题或有想法，欢迎在本仓库的 **Issues** 里留言。说明你的 Windows 版本、ClipFlow 版本，以及怎样操作会出现问题

作者：OpticsValley

- 邮箱：[opticsvalley@qq.com](mailto:opticsvalley@qq.com)

## 想参与贡献/开发？

普通用户可以先看本页和 [隐私政策](PRIVACY.md)，了解软件怎么用、数据保存在哪里。以下资料供开发者、测试人员和发布维护者查阅：

- [贡献与测试指南](CONTRIBUTING.md)介绍开发约定、测试命令和测试对桌面的影响。
- [核心测试说明](ClipFlow/ClipFlow.Tests/README.md)介绍测试环境与运行方式。
- [商店发布指南](docs/STORE-RELEASE.md)介绍打包、上传和发布检查。
- [1.3.2.0 验收记录](docs/VALIDATION.md)列出本次检查和结果。旧版本的功能与修复记录见[开发归档](docs/archive/README.md)。
- [第三方组件说明](THIRD_PARTY_NOTICES.md)列出依赖及许可来源，[AGENTS.md](AGENTS.md)记录仓库开发约定。


项目使用 C#、WinUI 3 和 Windows App SDK 2.2.0。开发需要 Windows、.NET 8 或更新版本；用 Visual Studio 时，安装 Windows 应用开发相关工具。

下载源码后，在项目文件夹中打开 PowerShell，执行：

```powershell
.\scripts\Build.ps1 -Run
```

第一次构建需要联网下载依赖。运行基础测试：

```powershell
.\scripts\Test.ps1
```

提交修改前请先阅读 [贡献指南](CONTRIBUTING.md)，商店打包说明放在 [发布指南](docs/STORE-RELEASE.md)，这些文档面向参与开发和发布的人员。

## 开源许可

ClipFlow 使用 [MIT 许可证](LICENSE)。欢迎使用、修改和分享，记得保留原有版权及许可声明。第三方组件的许可见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)
