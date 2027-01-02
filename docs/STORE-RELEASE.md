# Microsoft Store 与 GitHub 发布

本文供发布维护者查阅，介绍商店包身份、构建命令和提交前的检查。

维护者为 OpticsValley，本文对应应用版本 27.0.0.0。正式包面向 Windows 10 / 11 x64，最低版本为 10.0.19041.0。

## 身份与清单

源 `Package.appxmanifest` 用于本地开发，Publisher 为 `CN=OpticsValley`。`Build-Store.ps1` 从 `scripts/StoreIdentity.json` 读取商店身份，在独立产物目录生成商店清单。将 Partner Center 保留产品的 `Name`、`Publisher`、`DisplayName` 和 `PublisherDisplayName` 四个字段填入该本地配置。商店包的字段以生成后的清单和包验证结果为准。

| 字段 | 值 |
| --- | --- |
| Package/Identity/Name | `OpticsValley.ClipFlow-`（末尾横线属于身份，不可删除） |
| Package/Identity/Publisher | `StoreIdentity.json` 中的 `Publisher` |
| Package/Properties/PublisherDisplayName | `OpticsValley` |
| DisplayName | `ClipFlow - 剪贴板工具`（与 Partner Center 保留名称一致） |
| Version | `27.0.0.0` |
| TargetDeviceFamily | `Windows.Desktop` |
| MinVersion | `10.0.19041.0` |
| MaxVersionTested | `10.0.22621.0`（与目标框架一致，打包工具生成值） |
| 语言 | `zh-CN`, `zh-TW`, `en-US` |

Logo 引用 `Assets` 中的逻辑资源名，资源系统按比例和目标尺寸选择 PNG。应用面向 Windows 桌面。

商店身份集中配置在 `scripts/StoreIdentity.json`。打包脚本将商店保留名称写入独立商店清单的 `Package/Properties/DisplayName` 和 `uap:VisualElements/@DisplayName`，两者均为 `ClipFlow - 剪贴板工具`。本地开发清单和应用窗口名称仍为 ClipFlow。商店产品保留名称与包 Identity Name 是两个不同字段，不能相互替代。[微软说明](https://learn.microsoft.com/en-us/windows/msix/desktop/desktop-to-uwp-manual-conversion)

如果 Partner Center 报“清单使用了你未保留的显示名称：ClipFlow”，请删除上传页面里的失败文件，用当前脚本重新生成的 `.msixupload` 上传；Retry 不会修改旧包。包被拒绝时出现的“至少上传一个程序包”“设备系列不支持”等提示可能随有效包上传消失。当前包仅支持 Desktop，页面不要勾选 Mobile 或 Xbox。实际上传结果仍以 Partner Center 验证为准。

## 权限与审核说明

商店包仅声明 `runFullTrust`。应用以普通桌面用户权限运行，使用 Windows 剪贴板、本地存储和系统托盘。`windows.startupTask` 默认关闭，用户可在应用设置、托盘菜单或任务管理器管理。关闭窗口后由同一个桌面进程继续记录。便携版的开机启动使用 Windows 当前用户的启动项。

可填写到 Partner Center 的权限审核说明：

> ClipFlow 是 Windows 桌面剪贴板管理器，runFullTrust 用于普通用户权限下的剪贴板访问、本地保存及托盘交互。用户可主动启用 Windows StartupTask 开机启动，也可随时暂停、禁用或退出。应用不请求管理员权限，不安装服务或驱动，不上传数据，无云同步或遥测。

English: ClipFlow uses runFullTrust for standard-user desktop clipboard access, local storage and tray controls. Users may opt into Windows StartupTask sign-in launch and can pause, disable startup or exit. No administrator privileges, services, drivers, data uploads, cloud sync or telemetry are used.

## 构建上传包

先按[测试指南](../CONTRIBUTING.md)运行核心检查、后台控件检查和桌面验收。再在安装 WinUI、单项目 MSIX 和 C++ 构建工具的 Visual Studio 环境中执行以下命令。

```powershell
./scripts/Test-ReleaseReadiness.ps1
./scripts/Build-Store.ps1
# 可单独复核已生成的包：
./scripts/Test-StorePackage.ps1 -UploadPath '<实际生成的 msixupload 路径>'
```

脚本自动定位 VS MSBuild.exe（也可传 `-MSBuildPath`），以 Release、自包含 .NET/Windows App SDK、x64、`StoreUpload`、`AppxBundle=Never`、不本地签名生成 `.msixupload`。上传 ZIP 中包含 `.msix` 和符号包；不能将便携目录或单个 exe 重命名成上传包。关闭本地签名符合 Store 构建流程，商店负责正式签名；侧载另需匹配 Publisher 且受信任的证书，不提交私钥。

每次构建使用新的 `artifacts/store-*` 目录，避免误用旧包。脚本会核对真实包的身份、版本、入口、运行时、图标、权限及 MakeAppx 解包验证，并输出 SHA-256 与验收报告。结构检查不等于商店认证通过。

本地构建 MSIX 默认关闭签名。需要签名后侧载时，在构建机器的证书存储中准备带私钥且与包清单 `Publisher` 匹配的证书，并给 MSBuild 传入 `/p:AppxPackageSigningEnabled=true` 和 `/p:PackageCertificateThumbprint=<本机证书指纹>`。

## 提交前需在账号中完成

1. 确认 Partner Center 当前产品身份与上述值完全一致，应用名称已保留，开发者账号验证完成。
2. 将根目录 [PRIVACY.md](../PRIVACY.md) 托管为公开可访问页面，把最终 HTTPS 地址填入商店隐私政策 URL。GitHub 仓库公开后可使用该文档的公开地址，或启用 GitHub Pages。不要填写本地路径、私有仓库地址或未建立的占位 URL。
3. 填写中文应用描述、截图、分类、年龄分级、支持联系方式与权限说明。说明后台运行方式、暂停入口、开机启动默认关闭且可由 Windows 管理，以及不支持 OCR；不要宣称自动识别所有敏感信息。
4. 在 Windows App Certification Kit (WACK) 对可安装的签名包执行认证检查，并在干净 Windows 10 / 11 x64 环境验证安装、首次启动、图片和文本采集、退出、卸载、更新后数据保留。开发机源码验收不能代替这些结果。
5. 上传本次 `.msixupload`，检查 Partner Center 的包分析结果。更新时递增版本，版本最后一段保持 0。账号校验、受限能力审核和最终认证以 Partner Center 结果为准。

参考：[MSIX 上传包与签名](https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/ci-for-winui3)、[应用权限](https://learn.microsoft.com/en-us/windows/apps/package-and-deploy/app-capability-declarations)、[包要求](https://learn.microsoft.com/en-us/windows/apps/publish/publish-your-app/app-package-requirements)、[产品身份](https://learn.microsoft.com/en-us/windows/apps/publish/product-management-and-services)。

## GitHub 发布

在空输出目录生成自包含便携版，并明确指定要检查的可执行文件。下面的命令从项目读取版本号，保留三个语言资源和完整的许可目录。

```powershell
[xml]$props = Get-Content -LiteralPath ClipFlow/Directory.Build.props
$version = $props.Project.PropertyGroup.Version
$out = "artifacts/portable-$([guid]::NewGuid().ToString('N'))"
dotnet publish ClipFlow/ClipFlow/ClipFlow.csproj -c Release -r win-x64 --self-contained true -p:Platform=x64 -p:WindowsPackageType=None -p:DebugType=None -p:DebugSymbols=false -o "$out/app"
if ($LASTEXITCODE) { throw '便携版生成失败' }
./scripts/Test-BrandAssets.ps1 -Executable "$out/app/ClipFlow.exe"
[IO.Compression.ZipFile]::CreateFromDirectory("$out/app", "$out/ClipFlow-$version-win-x64-portable.zip")
```

只发布便携 ZIP 或检查过的源码。商店上传包、符号、构建日志、个人商店配置、证书和测试数据留在本地。默认品牌检查从标准 x64 Release 与 CI 输出中选择最近生成的程序。自定义输出时请传入 `-Executable`。

发布源码前可用 `./scripts/Export-Source.ps1` 生成 ZIP，并检查 `artifacts/source-export-*/source-files.txt`。源码归档包含文档、测试、脚本和品牌资源。发布页面所用的截图应采用合成测试数据，并在发布前核对内容。
