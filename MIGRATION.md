# Roadhog 通用能力迁移清单

原路径相对于 `C:\D\Develop\MyCode\Tool`，新路径相对于 `C:\D\Develop\MyCode\WOWwow`。迁移沿 `Tool.sln → Roadhog.csproj → Program.cs`、WinForms 组合入口、项目引用及发布入口核对。新解决方案中的项目引用均解析到本目录。

## 模块与验证

| 模块 | 原路径 | 新路径 | 验证 |
| --- | --- | --- | --- |
| 启动、产品配置和单实例 | `Tool.sln`、`Roadhog/Roadhog.csproj`、`Roadhog/Program.cs`、`Roadhog/Infrastructure/Composition/RoadhogServiceOptions.cs` | `WOWwow.sln`、`Wow/Wow.csproj`、`Wow/Program.cs`、`Wow.Updater/ProductConfiguration.cs`、`examples/product.example.json` | Release 还原及构建。默认及改名后的真实 WinForms 启动探测。 |
| 软件授权、设备身份、激活和凭据 | `Roadhog/{Core,Application,Infrastructure}/Licensing/`、`Roadhog/LicenseActivationForm.cs`、`Roadhog/LicenseUiText.cs`、`Roadhog/Build/New-OwnerLicenseGrant.ps1` | `Wow.Runtime/{Core,Application,Infrastructure}/Licensing/`、`Wow/Desktop/Shared/License*.cs`、`Wow/Infrastructure/Licensing/WorkerAuthorization.cs`、`Wow.Tools/`、`Build/New-OwnerLicenseGrant.ps1` | 模拟 HTTP 激活、登录、心跳、重试、撤销，DPAPI 往返，临时 ECDSA 签发及设备、产品校验，WinForms 激活和后台准入。 |
| 更新检测、校验、安装与回滚 | `Roadhog.Updater/`、`Roadhog/MultiAccountForm.Update.cs`、`Roadhog.Tests/RoadhogUpdateTests.cs` | `Wow.Updater/`、`Wow/Desktop/Accounts/AccountManagerForm.Runtime.cs`、`Wow.Updater.Tests/` | 模拟更新源，RSA-PSS 清单及 SHA-256 文件校验，启动失败回滚，中断恢复，损坏包与越界路径拒绝，安装数据保留。 |
| 构建、打包和发布 | `Roadhog/Build/CopyRoadhogRuntime.ps1`、`Roadhog/Build/New-ProtectedRoadhogBuild.ps1`、`Roadhog.Updater/Program.cs` | `Build/New-Release.ps1`、`Build/Publish-Feed.ps1`、`Wow.Updater/Program.cs` | 默认安装 ZIP，自定义名称签名 ZIP 与静态清单，两次发布校验，安装包内文件审计。Reactor 参数接入，商业保护工具分支待实机验证。 |
| JSON 配置、格式迁移、原子保存和密码保护 | `Roadhog/Infrastructure/Config/{AtomicJsonFile,JsonAccountConfigStore,JsonGlobalSettingsStore,JsonKmBoxNetDeviceConfigStore}.cs`、`Roadhog/Infrastructure/Login/LoginPasswordProtector.cs` | `Wow.Runtime/Infrastructure/Config/`、`Wow/Infrastructure/{Accounts,Hardware,Config,Persistence}/`、`Wow.Tools/` | 旧格式读取、配置校验、并发保存、打开中的旧读取流、取消、损坏保护、写入失败回退、DPAPI 凭据。 |
| 日志、诊断与异常边界 | `Roadhog/Core/Diagnostics/`、`Roadhog/Infrastructure/Diagnostics/`、`Roadhog/Program.cs`、`Roadhog.Tests/FileLog*Tests.cs` | `Wow.Runtime/{Core,Infrastructure}/Diagnostics/`、`Wow/Program.cs`、`Wow.Tests/FileLog*Tests.cs` | R1 和旧 JSONL 双格式、原符号编号、压缩、并发轮转、保留上限、重试汇总、完整异常。运行时写日志可在全局设置调整。 |
| Windows 进程、目录打开和本机依赖缓存 | `Roadhog/Infrastructure/Processes/`、`Roadhog/Infrastructure/Hardware/ProcessIdentityPresenceProbe.cs`、`Roadhog/Infrastructure/ToolBridge/ToolProcessApiClient.cs`、`Roadhog/Infrastructure/Shell/WindowsFolderLauncher.cs`、`Roadhog/Infrastructure/Vmm/MemProcFsNativeRuntime.cs` | `Wow.Runtime/Infrastructure/Processes/`、`Wow.Runtime/Application/Shell/`、`Wow/Infrastructure/Shell/` | 进程枚举、PID 与启动时间核对、子进程输出捕获、超时终止、并发暂存和损坏文件恢复。 |
| Worker 生命周期和 IPC | `Roadhog/Infrastructure/WorkerProcesses/{WorkerRpc*,WorkerProcessHost*,WorkerProcessManager*}.cs`、`Roadhog/Application/Workers/AccountWorkerHost.cs` | `Wow.Runtime/Infrastructure/WorkerProcesses/`、`Wow/Application/Accounts/AccountWorkerRuntime.cs`、`Wow/Program.cs` | 同用户命名管道认证、进度及结果、断开取消、重复启动、真实子进程接管、正常退出及状态清理。示例 task 每两秒触发一次。 |
| 每日任务、重试与优先级调度 | `Roadhog/Application/GameSessions/DailyGameSchedule.cs`、`Roadhog/Core/Accounts/DailyGameScheduleSettings.cs`、`SkillScheduling/`、`SkillScheduling.Tests/` | `Wow.Runtime/Application/Scheduling/`、`Wow.Tools/`、`SkillScheduling/`、`SkillScheduling.Tests/` | 跨午夜、固定重启时刻、暂停恢复和去重，定时任务可取消重试，优先级、尝试窗口和确认期限。 |
| 硬件通信、设备发现和占用 | `Hardware.KmBox/`、`Hardware.KmBox.Test/`、`Roadhog/Infrastructure/{Hardware,Input}/` | `Hardware.KmBox/`、`Hardware.Dma/`、`Wow.Runtime/{Core,Infrastructure}/Input/`、`Wow.Runtime/Infrastructure/Hardware/DeviceLeaseStore.cs`、`Wow/Infrastructure/Hardware/`、`Wow.Tools/` | 模拟 UDP 握手、错误应答、取消、FT601 身份及别名、占用互斥、设备绑定和配置界面。保留现有只握手探测。 |
| WinForms 公共控件、设置及清理 | `Roadhog/{UiChrome,SettingsActionCell,SettingsPalette,GlobalSettingsForm}.cs`、`Roadhog/Application/Shell/MainWindowOperations.cs` | `Wow/Desktop/Shared/`、`Wow/Desktop/Accounts/`、`Wow/Desktop/Hardware/`、`Wow.Runtime/Application/Shell/` | WinForms 句柄、配置对话框、按钮、模拟激活、批量任务、窗口退出清理。 |

## 混合代码的提取边界

| Roadhog 原目录 | 已提取的通用部分 | 原目录中的游戏依赖 |
| --- | --- | --- |
| `Application/Workers/`、`Infrastructure/WorkerProcesses/`、`Application/GameSessions/` | Worker 就绪与接管、进程身份、认证 IPC、并发取消、周期任务和每日时刻规则。 | 账号启动与登录、掉线重连、按游戏状态退出与重登、挂机意图及跨进程游戏命令，依赖 Aion 客户端和会话快照。 |
| `Core/Accounts/`、`Infrastructure/Config/`、`Application/SharedConfigurationRefresh.cs` | JSON 事务、旧格式迁移框架、硬件与全局设置、凭据保护。 | 账号启动档、跨账号共享的清包配置、交易成功记录、路径和角色方案，依赖游戏字段和工作流。 |
| `Infrastructure/Hardware/`、`Infrastructure/Vmm/`、`Infrastructure/Login/`、`Infrastructure/ToolBridge/` | USB 发现、只握手连接、设备租约、原生库暂存、进程捕获和密码保护。 | 读角色、VMM 内存结构、偏移量、特定客户端窗口与加速器适配、验证码模型与游戏图像预处理、外部游戏数据解析。 |
| `Application/{SemiAuto,StationaryCombat,Input,CombatFlow,Team,Trading,Travel}/`、`Core/{Api,Model,Paths,Profiles,Radar}/` | 键鼠通信基础、通用调度算法、日志编解码和采样机制。 | 职业技能、战斗和队伍规则、玩家和怪物、地图雷达、背包、交易、路线、游戏快照及记录这些状态的专用日志规则。 |
| `Form1.cs`、`MultiAccountForm.cs`、`AccountSettingsForm*.cs`、`RadarEditorForm.cs`、`Roadhog/tools/`、`tools/CombatFlowSoak/`、`tools/RadarMapCache/` | 公共控件、通用设置、异常边界、任务退出协调及发布脚本。 | 游戏设置页、雷达编辑、客户旧目录迁移、OCR 专用宿主、游戏长跑和雷达缓存工具，依赖原程序的运行目录和游戏数据。 |

## 二轮补迁

| 补迁项 | Roadhog 原路径 | WOWwow 新路径 | 验证 |
| --- | --- | --- | --- |
| 部署环境覆盖与授权准入 | `Roadhog/Infrastructure/Composition/RoadhogServiceOptions.cs`、`Roadhog.Tests/MainWindowRobustnessTests.cs`、`Roadhog.Tests/LicenseTests.cs` | `Wow/Infrastructure/Config/WowServiceEnvironment.cs`、`Wow/Infrastructure/Config/WowDataPaths.cs`、`Wow.Tests/ServiceSettingsTests.cs` | 路径覆盖优先级、小数超时、无效值回退、旧配置默认值。未授权命令在创建后台文件前被拒绝。 |
| 全局与单账号日志即时生效 | `Roadhog/Infrastructure/WorkerProcesses/{WorkerProcessHost.Backend,RemoteRoadhogRuntime}.cs`、`Roadhog.Tests/FileLoggingSettingsTests.cs` | `Wow/Infrastructure/Config/WorkerLogSettings.cs`、`Wow/Infrastructure/Accounts/JsonAccountProfileStore.cs`、`Wow.Runtime/Infrastructure/Diagnostics/FileAppLogger.cs`、`Wow/Desktop/Accounts/AccountSettingsForm.cs` | 实际子进程验证开关变化，无须重启。旧配置默认开启，禁用保留现有日志，临时坏文件沿用上次有效设置。 |
| 账号设置、路径及绕障框架、共享方案 | `Roadhog/AccountSettingsForm{,.Overview,.PathEditing}.cs`、`Roadhog/Application/AccountSettingsPersistence.cs` | `Wow/Desktop/Accounts/{AccountSettingsForm,RouteSettingsEditor,ObstacleSettingsEditor}.cs`、`Wow/Core/Accounts/AccountAutomationSettings.cs`、`Wow/Infrastructure/Accounts/JsonAccountSchemeStore.cs` | WinForms 及临时配置覆盖两种模式、手工路线和线段编辑、方案加载、保存、删除及写入回滚。当前位置读取、游戏数据和运行时导航由 Roadhog 的游戏适配器提供。 |
| WoW 偏移定义 | 组织方式参照 `Roadhog/Infrastructure/Vmm/AionVmmGameApi.cs`。 | `Wow/Infrastructure/Vmm/WowClientOffsets.cs` | 读取直接取 `Current`，构建号及 EXE SHA-256 用于记录偏移来源。70790 和 71037 作为历史定位参考。当前链失效时按读失败的位置重新定位并验证。 |
| WoW 当前世界数据 | 本机只读样本和游戏机 DMA 样本。 | `Wow/Infrastructure/Vmm/Wow71139WorldOffsets.cs` | 游戏机 DMA 连续 8 次通过角色 GUID、对象回指、XYZ 和相机视角校验，三次相机跟随坐标复核差为 0。单位表样本每次验证通过 12–13 个单位。 |
| 路径录制 | `Roadhog/AccountSettingsForm{,.PathEditing}.cs`、`Roadhog/Core/Paths/{PathRecordingBuffer,PathEditHistory}.cs` | `Wow/Desktop/Accounts/RouteSettingsEditor*.cs`、`Wow/Core/Paths/`、`Wow/Infrastructure/Paths/`、`Wow/Infrastructure/Vmm/WowRoutePositionProbe.cs` | 读取位置、间距录点、跨图阻止、编辑撤销和共享路线。适配 WoW 的合法地图 ID 0。后台读取以当前偏移检查角色身份及 XYZ 后发布整组坐标。 |
| 手动执行路径 | `Roadhog/AccountSettingsForm.cs`、`Roadhog/Application/StationaryCombat/StationaryCombatController{,.PathArrival}.cs` | `Wow/Desktop/Accounts/RouteSettingsEditor.Execution.cs`、`Wow/Application/Paths/RouteFollower.cs`、`Wow/Infrastructure/Vmm/{DmaRouteExecutor,RoutePoseStream,RouteFollowSnapshotProvider}.cs` | 就近起步、鼠标右键转向、W 前进、行进中微调、到点松键、跳跃脱困和取消清理。WoW 相机用设备实测方向和回读增益。DMA 与 KMBox 实机已验证三点顺序。 |
| 窗口退出、排空与设置互斥 | `Roadhog/MultiAccountForm.cs`、`Roadhog/Application/Shell/MainWindowOperations.cs`、`Roadhog.Tests/MainWindowRobustnessTests.cs` | `Wow/Desktop/Shared/OwnedDialogs.cs`、`Wow/Desktop/Accounts/AccountManagerForm.Runtime.cs`、`Wow.Runtime/Application/Shell/MainWindowOperations.cs` | WinForms 验证先关闭内层窗口、排空清理、拒绝并发设置及退出失败重试。 |
| 每日计划执行与持久化 | `Roadhog/Infrastructure/WorkerProcesses/WorkerProcessManager.Schedule.cs`、`Roadhog/AccountSettingsForm.Schedule.cs` | `Wow.Runtime/Application/Scheduling/DailyScheduleRunner.cs`、`Wow/Application/Accounts/AccountWorkerSchedules.cs`、`Wow/Desktop/Accounts/AccountEditDialogs.cs` | 可控时钟验证开启和结束窗口、执行截止取消、重启时刻去重、失败重试、重开恢复暂停及损坏状态保留。 |
| 通用鼠标定位、前台与输入恢复 | `Roadhog/Application/Input/{ScreenPointMouseMover,FeedbackMouseMover}.cs`、`Roadhog/Infrastructure/Login/{LoginWindowFocus,LoginInputRecovery}.cs` | `Wow.Runtime/Application/Input/` | 模拟指针验证归零和反馈步进、超时、取消、无回执时不重复发送、前台校验及输入释放。 |
| 设备冷启动、验证会话与硬件诊断 | `Roadhog/Infrastructure/{Hardware/HardwareVerificationSession,Input/KmBoxNetKeyboardInput}.cs`、`Hardware.KmBox.Test/Program.cs`、`Roadhog.Tests/KmBoxColdResetTests.cs` | `Wow.Runtime/Infrastructure/{Hardware,Input}/`、`Wow.Tools/Program.cs`、`examples/kmbox-diagnostics.example.json` | 独立注册表键验证会话；UDP 模拟器验证启动握手、键鼠清空、重试、取消和真实诊断命令。 |
| 键位选择和三态表头 | `Roadhog/AccountSettingsForm.cs`、`Roadhog/AccountSelectionHeader.cs` | `Wow/Desktop/Shared/{KeyboardPickerDialog,GridSelectionHeader}.cs`、`Wow/Program.cs` | 键位选择模态确认与取消，实际账号列表全选、部分选择和取消。 |
| 本机进程退出确认 | `Roadhog/Infrastructure/WorkerProcesses/WorkerProcessExitReconciler.cs`、`Roadhog.Tests/WorkerProcessExitReconcilerTests.cs` | `Wow.Runtime/Infrastructure/Processes/WindowsProcessExitReconciler.cs`、`Wow/Infrastructure/Hardware/WindowsHardwareDevices.cs` | 隐藏测试进程验证身份匹配、PID 或映像不匹配时拒绝终止、重复清理和超时重试。 |
| 串行操作、下游取消及延期清理 | `Roadhog/Infrastructure/Login/LoginOperationExecutor.cs`、`Roadhog/Core/Api/SnapshotReadBudget.cs` | `Wow.Runtime/Core/Common/{SerialOperationExecutor,OperationBudget}.cs`、`Wow.Runtime/Application/Input/FeedbackMouseMover.cs` | 超时后停用旧执行器，验证调用方取消、延迟资源清理、异常观察和嵌套作用域恢复。 |
| 原子发布诊断报告 | `tools/CombatFlowSoak/{ReportFilePublisher,AtomicJsonFile}.cs` | `Wow.Runtime/Infrastructure/{Diagnostics/ReportFilePublisher,Config/AtomicJsonFile}.cs` | 锁冲突限次重试、错误状态、取消清理及上一次有效报告保留。 |
| 通用发布资源与真实应用回滚 | `Roadhog.Updater/{UpdateProtocol,UpdatePackage,UpdateInstaller}.cs`、`Roadhog/Build/CopyRoadhogRuntime.ps1` | `Wow.Updater/{ProductConfiguration,UpdateProtocol,UpdatePackage}.cs`、`Build/New-Release.ps1`、`Wow.Updater.Tests/RealUpgradeScenario.cs` | 白名单资源签名、安装及回滚。用 1.0.0.0 和 1.0.1.0 发布文件做实际启动探测，验证失败回滚到原字节及成功升级时的配置保留。 |

计划执行以后台进程的启动、停止及重启为动作。游戏重登、地图和角色状态条件仍由 Roadhog 的会话层处理。通用鼠标定位使用调用方提供的坐标与确认结果，游戏窗口快照、目标转向计算和游戏验证码模型仍由原项目提供。

二轮 Release 测试包含主项目 76 项，更新器 11 项，SkillScheduling 7 项，DMA 5 项及 KMBox 6 项，共 105 项。更新器计数包括新版窗口探测和真实打包升级场景。桌面软件和命令行工具的 1.0.1.0 ZIP 位于 `artifacts/WOWwow-1.0.1.0/`。

默认模式中的启动按钮运行示例任务。启用授权时，由主界面持有授权会话。DMA 和 KMBox 本轮使用模拟及临时目录验证。更新使用模拟 HTTP 服务及测试密钥，静态发布写入项目内的测试目录。
