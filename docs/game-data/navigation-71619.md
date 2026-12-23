# 71619 客户端静态数据与寻路

## 2026-12-23 国服构建核对

官方 wowf `1.60.1.71619` 的 BuildConfig 为 `2544a6cbf19971cf97258bcc87b3285c`，根清单内容键 `f61686def5abb32f789b2727d9bda249`。核验构建配置、安装清单、编码块及下载内容的既有摘要校验后，与 [71542](navigation-71542.md) 根清单比较。

两版均有 2,433,339 条根记录；26 个分组、63 个 FileDataID 涉及 135 条内容变化，没有新增或删除记录。所检查的 17 类表中，ItemModifiedAppearance、ItemAppearance、SpellPower、SpellCooldowns、SpellEffect、ItemSparse 和 SpellName 有变化。Map、Creature、Item、TaxiPath、TaxiNodes、SpellRange、SkillLine、SkillLineAbility、FactionTemplate 和 Faction 未变。运行时数据仍来自正式快照，不把旧静态表内容写回目标机。

既有 71139 地图包覆盖 69 张地图，18,516 项资源逐项匹配新根清单，无缺失或变化，继续沿用。80 张地图登记中可对照的 78 个 WDT 没有变化；地图 13（FileDataID 857697）及 3109（7937200）的 WDT 仍未找到，未据此补造地图数据。

机器可读结果见 [静态资源核对](evidence/client-71619/static-resources.json)，包括变化表的前后内容键、全部变化 FileDataID、地图包摘要核对和缺失项。当前客户端指令、只读样本和限制见 [71619 客户端读数](client-71619.md)。本次没有进行游戏内寻路验收。

## 2026-12-23 当前客户端重新导出及 Debug 目录替换

用户将本机安装更新到 71619 后，`.build.info` 的 active wowf 与 EXE 均为 71619。从当前 CASC 重新导出 69/80 张地图、18,516 项资源。几何未变化，因此保留 `WowNavigationMaps.DataBuild=71139` 和原地图包格式，继续兼容用户已保存的雷达地图、障碍与缓存；没有仅修改 ZIP 版本号。

按用户「直接替换」指令，在 `Wow/bin/Debug/net8.0-windows` 更新当前 Debug 程序，并放入新 `navigation-data.zip`、`navigation-maps.json`。地图 ZIP 为 1,088,909,724 字节，SHA-256 `b45279aa5c71fcb58f4dcf55ac12efbaceb0fe875d9fa39e128221f55b73a9ce`，与导出文件一致。原目录的程序文件备份在隔离产物目录，账号、设备和方案配置没有重写。

通过现有 NavigationClientSettings 将全局地图来源从游戏安装目录切到上述 Debug 目录，原来源设置留有备份。部署后直接引用该目录的程序集校验 48 条唯一特征和 11 组布局通过。读取用户截图地图 0 的区域 `X=-6260..-6200, Y=300..380`，取得 12,429 个碰撞三角形、1,260 个雷达地形三角形，解决目录版本校验导致无法加载地形的问题。此项是离线地图读取验证，没有发送游戏键鼠或验证实际走路。

Debug 构建零警告、零错误，界面程序已重新启动。此次交付采用原目录直接替换，没有将另外的压缩包作为运行入口，也没有推送源码。
