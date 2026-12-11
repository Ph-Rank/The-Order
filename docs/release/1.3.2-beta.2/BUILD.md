# 1.3.2-beta.2 构建与校验

从发行标签或对应源码归档构建。使用 .NET SDK 10.0.401、锁定的 NuGet 依赖、Visual C++ 工具链和 Windows SDK 10.0.26100，以 Release x64 发布 WinUI 项目，设置 `NativeProductionCandidate=true` 和 `NativeMultilingualEnabled=false`。源码归档包含与发行包对应的攻略组件。

用 `native/scripts/package-native-release.ps1` 与 `native/scripts/package-native-installer.ps1` 和已校验的 Inno Setup 6.7.3 打包。用 `SHA256SUMS.txt` 核对发行附件，用 `SOURCE-MANIFEST.json` 核对源码。

自包含发布使用 .NET 10.0.16，依赖清单锁定 Microsoft.Bcl.Cryptography 10.0.16。两项均对应 [CVE-2026-128145 的微软公告](https://github.com/dotnet/runtime/security/advisories/GHSA-jhxf-6qff-p2jg)。
