# 启匣 UNFOLVA

[官方产品页 / Official website](https://ideorin.com/software/unfolva/) · [使用教程：打一个收到后就能看懂的 ZIP 包](https://ideorin.com/help/unfolva/)

<img src="assets/unfolva-icons/png/unfolva-128.png" alt="启匣图标" width="88">

启匣是一款 Windows 压缩与解压工具，支持浏览压缩包、搜索和选择条目、解压、校验，以及创建 ZIP 和 7z。文件处理在本机完成，官方版本免费、无广告。

当前公开源码对应启匣 **1.0**（内部修订 R30）。主要更新包括旧中文 ZIP 文件名识别、排序和搜索后保留解压选择、合法 7z 的目录顺序处理、异常退出后的临时文件恢复，以及资源管理器命令接收时机。

## 源码目录

- `src` 包含应用、压缩核心、工作进程和原生 Shell 组件。
- `installer` 和 `scripts` 包含安装器、应用身份清单和构建脚本。
- `tests` 包含回归程序及 Windows 集成测试。

完整重建需要固定的压缩引擎、原生组件工具链及相应许可资料。[构建说明](docs/BUILD.md)

## 许可与发行

自有代码采用 MIT 许可，图标按 CC0 1.0 提供。第三方组件分别适用各自条款。[MIT 许可证](LICENSE) · [图标声明](third_party/licenses/Artwork-CC0.txt) · [第三方软件](THIRD-PARTY-NOTICES.md)

[GitHub Releases](https://github.com/fengyuan0601-prog/UNFOLVA/releases) 提供源码快照。完整个人安装包的公开发行仍需核实部分第三方移植代码的再分发授权。
