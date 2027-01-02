# 第三方组件

本文供需要了解依赖来源和许可的用户与开发者查阅。

ClipFlow 自有代码和资源按 [MIT](LICENSE) 发布，版权归 OpticsValley 所有。第三方组件仍需遵守各自的许可要求。

| 组件                                               | 用途                                                   | 许可来源                                                                                     |
| ------------------------------------------------ | ---------------------------------------------------- | ---------------------------------------------------------------------------------------- |
| Microsoft.Graphics.Win2D 1.3.2 | 设置页顶部的实时高斯模糊与首次引导对勾路径 | MIT 许可，见随包分发的 Win2D-LICENSE.txt |
| Microsoft.WindowsAppSDK 2.2.0 / WinUI 3          | 提供 Windows 原生窗口、UI 控件和生命周期管理                         | NuGet 包附带的 license.txt（微软软件许可条款）。源码许可和二进制分发条款可能不同，以包内声明为准。 |
| .NET 8 运行时                                       | C# 运行环境。项目使用 self-contained（独立打包）模式，运行时包含在输出目录中。 | 遵守 dotnet/runtime 的 LICENSE 及运行时自带的 ThirdPartyNotices。                             |
| Microsoft.Windows.SDK.BuildTools 10.0.28000.2270 | 用于编译构建、处理资源以及打包 MSIX 的工具                             | NuGet 包许可条款，它是构建工具，不能因为源码是 MIT 就把整个 Windows SDK 当作 MIT 代码来用                              |
| Windows 的 winsqlite3.dll                         | 提供 SQLite 本地数据存储                                     | 由 Windows 系统自带，我们没有把这个 DLL 复制到源码或发布包中；遵守 SQLite 官方公有领域（Public Domain）版权说明                |

## 随应用分发的许可文件

源码中的 `licenses/` 文件会原样复制到便携版和 MSIX 的 `Licenses/`。该目录还包含本文及 ClipFlow 的 `ClipFlow-MIT.txt`。以下列出直接依赖和随包分发的传递依赖。

| 组件 | 许可和声明 |
| --- | --- |
| Microsoft.WindowsAppSDK 2.2.0 | WindowsAppSDK-LICENSE.txt、WindowsAppSDK-NOTICE.txt |
| Microsoft.WindowsAppSDK.WinUI 2.2.1 | WinUI-LICENSE.txt、WinUI-NOTICE.txt |
| Microsoft.Graphics.Win2D 1.3.2 | Win2D-LICENSE.txt |
| Microsoft.Web.WebView2 1.0.3719.77 | WebView2-LICENSE.txt、WebView2-NOTICE.txt |
| Microsoft.WindowsAppSDK.ML 2.1.70 | WindowsAppSDK-ML-LICENSE.txt、Windows-ML-THIRD-PARTY-NOTICES.txt |
| Microsoft.Windows.AI.MachineLearning 2.1.70 | Windows-AI-MachineLearning-LICENSE.txt、Windows-ML-THIRD-PARTY-NOTICES.txt |
| System.Numerics.Tensors 9.0.0 | dotnet-LICENSE.txt、Tensors-THIRD-PARTY-NOTICES.txt |
| .NET 8 运行时 | dotnet-LICENSE.txt、dotnet-THIRD-PARTY-NOTICES.txt |

两项 ML 依赖的第三方声明内容相同。Tensors 与 .NET 运行时的许可文本相同，第三方声明分别保留。实际 .NET 8 补丁版本以 `ClipFlow.runtimeconfig.json` 为准。升级依赖时请核对对应版本的许可文件。
