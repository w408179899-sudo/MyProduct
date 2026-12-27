# 2026-12-23 Game.dll 静态兼容性复核

桌面 `C:\Users\GoldGiven\Desktop\aion\Game.dll` 已更新，但当前 Roadhog 使用的地址和已覆盖对象访问布局没有变化，不需要修改现有读取器的偏移。此次补充新构建的静态证据和可复核脚本，运行时代码保持原样；没有推送、桌面部署或游戏实测。

## 样本身份

| 项目 | 样本 |
|---|---|
| 新 DLL 文件版本 / 产品版本 | `1926.1027.1215.7456` |
| 新 DLL SHA-256 | `46b05d9da81e38860181f24734e7fee99b55bd407c2d32a5d5396a5197ee3814` |
| 架构 / ImageBase | x64 / `0x180000000` |
| PE TimeDateStamp | `0x6B20E00B`（2026-12-15 06:36:59 UTC；PE 字段，不是本次验证时间） |
| SizeOfImage | `0x1431000` |
| 旧数据库 | 桌面 `aion/Game.dll.i64`，仅打开隔离副本，不保存修改 |
| 旧数据库记录的原始输入 SHA-256 | `834300c2a85b6427de2d4a4be2931ff2ea59fd70f48f31754f5c2181753bd786` |

旧数据库的输入指纹与仓库既有登录、兑换功能证据一致。本次没有旧磁盘 DLL，基线字节来自旧数据库；输入指纹不能独立证明数据库从未被打补丁。没有把旧数据库冒充新 DLL 的数据库。REA 对新 DLL 单独建立分析，并独立核实 `Game.dll+0x1C6820` 返回 27。

## 静态结果

原始首段 RVA 范围为 `[0x1000, 0xE23000)`。比较该范围内旧数据库记录的 17,384 个函数，函数范围合计 6,917,897 字节：

- 14,214 个函数逐字节相同。
- 3,170 个函数存在变化，全部差异是 8,259 个 `call rel32` 的目标操作数；其中 33 条保留原有的单字节前缀。
- 只允许旧、新目标均位于比较段之外且 opcode、前缀、地址、指令长度均不变的调用操作数变化。整段函数字节再次比较，不能漏掉反汇编未解码的尾部。
- 没有额外差异：已覆盖函数中的成员偏移、RIP 相对地址、常量、分支和读取宽度均未发现变化。共提取 104,855 条 RIP 相对引用。
- 扫描 `Infrastructure/Vmm`、`Infrastructure/Login/Native` 和 `Infrastructure/GameSessions` 中现有地址字面量，得到 59 个全局地址及两个背包方法地址，共 61 个；59 个全局地址都有原位 RIP 引用，样例指令及源码位置写入证据。
- 61 个地址处的连续 16 字节均与基线相同。两个背包方法仍分别是 `mov eax,27; ret` 与 `mov eax,28; ret`。数据初值相同本身不能证明运行时值正确，需要结合代码引用及场景验证。

已覆盖读取包括角色/目标、世界对象、队伍/标记、地图/频道、采集、HP/MP/DP、镜头、技能/快捷栏、物品/静态索引、窗口表、登录、光标和视口。派生窗口槽位和字段复用原有基址及成员偏移；本次没有绕过 Provider 或增加业务直接读取。

完整机器可读结果见 [static-comparison.json](evidence/game-dll-2026-12-23/static-comparison.json)。它保留样本身份、计数、每个源码地址的位置和指令样例，以及调用差异样例。复核程序见 [verify_static.py](evidence/game-dll-2026-12-23/verify_static.py)。

## 复核方式

使用已有的 IDA idapro 和 Capstone 环境。命令在 `C:\D\Develop\MyCode\Tool` 执行；脚本只读文件，复制数据库后打开，不加载或运行游戏 DLL。输出应写入隔离路径，再与已保存证据比对。

```powershell
$env:IDADIR = 'C:\D\IDA_pro'
$env:PYTHONDONTWRITEBYTECODE = '1'
C:\D\tuoKe\rea-ida-bridge\Scripts\python.exe `
  Roadhog/docs/evidence/game-dll-2026-12-23/verify_static.py `
  --baseline C:\Users\GoldGiven\Desktop\aion\Game.dll.i64 `
  --binary C:\Users\GoldGiven\Desktop\aion\Game.dll `
  --repository . --output .tmp/aion-static-recheck.json
```

该脚本针对本次原始首段布局，不是自动适配任意新客户端的解析器。后续新样本应重新核对输入指纹、比较范围与地址清单，不应仅沿用此次结论。

## 构建与测试

```powershell
dotnet build Roadhog.Tests/Roadhog.Tests.csproj -c Release `
  --artifacts-path .tmp/aion-update-20261223/build `
  -p:RoadhogSkipDesktopCopy=true --nologo -v:minimal
dotnet .tmp/aion-update-20261223/build/bin/Roadhog.Tests/release/Roadhog.Tests.dll --test-filter=decoder --test-workers=1
dotnet .tmp/aion-update-20261223/build/bin/Roadhog.Tests/release/Roadhog.Tests.dll --test-filter=business --test-workers=1
dotnet .tmp/aion-update-20261223/build/bin/Roadhog.Tests/release/Roadhog.Tests.dll '--test-filter=dma snapshot' --test-workers=1
C:\D\tuoKe\rea-ida-bridge\Scripts\python.exe -m unittest discover `
  -s Roadhog/docs/evidence/game-dll-2026-12-23 -p test_verify_static.py -v
```

Release 构建通过，0 warning / 0 error。三个筛选分别通过 18、8、8 项，目录注册用例重合一次，合计 33 个不同用例。覆盖现有解码器、正式快照、冷启动、部分读取、换会话、业务层禁止访问原始 API 等边界。静态复核器另用七种合成场景验证：允许普通及带前缀的外部调用目标变化，拒绝成员偏移、RIP 地址、对话框 ID、未解码尾部和内部调用目标变化。

本次未比较旧数据库中首段之外的 8,260 个函数，未证明变化后的调用目标语义等价，也未核实服务器行为、新资源或当前运行游戏进程。实机角色数据、登录及各业务场景仍待使用新客户端验证；静态兼容性不等于实机通过。
