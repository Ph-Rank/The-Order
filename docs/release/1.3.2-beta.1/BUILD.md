# 1.3.2-beta.1 构建与校验

从发行标签检出源码，或提取附带的对应源码归档。使用 .NET SDK 10.0.401、锁定的 NuGet 依赖、Visual Studio C++ 工具链和 Windows SDK 10.0.26100。以 Release x64 发布 WinUI 项目，设置 NativeProductionCandidate=true 和 NativeMultilingualEnabled=false。归档包含与发行包对应的攻略组件，源码检出可按 native/scripts/build-guide-overlay.ps1 生成该组件。

运行 native/scripts/package-native-release.ps1 和 native/scripts/package-native-installer.ps1，使用已校验的 Inno Setup 6.7.3。用 SHA256SUMS.txt 核对发行附件，用 SOURCE-MANIFEST.json 核对对应源码。安装器沿用现有的未签名分发方式。
