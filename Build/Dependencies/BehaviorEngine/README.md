# BehaviorEngine 1.0.0

本地 .NET 8 类库。相邻的 BehaviorEngine 工程在 Release Rebuild 成功后自动更新这里的 DLL，并在构建日志中输出 SHA-256。随后 Rebuild WOWwow 即可使用新引擎。

Wow.csproj 和 Wow.Tests.csproj 直接引用此处 DLL，Rebuild 自动复制到输出目录。单独编译 WOWwow 无需引擎源码、NuGet 引擎包或发布目录。引擎的 Debug、普通 Build 和使用 --artifacts-path 的构建不会更新这里的文件。
