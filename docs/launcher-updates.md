# 启动器更新与发布

当前 WinUI 应用使用完整的多文件 .NET 分发包，不使用历史 Rust 单 EXE 自替换流程。

在「关于 NorthStar」点击「检查更新」，读取本项目的公开 GitHub Releases，按语义版本比较选择新发布；正式版不提示测试版，迁移测试版可查看后续测试版或正式版。

应用仅下载文件名以 `winui-win-x64.zip` 结尾、来自本项目 GitHub Release 的完整包，并要求 GitHub 提供 SHA-256 `digest`。缺少可验证完整包时，提供发布页入口；不将旧 Rust EXE 当作 WinUI 更新。

退出启动器后，将完整分发包解压到新目录并运行。游戏、设置和账号资料默认位于 `%LOCALAPPDATA%/NorthStar/Launcher`；替换程序文件不会删除这些资料。手动迁入已有目录时请保留游戏目录。

维护者运行 `./scripts/Package-WinUI.ps1` 生成 Windows x64 ZIP 与 `.sha256` 清单，包含 .NET 和 Windows App Runtime。脚本不会覆盖同名版本，也不会自动推送代码或发布 Release。开发构建和部署验证方式见 [WinUI 迁移说明](winui-migration.md)。

历史 v0.1.0-beta.1 包的升级行为仅适用于原 Rust 桌面版，参考源码在 `legacy/rust/src/updater.rs`。