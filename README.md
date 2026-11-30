# 启匣 UNFOLVA

<img src="assets/unfolva-icons/png/unfolva-128.png" alt="启匣图标" width="88">

启匣是一款 Windows 压缩与解压工具，支持浏览压缩包、搜索和选择条目、解压、校验，以及创建 ZIP 和 7z。文件处理在本机完成，官方版本免费、无广告。

此仓库公开 R29 的自有源码，包括 WPF 界面、压缩核心、独立工作进程、Windows 资源管理器集成、安装器和测试。R29 个人版已在 Windows 11 x64 实测 ZIP、7z、RAR 默认双击和新右键菜单操作。

## 源码目录

- `src` 包含应用、压缩核心、工作进程和原生 Shell 组件。
- `installer` 和 `scripts` 包含安装器、应用身份清单和构建脚本。
- `tests` 包含回归程序及 Windows 集成测试。

完整重建需要固定的压缩引擎、原生组件工具链及相应许可资料。[构建说明](docs/BUILD.md)

## 许可与发行

自有代码采用 MIT 许可，图标按 CC0 1.0 提供。第三方组件分别适用各自条款。[MIT 许可证](LICENSE) · [图标声明](third_party/licenses/Artwork-CC0.txt) · [第三方软件](THIRD-PARTY-NOTICES.md)

GitHub Releases 提供源码快照。R29 安装包的公开发行需补齐随包第三方移植代码的再分发授权来源核对。
