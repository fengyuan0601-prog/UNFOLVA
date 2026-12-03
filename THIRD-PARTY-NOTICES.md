# 启匣 UNFOLVA 1.1 公开版第三方许可

启匣主程序及其界面采用 MIT，品牌图标使用 CC0 1.0。下列组件各自适用原许可。运行需要微软发行的 .NET 10 Desktop Runtime（x64）。

| 组件 | 许可和随包材料 |
| --- | --- |
| 7-Zip 26.06 x64，Igor Pavlov | engine/7z.exe 和 engine/7z.dll 均为未修改的原厂二进制。完整通知和许可证见 licenses/7-Zip-26.06.txt 和 licenses/LGPL-2.1.txt。7z.dll 涉及 LGPL、带 unRAR 限制的 LGPL、BSD 2-Clause 和 BSD 3-Clause。RAR 仅用于读取和解压，禁止使用其中的 unRAR 代码重建 RAR 压缩算法。 |
| ArchiveBridge.dll，IDEORIN contributors | LGPL-2.1-or-later。完整适配层源码和编译脚本见 source/ArchiveBridge。source/7z2606-src.7z 是原厂对应源码包，含头文件、引擎源码及原厂构建说明。 |
| .NET 10.0.15 应用宿主 | 两个启匣 EXE 由 .NET SDK 的开源 Windows x64 apphost 模板生成。MIT 与上游第三方通知见 licenses/dotnet-MIT.txt、licenses/dotnet-THIRD-PARTY-NOTICES.txt。安装包不包含 .NET Runtime。 |
| GCC 运行时代码、MinGW-w64 | 随包保留 GCC 运行时例外、GPLv3，以及 MinGW-w64 CRT 和 winpthreads 通知。只发行 GCC 编译的目标代码，无独立 GCC 工具或运行库 DLL。 |
| NSIS 安装和卸载程序 | NSIS 与 zlib，完整原许可证见 licenses/NSIS-COPYING.txt。 |
| 启匣图标 | CC0 1.0，声明见 licenses/CC0-ARTWORK.txt。 |

关闭启匣公开版后，可用相同接口的 x64 版本替换独立安装的 engine/7z.dll、engine/7z.exe 或 ArchiveBridge.dll。适用许可允许为调试替换后的库而进行逆向工程。

- [7-Zip 原厂再分发说明](https://www.7-zip.org/faq.html) · [原厂许可](https://www.7-zip.org/license.txt) · [26.06 对应源码](https://github.com/ip7z/7zip/releases/download/26.06/7z2606-src.7z)
- [.NET 在 Windows 的二进制许可](https://github.com/dotnet/core/blob/main/license-information-windows.md) · [10.0.15 apphost 来源](https://www.nuget.org/packages/Microsoft.NETCore.App.Host.win-x64/10.0.15) · [微软 .NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0)
- [GCC 运行时许可例外](https://www.gnu.org/licenses/gcc-exception-3.1.html) · [MinGW-w64 许可](https://github.com/mingw-w64/mingw-w64/tree/master/COPYING.MinGW-w64) · [NSIS 许可](https://nsis.sourceforge.io/License)
