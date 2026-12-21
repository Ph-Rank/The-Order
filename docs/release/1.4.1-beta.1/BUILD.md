# The Order 1.4.1-beta.1

使用 .NET SDK 10.0.401、Windows SDK 10.0.26100、Visual C++ 与 Inno Setup 6.7.3。核对 SOURCE-MANIFEST.json。随发行提供的源码 ZIP 已包含匹配的攻略组件，使用 Git 标签时需先运行 native/scripts/build-guide-overlay.ps1。

在 native 目录使用 scripts/native.ps1 依次执行 Restore、Build 和 Publish。自包含的 Release x64 发布使用 .NET 10.0.16、NativeProductionCandidate=true 和 NativeMultilingualEnabled=false。再运行 package-native-release.ps1 和 package-native-installer.ps1。两个打包输出均须使用仓库 .artifacts 下的新目录。

插件使用 [IB 0.7.247](https://github.com/Ph-Rank/Illusory-Body/releases/tag/v0.7.247) 与同一 Release 附件中的 [专用启动组件源码](https://github.com/Ph-Rank/The-Order/releases/download/v1.4.1-beta.1/VN-Upscaler-096120146dc9-source.zip)。用 native/scripts/build-illusory-body-overlay.py 对比官方包和专用构建。打包时以 -IllusoryBodyIdentity 传入与 IllusoryBodyRelease.json 哈希匹配的身份组件。
