# ClipFlow 27.0.0.0 验收

2027-01-02 在 Windows 11 x64 build 26300 上记录 27.0.0.0 版本的验收状态（含 SQLite schema v6 变更与最终发布门禁复审修复后的复核项）。本机使用 .NET SDK 11.0.100，应用自包含 .NET 8。GitHub Actions 使用 .NET 10，远程运行结果单独确认。上次发布的完整记录可用 `git show 4bacfb7:docs/VALIDATION.md` 查看。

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
| 核心测试与脚本 | x64 与 x86 核心检查均 **179 项通过**（含 v1–v5 升级与迁移后写入、同目录双实例图片写入与清理并发保护、WAL 未提交帧溢出崩溃回滚、覆盖索引、确定性扫描中途取消、确定性批量淘汰校验、快捷粘贴延迟回写会话回归、空串/空白截断/孤立代理项与锁下未来版本拒绝）；`Test-Harness.ps1`（含报告最低 `PASS` 项数校验）与 `Test-ReleaseReadiness.ps1`（**34 项通过**，含三语 `.resx` 257 键全量一致性校验）均通过 |
| 后台控件 | 在无低完整性标签限制的 Medium-IL 目录中完整执行 `Test-PreviewControls.ps1` 全部通过：`preview-controls` **39 项**（含 `ServiceScenario`、确定性在途搜索合并、确定性 H1/H2 后台内容排序竞态、H3 局部读失败视图一致性、快捷历史延迟粘贴状态保护、设置触发器审计与长前缀排序，最低 `PASS` 门禁 39）、无托盘关闭与生命周期 **23 项**（最低 `PASS` 门禁 23） |
| 桌面交互与集成 | 经用户授权在无低完整性标签限制的 Medium-IL 构建上依次全部通过：`Test-TitleBar.ps1` 常规（5 项）与 `-LegacyChrome`（5 + 5 项）、`Test-Tray.ps1`（16 + 4 项）、`Test-QuickFeatures.ps1`（28 + 12 项）、`Test.ps1 -Integration` 常规与 `-LegacyChrome`（各含集成 19 + 重启 1 + 鼠标缩放平移 1 + 托盘 16 项）、`Test-PackagedStartup.ps1`（原生启动 6 + 静默后台启动 3 项） |
| Release x64 | 构建通过，0 警告、0 错误；程序集未包含 Debug 验收场景（Release 500 档基准与 100 文件 `cleanup-live-images` 逐字节校验通过） |
| 便携版和 MSIX | 商店包生成、版本/图标/许可校验与 MakeAppx 解包校验需基于最终构建重新确认 |
| 待独立验收 | 使用独立用户配置的正式版冒烟（`Smoke-Release.ps1`，本机已有真实历史库未覆盖执行）、最终商店包验包、干净系统安装升级、Windows 10 实机、WACK 与 Partner Center 认证需在最终提交前确认 |

发布脚本从 `ClipFlow/Directory.Build.props` 读取当前版本。可另传 `-ExpectedVersion` 固定本次发布目标。生成的报告、测试数据和构建产物只保留在本地。
