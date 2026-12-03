# Windows 构建说明

本源码快照对应启匣 1.0（内部修订 R30） 的自有代码。构建环境为 Windows x64、PowerShell 7 和 `global.json` 固定的 .NET SDK 10.0.404。原生 Shell 使用 MinGW-w64，身份包使用 Windows SDK MakeAppx，安装器使用 NSIS。

## 固定输入

1. `src/Archiver.Core` 引用 `third_party/SharpCompress/SharpCompress.Local.csproj`。启匣 1.0 使用的版本为 `0.50.12-unfolva.1`，重建需要准备对应的补丁源码和程序集强名称输入。[SharpCompress 0.50.12](https://github.com/adamhathcock/sharpcompress/tree/0.50.12) · [校验清单](../third_party/SHA256.json)
2. ZIP 和 7z 创建使用独立的 7-Zip 26.06 Alone 引擎。`scripts/build-engine.ps1` 负责从固定来源编译，主构建使用 `third_party/engine/7za.exe`。[7-Zip 官方源码](https://www.7-zip.org/download.html)
3. 使用 `scripts/build-shell.ps1` 生成原生组件。需要资源管理器新菜单时，运行 `scripts/build-identity.ps1` 生成与 `installer` 清单相符的身份包，并通过 `PersonalIdentityPackage` 或 `TrustedIdentityPackage` 传入主构建。
4. 打包还需准备随包的第三方源码归档、许可、署名和运行时资料。[第三方软件](../THIRD-PARTY-NOTICES.md)

准备上述输入后，从仓库根目录运行 `scripts/build.ps1`，按需传入本机 SDK、缓存与新输出目录。使用 `scripts/package.ps1` 封装验收后的载荷。测试默认从当前工作目录定位源码和写入引擎，需外部样本时按相关测试入口传入固定的 `TestArchives` 路径。
