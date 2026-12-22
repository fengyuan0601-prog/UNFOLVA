# 构建启匣 1.1.4 公开版

准备 Windows x64、PowerShell 7、.NET SDK 10.0.404、MinGW-w64 UCRT64 的 GCC 和带 Unicode 构建工具的 NSIS。运行与验收还需要 .NET 10 Desktop Runtime x64。

在工作磁盘建立独立供应商目录。从 [7-Zip 26.06 原厂发布](https://github.com/ip7z/7zip/releases/tag/26.06)取 Windows x64 安装器与 7z2606-src.7z。从原厂安装器解出 7z.exe、7z.dll 和 License.txt，将 7z2606-src.7z 解到同目录的 7zip-source 子目录，并保留原始压缩包。构建脚本固定对应二进制和源码的 SHA-256。

将 .NET 10.0.15 原始 [MIT](https://raw.githubusercontent.com/dotnet/runtime/v10.0.15/LICENSE.TXT) 与 [第三方通知](https://raw.githubusercontent.com/dotnet/runtime/v10.0.15/THIRD-PARTY-NOTICES.TXT)保存为供应商目录下的 dotnet-MIT.txt 和 dotnet-THIRD-PARTY-NOTICES.txt。

从源码目录运行 scripts/build-public.ps1，参数 Work 指定构建输出目录，Vendor 指定供应商目录，Dotnet 指向 dotnet.exe，MingwBin 指向 GCC 二进制目录，Nsis 指向 makensis.exe。build.json 记录生成的安装包、发布负载及校验值。用于替换库而随包发行的适配层可用 build-bridge.ps1 单独编译。

程序以 ReadyToRun 预编译发布，首次还原会从 nuget.org 下载与 SDK 对应的 Microsoft.NETCore.App.Crossgen2 包。右键菜单和卸载程序使用的格式清单由构建脚本从 `ArchiveFormats.Extensions` 生成，不单独维护。

scripts/test-public-engine.ps1 的 Payload 指向 build.json 中的发布负载，Scratch 指向全新验收目录。可选 Fixtures 指向本地 RAR 和压缩 TAR 测试样本目录。scripts/test-audit-fixes.ps1 用同样的 Payload 与 Scratch 参数检查 1.1.1、1.1.2 和 1.1.4 的修复项，全部通过时退出码为 0。

## 可复现构建

同一提交、同一套工具版本，在不同目录和不同 `core.autocrlf` 设置下构建，得到逐字节相同的载荷与安装包：

- 仓库的 `.gitattributes` 固定文本文件检出为 CRLF；
- 构建脚本先清理 bin/obj，.NET 使用 `ContinuousIntegrationBuild` 与 `PathMap`，MinGW 去除链接时间戳、自动基址与源码路径；
- 载荷文件和安装向导位图的修改时间统一为提交时间；
- 版本信息附带提交号，因此需从 git 工作副本构建，脱离 git 的源码副本会得到不同的版本信息。
