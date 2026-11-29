# 第三方组件

本文供需要了解依赖来源和许可的用户与开发者查阅。

ClipFlow 自有代码和资源按 [MIT](LICENSE) 发布，版权归 OpticsValley 所有。第三方组件仍需遵守各自的许可要求。

| 组件                                               | 用途                                                   | 许可来源                                                                                     |
| ------------------------------------------------ | ---------------------------------------------------- | ---------------------------------------------------------------------------------------- |
| Microsoft.WindowsAppSDK 2.2.0 / WinUI 3          | 提供 Windows 原生窗口、UI 控件和生命周期管理                         | NuGet 包附带的 license.txt（微软软件许可条款）。源码许可和二进制分发条款可能不同，以包内声明为准。 |
| .NET 8 运行时                                       | C# 运行环境。项目使用 self-contained（独立打包）模式，运行时包含在输出目录中。 | 遵守 dotnet/runtime 的 LICENSE 及运行时自带的 ThirdPartyNotices。                             |
| Microsoft.Windows.SDK.BuildTools 10.0.28000.2270 | 用于编译构建、处理资源以及打包 MSIX 的工具                             | NuGet 包许可条款，它是构建工具，不能因为源码是 MIT 就把整个 Windows SDK 当作 MIT 代码来用                              |
| Windows 的 winsqlite3.dll                         | 提供 SQLite 本地数据存储                                     | 由 Windows 系统自带，我们没有把这个 DLL 复制到源码或发布包中；遵守 SQLite 官方公有领域（Public Domain）版权说明                |

本仓库 `licenses/` 保存 Windows App SDK 2.2.0、WinUI 2.2.1 与 .NET 8 的许可证和声明。构建会将这些文件和 ClipFlow 的 MIT 许可证复制到便携版和 MSIX 的 `Licenses/` 目录。实际 .NET 8 补丁版本以构建产物中的 `ClipFlow.runtimeconfig.json` 为准。升级依赖时应核对对应版本的许可文件。
