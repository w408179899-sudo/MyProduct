# WOW 数据资料索引

客户端基础资料位于 `C:\D\Data\魔兽无限1107`。目录里有 `功能目录` 与 `CALL目录`，多份报告针对 1.60.1.70862。当前项目使用 1.60.1.71309 的布局，入口集中在 [客户端偏移目录](../../Wow/Infrastructure/Vmm/WowClientOffsets.cs) 和 [71309 特征码](../../Wow/Infrastructure/Vmm/Wow71309CodeSignatures.cs)。

| 功能 | 笔记 |
| --- | --- |
| 71309 客户端特征码及实机只读核对 | [71309 客户端读数](client-71309.md) |
| 71309 CASC 资源、地图和寻路包 | [71309 客户端静态数据与寻路](navigation-71309.md) |
| DMA 绑定测试、角色名、等级与职业 | [读取角色资料](character-name.md) |
| 角色背包、普通容器、箭袋、物品表 | [背包与弓箭](inventory.md) |
| 猎人自动穿装、装备提示和换装确认 | [自动穿装](equipment.md) |
| 商人窗口、商品、全部修理按钮 | [商人货物与修理](merchant.md) |
| 角色和宝宝血蓝、光环、坐地与消耗品 | [挂机维护](care.md) |
| 挂机启动、寻路、整备实机验收 | [2026-12-02 挂机实机记录](hunt-live-2026-12-02.md) |

开发前先读相应功能笔记。新增证据记录客户端版本、资料来源、特征码定位、字段含义、能区分边界的样本及待验证内容。地址解析和读取校验留在 Infrastructure，跨账号和会话的数据由 [快照提供层](../../Wow/Infrastructure/Vmm/WowSkillSnapshotProvider.cs) 处理。UI 和挂机脚本使用正式快照。
