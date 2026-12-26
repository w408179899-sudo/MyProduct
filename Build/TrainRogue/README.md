# 盗贼战斗耗时与技能组合模型

## V2 出招期间的生命值百分比

训练文件的 `Timeline.Observations` 按 `StepIndex` 关联动作。新版本每条观察都导出以下两项，旧版 V2 可同时缺省。导入器会根据前后帧核对已提供的值。

- `TargetHealthLossPercent` 等于 100 ×（出招前目标生命值 − 反馈时目标生命值）÷ 目标最大生命值，四舍六入五取偶保留六位小数。数值 25 表示目标满血的 25%。回血为负，无变化为 0，缺少前后读数或最大生命值不一致时为空。该值可能包含普攻、持续伤害、治疗和其他来源。
- `SpellDamagePercent` 表示可独立归因的技能伤害占目标最大生命值的百分比。当前 `SpellDamage` 为空，`DamageSource` 为 `unknown`，因此此项也为空。不要用前一项填充此项。现有耗时和序列拟合仍使用原有标签。

可选的 `RecentLoss` 保存出招前的短期估算。`BuilderPercent` 对应邪恶攻击，`FinisherPercent` 对应当前连击点的刺骨。两项均以目标最大生命值的百分比表示，缺少可靠估算时相应字段为空，两项都为空时省略整个对象。可按同一步的 `TargetHealthLossPercent` 和 `Feedback` 回看结果。`kill_pending` 只表示等待反馈时战斗结束，无法证明该技能击杀。导入器校验估算范围，离线耗时拟合继续使用原标签。

其他职业的普通攻击技能也可记录以下 V2 可选字段。旧数据缺省时保持未知。

- `SkillGroup` 为规范化技能名的 16 位十六进制摘要，按职业分开使用。同名不同编号可共用短期样本，导出不含原始名称。
- `RecentSkillLossPercent` 为实际出招前该技能反馈窗口的保守净掉血估算，按目标最大生命值计算。结合 `Before` 的血量和 `TargetHealthLossPercent` 可回看预估和结果。不能作为单招归因伤害。
- `DelayedCast` 为真表示观察到读条或引导，排除在短窗口统计之外。
- `Actions` 的 `closer` 对比用技能摘要标识选项。对应的 `Steps` 记录原定、建议、实际技能编号和是否换招。离线工具可校验并统计这些职业的记录，盗贼专用的耗时与序列拟合仍只使用盗贼数据。

## 安装包内的模型

`Wow/Wow.csproj` 把训练好的参数作为资源 `Wow.RogueBaseline.json` 编译进主程序集。发布包里无需 Python、训练器、外置模型或训练数据库。客户端用 C# 本地推断。用下面的命令在解压后的程序目录执行自检，无需进入游戏。

```powershell
& .\WOWwow.Hardware.exe --verify-combat-model | Out-String
```

自检从正式程序集读取权重，对固定的两星状态执行一次预测，并输出模型名称、训练样本量、资源 SHA-256、两个耗时估值及该状态是否通过干预条件。`trusted=false` 表示此场景沿用配置。发布脚本在打包前运行此检查并核对源模型和内嵌资源的哈希。

自检还会在内存里运行一次阶段决策、更新、序列化、恢复及损坏数据检查。输出的 `onlineRoundTrip=1` 是自检样本，退出即丢弃，不会进入实战历史。

从 1.0.12.1225 起，同时内嵌 `Wow.RogueSequences.json`。自检核对 `combat-sequence-v1` 的版本、资源哈希、样本和组合数量，在内存中验证有历史前缀的排序、保存与重载。两种模型使用同一批来源，样本数有重叠，不能相加当作独立战斗量。

## 运行方式

桌面端挂机 Worker 在共享配置目录的 `combat-learning.db` 保存战斗，与 `camp-npcs.json` 同目录。只消费 Provider 已发布的正式快照。内嵌两招模型提供初值，`combat-policy-v1` 从各阶段的真实机会学习。角色存档按账号、角色、职业及基础版本隔离。常规启动优先恢复已提交的存档，缺少旧版两招存档时最多重放 7 天内 512 场匹配历史。成功保存后直接恢复长期统计。整场明细滚动保留 7 天，过期不清空模型。客户端不会改写程序内嵌的权重。

`RogueHistory` 用账号配置 ID、角色 ID 和基础模型内容共同生成的 SHA-256 指纹关联战斗。表中不写账号名和角色名，旧记录没有指纹就不参与恢复。模型内容变更会生成新分区，防止把已经合并进模型的旧训练批次再次计入。缺少数据库或历史记录时直接使用内嵌权重。数据库故障时丢弃本次局部恢复结果，重新使用内嵌模型。

启动进程前可设置环境变量 `WOWWOW_COMBAT_LEARNING`。修改只在新 Worker 启动后生效。

| 值 | 效果 |
| --- | --- |
| `off` | 关闭采集和学习。未知值也按关闭处理 |
| `collect` | 只记录原脚本战斗 |
| `shadow` | 本地预测并增量更新，保持原脚本决策 |
| `adaptive` 或未设置 | 分阶段预热、低风险试用和对照。符合条件后才能改变选怪、接近、起手、近战、等待或残血追击。缺少证据时沿用配置 |

旧两招模型的提前刺骨仍要求动态行为开启、终结倾向大于零、优先级为刺骨 6760 再邪恶攻击 1757、能量消耗分别为 35 和 45、两招均可用。组合决策可比较邪恶攻击 1752 或 1757 与刺骨 2098 或 6760 的合法后续。投掷 2764 只在原配置允许时参与。所有建议继续服从原执行器的发键前核验和反馈。程序不按掉血量猜星数。详情见[分阶段学习与验证](../../docs/game-data/combat-learning.md)。

在账号主界面选中一个账号，点击「战斗学习」。运行时可查看最近 12 场、已记录和已学习数量、建议与实际确认、耗时及版本。停机后可冻结、恢复学习、回退策略、重置单个角色或导出脱敏诊断。回退后保持冻结，核实情况再恢复。

## 记录与排查

1.0.13.1225 的账号战斗学习界面在组合步骤中区分「少攒一星试用」和「少攒一星对照」。`--verify-combat-model` 新增 `guidedRoundTrip=1`，从程序内构造的测试样本验证一次分配、额度扣减和加载。真实挂机记录不参与自检。

- `combat.learning.choice` 中 `reserved` 表示本阶段按原配置打，给后续技能留出比较机会。只有 `guided=true` 才实际进入新机制的随机分配。分到 `control` 时继续常规出招。
- `combat.learning.sequence` 的 `localBuilders` 是附近状态下的已确认邪恶攻击数量，`localFinishers` 是本人在多一星时已确认的刺骨数量，`followups` 是对应最大血量档下有邪恶攻击前序的记录。三者均按技能与装备隔离。`credits` 表示分配前的额度，换招后清空同组共享额度。
- `suggested` 是该记录所属模型的建议。判断真实执行应同时核对组合记录的 `Selected`、`Actual`、对应动作的 `Intervened` 和 `Feedback`。试用一个未知动作时，原有耗时预测仍可能偏向常规打法。
- `combat.learning.sequence_blocked` 记录临发复核未通过的原因。`InspectCombatEvolution.py` 的 `sequence_learning.discovery` 分开统计分配、提交、游戏确认、仅计时和状态变化。比较时按分配方式和概率分组。
- `combat.learning.comparison` 记录提前一星比较的结算。检查 `accepted`、`trials`、`controls` 和 `complete`。只有完整、干净且技能确认的可比结果才参与本版组合晋升。`sequence_learning.discovery.progress` 按时间窗、怪物和完整决策条件继续细分。`observed_baseline` 来自自然原招，只作参考，不能充当随机原招组 `control`。
- 起手改为接近怪物时，`battle.interventions` 只统计改动的实际技能，可能为零。检查 `choice` 的 `stage=opening`、`selected=approach`、时间线对应动作的确认以及首个提交技能。近战后投掷转身复核被拦截时检查 `combat.learning.throw_blocked`。

- `combat.learning.profile`、`catalog`、`equipment` 标识恢复和当前能力。`choice` 记录阶段、候选建议、选择概率及推断耗时。`cycle` 记录分段成本、有效性、试用、晋升和撤回。以 `store_closed` 及下一次加载验证实际持久化。
- `python -B Build/InspectCombatEvolution.py <数据库路径> --window-minutes 60 --min-samples 8` 只读汇总同期分组、行为多样性、风险、缺失标签和样本不足。旧数据不补标。模型未取得同条件对照时不能报告提速。

- `combat.learning.started` 输出职业、模式、策略和初始样本量。日志中的 `samples` 是出招数，同一场可以产生多条。
- `combat.learning.resumed` 输出基础样本数、重放场次、增量样本数及跳过的异常记录数。`combat.learning.resume_failed` 表示读取历史失败。
- `combat.learning.decision` 记录重点场景的 `baseline`、`suggested`、`spellId`、两种技能的覆盖量与估算耗时。0 表示无建议或未提交。`missing_arm` 表示缺少另一种选择，`sparse` 表示样本少，`uncertain` 表示两者差异不够确定。实际换招看 `intervened`。技能生效另看 `skill.rogue.decision` 和同场后续反馈。
- `combat.learning.battle` 记录结局、战斗时间、追击时间、排除条件、学习条数和换招次数。没有输入回执、交叉自卫、争抢、观测到回血等情况按保守规则排除。追击时间仅含近战出招后的跟随调用，无法单凭距离认定怪物逃跑。
- `combat.learning.store_ready` 和 `store_closed` 可核对数据是否真正写入。`store_failed`、`disabled` 以及 `dropped` 非零时检查日志和本机存储。数据库忙时队列最多保留 64 场，写满后丢弃新记录并在结束时报告。每场最多保留 128 步，超过后排除整场训练。
- `Battles` 使用随机战斗编号，`Steps` 保存输入前的状态和反馈。打开数据库后随写入滚动清理七天前的明细，`MonsterProfiles` 按怪物模板和等级保留样本数及最大生命值汇总。离线训练只用明细。需要跨周复训时在到期前通过 SQLite 备份接口做快照，保留原始批次。运行中直接复制主文件可能漏掉 WAL 中的记录。

用 `python Build/InspectCombatLearning.py <数据库路径>` 只读检查记录质量。追加 `--compare <另一份数据库路径>` 可比较相同角色等级、职业和怪物条件的观测值。

## 离线训练

在仓库根目录运行 PowerShell。训练器与正式程序编译同一份 `RogueLearningModel.cs`。以下命令把结果写到隔离目录，保留现有内嵌版本。

```powershell
$out = ".artifacts/rogue-fit"
dotnet build Build/TrainRogue/TrainRogue.csproj -c Release --artifacts-path $out
$trainer = "$out/bin/TrainRogue/release/TrainRogue.dll"
python Build/TrainRogue/test_train_rogue.py $trainer
$batch = (Get-ChildItem .artifacts/combat1225/*.jsonl).FullName
dotnet $trainer "$out/candidate.json" @batch
```

也可以把一个或多个真实 `combat-learning.db` 文件路径追加到最后一条命令，或仅使用数据库。每次从原始样本重新拟合。按战斗 ID 和同一时段的动作指纹排重，避免合并重复备份时多次计入同一动作。原始数据留在本机。验证完候选模型后，用它更新 `Wow/Core/Skills/RogueBaseline.json` 并重建主程序。

从 1.0.15.1225 起，客户可在「战斗学习」选中角色，点击「导出训练数据」。只接收客户同意用于训练的 `*.jsonl.gz` 文件。无需上传整个数据库或运行日志。导出保留战斗结束时间、随机战斗编号、游戏时钟、战斗条件和反馈，装备与决策分组号仅在本文件内有效。普通日志里的 `combat.learning.*` 事件仍不作为训练输入。

将文件放入独立的 `training-inbox` 目录。使用上面编译的训练器分别拟合两种候选模型。

```powershell
$logs = (Get-ChildItem -LiteralPath .\training-inbox -Filter '*.jsonl.gz' -File).FullName
dotnet $trainer "$out/candidate.json" @logs
dotnet $trainer --sequences "$out/sequence.json" @logs
```

1.0.16.1225 保留近战攒星和终结的选项，补充投掷起手距离、接近耗时、追击条件和决策原因。已收到的 1.0.15.1225 文件仍可用于当前两种训练，旧文件丢失的决策细节需从原库重新导出。数据库和客户文件按随机战斗编号去重。不同战斗即使时间、帧号、血量和技能相同也保留。只有缺少统一编号的旧探针才做近似匹配。

1.0.17.1225 起每行一个 `combat-training-v2` 战斗对象，末行 `combat-training-end-v2` 含总行数。新版训练器同时接收 V1 和 V2 文件。不要解压拼接或改名为旧探针日志。单行上限 1 MiB，单包解压上限 512 MiB。文件残缺、版本不匹配、计数错误、拟合步骤缺少必要字段或候选与已确认技能不符会中止导入。当前只拟合盗贼两招与连招，其他职业和争抢等记录不进入拟合。使用独立客户与时段的样本验证后再决定是否替换内置模型。

1.0.18.1225 的导入器会核对 V2 出招前后快照、动作字段和净变化。若同一战斗编号在客户包中的职业、怪物、时间或关键动作数据互相冲突，整批导入失败并保留原输出。旧版的非击杀标签差异不影响导入。含新版快照的战斗中，实际出招缺少输入回执时整场跳过，历史记录沿用原有门槛。

1.0.19.1225 起，V2 动作记录增加提交技能及补按回执。RetryCount 只统计首次发键之后的补按。没有这一字段或值为空表示未记录。训练器会核对补按次数、最后补按与反馈的先后顺序，拒绝技能编号不匹配或有未确认补按却标记为干净的记录。同一动作的多次发键只贡献一次样本。

1.0.20.1225 起，导出阶段也会校验 V2 观测数据。直接读取数据库会检查已关联的战斗时间线。客户文件与数据库同时输入时，同一场有效盗贼战斗的候选技能集合等训练字段必须一致。出现冲突时保留各份原始文件，核对来源后重新导出。耗时和序列训练都跳过超过 10 分钟的战斗。仅用于耗时的收尾动作也必须属于离线序列模型支持的技能。

多职业检查可使用下列命令。输出按职业、角色等级、怪物编号、技能编号分组。只统计无干扰击杀中有输入回执和确认反馈的动作，缺少等级或怪物编号时跳过。结果仅用于检查数据覆盖率，不参与出招。

```powershell
$logs = (Get-ChildItem -LiteralPath .\training-inbox -Filter '*.jsonl.gz' -File).FullName
dotnet run --project Build/TrainRogue -c Release -- --class-stats @logs
```

新记录以 `Timeline.Observations` 的 Before 和 After 为准。Power 保留原始资源类型、当前值和上限。EffectsIndex 指向同场 Effects。字段为空表示未采到或不适用。目标血量差与净资源消耗不能直接作为技能实际伤害与技能消耗。详见 [战斗日志字段与验证](../../docs/game-data/combat-learning.md)。

旧版 JSONL 按行读取。输入文件缺失、数据截断、缺少必填字段或中途读到不支持的 combat.learning.* 事件时，训练器返回退出码 2，保留原模型。遇到这类事件请改用对应的 combat-learning.db 或从脚本导出的训练文件。

## 技能组合训练

在仓库根目录执行，示例路径需替换为已获准使用的原始记录和隔离输出目录。

```powershell
dotnet build Build/TrainRogue/TrainRogue.csproj -c Release --artifacts-path .artifacts/fit
$trainer = '.artifacts/fit/bin/TrainRogue/release/TrainRogue.dll'
dotnet $trainer --sequences .artifacts/fit/sequence.json 'path/to/combat-learning.db'
python -B Build/TrainRogue/test_train_rogue.py $trainer
```

按整场时间排序。前 80% 拟合，后 20% 固定模型检查预测覆盖、历史命中和误差，最后合并重训。出厂文件只含聚合结果。无确认、重复、失序、超过 8 秒、血量回升等情况会切断连续招式。已确认动作可作为后续招式的历史，最长保留三步。若最后一个动作收到输入回执，同目标在 1 至 1000 毫秒内确认死亡且仍待技能反馈，保留 `kill_pending`，单列耗时标签。旧日志缺少回执时跳过这类样本。

用 `combat.learning.sequences` 查看内置及本地样本数，`sequence` 查看组合候选、排序与选招，`sequence_state_changed` 标记发键前状态变化，`sequence_result` 查看战后新增、仅计耗时的累计数量和实际确认结果。只读审计输出的 `sequence_learning` 分开报告获准换招、实际提交、游戏确认、状态变化与耗时标签。

## 两招耗时回归的适用范围

- 当前仅覆盖邪恶攻击 1757、刺骨 6760。SQLite 输入须是无争抢、确认击杀的盗贼战斗，只接受当时属于候选集合的已确认动作，或有明确输入回执、时序有效且距击杀 1 至 1000 毫秒的最后一条 `kill_pending` 动作。旧版隔离探针只接收已确认动作，要求同轮双技能已绑定、最大血量存在、目标一致。旧探针缺少完整候选集合和争抢标记，限用核对过角色及战斗条件的原始日志。
- 标签是提交动作到同目标确认击杀的毫秒数，包含普攻、后续技能和确认延迟。排除超过 60 秒的异常值，按 8 秒截尾来限制偶发追击对均值的影响。结果不用于计算单次技能伤害。
- 分别为两种技能训练岭回归。输入为常数项、剩余血量、剩余血量占比、最大血量、能量和连击点。每个技能独立拟合六个权重，离线与在线训练共用同一份代码。每次有效反馈更新正规方程并重新求解。文件首行数组记录格式版本、两个技能 ID 与样本数，接下来两行分别保存技能 ID、特征内积矩阵的下三角、特征与标签的内积以及权重。后续各行保存分组计数、均值与离均差平方和。载入时会核对权重与统计量。
- 候选决策限于 2 至 3 星，能量至少 45，怪物最大血量 200 至 399，剩余血量不超过 48 且不超过 20%。同类条件下两种动作各至少 8 条观察，实测耗时差需大于 100 毫秒加两倍估计标准误。回归预测和分组实测必须方向一致，预测差超过 100 毫秒，否则返回 `disagreement`。即使模型能对未见过的状态给出估值，也不能凭估值单独授权换招。
- 按完整战斗的结束时间划分前 80% 训练和后 20% 留出，报告已覆盖动作上的耗时平均绝对误差，以及仅按技能估算的对照误差。评估结束后用两部分合并生成候选文件。只观察到实际执行的动作，无法推断换招一定更快。上线前还要做同条件实机对照。
