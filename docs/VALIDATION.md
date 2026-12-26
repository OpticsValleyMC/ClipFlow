# ClipFlow 1.3.2.0 验收

2026-12-26 在 Windows 11 x64 build 26300 上执行非交互及桌面交互验收。本机使用 .NET SDK 11.0.100，应用自包含 .NET 8。GitHub Actions 使用 .NET 10，远程运行结果单独确认。上次发布的完整记录可用 `git show 4bacfb7:docs/VALIDATION.md` 查看。

## 运行方法

| 范围 | 命令 |
| --- | --- |
| 核心行为和测试脚本 | `./scripts/Test.ps1` |
| 图片和链接预览、录制图标、复制反馈、快捷键提示 | `./scripts/Test-PreviewControls.ps1` |
| 窗口、剪贴板、重启和托盘 | `./scripts/Test.ps1 -Integration -AllowDesktopInteraction` |
| 同一套流程的兼容外观分支 | `./scripts/Test.ps1 -Integration -LegacyChrome -AllowDesktopInteraction` |
| 浮窗分页及真实快捷键、自动粘贴 | `./scripts/Test-QuickFeatures.ps1 -AllowDesktopInteraction`，只测分页时加 `-PagingOnly` |
| 标题栏、主题和托盘专项 | `./scripts/Test-TitleBar.ps1 -AllowDesktopInteraction`、`./scripts/Test-Tray.ps1 -AllowDesktopInteraction` |
| MSIX 启动和正式版冒烟 | `./scripts/Test-PackagedStartup.ps1 -AllowDesktopInteraction`、`./scripts/Smoke-Release.ps1 -AllowDesktopInteraction -Executable '<Release exe>'` |
| 发布源码、图标与商店包 | `./scripts/Test-ReleaseReadiness.ps1`、`./scripts/Test-BrandAssets.ps1 -Executable '<Release exe>'`、`./scripts/Build-Store.ps1` |

桌面测试依次运行。重启验收复用主流程数据，图片鼠标输入和托盘验收使用各自的测试进程与数据目录。涉及系统剪贴板时，确认可以替换已有内容后再传 `-AllowClipboardOverwrite`。正式版冒烟使用运行者的应用数据目录。完整环境要求见[贡献与测试指南](../CONTRIBUTING.md)。

## 本次结果

| 范围 | 结果 |
| --- | --- |
| 核心测试与脚本 | x86、x64 各 143 项核心检查通过，脚本退出码、版本校验和清理检查通过 |
| 后台控件 | 预览与服务 33 项、无托盘关闭与生命周期 19 项通过 |
| 桌面交互与集成 | 托盘专项、标题栏（含 `-LegacyChrome`）、快捷历史与自动粘贴、打包自启动、完整集成/重启/鼠标缩放与 Release 冒烟均通过 |
| Release x64 | 构建通过，0 警告、0 错误。程序集未包含 Debug 验收场景 |
| 便携版和 MSIX | 版本、图标、许可文件及自包含运行时检查通过。商店上传包包含一个 x64 MSIX 和一个符号包，已用 MakeAppx 解包校验 |
| 待独立验收 | 干净系统安装升级、Windows 10 实机、WACK 与 Partner Center 认证需在目标提交环境确认 |

发布脚本从 `ClipFlow/Directory.Build.props` 读取当前版本。可另传 `-ExpectedVersion` 固定本次发布目标。生成的报告、测试数据和构建产物只保留在本地。
