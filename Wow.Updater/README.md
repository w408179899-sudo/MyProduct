# WOWwow 更新器

更新源按安装目录单独配置。主程序和 `Wow.Updater.exe` 放在同一目录，更新源文件为 `config/update-feed.json`，本地状态位于 `.updates/self-update`。首次构建没有预设更新地址或密钥。

在发布机生成一对专用于 WOWwow 的密钥。私钥用于打包签名，安装目录的更新源只存放公钥。构建的 `WOWwow.Hardware.dll` 版本必须与打包参数一致。

```powershell
Wow.Updater.exe --create-key <密钥目录>
Wow.Updater.exe --package <构建输出目录> <空的发布目录> <版本> <40位提交哈希> <私钥文件>
Wow.Updater.exe --configure-feed <安装目录> <HTTPS清单地址> <公钥文件>
Wow.Updater.exe --status <安装目录>
```

`--status` 只读取安装版本、更新源配置状态和恢复状态。清单使用 RSA-PSS 与 SHA-256 验签，ZIP 和文件分别核对大小与 SHA-256。安装会备份旧版并记录恢复所需的信息，启动检查通过后才确认版本。双击更新器可以恢复中断的安装。更新包仅包含运行时文件，账号配置和日志保留。

主界面的「检查更新」下载并暂存经过校验的程序包，确认安装后先停止后台任务，再启动更新器。更新器等待当前主界面退出，安装并探测新版窗口，最后自动打开客户端。发布包的名称、主程序文件名及更新器文件名可由安装目录的 `product.json` 配置。

发布脚本在当前项目内生成安装 ZIP 和签名更新源。`-SigningKey` 与 `-Commit` 生成签名更新，`-UpdateManifestUrl` 与 `-UpdatePublicKey` 将更新源加入完整安装包。静态发布时由 `Publish-Feed.ps1` 先复制 ZIP 和校验内容，再原子替换清单。

```powershell
.\Build\New-Release.ps1 -Version 1.2.0.0 -SigningKey <RSA签名私钥> -Commit <40位提交哈希>
.\Build\Publish-Feed.ps1 -ReleaseFeed artifacts/WOWwow-1.2.0.0/feed -WebDirectory <静态站点目录>
```

发布脚本默认下载并校验固定版本的免费 [ConfuserExNG](https://github.com/uxmanz/ConfuserExNG/releases/tag/v1.4.0)，保护客户端和后台运行库的方法体和字符串。挂机、路线执行、技能轮转、账号调度与进退重连的核心实现另有名称混淆、控制流混淆及调用代理。这些改写在程序集加载后仍保留。使用 `-ConfuserArchive <已下载的 ConfuserEx_bin.zip>` 可复用同一归档。安装 ZIP 和签名更新在受保护程序集通过启动探针后生成。`private-protection-output` 存放构建中间文件和日志。已有 `.NET Reactor` 流程可通过 `-ReactorConsole` 选择。

通用运行时资源可放在 `Wow/assets/`。发布时用 `-RuntimeAssets 'assets/help.txt'` 将指定文件列入 `product.json` 的 `runtimeAssets`。已安装的更新器使用该清单校验资源路径与签名，安装失败时恢复被替换的资源。为既有安装启用这项能力时，完整安装包会带上新版更新器和对应的产品配置。

```powershell
dotnet run --project Wow.Updater.Tests -c Release
dotnet run --project Wow.Updater.Tests -c Release -- --probe-client <主程序 Release 输出目录>
```

第二条测试会复制应用到临时目录并验证主程序的启动检查。测试源使用临时密钥和模拟 HTTP 响应。
