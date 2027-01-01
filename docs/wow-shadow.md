# WOW 离线影子回放

在仓库根目录完成 Release 构建后运行合成样本。

```powershell
$w = 'AIEngine.Worker/bin/Release/net8.0/AIEngine.Worker.dll'
dotnet $w compare-wow --manifest docs/implementation-v1/wow-shadow-v1.json --input docs/implementation-v1/combat-shadow.jsonl
```

清单中的 101、102 只用于夹具。接入其他导出前，根据宿主配置登记实际候选 ID，变更清单 ID 和构建标识。引擎按项目、场景、影子组、字段类型和单位校验。所有时间来自同一单调时钟，Hz 为每秒刻度数。deadline 为绝对截止刻度，最大窗口由清单约束。

每行包含 row 和可选 suggestion。宿主负责保证 observation 取自 Provider 发布的同会话正式快照，baselineSource 仅接受 mechanical-only。origin 声明无法独立证明采集来源。receipt 是宿主核验后已有的提交记录，必须关联实例、会话、快照、决策和时钟。重复决策或重复回执整组排除。缺失能量和连击点用 null 表示，适配器生成对应的 knownBy 布尔字段。已知的零值保留。仅向建议器传递状态与合法候选。

命令回放文件中已有的建议。程序接入可向 CombatShadow.CompareAsync 提供 IAdvisor。两次比较共享同一份只读提交记录，摘要覆盖实例、会话、请求和提交技能。sameRecordedSequence 仅验证这些记录未变，不能证明现场执行一致、建议被采纳或收益提升。夹具应排除 1 条来源未知的记录，剩余 2 条中有 1 次建议分歧、0 次提交偏离机械基线。

旧 combat-training-v2 导出使用 audit-wow --input 单独审计。缺失正式快照与回执链的历史数据不能直接转换成上述格式。两个命令均不创建训练标签，不连接客户端。
