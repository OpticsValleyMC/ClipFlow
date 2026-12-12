# 参与 ClipFlow 的贡献

本文供贡献者和维护者查阅，介绍提交、构建和测试项目的方式。

欢迎参与 ClipFlow。作者 OpticsValley 
目前仅我一人独自维护这个项目。

提交贡献即表示你同意按项目的 [MIT 许可证](LICENSE)发布，并确认自己有权提供这些代码和资源。

## 提交流程

1. **先查看已有 Issue。** 新功能、架构调整或大范围界面修改，请先提交 Issue，说明需求、方案和可能的影响，与维护者确认方向。小范围错误修复可以直接提交 PR，请附上复现说明。
2. **Fork 仓库并创建分支。** 从默认分支创建独立分支。每个 PR 聚焦一个问题，避免混入无关的格式化、依赖升级或图标重设计。
3. **遵循项目约定。** 遵守 C# / WinUI 3 和 MVVM 分层，沿用原生 Fluent 控件和主题资源，保证键盘可访问性。耗时 I/O 不应阻塞 UI。保持本地保存原则，不增加未经讨论的网络功能、遥测或权限。
4. **在 Windows 上构建和验证。** 日常运行 `./scripts/Test.ps1`。如果修改涉及剪贴板、图片、托盘、主题或视图，在空闲或独立的 Windows 桌面运行 `./scripts/Test.ps1 -Integration -AllowDesktopInteraction`，并按下表选择对应的交互验收。
5. **提交 PR。** 说明问题、修改后的行为、测试环境与结果、界面截图和已知限制，并关联 Issue。数据库变更必须提供版本化迁移，并验证旧数据、收藏和设置得到保留。

## 开发与测试

| 测试范围 | 命令 | 桌面影响 |
| --- | --- | --- |
| 核心行为和测试脚本 | `./scripts/Test.ps1` | 无应用窗口、系统输入或剪贴板操作，可在日常工作和 CI 中运行。 |
| 预览、复制反馈与快捷键提示 | `./scripts/Test-PreviewControls.ps1` | 后台检查图片和链接预览、录制按钮、复制后的排序，以及快捷键冲突提示。无需桌面交互。 |
| 完整 WinUI 集成与重启 | `./scripts/Test.ps1 -Integration -AllowDesktopInteraction`，降级分支加 `-LegacyChrome` | 打开测试窗口，使用系统剪贴板和桌面输入，包含新进程重启与托盘检查。 |
| 分页、搜索和窗口复用 | `./scripts/Test-QuickFeatures.ps1 -PagingOnly -AllowDesktopInteraction` | 短暂显示窗口和切换焦点，滚动由控件执行。 |
| 标题栏、云母和 Windows 10 回退 | `./scripts/Test-TitleBar.ps1 -AllowDesktopInteraction`，需要强制回退时加 `-LegacyChrome` | 显示、切换和调整测试窗口，控件和窗口消息由测试定向调用。 |
| 真实快捷键、指针和自动粘贴 | `./scripts/Test-QuickFeatures.ps1 -AllowDesktopInteraction` | 使用当前桌面的键盘、鼠标和系统剪贴板。 |
| 真实托盘菜单 | `./scripts/Test-Tray.ps1 -AllowDesktopInteraction` | 使用当前桌面的键盘、鼠标和系统剪贴板。 |
| MSIX 启动和自启动任务 | `./scripts/Test-PackagedStartup.ps1 -AllowDesktopInteraction` | 需要 Windows 开发人员模式和 MSBuild。临时注册独立验收包，通过设置页和托盘命令操作该包的 StartupTask，并验证后台剪贴板采集。 |
| 正式版启动、恢复、退出 | `./scripts/Smoke-Release.ps1 -AllowDesktopInteraction` | 启动真实 Release 应用并使用当前用户的应用数据。建议在独立测试用户下运行。 |
| 发布源码、图标与包结构 | `./scripts/Test-ReleaseReadiness.ps1`、`./scripts/Test-BrandAssets.ps1 -Executable '<Release exe>'`、`./scripts/Test-StorePackage.ps1 -UploadPath '<msixupload>'` | 检查源码、发布产物和包结构，无需桌面交互。商店包由 `Build-Store.ps1` 生成并自动验证。 |

涉及系统剪贴板的测试会在启动前检查它是否可用且为空。如果明确允许替换已有内容，可以加 `-AllowClipboardOverwrite`。测试结束时系统剪贴板可能留下合成数据。桌面截图单独使用 `-CaptureDesktopScreenshots` 开启，适用于需要核对原生窗口合成效果的验收。

环境要求和构建步骤见 [README](README.md)。测试项目的名称是 `ClipFlow.Tests`：它是使用 `dotnet run` 运行的可执行验收程序，并非 `dotnet test` 测试适配器。核心存储使用 Windows 的 `winsqlite3.dll`，不支持在 Linux 或 macOS 上运行；UI 集成测试需要交互式 Windows 桌面。

脚本通过 `$PSScriptRoot` 定位仓库，测试路径由 `Path.Combine` 和运行目录生成，并使用 GUID 隔离。请勿提交开发机绝对路径、用户数据库、剪贴板截图、`bin` / `obj`、签名证书、访问令牌或个人 Store 关联文件。

## 报告问题

提问或报告 Bug 时，请提供：

- Windows 版本和 ClipFlow 版本
- 复现步骤
- 预期结果和实际结果

截图或发送日志前，请记得打码，避免泄露密码、聊天记录等隐私信息。

如果发现严重安全漏洞，请不要在 Issue 中公开细节。可以先提交一条简单说明“发现了安全问题”的 Issue，再通过私信或邮件联系作者。
