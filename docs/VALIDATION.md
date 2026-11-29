# ClipFlow 1.3.0.0 验收

本页记录 2026-11-28 在 Windows 11 x64 build 26300 上进行的发布前检查。旧版本的测试记录见[开发归档](archive/README.md)。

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
| 核心行为、脚本退出码和清理 | 77 项核心检查通过，测试脚本检查通过 |
| 后台控件 | 6 项通过 |
| 完整桌面集成与重启 | 标准和兼容分支均通过。每个分支覆盖 19 组主流程、独立进程重启、真实鼠标缩放拖动和 14 项托盘检查 |
| 浮窗、分页和真实快捷键 | 12 项分页与缓存检查、26 项快捷键及交互检查通过 |
| 专项标题栏、主题和托盘 | Mica 及兼容标题栏检查通过，真实托盘操作通过 |
| MSIX 自启动 | 5 项系统启动任务检查和 3 项后台启动检查通过，独立验收包已移除。托盘自启动通过实际命令验证，菜单鼠标操作由托盘专项覆盖 |
| Debug 和 Release x64 | 构建通过，版本均为 `1.3.0.0`。本次便携 Release 使用离线构建，关闭 ReadyToRun |
| 正式版冒烟 | 7 项通过，覆盖启动、隐藏、单实例恢复与退出 |
| 发布源码、品牌资源和商店包结构 | 源码检查、9 项品牌检查与 32 项 MSIX 结构检查通过。商店包包含 x64 MSIX 和符号包 |

测试输出保存在本地 `artifacts/final-1.3.0.0/`，各测试脚本还会写入各自的报告目录。交互测试复跑前补上了系统剪贴板暂时占用的重试，并将原生图片拖动和托盘验收放进独立进程。链接检查覆盖采集、去重、回贴和弹窗按钮，实际启动外部浏览器未纳入本次自动验收。

Windows 10 降级测试在 Windows 11 上强制触发兼容外观。Windows 10 实机安装、WACK 和 Partner Center 认证需在相应环境验收。
