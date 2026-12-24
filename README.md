# WOWwow

Windows x64 桌面应用，使用 .NET 8 Windows Desktop Runtime。`Wow` 提供 WinForms 界面，`Wow.Runtime` 提供授权、配置、日志和后台进程，`Wow.Updater` 负责签名更新，`Wow.Tools` 提供命令行工具。设备通信由 `Hardware.Dma` 和 `Hardware.KmBox` 提供。`SkillScheduling` 可独立引用。

界面默认使用中文。在「全局设置 → 语言」选择 `English` 并保存，主界面立即切换，下次启动沿用所选语言。在英文界面中可通过「Global Settings → Language」切回中文。

客户端字段和特征码的开发记录见 [WOW 数据资料索引](docs/game-data/README.md)。

## 账号管理

启动程序后进入账号主界面。点击「添加账号」直接进入带「联通测试」的设备配置页，填写备注、DMA 读取编号和 KMBox 参数后，点击「保存配置」创建账号并绑定设备。角色名可稍后填写。选择已有配置的 DMA 会带入该设备的读取编号和 KMBox 参数。

行内「设备/角色」会打开当前账号的设备配置页，可修改账号备注、角色、USB 设备、读取编号和 KMBox 参数，并直接进行联通测试。点击「保存配置」后，账号列表会显示更新后的角色和读取编号。账号运行时，窗口会先询问是否停止任务以释放设备。勾选账号后可批量删除。账号配置存放在 `%LOCALAPPDATA%\WOWwow\config\accounts.json`。

行内「设置」打开账号设置。「挂机」提供原地打怪、路径打怪和自由打怪，以及手工目标名称筛选。「路径」可编辑复活路径、打怪路径、清包路径和绕障线段。使用「保存为」填写方案名，再点「保存账号设置」，即可把这些设置保存为共享方案。选择「加载到本账号」可预填设置，确认后再保存。账号凭据、设备绑定和定时计划各自保存在账号配置中。共享方案存放在 `%LOCALAPPDATA%\WOWwow\config\account-schemes.json`。

使用「自由打怪」时，可点「雷达选起点」，在地图上点击坐标后点「设为自由打怪起点」。这个起点也用作挂机中心。启动和战后从角色当前位置检查当前怪物快照，找到符合筛选条件且可达的怪就先去打。锁怪距离用于判断何时可以锁定已选的怪，远处目标先寻路接近。找不到可打的怪时，角色寻路返回同地图的中心，途中继续搜怪，发现目标就停止回程并去打。到中心仍没怪时停留搜索。未设置起点时，角色会前往附近可达地面继续找怪。等级范围默认低 2 级到高 2 级，两端都算，也可分别设置上下限。勾选「优先攻击主动怪」时，可达的主动怪优先。

录制路径时，先绑定账号的 DMA 并在游戏机进入世界，然后在「路径」中点击「添加当前位置到末尾」。末点距离按 XYZ 计算，默认 5 米。选中已有点后，「读取当前位置」会填入编辑框，点替换或插入才修改路径。复活路径和打怪路径共用 `config/shared-routes.json`，清包路径保存在 `config/cleanup-routes.json`。另点「保存账号设置」可将当前路线写入账号。

在「路径 → 清包路径」录制到商人的路线。在游戏中选中商人，再点「绑定当前 NPC」和「保存路径」。用「执行路径」可以单程试跑。

在「整备」中点「刷新背包」可查看行囊和普通随身包里的物品。选中一项或多项后，点「加入出售」「加入丢弃」或「加入保留」，再保存账号设置。

在清包商人旁点「出售并整备」。程序先出售匹配规则的物品，再用当前窗口的「全部修理」修复装备，并按箭袋容量补箭。每次购买 200 支。如果最后一组进了普通背包，程序会把缺少的同种箭并入箭袋。

挂机时，绑定同地图的清包商人后，普通背包满格会自动出发整备。猎人装备箭袋时，弓箭达到「整备」里的补给阈值也会出发，默认余量 200 支。可单独绑定弓箭商人。清包路径有录制点时按顺序走，只有商人坐标时自动寻路。确认整备解除触发条件后，自动寻路返回挂机区域。遇到威胁会先自卫，库存未达恢复条件会停在整备状态并等待库存变化。

「寻路」可以从角色当前所在位置走到同一张地图的指定世界坐标。点「读取当前位置」查看地图编号和 XYZ，填写目标 XYZ 后点「预览路线」或「开始寻路」。预览只生成航点，开始寻路会重新从当前位置规划并执行。点「停止」结束移动并释放键鼠。实际行走需要保持游戏前台，账号的 DMA 和 KMBox 需要空闲。

账号挂机期间也可以刷新当前怪物和技能栏、读取和记录坐标、查看雷达和预览路线、读取选中的清包 NPC。这些操作通过当前账号的后台读取游戏快照。

「寻路 → 打开雷达」自动加载当前视野的地形，拖动或缩放后补读。点「全图」查看当前地图的地块覆盖范围，放大查看地形细节。楼层 Z 用于显示对应高度的建筑碰撞和门口候选。路线断在建筑附近时会尝试连接经过地面和碰撞验证的通道。需要补门时，可在雷达分别标记门外和门内，或选中绿色候选门后点「采用候选门」，再保存地图。遇到需要交互的关门，请先在游戏中打开。

「路径 → 绕障 → 打开雷达」可以左键连续画墙，也可沿墙走并逐点记录脚下坐标，右键结束当前线条。可在指定墙段上留缺口、撤销和删除，并选择坐标或附近怪物来预览绕行。保存雷达地图后，勾选「启用绕障」并保存账号设置。手绘墙和门口按客户端构建及地图编号共享，存放在 `config/radar-maps/`。

WoW Forever 1.60.1.71427 可继续使用 [1.60.1.71139 寻路包](docs/game-data/navigation-71427.md) 读取静态地面和碰撞数据，覆盖普通地形、室内副本和战场。角色和目标需要位于同一张地图，附近也需要有可走地面。直接读客户端或重新导出数据包时，需要恢复 x64 CASC 读取库。执行 `Build/Restore-NavigationDependency.ps1`，或将与脚本相同的 `CascLib.dll` 及许可证放入 `Wow/Native/Casc/`。

在「全局设置 → 客户端目录」选择游戏安装目录或导航数据包所在目录。同一 Windows 用户下的 WOWwow 实例共用这项设置，自由打怪、寻路和雷达都会读取它。留空时会自动查找本地客户端或脚本附带的数据包。数据包按客户端版本校验，导出后的 `navigation-maps.json` 会逐张记录可用地图及缺失或加密资源。

```powershell
dotnet "<脚本目录>\WOWwow.Hardware.dll" --bundle-navigation-data "<魔兽客户端目录>" "<脚本目录>"
```

同一 Windows 用户下的管理器和各账号进程共用 `%LOCALAPPDATA%\WOWwow\navigation-mesh-cache` 里的静态导航网格。多个脚本同时请求同一个缺失区块时，由一个进程生成并原子写入，其他进程等待完成后复用。旧数据目录和脚本目录的预生成区块仍可读取，损坏的缓存会重新生成。各进程独立保留已解码的热区数据、临时门连接和动态避让信息。

打开管理器时会在后台预热上次寻路位置，点击「读取当前位置」也会预热附近区块。启用流畅移动和自动打怪后，账号启动时先预热已配置挂机点附近的普通、精细网格。多点模式预热第一个区域。未设置挂机点或预热超时时，路线规划阶段会补齐所需区块。预热完成日志 `navigation.cache.warmed` 记录耗时、内存和磁盘命中、网格解码、跨进程等待及存储异常次数。

可在「账号设置 → 挂机 → 基本设置 → 战斗行为 → 寻路方式」选择「精准移动」或「流畅移动」。已有账号默认使用精准移动。流畅移动先用 A* 规划路线，出发后根据实际速度、朝向和前方可通行空间提前转弯。普通拐点允许连续通过，门、跳跃、指定落脚点和终点保留原有精度要求。通道过窄、转不过去或需要处理战斗时，角色可能松开 W。

流畅移动的地面探照和局部绕行只查本段已经准备好的网格。开启躲怪的路段会根据最新怪群位置尝试绕行，找不到安全落脚点时停止并交回原来的重试或脱困流程。自由打怪途中先用已准备的地面判断能否直接接近候选目标，停车后再进行完整选怪和射线检查。首次规划、换图和超出当前范围后的重新规划仍可能读取地图。

排查时先看 `route.smooth.prepared` 的 `resident`、`detailed` 及区块来源，再看 `route.smooth.probe` 的转角和净空、`route.smooth.replan` 和 `route.smooth.immediate` 的绕行结果。可按 `route.forward.up` 区分终点松键、精准转向和紧急制动。`route.smooth.summary` 记录本段的提前过弯次数和探照耗时，行程中断还需查看 `route.walk_blocked` 或业务层的停止原因。

第一次换电脑也要直接复用网格时，可提前预生成后把脚本目录中的 `navigation-mesh/` 和 `navigation-data.zip` 一起复制过去。下面的命令预生成暴风城监狱（地图 34），去掉末尾的 `34` 可预生成数据包内所有可用地图。全图预生成会耗时，可按 Ctrl+C 暂停，再运行同一命令接着生成。

```powershell
dotnet "<脚本目录>\WOWwow.Hardware.dll" --prebuild-navigation-mesh "<脚本目录>" "<脚本目录>\navigation-mesh" 34
```

末尾加 `--include-detailed` 可在普通区块之外同时生成精细区块，已有的普通网格会直接复用。进度按地图区块坐标统计，结束时的 `built` 和 `disk` 按实际网格文件统计。要为本机其他脚本预先备好同一张地图，可直接将输出目录指向共享缓存。

```powershell
dotnet "<脚本目录>\WOWwow.Hardware.dll" --prebuild-navigation-mesh "<地图包目录>" "$env:LOCALAPPDATA\WOWwow\navigation-mesh-cache" 34 --include-detailed
```

「技能」可刷新当前 WoW 1.60.1.71427 的已学技能、宝宝技能与快捷键。选择角色技能后可加入执行顺序或起手列表。「刷新全部已配置技能」按当前栏位更新已有项。只勾选「启用技能释放」时，由用户在游戏中选中怪物，后台根据栏位、冷却、资源和射程判断施放。宝宝技能在候选树中供查看。

原地、多点和自由打怪默认使用「智能选怪」。「挂机 → 基本设置 → 战斗行为」中的鼠标右键默认选择「战斗时按需按住」。选择「始终按住」后，移动结束或对准怪物后继续按住右键。选择「仅移动或转向时按住」后，停步且转向结束就松开右键。选择「战斗时按需按住」后，平时保持右键，人物进战后只在移动或转向时按住，原地连续放技能时不重复按放。点击「保存账号设置」，下次启动挂机时使用该选择。

「挂机 → 打哪些怪」中，选择怪物并点击「加入击杀优先级」。未绑定复活路径时，点击「保存账号设置」将名单保存在账号和当前方案中。绑定已保存的复活路径时，沿用路径共享名单。自由挂机普通选怪时，按名单顺序优先选择符合条件且可达的怪物，名单内没有合适目标才选其他怪。共享过滤仍然生效，从左侧移除过滤会影响所有使用这份名单的账号。

「挂机 → 基本设置」可勾选「启用自动挂机」。先启用技能释放并配置技能，按需要录制巡逻路线和复活返回路线，再点「保存账号设置」并启动账号。后台按选怪距离、名字筛选和击杀优先级选择候选，按游戏当前的选敌键锁定并核对目标，进入射程后先执行起手，再按顺序执行常规技能。需要拾取时，在游戏中启用自动拾取并绑定「与目标互动」。运行时让游戏窗口保持前台。

勾选「拾取物品」后，后台会走到击杀目标的尸体旁，按游戏当前的「与目标互动」键拾取。普通拾取完成后，如果客户端仍将同一具尸体标为可剥皮，后台会再按一次交互键，等剥皮读条结束、产物窗口关闭后继续打怪。

三种自动挂机模式都会在角色死亡时暂停打怪和拾取，释放键鼠并点击「释放灵魂」。鬼魂寻路回到尸体旁，再用鼠标点击「接受」。确认角色存活后，后台处理当前威胁，再沿已配置的复活返回路线从首点走回挂机区域。途中再次死亡时重新执行恢复流程。复活返回路线终点作为原地挂机的中心。后台启动时读取账号配置，修改配置后可重启账号后台应用。

绑定账号的 DMA 和 KMBox 后，点「执行路径」从最近的路径点起步。勾选「循环路径」会在到达终点后接着去首点，同时勾选「到终点反向」会沿原路径折返。到点距离按 XY 计算，使用账号的「到点距离」。点「停止路径」会释放 W 和鼠标右键。

锁怪和寻路使用双轴分段拖动。「账号设置 → 路径 → 工具与诊断」可分别设置水平和俯仰每度使用的鼠标计数。某一轴留空时使用固定默认值，水平和俯仰分别为 5.8 和 8.4，可通过 `WOWWOW_PATH_YAW_PIXELS_PER_DEGREE` 和 `WOWWOW_PATH_PITCH_PIXELS_PER_DEGREE` 调整默认值。走路时的目标俯仰限制在向下 5° 到 35°。默认使用十段拖动，可用 `WOWWOW_PATH_DRAG_CHUNK_MODE=gradient` 切换梯度拖动。`WOWWOW_PATH_DRAG_PRIME_COUNTS`、`WOWWOW_PATH_DRAG_TAIL_COUNTS`、`WOWWOW_PATH_DRAG_STEP_COUNTS` 和 `WOWWOW_PATH_DRAG_STEP_DELAY_MS` 分别控制开头单格数、末尾单格数、梯度最大步长和段间延时。相机无响应时的光标复位坐标默认为 (200, 200)，可通过 `WOWWOW_PATH_RECOVERY_X` 和 `WOWWOW_PATH_RECOVERY_Y` 设置。

实机坐标读取使用独立的 [MemProcFS](https://github.com/ufrisk/MemProcFS) Windows x64 运行库。开发时将配套的 `vmm.dll`、`leechcore.dll`、`leechcore_driver.dll` 和 `tinylz4.dll` 放入本地 `Wow/Native/MemProcFS/`，构建会复制到程序目录。独立安装可以将同一套库放在 `WOWwow.Hardware.exe` 旁。

「全局设置」可打开硬件配置、配置目录、日志目录和授权窗口，也可设置托盘及日志保留。行内「设置」可单独关闭该后台的日志，保存后运行中的进程在下一次写日志时应用新设置。

启动按钮运行该账号已配置的后台任务，停止按钮会等待进程退出。主界面运行时会执行计划，固定时刻和手动暂停保存到数据目录。手动停止后，计划会等到下一个运行窗口或重启时刻。

## 云端方案

「账号设置 → 挂机 → 基本设置」可选择配置来源，旧账号和新账号默认用「本地」。选中一条已保存的本地方案，点「上传云端」即可发布整套配置。云端同名时会提示是否更新。上传成功后当前账号仍使用本地，切到「云端」并选中方案、保存账号设置后，新启动的后台才会读取云端方案。切回本地后恢复该账号原先保存的本地配置。

同一个云库的客户端都能编辑方案。云端方案把打怪、复活、清包路线、技能、怪物规则、绕障和所用地图的手绘雷达配置存为一份完整版本。启动时下载并使用一个版本，断网时用该方案的最近一次缓存。两台电脑同时修改同一方案时，需要先核对新版才能提交，保存失败的编辑可另存为本机草稿。「历史版本」可恢复内容并生成新版本，「另存到本地」可创建独立的本地自动化方案。

定时规则和日志设置可随方案保存。要在当前电脑应用它们，请在绑定云端方案时勾选「应用此方案的定时、日志和全局设置」。在计划执行电脑上勾选即可。账号登录凭据、硬件绑定和本机目录按电脑设置。

### 服务端部署和客户端连接

`Wow.Cloud.Server` 是独立的 .NET 10 ASP.NET Core 服务，通过 SQLite 保存方案和历史版本。请把 `Cloud__Database` 指向服务账号可写的持久化目录，例如 `D:\WOWwowCloud\plans.db`。每台客户端使用一个独立的随机令牌，服务端以 `Cloud__Clients__<电脑名称>` 配置，令牌至少 32 字符。使用 HTTPS 对外提供服务。若由同机反向代理终止 TLS，代理向服务端设置 `X-Forwarded-Proto: https`。

客户端启动前设置 `WOWWOW_CLOUD_URL` 为服务根地址、`WOWWOW_CLOUD_TOKEN` 为这台电脑的令牌，再重新启动 WOWwow。配置留空时可继续使用本地模式。客户端与后台从进程环境读取这两个值。

```powershell
dotnet publish Wow.Cloud.Server -c Release -o artifacts/wow-cloud-server
```

本机开发可以绑定 `http://127.0.0.1:5086` 并设置 `Cloud__AllowLoopbackHttp=true`。测试用例如下，测试会在回环地址启动临时服务并创建独立数据库。

```powershell
dotnet build WOWwow.sln -c Release
dotnet run --project Wow.Tests -c Release --no-build -- --test-filter 云配置
```

两台电脑验收时，用 A 上传一套本地方案，确认 A 仍选中「本地」。用 B 绑定并修改云端方案的路线和技能。A 绑定同一套方案再启动，后台日志中的 `worker.cloud_plan.loaded` 应记录新版编号。断开云端后再次启动应记录 `fromCache=true`。切回「本地」后应使用原来的本地配置。

## 硬件配置

1. 在主界面添加账号后，从「全局设置」打开硬件配置窗口。左侧列表跟随主界面账号，选中账号后点击「刷新 DMA」查看当前在线的 FT601 USB 设备。
2. 选择 USB 设备，填写实际对应的 `fpga://devindex=N`，以及 KMBox Net 的 IPv4、端口和 8 位十六进制 MAC ID。
3. 点击「联通测试」，分别查看 DMA 端点打开和 KMBox 协议握手结果。测试结果对应所选读取编号及网络地址。USB 物理设备与读取编号的对应关系按实际接线确认。
4. 点击「保存配置」更新选中账号的设备参数。账号列表无需另存。在主界面删除账号时，会一并删除该账号独享的硬件配置。

已停止的账号可以保存相同的 USB 设备、读取编号和 KMBox。每个账号独立保存，修改或删除一个账号不会改动其他账号的参数。例如甲、乙需要互换 0、1 号，先停两个账号，把甲改成 1 保存，再把乙改成 0 保存。设备下方的「已绑定」只提示哪些账号保存过当前选择。

同一套设备同一时间只能由一个账号使用。运行中的账号或活跃租约占用的 USB 设备和读取编号会从下拉框隐藏。设备释放后点击「刷新 DMA」即可重新选择。保存或启动时如果与本机运行中的账号冲突，提示会指出占用账号和冲突项。KMBox 的 IP 和端口相同，或 MAC 相同，都视为同一台设备。

DMA 枚举使用 Windows 设备信息，联通测试按编号打开并关闭 FT601 驱动通道。KMBox 测试只做协议握手。默认沿用同机 Roadhog 的 DMA 占用记录及 KMBox 端点、MAC 互斥锁，避免同时探测正在使用的设备。设置 `honorRoadhogHardwareLocks` 为 `false` 可使用本项目自己的占用记录和锁。[FTDI D3XX 接口文档](https://ftdichip.com/wp-content/uploads/2020/08/AN_379-D3xx-Programmers-Guide.pdf)

## 产品配置

将 [产品示例](examples/product.example.json) 复制为程序目录下的 `product.json`，可填写产品名、包标识、程序文件名、数据目录和授权服务。可执行文件名由 [发布脚本](Build/New-Release.ps1) 同步写入配置。`WOWWOW_DATA_ROOT` 可覆盖数据目录，默认写入 `%LOCALAPPDATA%\WOWwow`，更新源按安装目录配置。

部署时可用下列环境变量覆盖产品和数据配置。相对路径以安装目录为基准。授权超时支持秒的小数，非法数值保留配置值。

| 用途 | 环境变量 |
| --- | --- |
| 数据、配置、账号、日志路径 | `WOWWOW_DATA_ROOT`、`WOWWOW_CONFIG_ROOT`、`WOWWOW_ACCOUNT_CONFIG_PATH`、`WOWWOW_LOG_DIRECTORY` |
| 授权服务器、凭据及离线授权文件 | `WOWWOW_LICENSE_SERVER_URL`、`WOWWOW_LICENSE_CREDENTIAL_PATH`、`WOWWOW_OWNER_LICENSE_GRANT_PATH`、`WOWWOW_LICENSE_PUBLIC_KEY_PATH` |
| 请求时间、心跳及重试 | `WOWWOW_LICENSE_REQUEST_TIMEOUT_SECONDS`、`WOWWOW_LICENSE_HEARTBEAT_SECONDS`、`WOWWOW_LICENSE_HEARTBEAT_RETRY_COUNT`、`WOWWOW_LICENSE_HEARTBEAT_RETRY_DELAY_SECONDS` |
| 全局日志开关 | `WOWWOW_ENABLE_LOGGING`，为 `true`、`false`、`1`、`0`、`on` 或 `off` 等 |

默认安装可运行本地示例任务。启用 `requireAuthorization` 后，程序先验证授权，再打开主界面。已有有效的机器码授权或 CDK 会话时直接进入，未授权时显示激活窗口。主界面持有授权会话并负责续期，授权失效或主界面退出时，已启动的后台会结束。在线授权要求配置 HTTPS 服务，使用 `api/activate`、`api/login` 和 `api/heartbeat`。离线授权公钥 `license-public.pem` 和签发文件 `owner-license.json` 放入数据目录的 `config`。

```powershell
dotnet run --project Wow.Tools -c Release -- license-key artifacts/example-license-keys
dotnet run --project Wow.Tools -c Release -- device-id WOWwow
dotnet run --project Wow.Tools -c Release -- license-grant WOWwow <设备摘要> <离线私钥> <新授权文件>
dotnet run --project Wow.Tools -c Release -- migrate-kmbox <旧硬件配置> <新配置文件>
dotnet run --project Wow.Tools -c Release -- schedule-next examples/schedule.example.json
dotnet run --project Wow.Tools -c Release -- kmbox-diagnose <硬件配置> examples/kmbox-diagnostics.example.json
```

主程序支持 `--hardware`、`--discover-devices`、`--device-id`、`--list-processes <名称>`、`--decode-log <输入> <输出>` 和 `--pick-key [当前键位]`。`--worker-start <GUID>`、`--worker-status <GUID>` 和 `--worker-stop <GUID>` 可从命令行验证示例后台。开启授权时，命令行可查询和停止后台。

用 `WOWwow.Hardware.exe --decode-log latest.log decoded.jsonl` 解码日志。输出路径必须尚不存在，原文件保持不变。旧版 JSON 和 R1 可以混合读取。遇到无法解析的行，程序继续导出后面的有效记录，在标准错误中报告跳过的总数和前 10 个原文件行号，并返回退出码 1。此时输出只包含可读部分。全部解码成功时退出码为 0。

`kmbox-probe` 只测试连通性。`kmbox-diagnose` 执行 JSON 计划中的真实输入指令并报告指针采样，适用于明确指定的设备和操作窗口。

## 构建和测试

```powershell
dotnet restore WOWwow.sln
dotnet build WOWwow.sln -c Release --no-restore
dotnet run --project Wow.Tests -c Release --no-build
dotnet run --project Hardware.Dma.Tests -c Release --no-build
dotnet run --project Hardware.KmBox.Tests -c Release --no-build
dotnet run --project SkillScheduling.Tests -c Release --no-build
dotnet run --project Wow.Updater.Tests -c Release --no-build -- --probe-client Wow/bin/Release/net8.0-windows
```

`.\Build\Test.ps1` 可依次运行全部测试，配合 `-OldClientDirectory` 和 `-NewClientDirectory` 可用两份发布目录测试实际签名升级和回滚。主项目测试支持 `--test-filter <名称片段>`。

启动文件为 `Wow\bin\Release\net8.0-windows\WOWwow.Hardware.exe`。`Build\New-Release.ps1 -Version 1.0.0.0` 在项目的 `artifacts` 目录生成安装目录和 ZIP。签名更新和静态发布的参数见 [更新器文档](Wow.Updater/README.md)，源码对应关系见 [迁移清单](MIGRATION.md)。

单独存放的地图包在 `artifacts\protected-rebuild\maps`。需要携带地图时，把 `navigation-data.zip` 放到 `WOWwow.Hardware.exe` 同级，`navigation-maps.json` 是配套的地图清单。

原有硬件验证记录为 2026-11-29 实机识别到 8 个 FT601 USB 设备。空闲的 `fpga://devindex=4` 驱动通道打开、关闭成功，同套 KMBox 返回有效协议握手。
