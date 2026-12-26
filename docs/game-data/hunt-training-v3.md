# 野外挂机 V3 采集与本地训练

2026-12-25　第一版只记录观测和可选的掉血预测。原战斗 AI 模式、选怪、躲怪、技能和返程逻辑继续生效。没有自动上传。

## 多点挂机换区复核

从 1.0.69.1226 起，配置至少两个打怪区域的多点挂机可以在 V3 文件中记录换区。Search.Area.Current 包含当前区域的配置序号、地图、中心坐标和半径。Next 是本次找不到合适目标时按原顺序指定的下一区域。未导出区域名称。导出包含配置位置，请按授权范围收集。

只使用同会话正式快照。怪物调查版本须晚于本次世界快照并早于承载记录的下一次世界快照，间隔不超过 1500 毫秒。没有额外读取。相同搜索类型下的换区也会触发记录。旧数据和单点挂机缺少区域字段，不推算历史行程。

```powershell
.\TrainHunt.exe import .\feedback.db A .\hunt.jsonl.gz
.\TrainHunt.exe areas .\feedback.db
```

每次发起换区输出一行。Field、Run、Seq 定位出发记录。From 和 To 是两端配置。Departure 表示出发时搜索情况。SearchMs 是两次搜索开始之间的时间，包含路上战斗与等待。SawCombat、Escaped 和 Kills 反映已记录的战斗、避险和击杀。Escaped 仅表示曾处于避险状态。

- candidate 表示在指定区域首次记录到完整搜索且选择了候选怪物。next 表示到了仍未选出合适目标，继续换区。Eligible 是初筛数量，不能当作实际击杀量。前后调查都完整时，Unproductive 分别记为 false 和 true。途中死亡记为 death 和 true。
- 跨地图目的地 otherMap、改到其他区域 redirected、整备 maintenance、调查不完整 partial、过期 stale、掉帧或分组变化 gap、记录结束 incomplete 均保留未知结果。相隔超过六秒或序号不连续不能连接。自由挂机的 EmptySearch 不包含多点换区。
- 这是观测指标。找到目标不保证能击杀，沿途自卫也可能带来收益。当前不据此改变换区顺序。尚需实测不同地图的可用记录覆盖率及换区收益。

### 换区风险模型

1.0.70.1226 支持第 21 项任务 hunt-area-v1。1.0.69.1226 起收集的多点挂机区域记录可用于训练。以同地图、出发调查完整的换区为样本。目的地首次有效搜索有候选记为 0，继续换区或途中死亡记为 1，中断或证据不足保留未知。训练只使用实际指定的目的地。该概率描述空跑或死亡的合并风险，不能单独解释为死亡率或每小时收益。

预测输入为职业、地图、目的地区块（水平 64 码、垂直 32 码）、半径档和两配置中心的水平距离档。不会读取下一次调查、途中位置、战斗结果或后续帧的状态作为输入。每组至少 20 条有效训练样本才输出概率。当前没有玩家密度、实时刷新、角色战力或路线通行时间特征。

```powershell
.\TrainHunt.exe coverage .\feedback.db hunt-area-v1
.\TrainHunt.exe train-all .\feedback.db B C .\round
.\TrainHunt.exe stage .\round hunt-area-v1 .\trial
.\TrainHunt.exe check .\trial\hunt-area-v1.json
```

B 和 C 分别为筛选客户及最终测试客户，其他客户用于训练。保留相同版本的工具和私有目录。只有通过筛选和最终测试后才可在原保护打包命令中附加 `-HuntAreaCandidate .\trial\hunt-area-v1.json -HuntTrainingDirectory .\round`。使用 `--verify-combat-model` 核对 huntArea 与私有收据中的版本。

装入通过验证的模型后，影子或自适应模式在完整搜索且准备切换到同地图区域时记录 Forecast。按配置顺序最多再查看 16 个位置，记录有足够证据的同地图备选中风险最低的一项 Alternative。仍按原顺序移动。用 `TrainHunt.exe areas feedback.db` 查看两者，用 `TrainHunt.exe review feedback.db .\trial\hunt-area-v1.json` 核对同版本预测。备选不继承实际目的地的结果。未装模型的客户仍可积累训练数据。

2026-12-26 离线验收使用三个模拟来源，每组 48 条有效记录，另含调查不完整的样本。已验证独立分组、未见区域不打分、篡改备选分数拒绝复核、预测不改变目的地和保护后模型版本核对。尚无真实客户误差和改选收益结论。

### 多点换区对照试验

从 1.0.71.1226 起可在经授权的试用机器上设置环境变量 `WOWWOW_AREA_TRIAL=1`，启动客户端后使用自适应模式和至少三个打怪区域。默认关闭。移除变量并重新启动即可恢复原顺序。必须已装入经留验的换区模型且采集运行正常。未装模型的包只采集数据。

只在同会话完整调查没有可选怪、调查耗时不超过 500 毫秒、角色确认脱战且生命至少 75%、没有宠物战斗或自卫目标、怪物位置等级和类别完整、没有待应用设置时考虑改选。原定目标距离 5 至 200 码。备选必须在已配置的同地图区域内，距离至少 5 码且不比原定更远，高差不超过 8 码，直线未被当前怪物避障圈阻挡。仍由现有导航和途中自卫逻辑执行。

两个区域各需至少 40 条有效训练样本，原定风险至少 50%，备选至多 35%，风险差至少 20 个百分点。符合条件时随机各半保留原计划或改选。任一分配后，本次会话后续与配置区域数量相同次数的无目标换区均按原顺序执行。地图变化、导航受阻、整备和会话重启可能打断轮转。

Search.Area.Next 始终保留原计划。Trial.Id 标识分配，Applied 为 true 表示指定 Alternative.Destination。areas 输出的 To 为实际指定的目的地。只有指定区域产生结果标签，未去的区域不计入训练。没有到达证据时按中断处理，途中已观察到的死亡仍计入失败。

```powershell
.\TrainHunt.exe area-trials .\feedback.db .\trial\hunt-area-v1.json
```

按客户、安装、角色、版本、配置、出发区及两个目的地分别查看 Control 和 Switched。工具重算两侧预测，缺少身份、重复分配或分数不符时拒绝复核。FailureChange 为改选减对照的失败率差，乘 100 得到百分点。ArrivalMsChange 比较到达且有完整搜索的平均耗时。任一组无记录或有未知结果时两项均为空，某组无到达时耗时差为空。不能用少量观测判定模型可以推广。

2026-12-26 已用模拟数据核验两种分配、移动终点、连续轮转、风险门槛、影子模式、调查不完整、设置变化、低血量、采集失效、中断和重复反馈。尚未做游戏实测或验证真实客户收益。

### 换区前比较地面路线

1.0.72.1226 起，在上述换区试验条件全部满足时，使用同一位置、怪物避障圈和本地受阻记录试算两条地面路线。按导航点重新累计三维距离，只有备选路线不比原计划长时才抽签。任一条需要飞行、跳跃、特殊通道、起点修正或不能到达指定中心时，继续原顺序。试算不复用为移动命令，真正移动仍根据新快照重新规划并检查自卫需求。

两次合计采用 250 毫秒协作取消预算，调查开始后超过 500 毫秒、世界版本或会话变化、设置待更新、采集停止均放弃试验。协作取消的实际耗时可能超出预算，迟到的结果不能触发改选。关闭试验、未装模型、影子模式及原有条件未通过时均不增加试算。用户停止会直接取消任务。

- `TrainHunt.exe areas feedback.db` 的 Routes 显示两条计划路线的码数和试算耗时。paired 表示进入抽签，longer 表示备选绕路更远，originalUnavailable 和 alternativeUnavailable 表示缺少可比较的普通地面路线，timeout 和 changed 分别表示超时与条件变化。
- `TrainHunt.exe performance feedback.db` 的 AreaRouteResults 按上述原因计数。AreaRouteChecks、AreaRouteMs、MeanAreaRouteMs、MaxAreaRouteMs 分别是有记录的试算次数、总耗时、平均耗时及最高耗时。时间单位为毫秒，表示调用经过的时间。进程 CPU、内存和实际多开负载需另外测量。
- `TrainHunt.exe area-trials feedback.db 模型文件` 的 PlannedYardsChange 为改选组和对照组实际指定路线平均计划长度之差。它描述出发时的路线估计，途中重算、战斗和等待造成的时间变化应结合 ArrivalMsChange 阅读。旧版没有试算记录，保持未知，按 CheckAreaRoutes 区分不同版本策略。

离线验证覆盖备选直线 40 码但绕行超过 130 码、原路线 80 码时保留原路线，以及无路、楼层错误、跳跃、超时、版本变化、用户取消和旧数据兼容。实际客户的通行时间收益尚未验证。

### 换区后第一次击杀

用新版训练工具的 `areas` 和 `area-trials` 可复核已有换区记录，不需要为此升级客户端。原换区风险模型仍按到达时能否选出候选怪及途中死亡训练，后续击杀指标单独报告。两者观察的时间段不同。

- areas 的 Kills 是截至目的地首次搜索记录时已经确认的击杀增量。有候选怪时，从该帧之后继续跟踪 FirstKill。只有连续记录中击杀计数增加一次、LastKill 有效，才确认到达后的第一次击杀。FromDepartureMs 从出发搜索算起，FromArrivalSearchMs 从到达搜索算起，终点为首次记录到击杀的时间。时间受采样间隔影响。
- InitialTarget 为 true 表示第一次击杀的是到达时主动选中的目标，false 表示先杀了其他怪，null 表示缺少目标身份。中途重新选怪不会改写首次目标。left 表示未击杀就再次出发，death 表示首杀前死亡。掉帧、跨图、重复调查、整备、记录结束、击杀计数跳变、击杀与离区同帧等情况保留未知。
- area-trials 按原计划与改选分别统计。FirstKillRate 是全部分配中到达选出候选怪且在离区前产生首次击杀的比例，InitialTargetFirstRate 进一步要求首次击杀对象是到达时的主动目标。途中击杀、到达后立即换区和途中死亡不算成功。UnknownFirstKills 大于零时两项比率均不输出，缺少首次目标身份时仍可计算前一项。
- FirstKillRateChange 和 InitialTargetFirstRateChange 是改选减对照的比例差。FirstKillMsChange 是两组已确认首杀的平均耗时差，毫秒为单位。只在双方记录完整且都有首杀时输出耗时差。先核对死亡数、未知数和成功率，再看成功场次耗时。不可根据一次较快击杀推断长期收益。

### 预测换区后能否及时击杀

1.0.73.1226 支持第 22 项任务 hunt-area-v2。它预测从出发搜索开始，换区后 30 秒内没有确认目的地首杀的风险。30 秒是首版试验口径，包含赶路和接战时间。途中自卫击杀不抵扣。首次击杀其他怪也算一次有效击杀，是否为原目标可另查 FirstKill.InitialTarget。

- 训练沿用同地图、出发调查完整和实际指定目的地的限制。只用职业、地图、目的地区块、半径档、两区距离档以及出发时搜索类别。途中和到达后的数据仅用于判定结果。
- 到达后在截止时间内确认首杀记为成功，恰好第 30 秒也算。到达后继续换区、途中死亡、到达后首杀前死亡或离区记为失败。到达后有连续记录证明截至第 30 秒仍无目的地首杀也记为失败。最后一次未击杀记录早于 30 秒且下一次确认已超过 30 秒时，保留未知。证据不足的中断场次不参与拟合。
- 用 `areas` 的 NoTimelyKill 核对每次换区的标签。原版 Unproductive 仍表示途中死亡或到达后未选出目标。目的地有候选但打得慢时，两项可以不同。两个任务的训练和验证指标不能直接比较。

```powershell
.\TrainHunt.exe coverage .\feedback.db hunt-area-v2
.\TrainHunt.exe train-all .\feedback.db B C .\new-round
.\TrainHunt.exe stage .\new-round hunt-area-v2 .\payoff-trial
.\TrainHunt.exe check .\payoff-trial\hunt-area-v2.json
```

在全新轮次中保留独立筛选和最终测试客户。也可用 train-area-payoff 单独试算。通过验证后在保护打包命令中附加 `-HuntAreaCandidate .\payoff-trial\hunt-area-v2.json -HuntTrainingDirectory .\new-round`。两版共用 Area 位置，每次只带一个版本。发布时核对 huntArea 摘要。第二版记录 AreaPayoff 标记，仅作旁路预测，打开 WOWWOW_AREA_TRIAL 也不会改选。用 `review` 复核第二版同版本回传，原来的 `area-trials` 仍只用于第一版试验。

离线模拟中，两个目的地都能选到怪，但首杀耗时有差异。三个模拟来源各 48 条有效记录、2 条未知，按别名划分。已覆盖截止时间、缺失反馈、版本标记错误和只记录预测的限制。真实客户覆盖率和收益尚未验证。

## 复核换区预测和备选路线

把安装了第二版换区模型的客户回传按稳定别名导入一个单独的库。保留发布凭据旁的原始 ZIP 和本地训练轮次目录。

```powershell
.\TrainHunt.exe import .\after.db customer01 .\customer01
.\TrainHunt.exe import .\after.db customer02 .\customer02
.\TrainHunt.exe area-evidence .\release\hunt-release.json .\new-round .\after.db > .\area-review.json
$LASTEXITCODE
```

先核对 ZIP、试验凭据、模型和封存数据库摘要，再按客户端、发布时间、模型版本和预测目标筛选。报告单列缺来源、其他客户端、发布前、不同模型和调查不完整或跨地图的次数。按客户、安装、角色、职业、地图、模式、规则和策略分组。原训练、筛选和终测来源即使改名，仍按安装和会话等标识排查重叠。历史缺安装标识时不能证明独立性。独立来源数按别名计算，仍需人工确保每个客户使用唯一且稳定的别名。

- Departures 包含未评分的同地图完整出发。Unsupported 表示原路线没有评分，Thin 表示只有 20 至 39 条训练支持。Calibration 中的 Unknown 表示给了分但没看到可靠结果。LowRiskAdverse 统计预测风险不超过 25% 却失败的次数，FalseAlarms 统计风险至少 75% 却成功的次数。
- LowerRisk 统计备选风险较低的次数。StrongAdvantage 要求两边各有至少 40 条支持，原风险至少 50%，备选风险至多 35%，差距至少 20 个百分点。只统计客户端记录的备选，未记录备选不能推断附近没有好路线。
- Comparisons 在同一组内匹配起点、终点、半径和出发调查类别，忽略配置顺序。WithoutOutcome 统计备选路线缺少实际结果的建议数。两次建议对应一次实际到访时只算一次到访。FailureChange 为备选减原路线的实测失败率，同一路线可能出现在多个比较里，不要跨比较累加。回传期间其他时刻的到访只能提供参考，不能证明当时换区一定更好。

退出码 1 表示校验或执行失败，2 表示命令用法错误，3 表示需复核。初始筛查要求至少两个独立来源、无缺失来源的出发记录，且各组职业有训练和终测记录、评分支持充足、通过校准检查、出现明显预测优势。每对路线各需至少 40 个已知结果和两次运行，且备选实测失败率更低。退出码 0 仅表示通过离线筛查，不会开启改选或发布模型。

## 巡逻怪接近与实际参战

1.0.74.1226 支持 hunt-patrol-v1。用现有 V3 周边怪物记录预测一只正在接近的怪物在后续 10 秒内是否会威胁角色或宠物。客户照常挂机即可，旧 V3 若已有完整调查、调查版本、职业等级、躲怪半径和移动方向也可回放。无模型时照常采集。装有模型并处于 Shadow 或 Adaptive 时，仅在已有正式快照上计算和记录，不增加读请求，不改变选怪和移动。

以下命令在已经按客户分开导入的数据库上运行。screen 和 reserved 为两个独立来源，另需至少一个训练来源。系列训练要求各来源有安装标识。每轮使用新目录。

```powershell
Start-Process .\TrainHunt.exe -ArgumentList 'patrols .\samples.db' -Wait -WindowStyle Hidden -RedirectStandardOutput .\patrols.jsonl -RedirectStandardError .\patrol-counts.json
.\TrainHunt.exe train-series .\samples.db screen reserved .\series\round01
.\TrainHunt.exe stage .\series\round01 hunt-patrol-v1 .\patrol-trial
.\TrainHunt.exe check .\patrol-trial\hunt-patrol-v1.json
```

打保护包时可附加 `-HuntPatrolCandidate .\patrol-trial\hunt-patrol-v1.json -HuntTrainingDirectory .\series\round01`。核对 huntPatrol 摘要和发布凭据的 Patrol 项。收到新回传后，运行 `TrainHunt.exe review after.db patrol-trial\hunt-patrol-v1.json`，按实际模型版本和接近事件开头的分数复算。没有预测分数的事件仍可以用 patrols 检查采集覆盖。

- 从三次调查估算移动方向。针对主动怪或精英，按当前角色站位、怪物平面速度和高度差，计算未来 5 秒内首次进入配置半径的时间。已经处于范围内、远离、不会相交、已被占用、已经交战或角色已主动指向的怪不作为新接近事件。训练输入只用当时的职业、战斗和移动状态、已有威胁数、精英和等级危险标记、半径与预计接近时间分组。
- 同一次运行内按怪物编号和种类跟踪。持续靠近只计一次。看到它向外离开半径至少 3 码且上次观察已结束，之后再接近可计新一次。Pass 大于 1 表示连续观察到同一只怪再次接近。中途丢失不追认。多只同时接近分开统计。
- player、pet、threat 表示调查确认威胁，不能证明谁先造成伤害。quiet 需要持续调查覆盖 10 秒。角色已指向该怪、同次调查同时看到交战和威胁、被占用、跨截止时间才首次出现威胁、死亡、怪物消失、采集截断和断档都保留为未知。相邻新调查间隔上限为 5 秒。重复调查不延长已观察时间。未知不参与训练。MovingMs、EscapeSeen、LowestHealth 为同时发生的情况，多怪场景会重叠，不能直接归因为某一只怪或累加成绕路成本。
- 每个分组至少 20 个有效训练事件才给分。观察到参战的概率受既有躲避策略影响。当前模型不能据此判断清理一只怪能省下多少时间，也不会突破精英、等级或区域限制。

离线模拟的 43 帧含 15 次接近，5 次确认威胁、1 次观察期内未见威胁、9 次未知，含 1 次同怪返回。另用三个独立模拟安装各 48 条已知和 1 条未知验证训练、筛选和留验。模拟结果仅验证流程，真实客户覆盖和收益待测。

## 清理巡逻怪的成本和后续收益

可直接复用带选怪候选和完整周边调查的 V3 记录。先把回传文件按客户稳定别名导入一个本地库。分析期间使用同一份不再写入的库，工具先匹配接近事件和选怪，再回放选怪周期。以下命令都在开发机执行。

```powershell
.\TrainHunt.exe patrol-costs .\samples.db > .\patrol-costs.jsonl
.\TrainHunt.exe patrol-impact .\samples.db > .\patrol-impact.json
```

### 怎么读明细

先看到某只怪接近，随后在接近观察期内第一次明确看到它出现在候选或规则过滤名单上，才会建立关联。仅使用同一运行、角色、配置和地图中连续的记录。选怪时间必须晚于接近记录。已经进入自卫或主动交战而结束的接近事件不追溯匹配。未记录候选、距离太远而未入选和缺调查都可能导致没有匹配，不能解释成角色成功躲过了它。

- selected 表示有其他候选时主动选中巡逻怪，other 表示它可选但角色先打了别的怪。only 为唯一候选，filtered 开头的项给出规则拦截原因。uncertain 包括当时已经受威胁、意图不一致、正在逃生或记录滞后超过 1.5 秒等情况。前三种主动判断要求自由选怪、非战斗、没有已知威胁且意图与选择一致。
- 以选怪所在记录为起点，到下一次有效选怪结算 CycleMs、Kills、CombatMs、RecoveryMs、LootMs 和血量下降百分点之和。只有整个周期的血量记录都可比才给出 NetDropsPercent。SelectedExtraYards 是所选路线计划步行距离超过直线进入攻击范围所需距离的部分。MovingMs 由相邻记录之间的移动状态累计。两者均不能单独说明哪些开销由巡逻怪导致。
- FirstThreatMs 表示首次看到该巡逻怪构成威胁，FirstThreatWhileAnother 表示同次调查还看到别的怪威胁角色或宠物。KillMs 依赖该怪编号对应的击杀计数增加，不能用消失代替击杀。SoloKillObserved 为真需要看到交战威胁及击杀，击杀前调查连续且未见死亡、其他交战对象或其他击杀。缺少证据时保留未知。截断周期仍保留已观察到的事件，周期总量留空。
- Follow 从选怪所在记录起继续跟踪 30 秒，跨越后续选怪。记录同一只怪在下次选择后又构成威胁、后来主动选中它、击杀后出现其他同种威胁，以及后续有效击杀。观察到同种怪不能认定它刚刷新。没有记录到威胁也不能推断全程安全。断档、运行结束或跨过截止点才看到击杀或生死变化时，窗口击杀数留空。

### 怎么读汇总

一次选择可能涉及多只巡逻怪，按 Run 和 Seq 关联明细，不能将同一次选择重复累加。汇总单列涉及多只的选择、意图不清、唯一候选、规则过滤和缺少客户来源的记录。其余按客户和角色、职业、地图、规则、策略、怪物种类、是否再次接近、精英和等级风险、血量档、预计接近时间档、计划步行档、附近其他怪、沿途危险、是否直达及候选数分组。MatchedScenes 只计两边都有完整周期的组。

变化量按 selected 减 other 计算。任一侧有中断周期就不输出周期效率差，已经看到的死亡仍列入 DeathsSeen。30 秒统计沿同一运行按时间保留首个符合条件的窗口，重叠部分不重复计入。任一侧存在未结算的非重叠窗口就不输出 MeanKills30sChange。以上为历史观察，选怪偏好、角色强度和环境仍可能不同。报告不会启用优先清理，也不能用作改选后的收益承诺。

离线用 12 条匹配明细复核了 11 次选怪，其中有 1 次涉及两只巡逻怪。另用模拟记录验证了两个首轮击杀数相同的选择，后续 30 秒结果分别为 2 和 1 次击杀。已覆盖跨截止点、后续主动选中、同类不同怪和重叠观察。真实回传中的匹配量和实际收益尚待验证。

## 选怪时预测清理巡逻怪的周期成本

1.0.75.1226 增加 hunt-clearance-v1。第一版巡逻模型预测单只怪接下来会不会威胁角色或宠物。清理模型比较当前几种选法各自出现低效周期的概率。两个模型可一起使用。清理模型只记录预测，不修改选择，不发送输入。

### 客户端记录

启用 V3、自由打怪且进入智能选怪时，从已有的正式调查中取证。角色须已确认脱战，角色和宠物没有受到已知攻击。只检查已经通过原策略筛选的 2 至 3 个普通主动怪。要求最近三次完整调查版本递增，首尾至少相隔 0.6 秒，相邻不超过 2 秒，当前调查版本晚于角色快照，选怪时距开始调查不超过 500 毫秒。使用角色当前站位和怪物平面速度推算进入低等级主动怪警戒圈的时间。候选中必须恰好一只从圈外在未来 5 秒内进入。方向不可靠、精英、高等级危险怪、目标被占用、会话变化或多人选怪争抢模式等情况不产生该样本。

在选怪当时固定 Choice.Clearance 的调查版本、地图、观察时间、半径、各候选的种类编号、相对位置、速度和接近者下标。使用候选顺序关联 Approach.Tokens。后续记录时即使角色已经交战或调查已更换，也不替换选怪当时的运动信息。无需额外读取，不写入游戏对象 GUID。没有模型也可采集。装有模型且处于 Shadow 或 Adaptive 时附带每个候选的支持量和风险分数，每组有效支持不足 20 时风险为空。

### 训练与复核

训练按职业、地图、选怪时的血量档、预计接近时间档、巡逻怪和候选相对等级、是否选择接近者、能否直达、计划步行距离、周围与沿途危险分组。只用实际选择对应的完整周期结算。周期从选怪记录延续至下次有效选怪，出现死亡、没有击杀或平均每次击杀超过 30 秒计为不利。中断前确认的死亡仍为不利，其余断档和未结束周期标记未知。旧数据缺少选怪前调查时不能补造事实，仍可用 patrol-costs 做历史分析。

```powershell
.\TrainHunt.exe clearance-costs .\samples.db > .\clearance-costs.jsonl
.\TrainHunt.exe clearance-impact .\samples.db > .\clearance-impact.json
.\TrainHunt.exe coverage .\samples.db hunt-clearance-v1
.\TrainHunt.exe train-series .\samples.db screen reserved .\series\new-round
.\TrainHunt.exe stage .\series\new-round hunt-clearance-v1 .\clearance-trial
.\TrainHunt.exe check .\clearance-trial\hunt-clearance-v1.json
```

clearance-costs 和 clearance-impact 沿用前节的周期与后续 30 秒统计，按选怪时的接近者下标分组，不要求事后再次观察到接近。Pass 和 Repeated 留空，表示该调查本身没有提供历史接近次数。Clearance.Scores 是周期预测，不能当作巡逻怪主动攻击的概率。对照时注意同角色、同条件下两种选法是否都出现过，以及是否存在中断。

训练、筛选和最终留验使用不同客户。验证通过后可给保护打包命令加上 `-HuntClearanceCandidate .\clearance-trial\hunt-clearance-v1.json -HuntTrainingDirectory .\series\new-round`。核对 huntClearance 摘要以及 Clearance 发布项。新回传用 `TrainHunt.exe review after.db clearance-trial\hunt-clearance-v1.json` 复算对应版本的所有候选分数，只将实际选择的结果计入误差。

离线验证使用三个模拟安装，每个有 96 个完整周期和 1 个未结束周期。覆盖调查倒退或缺失、双怪同时接近、方向反转、已交战、调查过期、会话切换、选怪后快速开战及未选项预测被篡改。模拟数据用于验证流程，不随客户包发布。还需要真实客户回传评估覆盖率和收益。

## 巡逻怪优先清理试用

1.0.76.1226 支持受控改选。默认只记录建议。自由智能打怪、Adaptive、已加载 hunt-clearance-v1、战斗学习有效且正在采集时，可设置 `WOWWOW_CLEARANCE_TRIAL=1` 开启。两种周期试用同时启用时，原有周期试用优先。

只在已有候选中比较原目标和正在接近的普通主动怪。要求血量至少 75%，两边各有至少 40 条支持，原目标低效概率至少 35%，接近者至多 20%，差距至少 15 个百分点。接近者等级不得超过角色或原目标，计划步行距离不能增加，目标附近及沿途无额外危险。沿用原策略的目标、地点历史、接近风险、刷新及周期判断。提名之前再次核对角色状态、设置、会话和 500 毫秒调查时限。

符合条件时用随机编号分组，约一半维持原选择，另一半优先清理。两组都进入 30 秒冷却。Choice.Clearance.Draw 记录建议、试用与实际改选。回传用以下命令复算所有候选分数并核对分组。

```powershell
.\TrainHunt.exe clearance-trials .\after.db .\clearance-trial\hunt-clearance-v1.json
.\TrainHunt.exe clearance-effect .\after.db .\clearance-trial\hunt-clearance-v1.json
.\TrainHunt.exe clearance-evidence .\release\hunt-release.json .\series\new-round .\after.db
```

发布后用 clearance-evidence 核对原始 ZIP、发布凭据、模型和封存数据库。Groups 展示匹配版本且在发布后发生的试用，Independent 只汇总职业已覆盖、来源独立的试用。按客户别名和安装、运行等标识排除训练、筛选及终测来源。历史身份不完整时，所有来源均按未证实独立处理。Reused 统计这类试用及重复来源的试用次数。每组两侧各至少 20 次完整周期、无死亡且通过独立客户效果检查才通过初筛。返回 3 时需人工复核。

按角色、地图、策略及候选组合比较完整周期的击杀效率、死亡、目标击杀率、低效比例、恢复和药水消耗。按客户等权和两组较小样本量加权分别汇总。缺少对照、周期中断、少于两个匹配客户、关键指标退化或击杀效率未提升时返回 3，提示人工复核。模拟试用验证了分组与结算，真实客户收益待验证。

## 批量收取多客户回传

在开发机建立 incoming 目录，每个客户使用一个固定别名作为子目录名。把该客户导出的 .jsonl.gz 或 V3 数据库备份放在子目录顶层。预览和导入都按目录名及文件名顺序处理，同一批次共用一个数据库。

```powershell
.\TrainHunt.exe preview-inbox .\local.db .\incoming > .\preview.jsonl
$LASTEXITCODE
.\TrainHunt.exe import-inbox .\local.db .\incoming > .\import.jsonl
$LASTEXITCODE
```

预览只使用临时副本。每行报告含来源和文件名，成功时列出新增、重复和安装标识，失败时列出 Rejected。空目录、别名大小写冲突、安装标识缺失和跨客户重复安装均会报错。退出码 1 时检查失败项，已成功导入的文件保留。修正后可重复执行。旧版缺少安装标识的记录仍可用单客户 import 单独复盘。训练前按客户选定筛选和最终留验来源。

### 直接从回传目录训练

将本轮需要的全部客户文件放入 incoming，指定筛选客户 screen 和最终留验客户 reserved。训练目录放在回传目录外，沿用同一系列根目录，每轮使用新的子目录。

```powershell
.\TrainHunt.exe train-inbox .\incoming screen reserved .\series\round01 > .\round01.jsonl
$LASTEXITCODE
```

工具从空临时库开始，逐文件输出导入结果。任一文件被拒收时返回 1，停止训练。全部通过后按 train-series 规则封存数据库、检查历史来源并训练，最后一行列出训练分组、摘要和各模型结果。返回 0 表示至少一个候选通过筛选，返回 3 表示本轮已保存但没有候选。最终留验仍需执行 stage。后续轮次需要旧数据时一并放入回传目录。

同一系列中，客户归属、批次编号集合、筛选和最终留验来源全部相同时，train-inbox 会提示已有轮次并返回 1。新增批次后仍须核对有效样本量。切换筛选来源时，最终留验客户仍需满足历史隔离要求。

### 一次留验多个候选

在系列训练完成后，根据筛选结果选定候选名单。首次查看最终客户结果前执行以下命令，输出目录须为新目录。

```powershell
.\TrainHunt.exe stage-selected .\series\round01 .\trials01 hunt-clearance-v1 hunt-patrol-v1
```

工具先复算全部候选，确认训练快照、分组和模型一致后才固定名单并开始最终留验。名单保存在私有轮次目录的 private-final-models.json。同轮重试使用原名单和顺序。每个通过的模型在独立子目录中生成模型文件及 trial.json。results.json 列出通过和拒绝原因。返回 0 表示全部通过，3 表示至少一个候选未通过，1 表示执行失败。涉及已绑定旧版本的升级比较时使用 stage-upgrade。

### 将留验结果接入保护打包

在原保护打包命令上附加 `-HuntTrialRoot .\trials01 -HuntTrainingDirectory .\series\round01`。默认选用本轮全部通过项。只发布部分模型时再加 `-HuntTrialModels hunt-clearance-v1`。在 PowerShell 中可用数组指定多个模型。一次只使用一个私有轮次，单项候选参数与批量选择分开使用。

脚本核对固定名单、结果顺序、封存库摘要、模型版本和私有验证凭据。指定被拒绝的模型、同一位置选中多个版本或缺少必要依赖时停止打包。打包后核对 hunt-release.json 中的模型清单和保护程序启动校验。原始训练库、留验报告及发布凭据留在开发端。

### 保留上一版已发布模型

升级时在原保护打包参数中增加 `-HuntPreviousRelease .\previous\hunt-release.json -HuntPreviousTrainingDirectory .\history\round01`。如果旧包使用了多个训练轮次，在 PowerShell 中传入对应目录数组。保留旧凭据旁的原始 ZIP。新模型仍使用单项候选参数或批量留验目录。

脚本核对旧包摘要、每个旧模型的验证凭据、模型文件和封存数据库。未指定替换的位置沿用旧模型。新增位置使用通过留验的模型。替换旧位置时要求同一模型系列，并核对 stage-upgrade 对应的旧包、旧模型和提升结果。该模式适用于保留已有能力的升级。需要主动移除模型或更换预测目标时，按实际选择重新指定完整发布名单。

### 单独回退挂机模型

使用新的客户端版本，在原保护打包参数中指定当前包、较早的回退来源和需要回退的模型位置。提供两版所涉及的私有训练目录。以下示例回退 Patrol 位置。

```powershell
$options = @{
    HuntPreviousRelease = '.\current\hunt-release.json'
    HuntPreviousTrainingDirectory = @('.\series\round01', '.\series\round02')
    HuntRollbackFrom = '.\earlier\hunt-release.json'
    HuntRollbackSlots = @('Patrol')
}
```

在原打包命令中加入 @options。早期包有同系列模型时恢复该版本，早期包缺少该位置时移除当前模型。其余位置沿用当前包。脚本检查归档摘要、私有证据及模型依赖。新凭据记录当前包和回退来源的摘要，以及每个位置的 From 和 To。To 为空表示移除。模拟回退已验证移除 Patrol 并保留 Clearance 的情况。

### 核对升级与回退记录

用 verify-transition 检查两次发布之间的模型变化。训练根目录须包含所涉及的私有轮次。回退时在最后附加回退来源凭据。

```powershell
.\TrainHunt.exe verify-transition .\old\hunt-release.json .\new\hunt-release.json .\history
.\TrainHunt.exe verify-transition .\new\hunt-release.json .\back\hunt-release.json .\history .\old\hunt-release.json
```

工具核对归档摘要、客户端版本、来源关系、各模型的留验凭据及升级对照。逐项列出 added、retained、upgraded、removed 或 restored。验证失败返回 1。模拟清理模型在 96 个独立留验周期上完成升级和旧版回退。模拟误差变化仅用于验证流程。

## 战斗中遇到巡逻怪的回放

```powershell
.\TrainHunt.exe patrol-combat .\samples.db > .\encounters.jsonl
.\TrainHunt.exe patrol-combat-summary .\samples.db > .\summary.jsonl
```

使用已有 V3 记录。角色正在战斗且有明确交战目标，首次看到巡逻怪接近时开始跟踪。已经在撤离或移位中的记录不作为起点。多只同时接近按一次遭遇计数。最多观察 30 秒，遇到原目标击杀、确认脱战、死亡、撤离失败、换目标、整备或记录中断时结算。

stationary 表示连续调查中没有观察到移动或撤离，且确认击杀原目标。reposition 记录战斗移位，OriginalResumed 表示到达后再次看到与原目标交战。escape 记录撤离，reposition-escape 表示移位后转入撤离。只有移动标记或调查不完整时保留未知。ExtraThreats 为观察到的其他威胁编号数，SurveyGap 标记调查缺口。安全脱战需要撤离结果为 safe，且角色已退出战斗和逃生状态。

汇总按来源、角色、地图、规则、策略、精英和等级风险、预计接近时间、已有威胁数、血量、是否多只接近及动作分组。原地击杀的识别依赖完整观察，历史统计有选择偏差。动作间的效果比较需要额外记录决策时可行方案和选择依据。

### 战斗移位时的路线证据

1.0.81.1226 在战斗移位和 V3 采集启用时记录 PatrolDecision。复用已发布的角色状态、周边调查及原有路线规划。仅在完整调查中已有巡逻轨迹投影覆盖角色站位时记录。World、Survey 与写入帧的 Publication 按顺序递增，同次调查只记一次。Enemy 是本次运行的交战目标编号，Health 为当时血量百分比，Approaching 为覆盖站位的巡逻轨迹数。

Decision 为 route 时存在可选路线，blocked 时规划未选出路线，pending 表示检测到危险但尚未完成规划，continue 表示当时未命中危险圈。Planned 为规划条数，Viable 为可用候选数，SafeRoutes 为沿途和终点风险计数均为零的候选数。未完成规划时三项留空。EscapeEnabled 仅表示逃生功能开关，实际退路仍需看撤离阶段的规划结果。

patrol-combat 在同一运行、同一交战目标的接近窗口内关联首次决策，并报告移位前决策次数。下一帧才记录的决策使用自身时间和调查版本，避免用后来发生的战斗结果替代选路依据。缺少接近起点时仍可从原始 V3 记录检查 PatrolDecision。已用模拟完整调查验证可用路线、无路和重复调查。真实覆盖和收益待验证。

### 逃生首段实际退路

1.0.82.1226 在逃生规划器第一次筛选路线时固定 Retreat.FirstPlan。使用原有正式角色和怪物快照，记录世界及调查版本、规划条数、可用条数、最低风险、追兵数量及已定位数量。后续重试保留第一次结果。零风险路线还需检查是否穿过追兵、是否能拉开距离。

```powershell
.\TrainHunt.exe retreat-routes .\samples.db > .\retreat-routes.jsonl
```

每次撤离输出一条。unobserved 表示缺少首段规划记录，partial 表示调查或追兵定位不完整，blocked 表示完整调查下没有可用路线，risk 表示可用路线均有风险，exposed 表示有零风险路线但没有同时满足避开追兵和拉开距离的路线，clear 表示至少有一条满足以上条件。Result 记录实际撤离结果，未结束时为空。巡逻怪回放也会关联首次退路记录。

该证据产生于实际进入逃生后的第一次规划。继续战斗时的假设退路仍未知。零风险只表示当时已观测范围内的规划风险，后续新增威胁和路线受阻需单独看实际结果。

### 战斗中试算第一段退路

1.0.83.1226 支持在巡逻怪接近、角色仍在战斗时试算首段退路。默认关闭。开启 V3 采集、战斗移位和逃生后，可设置 `WOWWOW_RETREAT_PREVIEW=1`。仅在完整调查、追兵定位充分、同一会话及正式快照有效时运行。每个角色最多每 10 秒执行一次。使用已有调查和本地规划器，试算结果仅用于记录。

PatrolDecision.EscapePreview 使用与实际逃生首段相同的路线筛选和风险统计，沿用当时的巡逻轨迹预测。PreviewMs 记录试算耗时。50 毫秒后请求取消，规划器在检查取消时退出，耗时可能超过预算。超时或快照变化时结果留空。实际进入逃生后仍按最新调查重新规划。

```powershell
.\TrainHunt.exe retreat-preview .\samples.db > .\preview.jsonl
```

按来源、角色及策略统计决策数、试算次数、完成数、超时、未获得结果及平均和最大耗时。没有试算的决策保留在总数中。patrol-combat-summary 分别展示当时试算和正式逃生规划。模拟验证覆盖可用路线、无路、超时及默认关闭，控制机实际负载和客户收益待验证。

### 对照试算退路和正式逃生

```powershell
.\TrainHunt.exe retreat-compare .\samples.db > .\route-pairs.jsonl
.\TrainHunt.exe retreat-compare-summary .\samples.db > .\route-summary.jsonl
```

从每次有路线结果的试算起，沿同一角色、地图、配置和运行跟踪最多 10 秒。只关联随后首次逃生的首段规划。正式规划的角色版本须晚于试算调查，且两次调查都完整。出现新决策、换目标、击杀、断档、超时或缺少实际规划时单列原因。两次规划发生在同一记录中时保留为 ambiguous。

Agreed 比较路线类别。LostClearRoute 统计试算有零风险且可拉开距离的路线，正式规划时已失去这类路线的情况。PursuerChange 和 RiskChange 为正式规划减试算。只有找到两次规划各自对应的角色快照才计算站位变化，缺失时留空。DelayMs 使用正式规划角色快照时间减试算时间。

汇总按客户、角色和策略统计。AgreementRate 仅用完整配对，ClearLossRate 仅用其中试算为 clear 的记录。两项均需看分母。AddedPursuers 和 MovedOverOneYard 仅描述同时观察到的变化。未进入逃生的试算缺少正式路线结果，不能据此估计所有战斗中的路线准确性。

## 预测安全退路丢失

1.0.84.1226 支持 hunt-route-loss-v1。仅在战斗试算有完整调查、至少一条零风险且可拉开距离的路线时给出预测。模型估计随后 10 秒内实际进入逃生且有有效对照时，这类路线是否已经消失。没有正式规划结果的试算保留为未知。

训练只使用试算时的职业、血量档、接近的巡逻怪数量、追兵数量、可拉开距离的路线数量及是否存在零风险移位路线。后续站位、追兵变化、实际路线和战斗结局只用于复核。样本量少于 20 的分组保留支持数，概率为空。

```powershell
.\TrainHunt.exe coverage .\samples.db hunt-route-loss-v1
.\TrainHunt.exe train-series .\samples.db screen reserved .\series\new-round
.\TrainHunt.exe stage .\series\new-round hunt-route-loss-v1 .\route-trial
.\TrainHunt.exe check .\route-trial\hunt-route-loss-v1.json
.\TrainHunt.exe review .\after.db .\route-trial\hunt-route-loss-v1.json
```

保护打包使用 `-HuntRouteLossCandidate .\route-trial\hunt-route-loss-v1.json -HuntTrainingDirectory .\series\new-round`。核对 huntRouteLoss 和 RouteLoss 发布项。启用 V3、战斗移位、逃生和退路试算后，Shadow 或 Adaptive 模式会记录策略版本和 PatrolDecision.RouteLoss。预测仅用于旁路复核。

三组模拟安装各有 48 条已知和 1 条未知，验证了独立留验、缺少支持和分数篡改。实际回传中须关注未进入逃生的比例，模型概率只适用于有实际规划对照的样本。

### 发布后复核安全退路预测

```powershell
.\TrainHunt.exe route-evidence .\release\hunt-release.json .\series\new-round .\after.db
```

工具核对发布包、模型及封存训练库，按实际客户端版本、发布时间和模型版本筛选。按角色及策略分组，独立来源排除训练、筛选和终测客户及相同安装或会话标识。旧训练库缺少身份信息时无法确认独立性。

Decisions 包含所有匹配版本的巡逻决策。NoPreview 表示没有试算结果，TimedOut 为其中超时项。Ineligible 表示调查不完整或试算时没有安全退路。Eligible 中的 Unsupported 表示样本不足 20，Thin 表示支持量为 20 至 39。Coverage 为有分数的比例，PairedFraction 为能和实际逃生对照的比例。Outcomes 列出未配对原因。Calibration 只评价有分数的记录，LowRiskAdverse 统计风险不超过 25% 却失去安全退路的次数，FalseAlarms 统计风险至少 75% 但退路依然存在的次数。

初筛要求至少两个独立来源有有效结果，各组职业已覆盖、支持充分、至少 40 个已知结果和两次运行，未知比例不超过 25%，同时具备两种结果，误差优于固定先验且无低风险漏判和高风险误报。返回 3 表示需要人工复核，1 表示校验失败。报告用于判断预测质量，提前逃生收益仍需独立验证。

### 回放提前逃生提示

```powershell
.\TrainHunt.exe escape-advice .\after.db .\route-trial\hunt-route-loss-v1.json > .\advice.jsonl
.\TrainHunt.exe escape-advice-summary .\after.db .\route-trial\hunt-route-loss-v1.json > .\summary.jsonl
```

工具复算已记录的退路丢失概率，按实际版本检查分数。只分析有分数且起点明确的试算。按顺序判断支持量不足 40、风险低于 75%、血量至少 65%、血量低于 45% 或移位规划尚未结束。其余记录标为 reviewEscape，供复核是否值得提前逃生。这些阈值是离线筛查起点。

跟踪随后 10 秒内实际发生的移位、原目标击杀、撤离、死亡和最低血量。新决策、换目标、断档或超时会中止观察。汇总列出 3 秒内击杀原目标的次数，方便判断提前逃生可能放弃的战斗机会。只有正式规划可配对时才统计安全退路丢失。缺少血量记录或未完成观察时保留未知。使用 route-evidence 核对整体覆盖和来源。

### 提前逃生的受控试用

1.0.85.1226 将接近观察提前到预计 8 秒内进入警戒圈的巡逻怪。保留原有战斗移位判断。启用 V3、战斗移位、逃生和退路试算，装载已验证的 hunt-route-loss-v1，在 Adaptive 模式下设置 `WOWWOW_ROUTE_TRIAL=1` 才能参与试用。默认关闭。

仅在自由打怪、现有判断允许继续战斗、完整试算存在能拉开距离的零风险路线、只有一名追兵、角色血量至少 45% 且低于 65%、目标血量高于 30% 时考虑试用。模型要求至少 40 条支持且退路丢失概率达到 75%。正在施法、等待技能反馈、设置变化或处于恢复期时跳过。每次分组后冷却 30 秒。

随机编号将符合条件的决策分成原策略和提前逃生两组。提前逃生组须在 500 毫秒内取得更新的完整调查，仍为同一角色、同一交战对象和单一追兵才允许进入原有逃生流程。PatrolDecision.Trial 记录分组，Retreat.RouteTrialId 标记实际启动。试用结果独立分析。

```powershell
.\TrainHunt.exe escape-trials .\after.db .\route-trial\hunt-route-loss-v1.json
```

按角色、策略和模型分组统计两侧分配次数、实际启动、击杀、脱战、死亡、撤离失败及血量变化。窗口为决策后 10 秒，未结束和断档按未知统计。分组缺失、未知结果或提前组未启动时返回 3。试用记录排除在原有退路丢失模型训练及旁路误差之外。

### 隔离提前逃生试用样本

从 2026-12-26 新增 routeTrialUnknown 的训练工具起，承压模型 v1、v2 遇到提前组分配或带试用编号的撤离时，将受影响的承压窗口记为未知。分配后未能启动也按未知处理。原策略组按原有判定继续统计。使用 `pressure` 查看每组的 routeTrialUnknown，它包含在 unknown 中。

普通撤离模型 hunt-retreat-v1 的训练、验证、最终测试和预测复核排除带 RouteTrialId 的撤离，避免试用结果改变普通撤离的失败率、损血和成功耗时。原始样本仍可通过 `retreat-routes` 按 RouteTrialId 查看，并用 `escape-trials` 和 `escape-follow` 复盘。历史候选的 `verify` 可尝试旧口径，仍须逐字节匹配。新一轮训练使用新口径。

选怪、接近、额外引怪、聚怪、承载和补刀观察遇到提前组分配或带试用编号的撤离时，中止尚未完成的判断。已确认的结果保留。原策略组继续观察，后续重新选怪可开始新窗口。选怪周期和清理路线的周期对照也使用这条边界。使用 `cycles` 查看 RouteTrialUnknown，`adds` 和 `packs` 查看 routeTrial 原因。未完成的结果不计入原动作的失败率。

从 1.0.86.1226 起，本地承载与聚怪观察也在试用介入时清理受影响的近期记录。客户导出仍保留分组、实际撤离和战斗结果。历史样本可直接用新版工具重算。

### 提前逃生后的 30 秒

```powershell
.\TrainHunt.exe escape-follow .\after.db
```

每次分组输出一行，按 Id 追踪实际启动、脱战、恢复战斗或重新选怪、首次击杀和原目标击杀。时间从分组决策开始，单位毫秒。只有带相同试用编号的撤离会计入 Started。脱战后首次选怪或重新交战计入 Resumed，MeanResumeMs 从脱战开始计时。

escape-trials 同时输出两组的 30 秒统计。Kills30sChange 是提前组每次分配平均击杀数减去原策略组的对应值。两组都要有完整窗口，且提前组全部实际启动。遇到断档、重叠分组、会话中断或跨过截止点时击杀或生命状态变化，窗口击杀数留空。死亡单独统计。原有退出码仍反映 10 秒结果，复核时还要检查 Complete30s 和 Assigned。

### 按发布版本复核提前逃生

```powershell
.\TrainHunt.exe escape-evidence .\release\hunt-release.json .\series\new-round .\after.db
```

保留发布凭据旁的原始客户压缩包，以及训练轮次的清单、模型和数据快照。工具校验文件摘要，按客户版本、分组时间和退路模型版本筛选试用记录，复算预测分数。MissingOrigin、OtherClient、BeforeRelease、OtherRevision 是按顺序排除的分配次数。Reused 记录与训练、验证或最终测试来源重合的分配次数。改名或换角色后仍按安装标识核对。

Groups 保留每组的实际结果。IndependentCustomers 只统计有完整来源记录、职业经过训练和测试、两组均完成观察且能计算 30 秒击杀差值的独立客户。每个客户只计一次。样本不足两名独立客户、任一组每侧不足 20 次、来源或职业不符合条件、结果不完整、缺失血量、死亡、提前撤离失败或平均击杀下降时返回 3，需人工复核。文件或预测校验失败返回 1。返回 0 表示通过这些初筛条件，是否扩大试用仍需结合实际收益判断。

## 客户怎么取数

在含本次改动的程序中，启动自动挂机并保持战斗学习开启。无需先打完一场战斗。账号管理 → 战斗学习 → 挂机数据，选择当前账号或全部账号，保存 `hunt-training-*.jsonl.gz`。这份文件包含位置、时间和战斗环境，按授权范围选择账号。原“导出训练数据”仍然提供 V2 技能样本，供 Build/TrainRogue 使用。

也能从完整 SQLite 备份读取 `config/combat-learning.db` 的 HuntFrames 表。程序运行中只复制主文件可能缺少 WAL 中的记录，优先使用界面导出。原库还含其他表，导入器只查询挂机表。文件中没有 V3 表的旧版无法还原过去的野外现场。

设置环境变量 `WOWWOW_HUNT_TRAINING=0` 并重启账号可单独关闭新增采集。关闭原战斗学习也会关闭 V3。原冻结开关控制学习策略，不能当作停止记录。日志事件为 `hunt.training.ready`、`hunt.training.failed`、`hunt.training.disabled` 和 `hunt.training.closed`，关闭时看 written 和 dropped。

1.0.31.1225 起，保存前会展示实际时间范围、账号范围、记录数、已关联战斗数、压缩大小和字段范围。取消会清除预览临时文件，保留原目标文件。本地按七天和 50 万条上限清理，建议在触及任一上限前导出。重复导出允许时间重叠。

### 检查周边调查覆盖

本机默认数据库位于 `%LOCALAPPDATA%\WOWwow\config\combat-learning.db`。导入后执行 `TrainHunt surveys .\local.db`，按客户代号、客户端版本、职业、地图和阶段统计。Frames 为记录帧数，CompleteThreats 为完整调查中发现追兵的帧数，Pressure 为带承压记录的帧数，Rates 为有连续承压观测间隔的帧数，Choices 为选怪记录数。训练可用窗口数另看 `pressure` 和 `targets`。

1.0.87.1226 起，采集器从已发布快照记录调查缺口。partial 表示调查不完整，contacts 表示有未识别接触对象，both 表示两者同时出现，stale 表示调查时间超出允许范围。complete 表示完整。旧记录和缺少调查时使用 incompleteUnknown 或 missingUnknown。统计保留未知值，避免把缺失调查解释成周围安全。

## 多客户批次和统一训练

在 Windows x64 安装 .NET 8 运行时并解压开发端工具。先确认每个客户授权用途和保留期限。不同授权范围请分库。同一个客户的所有设备和重装实例仍要用同一客户代号。不要填真实账号。建议把每个客户的数据放入单独目录，在开发端执行以下命令。

```powershell
$tool = '.\TrainHunt.exe'
& $tool preview .\local.db A .\incoming\A
& $tool import .\local.db A .\incoming\A
& $tool import .\local.db B .\incoming\B
& $tool import .\local.db C .\incoming\C
& $tool batches .\local.db
& $tool coverage .\local.db hunt-pressure-v2
& $tool train-all .\local.db B C .\round-001
& $tool replay .\round-001 hunt-pressure-v2 10
& $tool stage .\round-001 hunt-pressure-v2 .\trial-001
& $tool verify .\round-001\private-samples.sqlite B .\trial-001\hunt-pressure-v2.json C
```

1. preview 在本地临时副本中依次预演目录顶层的 .db 和 .jsonl.gz 文件。关闭时删除临时副本，预留足够磁盘空间。import 按文件提交，单个文件冲突或损坏时回滚该文件，其他文件继续处理。检查退出码和错误输出。整包重复会显示 AlreadyImported，部分重复看 Added 和 Duplicates。
2. 每份新记录包含本地训练库随机编号、库内随机角色编号和客户端版本。数据库复制会保留编号。相同安装编号在同一开发库不能分给两个客户。旧记录没有该编号，MissingOrigin 给出缺失量。批次 ID 取自按输入顺序规范化后的记录内容。压缩方式变化不会增加同一批次。
3. train-all 会在全新目录固定数据库快照、训练工具标识、客户分组、批次清单、候选和评分。B 参与验证筛选，C 保留到 stage 做最终测试，其余客户参与训练。数据不足或风险预测没有区分度时跳过对应任务。二十二个任务包括两版掉血风险、两版多怪承压、增援前承压、收尾、多怪掉血、出口、选怪损血、选怪额外追击、选怪地点历史、同类主动怪再次出现、整备返程延误、接近目标受阻、完整选怪周期、多点换区、换区首杀、投掷后等待、移动拉怪、逃生、首段路线和后续逃生路段。技能连招仍由 TrainRogue 训练。保留当轮工具和目录，勿将 private 文件交给客户。
4. stage 只对已选候选做最终测试。工具检查快照、复训结果、正反例、预测区分度及相对固定概率基线的误差。输出仅含模型和 trial.json。SplitEvidence 为 aliases-only 表示历史数据仍依赖人工分组，installation-checked 表示已核对安装编号，两者都需要操作者核实实际客户独立性。不能反复用 C 调参。通过离线测试后先小范围旁路试用，另行比较现有模型与实际挂机结果。
5. 撤销一份已导入的文件用 `undo <库> <完整批次ID>`，仅移除该批次独有记录，旧版导入且无法追溯批次的记录保留。使用 `exclude .\local.db A .\without-A.db` 从独立副本排除 A 并保留原库。既有训练快照和已发模型不会随之改变。按 private-training.json 的 Training、Validation、Reserved 和 Batches 查找受影响版本，重新选择独立分组并训练。

### 撤销前检查重叠记录和训练影响

```powershell
.\TrainHunt.exe batches .\local.db
.\TrainHunt.exe preview-undo .\local.db <完整批次ID> hunt-loss-v1
```

把尖括号及其中内容替换成批次 Id。预览在临时副本执行撤销，原库保留。OriginalAdded 是当时新增的帧数，Removed 是现在撤销会删除的帧数，Shared 是其他批次或旧库仍引用的帧数。RemovedRuns 是会完全消失的会话数，RemainingFrames 是该客户剩余的帧数。

指定模型时，Before 和 After 统计该客户撤销前后的有效窗口 Labelled、其中的危险结果 Adverse 和缺少结局的窗口 Unknown。统计按训练筛选条件计算，位于客户权重调整之前。撤销一帧可能让多个窗口失去结局。省略模型名时只核对记录归属。其他批次发生变化后需要重新预览。

### 下一批该收什么数据

用创建本轮的同一份训练工具，按模型查看详细采集清单。已生成候选、验证未通过和数据不足的任务均可查询。

```powershell
.\TrainHunt.exe collection-plan .\round-001 hunt-pack-v1 20
```

工具核对封存快照、客户分组和批次，重新计算训练结果。清单只统计训练和验证客户，不生成留验凭据。每类默认列出 10 项，可指定 1 至 100。总数不受显示条数影响。

- MissingTraining 列出验证中出现但训练支持不足的分组，优先显示受影响的验证记录多、危险结果多的分组。Sources 列出各训练客户的原始数、有效数及权重限制。Shortfall 是达到该模型最低支持量还差的有效记录数。
- MissingValidation 列出已有训练记录但没有已知验证结果的分组，按有效训练量排序。优先从独立验证客户补充相似场景。Scene 展示对应分组中出现最多的场景，缺验证时使用训练场景。
- Incomplete 按场景列出缺少结局的训练和验证窗口。先核对断档、提前退出或其他动作介入。一个场次可能包含多个窗口，不能直接当作客户数或战斗场数。

清单仅供本地使用。达到支持量后仍需满足结果多样性、独立验证和最终测试要求。

从 2026-12-26 起，train-series 和 train-all 每项任务的输出和本地 private-training.json 都带 Collection。训练失败或缺样本时也能看到诊断。只统计训练和独立验证客户，排除最终测试客户和未参加随机试验的返程选择。客户模型文件不带这些明细。

1. 先看 Issues。training-empty 或 validation-empty 表示对应一侧没有确定结果。对照 TrainingUnknown 和 ValidationUnknown 判断是否已有观测但缺结局。no-adverse 和 only-adverse 表示只有一种结局。优先补充自然发生的完整记录，不要人为制造死亡。
2. Fallback 是独立验证中只能使用总体概率的记录数。FallbackKeys 是涉及的分组数。Priority 按受影响记录数、危险结果数降序列出前十组。ExampleScene 是该分组的一个职业、地图、血量和阶段示例，同一分组可能覆盖多个场景。
3. Shortfall 是该分组距离最低支持量还差的有效训练条数。例如聚怪分组已有 19 条有效训练记录，还差 1 条。客户权重调整可能改变有效数量，不能保证新增一条原始记录就能补足。优先从训练客户收集相似场景，保持验证和最终测试客户独立。
4. DistinctPredictions 少于 2 时，即使记录很多也无法验证区分风险的能力。补足数量后还需核对独立验证和最终测试结果。validation-fallback 是覆盖提示，单独出现不代表训练失败。发布前会重算并核对候选的采集建议。

### 连招和战斗压力一起看

在开发机执行 `TrainHunt.exe combos feedback.db`。使用原有 V3 挂机导出，无须客户另开采集。每行是一组统计，保留客户代号、职业、地图、阶段、模式、威胁数、精英数、前后技能及用途、任一步是否有模型介入、后一步主动目标标记。不同等级可进入同组。

- Band 沿用挂机风险报告的分档。在第二步反馈写入帧，角色每秒净损血占最大生命的比例低于 1%、1% 至不足 4%、至少 4% 分为 low、mid、high。目标每秒净损血达到上次观测剩余血量的 10% 记为 fast，否则为 slow。目标不匹配或数据缺失时对应项为 unknown。它们描述当时的战况，不能当作角色固定战力或出手前的预测。
- Starts 是第零步。MissingPrevious 包括前一步缺失、目标变化、时间逆序和记录中断。Pairs 仅统计同一次战斗、同一目标、步号连续的相邻两步。三步连招可贡献两对。重复的战斗步号会报错。
- Clean 要求两步都有已确认回执和效果、没有重试或混杂标记、反馈均在 10 秒内，且前一步反馈不晚于后一步出手。其余配对计入 Uncertain。Measured 只统计 Clean 中第二步双方净损血百分比齐全的记录。均值保留负数表示净回血，不能解释为技能单独造成的伤害。
- RiskKnown、Adverse 和 RiskUnknown 使用第二步反馈帧之后的挂机掉血窗口。4 至 6 秒后角色净损血达到最大生命的 10% 或窗口内死亡计为危险。缺结局保留未知。CleanRiskKnown 与 CleanAdverse 只看干净配对。相邻窗口可能重叠，不能把配对数当作独立战斗场数，不能据此直接认定模型有收益。

完整连招训练仍使用 TrainRogue 的战斗数据。这里可用于挑选需要回放的场景，不作为完整连招可训练数量。

### 核对连招训练与挂机风险

同一批客户的战斗导出和挂机导出分开保存。例子中 feedback.db 已用 TrainHunt import 导入挂机记录。开发机上生成新候选时执行第一行，已有候选可直接从第二行开始。多份战斗数据按同一清单追加到前两行末尾。战斗输入支持 .jsonl.gz 或备份 .db，不支持缺少原始步号的旧探针 .jsonl。

```powershell
.\TrainRogue.exe --sequences candidate.json combat-training.jsonl.gz
.\TrainRogue.exe --sequence-audit private-index.json candidate.json combat-training.jsonl.gz
.\TrainHunt.exe sequence-review feedback.db candidate.json private-index.json
```

第二行重新运行连招训练的过滤、去重、时间分组与最终拟合。只有复现的模型文件字节完全一致、总步数和计时步数相符时才生成新的私有索引。保留原始战斗编号、步号、出手偏移、技能编号、历史深度和验证分组。索引不得随客户包分发。不同战斗可能产生相同的模型字节，复现结果不证明历史输入唯一。保留原始批次，使用自己刚生成的索引。索引没有数字签名。

第三行核对模型摘要和记录数量，再按战斗编号和原始步号关联。Conflicts 表示同一步的职业、技能、出手偏移、反馈或回执冲突。HuntOnly 表示只有挂机记录，可能是战斗档案缺失或训练已过滤。ModelOnly 表示该训练步缺少挂机反馈。三项互斥。冲突或没有任何匹配的确认步时返回 3，数据错误返回 1。其他情况返回 0，仍需查看覆盖情况。

Confirmed 是匹配的确认步。MatchedPrefixes 是其中有前招上下文且挂机相邻两步都匹配的数量。TimingOnly 只用于收尾耗时，不计入确认步。Groups 中按 Sequence 再拆分风险，train 表示时间切分的训练段，holdout-refit 表示当时用于验证、最终重新拟合时纳入的后段。后段不能再当作成品模型的独立测试。统计描述输入经验，不能保证每个模式仍留在有限容量的模型中。正式发布前仍要另用独立客户验证。

### 用额外客户对比两版连招模型

在开发机运行 `TrainRogue.exe --sequence-compare plan.json`。先用 TrainHunt import 把训练和测试各方的挂机导出按客户代号导入同一个库。保留两版候选各自的战斗训练原件。以下路径相对计划文件，Tests 中的 Customer 必须和导入时的代号一致。

```json
{
  "HuntDb": "feedback.db",
  "Current": {"Model":"old.json","Files":["A.jsonl.gz"]},
  "Candidate": {"Model":"new.json","Files":["A.jsonl.gz","B.jsonl.gz"]},
  "Tests": [
    {"Customer":"C","Files":["C.jsonl.gz"]},
    {"Customer":"D","Files":["D.jsonl.gz"]}
  ]
}
```

- 两版各自从声明的战斗档案重新拟合并逐字节核对，支持战斗导出和备份 .db。缺少历史原件或旧探针没有战斗编号时不能据此确认独立性。测试数据只参与打分。已有模型和数据库均只读。
- 通过战斗编号、原始步号、技能、出手偏移关联挂机记录。每场参与比对的战斗至少有一个可对应的技能且有安装标识，才算已关联。跨组重复战斗、客户混用、安装标识或运行编号跨客户、关联动作冲突均报错。只凭档案无法辨认更换安装后又换代号的同一客户，收集时应保持客户代号稳定。
- ByStep 比较两版都能预测的已确认动作，ByCustomerChangeMs 对各客户的平均绝对误差变化等权平均，ByPrefix 仅看出手前存在连续技能历史的动作。ChangeMs 为新版减旧版，负值表示更准。目标值是实际出手后剩余击杀耗时，上限 20 秒。Lost、Gained 和 Neither 分别表示丢失覆盖、新增覆盖和均无法预测。LostHistory 表示旧版能匹配历史，新版只能使用无历史预测。收尾计时 Timing 单列。
- 返回 2 表示输入或隔离检查失败。返回 3 表示需要复核，包括未关联、少于两名测试客户、任一客户缺少共同预测、客户或技能分组误差上升、丢失覆盖或历史、按动作或按客户或有历史动作的误差没有下降。返回 0 仅表示通过本轮离线筛查。小样本仍可能偶然通过，不能证明换招后实战收益提高。用过的测试客户参与调参后，应另留新客户做最终验收。工具不会自动发布。

### 从正式版的 162 条连招经验首次升级

2026-12-26 在本地将 .artifacts/combat1225 中含出招记录的 7 份早期日志与 .artifacts/learn1225 中 4 个数据库的 SQLite 备份合并，重建 50 场、162 个动作、112 种组合的 RogueSequences.json，逐字节匹配仓库正式文件。另一个 RogueBaseline.json 按当前训练规则得到 153 条，与正式 176 条不一致，保留原有正式文件。两个模型不可互换。

该批战斗产生时尚无安装标识。首次升级可以在上述计划的 Current 内额外指定 LegacyOwner，填原始数据归属方的稳定代号，Files 列出这 11 份原件。仅支持原始正式连招模型。保留的 plan.template.json 采用 local-archive 作为这批本地历史的代号。模板里的 A、B、C 是占位示例，分别对应新增训练客户和两名外部测试客户。复制模板再填写实际文件及代号，不要把测试客户用作训练客户。

1. 旧版复现需同时通过正式文件 SHA256、原始战斗编号、时间与有效动作摘要校验。未标记 LegacyOwner 的正常流程仍拒绝旧探针。Candidate 不能使用 LegacyOwner。后续升级以最近一次发出的正式候选及其完整训练档案作为 Current，移除 LegacyOwner。
2. 新增训练与测试须晚于这批旧战斗。训练和测试档案仍要有挂机记录关联。测试客户不得与历史归属方相同，测试记录必须带有原始正式模型摘要。缺失或不同会增加 TestSeedMismatch，返回 3 要求复核。LegacyBattles 单列历史场数，Unlinked 只按新档案计数。
3. LegacyInstallationVerified 为 false 表示原始安装无法由旧日志验证，核对采集来源后再使用。换代号或重装的同一客户不能算外部独立测试。不能确认来源时不要发布。首次方案同时适用于 --sequence-compare 和 -SequencePlan，旧日志仍不能用来生成逐步关联的 --sequence-audit 索引。

原始日志和本地数据库含私有信息，只留在开发端。保留私有快照、hashes.json 与模板，勿随工具或客户包分发。

### 核对正式两招耗时模型

2026-12-26 追查了前述 176 与 153 的差异。相同的 7 份出招日志和 4 份数据库，用旧版训练器以及新版只读回放都能逐字节复现仓库中的 RogueBaseline.json。旧版计入了击杀前 1 秒内的 18 条早期日志待确认动作和 5 条数据库 kill_pending 动作。这些动作缺少明确的输入回执，不能当作技能命中。合计为邪恶攻击 7 条、刺骨 16 条。按当前条件筛选后从 51 场 176 条变为 50 场 153 条。正式文件未替换，新训练仍排除这些不符合条件的动作。

在开发机上执行下列命令。$private 指向开发端原始快照目录，$later 指向更晚的战斗档案。无需回放时可省去 --later 及其后参数。

```powershell
$files = @((Get-Content "$private/plan.template.json" -Raw | ConvertFrom-Json).Current.Files | ForEach-Object { Join-Path $private $_ })
.\TrainRogue.exe --baseline-audit "$private/RogueBaseline.json" @files --later $later
.\TrainRogue.exe --baseline-coverage "$private/RogueBaseline.json"
```

- baseline-audit 只核对这版正式文件和原始历史编号、时间与动作摘要，不写出新权重。LaterBattles 为后续观测，不能包含原始战斗或早于训练截止时间的出手。OriginalMaeMs 是正式版平均绝对误差，CurrentMaeMs 是用当前筛选条件拟合相同原件后的误差。剩余击杀时间按 8 秒封顶。后续档案只用于打分，按时间隔离不能证明客户独立。
- baseline-coverage 可检查任意可加载的两招耗时模型。按 2 或 3 星、目标剩余 1–24 或 25–48 点生命、能量 45–79 或 80–200 列出 8 个分组。BuildShortfall 和 FinishShortfall 分别是距离每种动作至少 8 条的缺口。还要求目标最大生命 200–399、剩余生命不超过 20%、两种估计方向一致及差距充分。数量达标不保证换招。禁止将被排除的动作补成已确认样本。
- 本地后续 48 场 231 次观测中，正式版和当前条件重拟合版平均绝对误差约 1640 和 1668 毫秒，均没有达到两招模型独立换招门槛。正式版最接近门槛的是 2 星、剩余 25–48 点生命、45–79 能量，有 5 条邪恶攻击和 1 条刺骨。个人追加经验、连招模型和阶段策略另计，此结果不能说明客户实战没有介入。

### 查两招为什么缺少可比较样本

执行 `TrainRogue.exe --baseline-opportunities combat-training.jsonl.gz`，也可输入战斗数据库备份或多份档案。沿用两招训练器的整场筛选、战斗编号去重与有效步筛选。缺少候选记录的早期探针不能用于此命令。AdmittedBattles 只包含整场筛选已通过的盗贼战斗，争抢、未击杀或整场被排除的记录不在分母里。

1. Steps 为整场筛选后看到的全部步骤。StepGroups 按技能与技能等级、星数、目标最大生命、剩余生命、能量、候选集、剩余血量比例依次归类，每步只计一次。
2. BucketSteps 表示满足两招统计分组的动作，ExactPair 进一步要求候选刚好为 1757 和 6760。FilteredPairSteps 是这批动作中未通过实际训练筛选的数量。TrainedPairSteps 是进入模型低血量分组的数量。
3. WithinTwentyPercent 只统计已进入训练且目标剩余生命不超过最大值 20% 的动作。Builders 和 Finishers 统计其中的两种技能，TimingOnly 是其中只能用于计时的收尾动作。TrainingCoverage 是新训练数据的分组覆盖，WindowCoverage 只看满足上述比例的子集。两者都不含旧模型的初值。
4. 2026-12-26 后续本地样本有 48 场 315 步，其他技能或等级 47 步，星数不符 162 步，剩余生命不符 102 步。仅 4 步同时有两种候选且进入低血量训练分组，其中 1 步剩余 48/239，超过 20%。其余 3 步均为邪恶攻击。不能凭离线字段还原临发安全复核、个人设置、其他阶段已经介入等条件，不能直接当成 3 次允许试招。

### 将通过验证的连招模型打进保护包

在开发仓库原有的 Build/New-Release.ps1 命令末尾追加 `-SequencePlan D:\training\plan.json`。使用上一节的同一份计划。Current 应指向客户上次使用的模型，优先核对上次 sequence-release.json 的 Selected 或上一版程序自检的 sequenceSha256。工具能复现指定对照，无法推断客户机器实际安装的版本。首次升级如果缺少旧模型的训练原件，保留当前内置模型，先整理来源档案。

1. 打包脚本在隔离目录编译 TrainRogue，重新对比。需复核或失败时停止。通过后分别复制、核对前后两份模型，只有新模型作为 Wow.RogueSequences.json 嵌入。保护后通过 --verify-combat-model 检查实际摘要。没有指定这两个选项时仍用仓库原有模型。每次正式构建都要明确选择所需版本。
2. 保留完整发布目录。sequence-release.json 记录归档摘要、对照和选中模型摘要、训练器及报告摘要。private-protection-output/sequence 保存 previous.json、selected.json 和 comparison.json。私有报告可能有客户代号。只向客户分发成品压缩包或原有签名更新，禁止分发开发目录。收据用于本地一致性核对，不能代替签名。
3. 需要恢复对照模型时沿用原有构建参数并提高客户端版本，移除 -SequencePlan，改用 `-SequenceRollbackFrom D:\releases\上一轮候选发布目录`。脚本核对原压缩包、比较报告和两份模型。回滚只恢复该次计划里的 Current 连招模型，保留其他模型需继续提供各自参数。不会恢复整套历史客户端或删除客户学习记录。
4. 用 `python Build/TrainRogue/verify_sequence_release.py 候选发布目录 回滚发布目录` 验证可信的本地构建。脚本核对归档中每个文件与本地安装目录一致、检查私有文件和回滚关联，并运行本地程序的模型自检。若指定了非默认程序名，在两个目录后追加程序文件名。

2026-12-26 在隔离目录使用模拟客户档案验证。两个保护构建都通过启动探针，各 31 个安装文件与归档逐字节一致。候选 27 条，回滚 13 条，摘要与各自的输入一致。篡改私有对照模型、改动比较报告、仅一名测试客户均被拒绝。未发布这些模拟模型，未测真实战斗收益。

### 复核随机连招试用

同一个客户、同一时间段导出挂机数据和战斗数据。将挂机文件导入本地库，再用一份战斗导出关联复核。每份战斗导出的决策组、装备组和技能组编号只在该文件内有效。不要拼接多份导出或累加重叠窗口。

```powershell
.\TrainHunt.exe import .\feedback.db A .\hunt.jsonl.gz
.\TrainRogue.exe --sequence-trials .\combat.jsonl.gz .\feedback.db
```

- All 包含所有未超时的引导式随机连招决策，Adjacent 是挂机记录明确标注相邻血量试用的子集。ExpiredTrials 单列超时回退，UnknownBranch 为无法确认分支的决策数。旧档缺少标记时不能推断为相邻试用。
- Trial 和 Control 分别为试用与默认打法。Assigned 在清洗前统计，Deaths、AddedEnemy、PendingKills 包含未入选的场次。Accepted 是客户端接受的对照记录。Verified 还需两份导出的战斗、步号、技能、时点和选择相符，有对应角色、模型、策略、装备和决策分组，技能确认且无混杂或重试。Unlinked 表示缺少完整关联或分组。重复战斗、重复关联技能、冲突和耗时不符会中止复核。
- 按客户、安装、角色、客户端、模型、地图、模式、策略、等级、怪物、装备、技能、抽签分支和场景分组。每组按两臂中较少的样本数加权汇总组内均值差。所有差值均为试用减默认，负值表示该指标降低。无匹配时返回 null。权重仅用于汇总，不能当成独立配对场次。
- RiskWeight 对应所有已关联分组，ChangeDeathPoints 和 ChangeAddedEnemyPoints 是死亡和额外引怪发生率的百分点差。MatchedWeight 对应双方均有 Verified 的分组，ChangeMs 为决策至战斗结束再加战后恢复的毫秒差。LossWeight 仅统计双方均有损血观测的可比较分组，ChangeBattleLossPoints 为整场损血占最大生命比例的百分点差，最高按 100% 计。
- 先看两边未关联、死亡、额外引怪和未确认数量，再看耗时。只在成功确认的场次中提速不代表全部挂机收益提升。工具只提供复核证据，不自动发布或晋升。

### 发布后核对连招介入

从 1.0.67.1226 起，V3 挂机导出的 Origin.SequenceSha256 记录客户端内置连招文件的 SHA256。每个进程首次写入时计算一次。它只标识随包提供的模型。角色本地经验仍单独累积。旧记录缺少摘要时保留未知，不能按客户端版本猜测。

用 `TrainHunt.exe performance feedback.db` 可单独查看一批数据。按角色、地图、模式、配置和版本分组。以下计数只涵盖已有出手记录的连招决策，发键前取消的建议不计入。

- SequenceDecisions 是有关联决策的技能步数。SequenceRecommendations 表示建议偏离默认，SequenceSelections 表示最终选择偏离默认。SequenceSeedSupport 表示所选预测使用了内置样本，不能据此认定内置模型促成了换招。
- SequenceChangedState 和 SequenceDiverged 分别统计临发状态改变、实际技能与选择不同。排除这两类后，按选择实际换招计入 SequenceIssuedChanges。
- SequenceConfirmedChanges 还要求战斗模块标记介入、回执与反馈均确认、无重试或混杂。SequenceConfirmedWithSeed 是其中所选技能预测含内置样本的次数。重复的战斗步号会报错。
- 从 1.0.68.1226 起，技能步的 Sequence.AdjacentDraw 标识由相邻血量经验触发的随机比较。AdjacentTrials 和 AdjacentControls 按原选择分别统计试用刺骨与保留邪恶攻击，包含提交前改回其他技能的记录。AdjacentConfirmedTrials 只计符合 SequenceConfirmedChanges 的试用。未关联技能步的抽签、排名超时和旧版无标记记录均不计入这三项。不能用抽签数代替有效对照数或收益。

保留 sequence-release.json 及其同目录原始压缩包。用 `TrainHunt.exe sequence-field sequence-release.json before.db after.db` 复核更新前后的盗贼挂机表现。适用于候选及回滚收据。先核对压缩包摘要，再核对更新后客户端版本、内置摘要及发布时间。按客户、安装、角色、地图、模式、规则和挂机策略匹配唯一的较早对照组，要求旧版摘要等于收据的 Current。建议分别导入单次更新前后时间段，避免多个旧客户端混在一起。

返回 1 表示数据或收据错误。返回 3 表示需复核，包括缺少摘要、对照不足或不唯一、少于两名匹配客户、非自适应、缺少有内置样本支持的确认换招、无击杀、死亡率或意外增援率上升、每小时击杀未增加。返回 0 只表示没有触发这些检查，仍需核对观测时长、角色能力变化与场景差异。首批接入前的旧客户没有摘要，需要先用新版保留一次基线再评估后续更新。

## 选怪周期效率预测

1.0.63.1226 增加第 20 项任务 hunt-cycle-v1。旧版 V3 数据只要有选怪记录、连续快照和确认击杀计数，就可以重新训练。用 `TrainHunt.exe cycles local.db` 查看各客户各分组的周期、耗时、击杀、死亡、拾取、恢复和维护统计。用 train-series 批量训练，或用 train-cycles 单独试算。发布流程仍走 replay、stage 或 stage-upgrade，经核验的模型用 -HuntCycleCandidate 嵌入试用包。

周期从记录选怪的帧到下一次记录选怪的帧，含途中接近、绕行、战斗、拾取、恢复、跑尸与整备等实际耗时。发生死亡或完整周期零击杀算不利结果。其余按每次确认击杀平均耗时是否超过 30 秒分类，恰好 30 秒算达标，35 秒打两只也算达标。30 秒是 v1 试验阈值。没有把击杀折算为经验、金币或净利润。时间包含后续找怪与等待，无法单独归因于某只怪。

换运行、角色、地图、策略、版本倒退、缺序、超过 6 秒的采集间隔、异常击杀计数或未完成时，保留已证实的死亡，其他结果按未知处理。InterruptedDeaths 只记已看到死亡但周期未完整结束的场次，不混入完整周期的每小时统计。请同时检查 Unknown，不能只看已知样本。

模型以选怪时的职业、地图、血量区间、怪物特征、步行距离、周边环境和沿路风险分组。Shadow 和 Adaptive 模式下，有模型的客户端只旁路记录候选分数，样本支持少于 20 时概率为空。Policy.CycleModel 保存版本，CycleScores 顺序对应 Choice.Options。只用实际选择的目标计算预测误差，review 会核验各候选分数。模型不会改变技能、移动或选怪。客户实机收益、缺帧率、不同职业的时间预算及多开开销待验证。

## 选怪效率对照试验

1.0.64.1226 起，具备 hunt-cycle-v1 模型的试用包会记录满足条件的建议。默认保持原选择。只在指定试用进程启动前设置 `WOWWOW_CYCLE_TRIAL=1`，并启用 Adaptive、战斗学习、V3 采集和自由挂机智能选怪，才允许对照改选。移除变量后重启恢复旁路。未带效率模型时无效。

只有角色和宠物均未参战、确认安全、血量至少 60%、调查完整且及时、候选均通过原有筛选时才考虑改选。选怪、地点、接近和刷新风险的已有建议优先。试验只比较同等级差、同主动性、同直达条件的普通怪，不能增加周边怪物数量，沿途与终点无已知危险，距离和步行增量均不超过 1.4 码。若已有接近或风险模型，备选不得比原目标更差。双方训练支持数至少 40，原目标不利概率至少 35%，备选不高于 20%，且至少改善 15 个百分点。阈值是初始试验参数。

符合条件时每次独立分配，约一半保留原目标，一半采用建议。Choice.Cycle 记录随机决定编号、建议下标、是否参与试验、是否已改选、调查版本和地图。改选只表示提名改变，实际接近和击杀仍可能失败。performance 里的 CycleRecommendations 包括旁路建议，CycleTrials 只含试验分配，CycleSwitches 表示实际改选。approaches 区分 cycleShadow、cycleControl、cycle。

在本地执行 `TrainHunt.exe cycle-trials feedback.db hunt-cycle-v1.json`。工具复核各选项预测、版本和分组，按同一客户、角色、地图、策略及候选组合比较 Control 和 Switched。两组分别列开始次数、未知、已知不利结果、未完成但死亡、完整周期耗时、击杀、死亡和补给。变化量为改选组减原选择组。Incomplete 为真时有缺组或周期未结束。小样本不能证明效率提升。模拟验证覆盖过期调查、缺少完整信息、血量不足、其他模型优先、分组篡改和两组回传。真实触发率、净收益与控制机负载待验证。

### 核对改选后实际打了谁

开发机用 `TrainHunt.exe cycle-trials feedback.db hunt-cycle-v1.json` 复核已部署版本的原始模型。两组中的 Target 按本次提名的目标编号跟踪。每次选怪到下一次选怪只计一个周期。

- Contacted 表示看到目标接战或击杀证据。接战可以由角色战斗中锁定且正在交战、对该目标的确认技能反馈、完整新调查中的本方受威胁或宠物攻击确认。选中、移动、发键本身都不算。MeanObservedContactMs 是从记录提名到首次看到证据的平均毫秒数，受采样间隔影响。
- Killed 表示击杀计数增加一且 LastKill 与所选目标匹配。OtherKills 是期间击杀的其他怪物数量。OtherFirst 统计先杀其他怪的周期。OriginalKilledAfterSwitch 统计改选后仍击杀原目标的周期。新选怪帧只用于确认此前击杀，不能将它的战斗状态归给旧目标。
- CompletedKillRate 只按完整周期计算目标击杀率。NoContactAtClose 和 ContactOnlyAtClose 分别表示完整周期结束时没观察到接战，以及已看到接战但没确认目标死亡。Unresolved 是中断且没确认目标击杀。中断前已确认的目标击杀计入 Killed，但不计入 CompletedKills。完整周期的总击杀和耗时继续包含其他怪物。

用 `TrainHunt.exe cycle-impact feedback.db hunt-cycle-v1.json` 汇总同一模型的试验结果。先在同一客户、角色、版本、地图、设置和候选组合中比较两组。缺组或任一周期不完整时整组只报告数量，不计算收益。各组按两臂中较小的启动次数加权，先汇总到客户，再分别输出客户等权的 ByCustomer 和按匹配量加权的 ByMatchedVolume。变化量均为改选组减去原选择组。比例字段是小数，例如 0.05 表示增加 5 个百分点。任一纳入的组缺少用药记录时，相关用药变化留空。

退出码 3 表示需要复核。可配对客户少于两位、存在未配对或不完整组、任一配对组击杀速度或选定目标击杀率下降、死亡率或不利周期占比上升、任一汇总方式未提高击杀速度时都会触发。退出码 0 只说明未发现上述问题，不代表统计显著或允许自动发布。仍需检查样本量、恢复时间和药耗。单独的接战证据不能确定谁先攻击。

## 连续训练与最终测试隔离

准备多次更新同一产品时，建议从第一轮起改用 train-series。把各轮私有目录直接放在同一个专用目录下，试用包放在外面。不要将私有目录交给客户。示例假定 A、B、C 已经导入，D 是之前没有参与的客户。

~~~powershell
& $tool train-series .\local.db B C .\history\round-001
& $tool replay .\history\round-001 hunt-pressure-v1 10
& $tool stage .\history\round-001 hunt-pressure-v1 .\trial-001

& $tool import .\local.db D .\incoming\D
& $tool train-series .\local.db B D .\history\round-002
& $tool replay .\history\round-002 hunt-pressure-v1 10
& $tool stage-upgrade .\history\round-002 hunt-pressure-v1 .\previous-release\hunt-release.json .\history\round-001 .\trial-002
~~~

每条命令成功后再执行下一条，示例最后一步假定第一轮已经发布。C 可以在第二轮参与训练，D 负责独立最终测试。多轮共享尚未评分的预留客户时，只有先开始评分的一轮可以使用它。stage 和 stage-upgrade 开始最终评分就记录使用，即使未通过，其他轮次也不能再拿同一客户测试。同一轮的不同候选可以共用该轮预留组。

- 单项训练和 train-all 也会核对库内不同客户是否共享安装、挂机、战斗、技能所属战斗、逃生、返程或其他已记录的事件编号。一个客户的补传和跨帧记录允许重复出现相同事件。跨客户冲突在训练前拒绝，原始导入保留以便排查。
- train-series 还要求来源完整。训练和开始最终评分时都会扫描该目录下各直接子目录中的历史快照，检查新预留客户是否出现在历史训练、验证或已评分客户中。旧版私有目录没有评分尝试记录，按已经查看过最终结果处理。扫描成本随历史总量增加，运行在开发机。
- 请一起保留 private-series.id、private-series.log、各轮冻结库、私有清单、private-final-started.txt 和当轮工具。已登记的目录、清单或使用记录缺失时先恢复备份。不同根目录之间不会自动联查。已有普通轮次可将完整私有目录作为直接子目录纳入核验。独立的 train-all 不负责追溯其他轮次。
- 没有稳定客户代号、安装编号和共同事件编号时，程序无法识别同一人重装后重新取名的情况。客户不足时保留原模型，等有新来源再验证。

## 验证客户案例回放

2026-12-26 起，训练工具在汇总后按固定顺序输出模型分组、成功脱战时间和验证评分。相同的有效统计量不再因场次随机编号改变分组顺序而得到不同模型版本。新旧排序首次切换时版本可能变化。verify 可以按旧顺序重算历史候选，仍要求模型文件逐字节一致。每轮数据快照、批次、训练工具标识和时间各自保留。

在 train-all 后对状态为 candidate 的任务运行 replay。命令核验本轮工具、快照、分组、客户权重及模型文件，重新计算验证客户的样本。只在本地使用输出，包含场次和时刻，不要交给客户。建议先看以下几项。

- Labelled 和 Unknown 分别是有结局和缺少结局的数量。Fallback 表示训练证据不足、评分使用总体概率的已知结局数。各任务对不利结局的定义不同。
- WorseThanPrior 是误差超过总体概率基线的分组数。Weakest 按分组 Brier 减去 Baseline 从大到小列出，请同时检查样本数。如果差值都小于零，排在前面的分组仍有改善。
- Cases 按单次预测平方误差从大到小列出。Prediction 是候选离线预测，Loss 为真实记录按该任务定义得到的不利结局标志。Context 最多提供同次挂机之前 3 帧、当帧和之后 8 帧的摘要，OffsetMs 以案例帧为零。序号跳跃或提前结束表示记录不全，结局可能在显示范围之外。案例不等同于客户已使用该模型，也不能证明换个操作就会更好。
- 最后一个参数可省略，默认 10，范围 1 至 50。回放不展示最终测试客户的案例，不写发布凭据。仍需单独执行 stage。

## 已发布模型升级对照

首次试用一个模型可执行 stage。已有同类模型时，在新一轮 train-all 和 replay 后，选定候选，用下面的命令代替 stage。旧包的 hunt-release.json 和 ZIP 放在原目录，旧私有轮次保留训练清单、冻结库、对应模型和验证凭据。示例中的 round-002 应使用未参与 round-001 的新最终测试客户。

~~~powershell
& $tool stage-upgrade .\round-002 hunt-pressure-v1 .\previous-release\hunt-release.json .\round-001 .\trial-002
if ($LASTEXITCODE -ne 0) { throw '升级未通过，保留旧模型' }
~~~

工具核对指定旧包、模型文件、原验证凭据和数据快照。只能比较同一任务、不同版本。新最终测试客户与旧轮次任何分组的客户代号、安装编号或挂机场次重叠都会拒绝。旧库或新最终测试样本缺少安装编号时无法完成核验。同一客户重装后换代号仍需人工核实。旧包由操作者指定，工具不能确认客户实际安装了它。

第一行 JSON 是本地比较报告。All 在同一批有结果的记录上比较新旧预测，缺少依据时用各自训练集的总体概率。Matched 只统计双方都有依据的记录。Change 为新版减去旧版的 Brier 误差，负值代表改善。两项都要改善，且 LostCoverage 必须为零。GainedCoverage 表示新增覆盖。Unknown 计入缺少结果的记录数。Scenes 按职业、地图、血量区间和行为阶段列出误差变化，退步最多的排在前面。RegressedScenes 需逐项复核，小样本波动不会单独阻止旁路试用。

对照和原有独立测试全部通过后，第二行 JSON 为试用清单。trial.json 只增加旧包、旧模型摘要和汇总指标。分场景明细留在开发端。私有轮次的 upgrade-*.txt 绑定这次对照，开始最终评分后该任务不能改用普通 stage 或更换对照包。失败后不要删掉文件反复使用相同测试客户调参。旧版 stage 仍可在没有绑定的新目录执行，工具不会自动发现既往发布。升级对照只衡量预测，真实收益仍需 field-review。

## 验证后打包与版本追溯

2026-12-25 起，新发布脚本的所有 `-Hunt*Candidate` 参数都要求使用新版 stage 产物。只做基础采集、没有指定野外模型时沿用原打包方式。旧训练目录请保留原工具做历史复验。需要进入新版发布流程时，用新版工具对冻结的数据副本重新执行 train-all 和 stage，不能自行补写凭据。

例如已在同级目录生成 round-001 与 trial-001，试用的是 hunt-pressure-v2。把以下参数加入原有保护包构建命令，保留原授权、运行时和客户资源参数。

```powershell
$huntOptions = @{
    HuntPressureCandidate = '.\trial-001\hunt-pressure-v2.json'
    HuntTrainingDirectory = @('.\round-001')
}
# 在原有 New-Release.ps1 命令末尾追加 @huntOptions
```

1. stage 核对原始快照、客户分组、批次清单、权重及复训结果，独立测试合格后才生成模型和 trial.json。私有训练目录额外保存每个模型的 validated-*.sha256。保留整个私有目录，勿发给客户。重复 stage 需使用新输出目录，既有凭据必须相同。
2. Trial 中 Round 是私有清单的 SHA256，ModelSha256 对应模型文件，Trainer 标记训练工具，Format 标记 V3 格式。TrainingClasses 是有训练标签的职业，TestedClasses 是独立测试里预测有样本支持的职业。两者不保证每个职业均已验证收益。RequiredSpells 记录已知必要技能，投掷等待和移位拉怪要求 2764，空列表表示没有声明额外技能要求。实际行动仍需满足各自开关及运行时条件。
3. 发布脚本核对参数对应的模型类型、完整模型摘要、留验结果和私有凭据。多个模型可来自不同轮次，HuntTrainingDirectory 可传多个目录。省略时只搜索试用目录的上一级及其直接子目录。投掷等待或移位拉怪依赖 hunt-target-adds-v1。打包后还会启动受保护的程序，核对实际加载的模型版本。
4. 带野外模型的正式 ZIP 旁有 hunt-release.json，记录程序版本、原始压缩包名与摘要、时间、各模型版本及留验信息。归档时把原名 ZIP 和清单放在一起。给客户的副本可以单独改名。私有凭据和发布清单用于受信任的本地流程核对文件，不能代替更新签名。无模型的基础包及旧版无清单包不在查询范围内。

客户提出排除历史数据时，先在开发机查出关联发布记录。第二个目录包含训练轮次，第三个目录包含发布归档，可以分别设置。工具递归查找，跳过文件系统链接。

```powershell
& $tool impact A .\training-history .\release-history
```

Results 按模型列出关联的 ZIP 和版本。training 为训练分组，Effective 为该客户对此模型贡献的有效计数。validation 和 final-test 分别表示参与筛选和最终测试的分组。Batches 为该轮该客户的批次范围，不代表每个批次都有可用标签。ArchiveStatus 为 verified、changed 或 missing。私有清单或凭据无法匹配时输出 unlinked，不能判为无影响。存在未关联模型或相关 ZIP 缺失、变更时返回 3，没有找到任何发布清单时返回 1。客户代号必须与导入时一致。结果只能证明已打包，实际部署需另核对客户版本。旧包无此清单时需人工检查。排除后另建库、复训、留验、重新打包，保留旧版便于核查和回退。

## 更新后的实际表现复核

保留带模型 ZIP 的原名归档、同目录的 hunt-release.json、私有训练目录及已验证的模型文件。用相同客户代号分别导入升级前后的观察数据，时间范围不要重叠。建议每次只改变一个模型或一项介入开关。

```powershell
& $tool import .\before.db A .\previous
& $tool import .\after.db A .\feedback
& $tool field-review .\release\hunt-release.json .\training-history .\before.db .\after.db 0.25
```

工具先核对归档 ZIP、发布清单、训练轮次、私有凭据和模型文件，再查找与发布版本一致的客户记录。可以用新版复核工具读取留存的旧发布清单和模型，重新 stage 仍要使用当轮训练工具。客户时钟与打包机时钟需要一致。以下结果都只代表观测到的记录。

- Paired 为配对组数。按客户、安装、角色、职业、地图、规则、学习模式和挂机模式匹配。只有唯一且严格早于更新后数据的有效基线才计算差值。noBaseline 和 ambiguousBaseline 分别表示未找到或有多个可比基线。PolicySwitchesChanged 表示控制开关是否变化。装备、路线和玩家密度等条件仍可能不同。
- OtherClientGroups、UnknownOriginGroups 分别统计其他客户端版本和缺少来源的组。beforeRelease 表示组内含早于构建的记录。unknownPolicy、noVersion、versionMismatch 和 noDuration 分别表示缺少策略、无可核对模型、版本不匹配和无连续计时。这些组不做收益对比。NotObserved 记录包内有、该组策略未报告的模型。没有观测到某个模型，不能据此判定它被卸载。
- Risks 按模型分别核对客户实际写入的预测和当时版本的计算值。Labelled 是可以结算的预测数，Unknown 为已预测但无法确认结果的数量。没有足够支持或未写出预测的记录不当作成功。最后一个参数是低风险复核阈值，范围 0 到 1，默认 0.25，不改变客户端决策。Missed 表示预测不高于阈值且实际结果不利。MissedFraction 的分母是所有已知不利结果，LowRiskAdverseRate 的分母是已知结果中的低风险预测。Examples 最多保留五个可定位的运行编号、序号、时间和预测值。每种模型的目标不同，例如聚怪模型的不利结果也包含未观察到两只怪同时掉血，不能把所有漏判都当成死亡。
- After 和 Before 包含观测时长、确认击杀、死亡、撤离成功与失败、恢复时长、补给请求、选怪和出口改选率。WaitVetoRate、ShiftVetoRate 为对应决策中的否决比例。PressureTriggerFraction 为撤离中由压力模型触发的比例。连续拉怪与聚怪按尝试编号统计，每次尝试经过多个阶段只计一次。目标和出口改选只代表采用了不同方案，未必执行成功。
- Change 为更新后减更新前。UnplannedAddsPerPursuitHour 只按已有追兵、意图稳定、相邻调查完整且版本前进的可比时间折算，排除原计划目标和已记录的连续拉怪。额外追兵不一定由角色误引。OtherArrivalsPerObservedHour 还包含最初遇敌。SafeRetreatSeconds 只统计确认安全的撤离，应同时查看失败和未完成数量。缺少必要分母时差值为空。药水请求不等于实际库存扣减。

退出码 1 表示文件或预测核对等发生错误。退出码 3 表示需要人工复核，例如基线缺失、版本冲突、预测样本不足、职业未覆盖、出现低风险不利结果或某项收益变差。退出码 0 仅表示本次检查没有发现这些信号。样本量不足时不要据此扩大试用范围。此命令不会发布模型、自动调整开关或替客户回退。

## 多客户训练权重与新旧模型对比

开发端统一训练工具从 2026-12-25 的 key-lower-median-floor20-v1 版本起，单项训练和批量训练都按以下方式处理。保留每轮对应的工具和私有目录，旧模型仍可由原客户端加载。要复现以往训练或对旧训练目录执行 stage，请配套使用当时的工具。

1. coverage 按职业、地图、血量、阶段、近期自身净掉血速度和目标净掉血速度分组。sceneShare 为该客户在同一组全部已知结果中所占比例，含留验客户。没有已知结果时显示 unknown。loss 的分界为每秒 1% 和 4%，targetDrop 的分界为每秒 10%。这两项描述当时状态，不能直接解释为角色战斗力。
2. 训练先排除验证和最终测试客户。针对每个预测条件，统计每位参与者的已知结果数。仅一位客户有该条件时保留原计数。多人时，取排序后靠下的中位数与 20 中较大者作为单客户上限。例如两人分别有 120、20 条，这一组按 20、20 计。少于上限的记录不放大。不同条件独立计算，独有场景和其他客户没有覆盖的场景仍可能由单个来源主导。
3. 按各自原始不利比例乘以有效计数，按条件合计后四舍五入到整数。原来两种结果都出现过时，每种至少留一个计数。罕见事件的比例可能受取整影响。原始数据不删减，验证和最终测试按真实事件计分。模型 Train 和模型中的样本量使用有效计数。
4. 私有训练清单的 Weights 保留原始数 Raw、有效数 Effective、原始和有效不利数、客户明细 Sources 以及限制过的条件数 CappedKeys。EventRate 按原始事件平均，CustomerRate 先算每位训练客户的不利比例再取平均。stage 会复算并校验，客户代号和这些明细不进入试用模型目录。

用独立的新观察库比较已发布和候选模型。操作者需要核对实际客户身份、授权和时间范围，避免复用训练、调参或最终留验记录。

```powershell
& $tool compare-customers .\fresh.db .\old\hunt-pack-v1.json .\new\hunt-pack-v1.json
```

ByEvent 按全部已知事件计算平均预测误差，ByCustomer 给每位有已知结果的客户相同权重。Change 为候选减当前，负数表示预测更准。两者均包含缺少支持时使用的先验值。Matched 开头的指标仅统计两版均有足够支持的记录。Rows、MatchedRows 和 Segments 可定位客户及职业、地图、阶段和战斗压力的差异，其中 Baseline 为当前模型误差，Brier 为候选模型误差。没有已知结果的客户只计入未知记录，无法评价改善。

退出码 0 要求两个口径在全量和共同覆盖样本上均改善，至少两位可评价客户且每位都有共同覆盖，两种范围内都没有客户平均误差上升。其他有效对比返回 3，输入或执行错误返回 1。该检查不能代替样本量评估、分场景复核和实机收益验证。

## 本地开发端

用 .NET 8 或兼容 SDK 在仓库根目录构建。发布的命令行工具依赖 Windows x64 .NET 8 运行时。

```powershell
dotnet publish Build/TrainHunt -c Release -r win-x64 --self-contained false --artifacts-path .artifacts/hunt-v3 -o .artifacts/hunt-v3/trainer
$tool = '.\.artifacts\hunt-v3\trainer\TrainHunt.exe'
& $tool import .\local.db customerA .\a.jsonl.gz .\a-next.jsonl.gz
& $tool import .\local.db customerB .\b-backup.db
& $tool summary .\local.db
& $tool retreats .\local.db
& $tool train .\local.db customerB .\candidate-001.json
& $tool check .\candidate-001.json
```

- 同一客户的所有批次使用同一匿名代号。代号由操作者指定，不能自动识别客户重装。不要把不同客户的记录混入同一份输入。数据集路径需与客户原库分开。
- 每个文件独立事务。按 Run 和 Seq 去重，同一事件内容冲突或同一会话归属冲突时整份文件回滚。summary 统计记录数，不能把帧数当作独立战斗次数。
- train 将指定客户的全部记录留作验证，其他客户用于训练。两侧都需要有可用样本。输出文件必须是新文件。此工具只处理 V3 挂机数据。
- 模型按职业、战斗标志、挂机阶段、血量区间、威胁数量及是否在移动离开危险区分组，稀疏分组向训练总体比例收缩。未知战斗标志和未知怪物数单独分组。
- 标签取约 4 至 6 秒后首次可用时间点的净损血是否至少 10 个百分点，也计入此前观测到的死亡。序号中断、地图变化、时序异常、血量不可比或缺少结尾均不推断成功。窗口会重叠。
- Brier 为留验概率均方误差，越低越好。baseline 为训练侧统一概率。check 对版本、指标、样本数和概率范围做基础检查，不会重跑验证。未优于基线的候选不能加载。单次改善不能证明实际死亡率下降。
- 常规构建不带掉血模型。审核真实留验结果后，可以在隔离构建时指定 `-p:HuntLossCandidate=候选文件绝对路径`。模型资源名为 `Wow.HuntLoss.json`，有效时只写 ShadowModel 和 ShadowLoss，不接管动作。撤掉构建参数重新构建即可移除。不得把模拟测试模型作为客户模型发布。

### 风险误报和证据量

新版训练工具的 `review` 与 `field-review` 可以复查之前保留的模型和回传数据。前者按来源和阶段分析，后者先核对发布凭据，再按客户、角色、地图和策略等分组。每个模型的 Calibration 记录以下指标。

- Total 和 Bands 分别是整体和四档风险统计。边界按预测值划分，0 至 25% 含两端，超过 25% 至 50% 含上限，超过 50% 且低于 75%，以及至少 75%。UnknownFraction 是未知结果占该组已记录预测的比例。未知结果不进入误差或误报分母。无分母的比率为空。
- MeanPrediction 和 ObservedRate 是已结算样本上的平均预测风险和实际不利比例。Bias 为前者减后者，正数表示平均高估风险。Brier 为预测概率与实际结果的平均平方差。Baseline 用同一批样本和模型训练时的固定先验概率 Prior 计算。BrierChange 为前者减后者，负数代表表现好于固定先验。它不能直接表示优于上一版模型。
- FalseAlarms 统计预测至少 75% 而实际没有发生不利结果的次数，FalseAlarmFraction 的分母是实际没有发生不利结果的次数。LowRiskAdverse 统计预测不超过 25% 而实际发生不利结果的次数。FalseAlarmExamples 与 LowRiskExamples 各保留至多五个运行编号、帧号、时间和分数。单次预测落空不证明策略错误，角色采取避险措施也可能改变结果。field-review 自定义低风险阈值只影响 Missed 及其相关字段，不改变四档边界。
- Reasons 是试用复核提示。默认少于 40 条已结算预测记为 fewLabels，有已结算结果的运行不足两次记为 fewRuns，未知比例超过 25% 记为 manyUnknown。整体误差不低于固定先验记为 noImprovement，任一档至少 40 条已结算预测且误差高于固定先验记为 bandRegression。这些是初始观察门槛，不能保证统计显著性。同一轮运行中的连续预测可能相关。

`field-review` 出现上述任一提示时，对应模型的 NeedsReview 为真，命令返回 3。仍保留原有的低风险漏报、职业、版本、前后表现等检查。`review` 只输出分析，正常生成报告仍返回 0。两条命令均不会修改客户端或自动发布。

离线复核覆盖低风险漏报、高风险误报、分档退化被整体均值掩盖、样本不足、末尾无法结算、跨运行计数以及合法的正常对照。用 1.0.57.1226 模拟试用包的回传复查，8 条已结算预测中有 4 条高风险误报，另有 2 条未知。独立构造的 10 次模拟运行共 40 条高风险误报，低风险漏报为零，仍被标为需要复核。这些数据不能代替真实客户效果。

## 模型复核与下一轮客户反馈

保留每轮训练时的本地数据集快照、工具版本、留验客户代号和原始候选文件。客户收到的程序只嵌入通过审核的模型。数据集和客户代号留在开发端。

```powershell
& $tool train-environment .\local.db customerB .\environment-001.json
& $tool verify .\local.db customerB .\environment-001.json
& $tool import .\fresh.db customerC .\c.jsonl.gz
& $tool compare .\fresh.db customerC .\candidate-001.json .\environment-001.json
& $tool import .\feedback.db customerA .\a-after-update.jsonl.gz
& $tool review .\feedback.db .\environment-001.json
```

- train 保留 hunt-loss-v1。train-environment 训练 hunt-loss-v2，在前者的输入上增加周边威胁分组。普通主动怪和精英均可跟踪。根据最近三次不同怪物观测估算平面速度，拒绝掉头、跳点、过短或过长的间隔。以角色位置固定为假设，估计未来五秒是否进入配置半径。输出是接近迹象，无法证明真实仇恨或可通行性。只有新程序采集的记录可能带速度，旧记录仍可用位置。
- verify 用原数据与留验分组重新训练并逐字节比较模型。结果一致只证明模型可复现，不能证明源数据完全相同。未通过 check 的候选也会被拒绝。
- compare 在同一个额外客户的相同观测窗口计算两个模型的误差。调用方负责确认该客户从未用于两者的训练或调参。Brier 为新模型误差，Baseline 为旧模型误差。总体无改善时返回码 3，不能据此自动发布。还要检查各阶段表现、缺失率与独立会话数量。
- review 对更新后收回的记录按模型文件版本精确匹配，复算预测检查一致性，再按客户和阶段汇总。Baseline 为发布模型的训练总体概率对应的误差。没有匹配版本或预测不一致时报错。Phase 为星号的行是所有阶段汇总，Unknown 表示缺少可核对的结果。没有可用标签时误差为 null。
- 以上只比较概率预测。实际死亡率、主动躲怪收益和多开性能需要另行验证。不能将重叠窗口视为相互独立的战斗。

## 采集边界

- 复用 DmaHuntSession 已取得的正式世界快照和怪物快照，不额外轮询。按新发布版本采样，战斗和退出危险区约每秒一次，其他稳定状态约每四秒一次，阶段、目标、生命状态等变化可提前采样。没有新的世界发布就没有新帧。
- Run 为随机会话段编号，切换会话或发布代次后重新生成。怪物使用段内编号。Battle 可与活动战斗关联。Nominated、Engaged、Target 分别是提名、接战、当前目标。ConfirmedKills 是控制器累计确认次数。Moving 表示移动流程中的读取，Escaping 仅表示执行现有危险圈离开路线，均不能推断实际移动或成功脱战。
- 只使用最近收到且同会话的怪物观测。超过 1.5 秒记未知。SurveyAgeMs 是收到该对象以来的时间，不代表底层采集时延。Visible 和 Threats 基于整个怪物列表，明细优先保存目标和威胁，最多 24 只。缺少怪物观测时不会写成零只。
- 每个写入端最多排队 256 条，后台压缩、批量写库。每次清理保留近七天且全库最近 50 万条，约五分钟检查一次，多开时可能早于七天淘汰。没有固定磁盘字节上限。队列满或写入失败可丢样，异常停止可能损失末尾未提交记录。
- 本版尚未记录完整候选路线、所有技能反馈、逐只追兵脱战结果及经济收益。不能用它证明全程避险已实现。

## 1.0.26.1225 增加危险区出口训练

正常挂机遇到危险圈并选出可走路线时，V3 会记录可选数量、最多六条候选路线、模型建议、实际选中项、执行结果和中断原因。Options[0] 是原规则首选，Selected 指向实际方案，Suggested 指向建议方案。进入移动和返回结果共用同一编号。结果在下一份同会话正式世界快照上写出，退出、切换会话或写入中断可能缺少结尾。

| 设置 | 效果 |
|---|---|
| 默认 | Adaptive 开启自由挂机持续逃生和战斗移位，允许可用的出口、选怪、压力模型按安全条件介入。其余模式不自动开启。下列开关设为 0 可单独关闭，移除后按模式恢复默认 |
| WOWWOW_COMBAT_REPOSITION | 控制自由挂机战中移位。同一只目标仍追击时允许移动。额外攻击者、目标变化、死亡、切换会话或路线风险升高会打断旧路线 |
| WOWWOW_APPLY_EXIT_MODEL | 仅在加载有效出口模型且战斗学习为 Adaptive 时允许改变出口。设为 0 或使用 Shadow 时只记录建议 |

设置环境变量后重启对应进程，移除变量后重启恢复默认。试用移位会在原先直接进入自卫的场景按约 700 毫秒间隔请求同会话怪物快照，需评估实机多开开销。它只处理单个当前追兵，不能替代多追兵持续逃生。普通巡逻预测基于移动趋势，精英及高等级怪仍受配置的危险距离约束。移动结束后短暂阻止反向追击。角色正常战斗可继续。

```powershell
& $tool train-exits .\local.db customerB .\exit-001.json
& $tool verify .\local.db customerB .\exit-001.json
& $tool review .\feedback.db .\exit-001.json
```

出口模型按战斗状态、巡逻预测、折点、沿途和终点风险及距离分组。只用实际选中并有确定结果的路线。真实到达按成功记录，卡路、移动死亡、因新增威胁和路线变化中止计为未完成，其他不明中断和出发前取消不参与训练。未回收到终态的事件无法评分。到达出口不表示已经脱战。review 只核对该版本给实际所走路线留下预测的记录。不同任务的模型不能互相比误差。

经独立验证后，可在 Build/New-Release.ps1 指定 -HuntExitCandidate，默认不嵌入。每种候选分组至少有 20 条已标记样本才给建议。两条路线须通过原有安全检查，沿途和终点风险数量相同，路程及综合代价增加分别不超过 5，且预测失败率降幅至少 5 个百分点才允许换路。以上是试验参数。历史由原规则选择的路线存在选择偏差，需要另做小范围真实试用。

如需自包含客户包，指定 -SelfContained 和 -CustomerAssetsDirectory，后者指向受信任的已有客户安装目录，只复制授权公钥和机器码工具。发布时保留原授权及数据根目录配置。1.0.26.1225 采集包没有内置模拟风险模型或出口模型。

## 低血量逃生试用

持续逃生只在自由挂机生效。Adaptive 默认开启，设置 `WOWWOW_HUNT_ESCAPE=0` 并重启可关闭。开启后会采集人物战斗标志，逃生中还会复查附近怪物，控制机多开负载需要实测。

初始参数为血量低于 45% 且至少两只追兵或有精英追兵，单只普通追兵时低于 25%。规划器比较 16 个方向的可达路线，考虑途中和终点危险、巡逻预测、远离追兵的距离、原方向和已受阻方向。到达一个点仍未脱战时继续选路。连续三次受阻、七秒无进展或总时间超过 45 秒会退出撤退流程。该版本的触发和路径选择使用规则，尚未用客户逃生结果训练控制模型。

确认安全要求人物和宠物脱战、无追兵、当前位置无已知危险，间隔至少 700 毫秒再次取得新人物版本和新的完整怪物列表，血量没有继续下降。切换会话会清除撤退状态。恢复前再次检查周围，短期跳过原追兵。

查看事件 `hunt.retreat.started` 和 `hunt.retreat.end`。导入后用 `retreats` 按客户和结果汇总。episodes 是独立次数，withAdds 是遇到新追兵的次数，meanMs 是平均观察时长，meanDropPoints 是从起始血量到最低血量平均掉了多少个百分点。safe、died、stuck、timeout 分开报告。没有结尾、证据不足或结尾冲突归入 unknown。卡路或超时只代表本次撤退中止，不能当作死亡。未开启或没有遇到逃生条件时，报告可能为空。

## 整备返程避怪与耗时

1.0.50.1225 起，自动整备进入 Return 阶段后，地面步行和返程飞行点接近使用当前会话发布的怪物调查。包括落单低级主动怪，采用普通主动怪半径，抱团或高危主动怪取相应配置中更大的半径，保留楼层容差。跨会话、调查不完整、主动怪缺位置时停止该次规划。沿原路脱离已经覆盖自己的危险圈仍然允许。去商人处、手动旅行和地形脱困短步沿用原逻辑。

1. 先检查普通地形路线。能避开时直接绕行。全避让无解时，每次整备返程最多安排一次两秒等待，到期按新调查重新规划。
2. 仍无解时，尝试优先绕开抱团和高危怪，再尝试只绕开高危怪。比较可行候选穿过的高危、抱团、主动怪总数，最后比较路长。只放行选定路段涉及的原怪物。移动中每约 700 毫秒复查前方 12 码，新怪、危险级别升高或原怪移动超过 3 码均可触发重算。受击时仍可停步自卫。
3. 自由挂机有合格刷新预测时，先满足实际避怪要求，再尝试同时避开预测区。使用同一模型开关。模型只观察时记录路线遇到的预测区数。无法同时避开预测区则保留实际避怪方案。离开击杀点后若观察中断，原预测不会沿用到远处返程。

V3 的 ReturnPath 记录匿名行程、步骤、可见主动怪数、路线涉及的主动怪数、预测区数和计划距离。日志事件为 hunt.maintenance.return_path。clear 表示无需实际绕行，detour 表示避开当前怪物，forecast 表示为刷新预测改道，wait 表示等候复查，unavoidable 表示候选均无法完全绕开。计划不证明已走完，也不证明发生了战斗。

确认回到原挂机点后，有规划记录的行程产生 ReturnResult。使用单调时钟从进入返程到确认抵达计时，包含中途休息、自卫和等待。运行 `TrainHunt performance 客户库.db` 查看 CompletedReturns，依次按乘机、有暴露、绕行、短等后直走、直走分组。ReturnPlannedExtraYards 是各次规划的额外距离之和，重算可能重叠。未完成行程不计入完成均值。不同路线和角色的均值不能直接证明绕路带来收益。

离线验证覆盖落单低级怪、无法绕行、等候后离开、跨楼层、沿途新怪、受击、自卫后恢复及预测观察和启用。模拟导入 6 个规划事件和 5 个完成记录，核对等待、暴露、绕行和乘机分组。真实客户的绕行收益和多账号开销尚待验证。

## 返程延误预测

1.0.51.1226 起，首个地面规划通往原挂机点附近时，在 ReturnPath.Forecast 中记录路线、决策时间和此前已花的时间。起终点按水平方向 20 码、垂直方向 5 码分格。没有新字段的旧记录仍可做 performance 汇总，不补猜起终点和决策时间。

运行 `TrainHunt returns 客户库.db` 查看同一客户、安装、角色、职业、版本、地图、规则和策略下的分组。按起终点格和原始路径长度每 10 码分组，展示首次决策、主动怪数量、完成耗时、观察到的战斗和恢复时长。ExtraVsClearSeconds 为相对同组直行均值的秒数差，没有可靠角色来源或直行参照时留空。战斗按前帧战斗状态或 Fight 阶段估算，恢复按非战斗的 Care、Resting 阶段估算。时间差包含怪物分布等影响，不能据此断言改走另一条路就能节省同样时间。

训练每趟最多取首个决策一次。必须有同运行连续快照、递增的发布版本、完整规划序号和吻合的到达记录。中断、换图、死亡、乘机、间隔超过 6 秒、计时不一致和缺步骤均不标作成功或延误。耗时从首次决策计到返程确认，包含等候、自卫、恢复和后续改道。初始延误标准为超过 15 秒加原始路长每码 0.2 秒。这是待实测校准的比较标准，不代表角色实测速率。

`train-all` 包含 hunt-return-v1。单独训练可用 `TrainHunt train-returns 客户库.db B 候选.json`。预测按地图、起终点、首次选择、主动怪数量、原始路长和计划增加的距离查表。只使用当时可知的信息。通过独立验证和 stage 后可用 -HuntReturnCandidate 嵌入试用包。Shadow 和 Adaptive 仅在对应分组至少有 20 条训练样本时记下预测。不会因此改走危险路线。使用 review 或 field-review 复核支持量、预测值和实际延误。

专项测试覆盖记录往返、同路线对照、缺失与异常窗口、伪造预测和控制器加载后的旁路评分。三组模拟客户各 128 趟验证训练、验证和最终测试流程。真实客户的可比较行程数量、延误基准、预测准确率和改道净收益仍待实测。

## 同一只主动怪的两侧绕行

1.0.52.1226 起，hunt-return-v1 可以比较同一条路上从一只普通主动怪两侧绕开的方案。仅针对自由挂机整备完成后的首次地面返程。角色和宠物须确认脱战，主动怪的等级和普通品质已知。排除高危怪、多个主动怪、飞行、固定城市路段、跳跃、门、跨层和刷新预测冲突。原方案必须已经绕开怪物。只额外规划一次，备选也须通过地形、实际危险和预测检查，落点与原方案相距不超过 1 码，增加的长度不超过原路的 15% 且最多 20 码。规划超过一次移动复查间隔则不使用备选。行走中仍按原流程复查新怪和自卫。

| 工作方式 | 条件 | 行为 |
|---|---|---|
| 受控采集 | WOWWOW_RETURN_TRIAL=1，Adaptive 未冻结且开启采集 | 可无模型使用。按匿名行程编号随机分到两侧之一，各占 50% 的分配概率。该开关优先于模型改选 |
| 旁路复核 | 嵌入返程模型，采集开启，两个开关均关闭 | 同时记录两侧预测，沿原方案行走 |
| 模型介入 | WOWWOW_APPLY_RETURN_MODEL=1，受控采集关闭，已嵌入模型，Adaptive 未冻结且开启采集 | 两侧各至少 20 个样本，备选的延误概率比原路低至少 15 个百分点才切换 |

两个环境变量默认关闭。普通包不带试验模型，不开启受控采集时继续原有避让。只要缺少合格的第二条路，继续按原有逻辑处理。旧版普通路线评分不会用于决定从哪一侧走。

ReturnPath.Choice 保存怪物位置分格、两侧方向与长度、各自支持量和预测、分配方式及选中方案的概率。方向相对于起点到终点的连线计算。训练只给实际选择的方向记结果。双路线样本只用随机分配的记录拟合。旁路和模型改选的结果保留给 review、field-review 和 performance 复核。旧版单路线记录继续单独评分。

运行 `TrainHunt return-choices 客户库.db`。同角色、同版本、同策略、起终点分格、原路长度档、挡路点分格及两侧方案相近时对比 Standard 和 Alternative。Assigned 包括中止，Completed 只含连续且确认到达的记录。两侧都有样本、均完整且来源明确的随机分组才列 ObservedSecondsSaved。正数表示样本中备选平均少用的秒数。该差异未经显著性检验。performance 的 ReturnTrialAlternatives 和 ReturnModelChanges 分开统计试验分配与模型改选。

stage 逐个复核达到改选门槛的场景。随机样本若有匿名来源或结果未知，拒绝该候选。独立验证和最终测试客户各自须两侧均至少 20 趟完成记录，且备选的延误率和平均耗时都更低，平均战斗时长不增加。单独的整体预测误差改善不能代替这些条件。

离线专项覆盖实际改道、仅观察、随机分配、缺少支持、无路、超长、超时、换代、战斗状态和精英怪。三组模拟客户各 128 趟，验证了两侧分别训练、独立验证和未选路线预测篡改检测。真实客户的场景覆盖、额外规划负载及收益仍需实测。

## 普通怪群绕行与主动短等

1.0.53.1226 扩展上述自由挂机首次地面返程决策。保留单怪旧数据和模型键。没有开启试验且没有嵌入返程模型时，沿用原有避让。普通客户包不含模拟模型。

### 怪群

一次调查可比较最多 24 只普通主动怪。要求身份互异、等级和普通品质已知、同层且不含高危怪。原路线须从所有怪的同一侧通过。对每只怪检查实际避让圈，在原侧加入临时障碍，一次规划另一侧。备选须从所有怪的另一侧通过，且整条路径不能穿过任一实际或预测危险圈。不会把穿过怪群中间的捷径当作另一侧。起点已在危险圈内、怪物不在路线纵向范围内、地形或路线不满足比较条件时，保留普通避让和脱险处理。

多怪记录增加 ReturnPath.Choice.Cluster.Members，按坐标分格、危险类别和避让半径排序。同格多只怪分别保留。位置采用水平 10 码和垂直 5 码分格，半径向上取整到 0.1 码。交换怪物读取顺序不改变模型分组。数量、布局、类别或半径变化会分开统计。单怪模型不能据此改选多怪路线。

### 等候与立即绕行

设置 WOWWOW_COMPARE_RETURN_WAIT=1 后，比较目标改为立即绕行和原地短等两秒后重新规划。该设置单独使用不会授权随机试验或模型改选。以下条件和上一节相同，默认两个控制开关均关闭。

- 受控采集另设 WOWWOW_RETURN_TRIAL=1。分配概率各为 50%。只在 Adaptive 未冻结且采集开启时可用。
- 已嵌入返程模型，两个控制开关都关闭时，只记录预测。
- 受限介入另设 WOWWOW_APPLY_RETURN_MODEL=1，关闭受控采集。两种方案各至少 20 条且短等的预测延误概率低至少 15 个百分点时，才允许短等。

只在已找到安全绕路、额外距离至少 10 码、角色与宠物脱战、没有有效刷新预警、当前位置距各危险圈边缘至少 25 码时考虑短等。使用单调时钟，最长安排一次两秒等待，期间不阻塞主循环。战斗、代次变化等会结束等候，原有自卫和恢复入口仍有效。实际重算时间受控制循环调度影响。再次使用新调查规划，无法绕过时仍保留原本的强制等待和分级避让。

在 `TrainHunt return-choices 客户库.db` 中，Scene 以 hold2/ 开头时 Standard 是立即绕行，Alternative 是短等再规划。方向和距离为零代表等候动作。group/ 表示怪群分组。ReturnPath.Reason 的 hold 和 wait 分别表示主动短等与无路时的强制等待。ReturnResult.HoldMs 记录到重新检查所用的实际毫秒数，性能报告以 ReturnOptionalHolds 和 ReturnWaits 区分。等待不足两秒或缺少后续重算的行程不作为短等成功样本。对照采用整趟耗时，包含等待本身。发布复核还要求备选组的平均无法避让次数没有增加。

离线测试覆盖怪群顺序互换、第三只怪加入、等级缺失、混入精英、备选碰到第二只怪、过早中止、等待到期、怪物离开与仍在原地。三组模拟客户各 512 趟，分别包含单怪和怪群的两侧绕行及短等对照。尚无真实客户收益结论。

## 无可选目标时的等待和移动

1.0.56.1226 起，自由挂机到达正常选怪步骤时采集 Search。沿用 Provider 已发布的附近调查，只记录调查版本、开始时间、完整性、附近总数、初筛可选数和因避让被过滤的数量。后者只在完整调查且没有可选目标时计算。调查与记录须同会话同代，调查版本早于记录版本，距调查开始不超过 1.5 秒。相同分类下更新调查编号不强制写帧。

运行 `TrainHunt.exe performance feedback.db` 查看 SearchSamples。available 表示通过初筛，后续仍可能没有通路。partial 表示信息不完整或有未识别接触，empty 表示调查中没有怪物，avoidance 表示全部因避让被过滤，other 表示其他条件过滤，mixed 表示两类都有。采样次数受写帧间隔影响，不能直接换算成等待时间。

EmptySearch 按无目标原因汇总。仅对前后均存活、明确脱战、未逃生、没有新增击杀、调查完整且原因一致的连续帧估时。调查版本和时间须递增，帧间隔和调查间隔均不超过 6 秒，取两者较短值。StillMs 表示两端均静止，MovingMs 表示两端均移动，MixedMotionMs 表示两端状态不同。AvailableNext 只统计下一次连续采样恢复可选的次数，无从确认何时恢复的区间不算耗时。没有记录不代表等待为零。

Cycles 和 Tactics 在两次选怪之间按相同口径累计，`TrainHunt.exe efficiency feedback.db` 的完整周期对照也包含该统计。它是总时间的组成部分，不能再加一次。旧记录、整备返程、先行避险、选怪前的休息都不算自由选怪空等。离线验证覆盖重复调查、窗口过期、缺失调查、换代、跨地图、分类变化与完整周期归集。

## 规则过滤目标复盘

1.0.55.1226 起，执行自由挂机首次智能选怪并生成 Choice.Approach 时，Filtered 最多记录距离最近的三只受避让限制的怪。仅从同次已发布调查取值，排除已归属、正在自卫、区域外、临时跳过及等级或名字不合要求的对象。每只只记录匿名编号、直线距离和原因。elite 为精英，level 为达到危险等级差且被直接拦截的主动怪，group 为其余直接拦截的抱团怪，zone 为落在危险区域的其他目标。不给它们规划路线或开放攻击权限。

导入后运行 `TrainHunt.exe filtered-targets feedback.db`。按角色环境、原因和相对远近分组，每个观察到的被过滤目标计一次，同一只可能跨决策重复出现。Closer 表示比实际选择更近，MeanDistanceGap 是实际目标距离减去过滤目标距离。SelectedDelayed 和 SelectedUnknown 分别统计实际选择受阻和无法判断的次数。MeanSelectedWalk 是计划步行距离，MeanObservedMovingSeconds 是接近阶段观测到的移动时间。它们随被过滤目标计数，不能跨组相加当成总耗时。

沿用下节最长 60 秒的观察窗口。LaterKills、OtherClaims、Unknown 分别表示后来确认击杀、连续归属证据和无法判断。缺失、观察不连续或单次归属标记不足以判定被抢。旧数据和无可选目标的空等不计入该报表。结果只用于排查潜在的过度避让，不能证明当时打它更安全或更快。整备返程不参与。离线测试覆盖匿名化、排除已归属精英、三条过滤记录并存、重复编号、跨地图中断和归属证据不足。

## 选怪后续与接近受阻

1.0.54.1226 起，自由挂机首次智能选怪时，Choice.Approach 保存至多三个同类可选目标的运行内匿名编号及当时有效攻击距离。沿用已有候选筛选和规划预算。直接可攻击的目标也比较同一批候选，采集可能多做本地视线检查。只消费已发布的会话数据。没有候选编号的旧记录仍能用于原有选怪任务。

运行 `TrainHunt approaches 客户库.db`，按来源、角色、版本、职业、地图、策略、实际改选原因、能否直接攻击和额外计划步行分组。

- MeanExtraWalk 是计划步行减去直线接近下限后的非负部分，下限取目标距离减有效射程，最低为零。额外计划步行至少 5 码单独列出。MeanWalkChange 比较实际选择和原首选的计划步行。路径形状、地形和视线都会影响差值，不能直接认定为无效绕路。
- 每次选择最多跟踪 60 秒。SelectedKills 统计选中后确认击杀，LaterKills 统计本次没选但后来确认击杀，OriginalKilledAfterSwitch 专看改选后又打到原首选。按候选出现次数计数，同一只怪可能在多次决策出现。每个运行最多同时跟踪 64 次决策，超过时结束最早的窗口。
- 两份时间递增、完整且未截断的调查连续看到 Tapped，间隔不超过 5 秒，且未观察到己方交战时，记为归属标记。OtherClaims 统计未选候选中的这类情况，OriginalClaimedAfterSwitch 只看被替换的首选。后续确认己方击杀优先。消失、单次标记和缺失调查不能证明怪被其他玩家击杀。UnknownSkipped 单列不明确的候选。
- MeanContactSeconds 按首次观察到交战、己方技能确认、成为追兵或确认击杀的时间估计。MeanObservedMovingSeconds 按相邻帧的移动状态估算至接触、超时或跟踪中断。结果不等于准确移动轨迹。

第 19 个任务 hunt-approach-v1 只给实际选中的目标标注接近结果。初始时间预算为 5 秒加计划步行每码 0.2 秒。预算内有接触证据算及时。超过预算仍有完整调查确认目标可见、角色未参战且仍在跟踪，或接触前观察到归属标记、死亡，记入受阻。首次接触的观测区间跨过预算且此前未证实超时，按未知处理。换运行、换地图、角色或策略改变、缺序、发布版本回退、间隔超过 6 秒结束窗口。未选目标的结果仅用于复核。

可用 `TrainHunt train-approaches 客户库.db B 候选.json` 或 train-all 训练。按职业、直接攻击、主动性、步行距离、额外步行、周围及沿途危险分组。通过 stage 后用 -HuntApproachCandidate 嵌入试用包。Shadow 和 Adaptive 默认只记录预测，至少 20 条训练记录才给出该分组的风险值。review 和 field-review 同时核对所有候选的支持量和预测值，误差只计算有结果的实际选择。

### 接近受阻模型受限改选

1.0.57.1226 起，先用通过独立验证的试用包在 Adaptive 下记录建议。检查 `TrainHunt approaches feedback.db` 的 approachShadow 和 review 的受阻误判。试用时仅在指定控制进程中设置 `WOWWOW_APPLY_APPROACH_MODEL=1` 后启动。取消该变量并重启恢复旁路。Shadow 永远不改选。没有嵌入模型时开关无效。

- 仅限自由挂机的首次智能选怪，要求训练采集开启、战斗学习有效、角色和宠物脱战、角色血量至少 60%。已有目标风险或地点风险改选建议时不参与。有生效的刷新预警时保留原决策。
- 默认试用门槛为两组各至少 40 条训练样本，原目标受阻率至少 35%，替代目标不超过 20%，改善至少 15 个百分点。仅比较同类、同攻击方式、无更高等级差的普通目标，附近危险数和沿途风险数均为零，附近怪物数不增加，距离和计划步行各最多增加 1.4 码。候选地点不允许有近期失败记录。启用其他目标或地点模型时，两边都须有相应评分且风险不能升高。
- performance 的 ApproachRecommendations 和 ApproachSwitches 分别表示建议与执行次数。approaches 的 approach 表示执行改选，approachShadow 表示建议未执行。targets 中原目标模型的执行次数剔除了其他模型的改选。
- `TrainHunt approach-cycles feedback.db` 按相同来源、安装、角色、客户端、地图、模型和其他策略对照 Adaptive 的两种设置。按两边的风险分组、等级差、角色等级和血量档匹配。Context 展示关闭改选时的设置。BaselineStarts 和 SwitchStarts 包含未结束的观察，Baseline 和 Switched 只统计从该次建议到下一次选怪的连续完整周期。Paired 表示两侧都有完整周期。变化量以改选减原选计算。先查样本数、未完成比例、死亡、恢复、额外引怪，再看每小时击杀。环境变化和样本选择仍会影响差异，不能把差值直接当作因果收益。

离线测试使用真实训练器生成的模拟数据模型，覆盖控制器改选、未授权、Shadow、未确认脱战、低血量、较高等级、采集关闭、篡改记录以及跨角色隔离。未通过客户实机验证。

离线测试覆盖采集编号与调查一致、改选原目标后来被击杀或出现归属标记、重复与缺失调查、跨图、重复候选和修改未选候选的分数。模拟客户训练、验证和最终测试各 128 次。尚需真实运行评估覆盖率、额外本地计算开销和避怪收益。

## 同类主动怪再次出现

1.0.48.1225 起，自由挂机利用原有 V3 快照观察清理后同类主动怪重新出现的时间。只使用已发布的世界和怪物调查，不增加游戏读取。旧 V3 记录若已有完整调查版本、自由挂机策略、连续位置和击杀关联，也能从原始记录重建训练窗口。实时观察随运行、地图、发布代次或策略变化重置。

1. 击杀前需要至少两次调查，在至少半秒内看到同一只未追击的主动怪停留在原地附近。以停留地点为观察中心。确认击杀后，检查原地点四码内、高度差三码内是否已经没有同类怪物。角色需要留在三十码内。
2. 从确认空场时开始预测未来 15 秒。按地图、怪物种类和距离确认击杀的时间分组。同一地点的训练窗口不重叠。同时最多观察 12 个地点，单个地点最长 15 分钟。观察到新的同类主动怪后，至少再确认一次它仍在附近且基本静止，才记为 returned。间隔下界是最后一次确认空场的时刻，上界是首次发现新怪的时刻，两者都从确认击杀起计算。清理后一直观察满窗口仍为空场，记为 clear。
3. 同一编号折返、移动经过、观察范围变化、单位列表截断、调查不完整、连续调查间隔超过 5 秒、跨会话和缺失结局等情况不作为确定的刷新或空场结果。巡逻怪恰好停下也可能满足条件，部分原编号复用的真实刷新会被漏掉。模型估计的是可观察的再次出现概率，无法还原服务器的精确刷新时间。

```powershell
& $tool respawns .\local.db
& $tool coverage .\local.db hunt-respawn-v1
& $tool train-all .\local.db B C .\round-respawn
& $tool stage .\round-respawn hunt-respawn-v1 .\trial-respawn
& $tool review .\feedback.db .\trial-respawn\hunt-respawn-v1.json
```

respawns 按客户、地图、怪物种类和时间段汇总样本数。FromSeconds 是起步时间分组的下界。EarliestMs 和 LatestMs 给出该组观察区间的最早下界与最晚上界。Respawns 保存预测窗口开始时的地点、击杀序号、已过时间、样本量和概率。Choice.Respawn 保留影响选怪的预测、建议和是否采纳。performance 和 field-review 分别统计 RespawnWarnings 和 RespawnSwitches。独立复验时重建观察过程，核对实际记录和模型预测。

通过独立验证后可用 -HuntRespawnCandidate 嵌入模型。默认只观察。Adaptive 未冻结、开启采集且设置 WOWWOW_APPLY_RESPAWN_MODEL=1 才能改选。至少 20 个训练窗口支持、概率达到 60%、调查不超过两秒且预测仍在 15 秒内时，才考虑避开该点附近的目标。沿用普通主动怪避让半径。只比较原智能选怪范围内的近似候选。现有选怪模型和地点历史均未建议改选，且已加载模型对备选均有支持、风险没有升高时，才有资格切换。对需要步行的备选还检查接近路线。无合格备选时保持原方案。

1.0.49.1225 起，自由挂机可将同一预测用于以下可选动作。沿用上述开关和门槛，各拉怪功能仍须满足自身启用条件。

- 计划休息时，确认角色和宠物均未参战才因刷新风险另找落点。现场已有危险时，优先根据实际怪物撤离。休息结束可以放弃回到危险原点。保命恢复和整备返程不受这项预测控制。
- 拾取时优先处理够得着的尸体。需要走动且有安全备选时才调整顺序。保留原尸体和已提交的拾取、剥皮确认流程。
- 投掷等候、移动拉怪、连续拉怪和聚怪在计划和执行中检查风险。已切换到第二只怪、尚未投掷时可撤销并尝试恢复原目标。

运行 `TrainHunt respawn-actions 客户库.db`，按客户、地图、动作、阶段和是否介入查看记录。RespawnActions 记录关联窗口、当时的预测、时间和碰到风险的路段，每帧最多 8 条。Unlinked 表示缺少起始窗口，应补齐原始数据再复查。已存在的窗口与动作矛盾时拒绝复核。performance 和 field-review 的 RespawnActionWarnings 包含观察及介入，RespawnActionVetoes 统计介入条数。同一次决策可能排除多个候选，不能把介入次数当成成功避怪次数。训练结果按实际观察窗口统计，每条动作不会额外生成一份刷新结果。

离线专项覆盖休息换点、拾取顺序、投掷前恢复目标、移动途中中止、过期与仅观察、缺失或矛盾窗口。三组模拟客户各 64 场，训练、验证、最终测试各 128 个窗口。模拟模型只在隔离包中使用。

离线测试覆盖两段连续观察、假巡逻、同一编号返回、断档、跨地图、调查截断、篡改预测、风险过期、旁路观察、战斗中不改选及实际改选记录往返。三组模拟客户各 60 场产生 120 个可标注窗口。真实刷新覆盖率、跨区域差异、额外引怪变化和控制机开销仍需现场验证。

## 选怪地点历史

1.0.46.1225 起，V3 自由挂机智能选怪在脱战时记录 Choice.Places。以选怪时怪物所在位置为中心，统计八码内且高度差不超过三码的近期失败经历。这里的地点代表选择该目标时的位置，实际发生死亡、卡路或追击的位置可能不同。客户导出的候选坐标属于位置数据，须按授权范围处理。

每个角色在当前地图最多保留 64 次失败，换地图、换会话、发布代次改变或时钟倒退时清空运行中的记忆。每条记录 15 分钟过期，最近一次已超过或达到 5 分钟时只观察。历史随挂机自然积累，不需要预先准备模型。训练按职业、血量、直射、主动性、附近威胁、三类失败记录、是否反复发生以及最近一次失败的新旧分组。模型没有保存具体地图坐标，也不会因为其他客户在某地死亡就直接禁止本角色经过。

每个选怪窗口只结算一次。起步需要完整的新近调查、明确的主动目标和零追兵。死亡记 death，仍在选中或接近同一目标时移动阻塞计数 Blocks 增加记 blocked。已观察到该目标追击后或同一次调查中又出现其他追兵记 added，包括追击宠物的怪物。确认击杀且有新鲜调查，或观察满 10 秒仍只有该目标追击，记 clean。断档、换目标、主动连续拉怪、进入逃生、观察不足等记 unknown。短期结果不能代表整场战斗或证明失败原因。

```powershell
& $tool places .\local.db
& $tool coverage .\local.db hunt-place-v1
& $tool train-all .\local.db B C .\round-place
& $tool stage .\round-place hunt-place-v1 .\trial-place
& $tool review .\feedback.db .\trial-place\hunt-place-v1.json
```

使用 -HuntPlaceCandidate 嵌入通过独立验证的候选。默认只评估。需 Adaptive 未冻结且设置 WOWWOW_APPLY_PLACE_MODEL=1 才能改选。沿用智能选怪原有候选预算、优先级和安全筛选。原选怪模型已有改选建议时地点模型不干预。原模型存在时两只怪都必须有其有效预测，备选风险不得升高。地点模型两边各需至少 20 个样本，备选近期失败更少，预测风险最多 25% 且至少低 10 个百分点。该功能不接管自卫、逃生或整备返程。

places 分客户和地图列出结局及改选情况。performance 和 field-review 中的 PlaceDecisions、PlaceSwitches 分别记录地点决策和实际改选次数。离线已测试误引、死亡、阻塞、调查缺口、旧记录失效、楼层、发布换代、战斗中不改选以及三组模拟客户各 120 次选怪的训练和复验。仍需核对真实客户的调查覆盖、收益和多开负载。非选怪期间的寻路卡点和死亡不纳入这项训练。

### 重新启动后恢复近期地点

1.0.47.1225 起，在 V3 自由挂机控制器启动时，后台只读本机 config/combat-learning.db 中尚未过期的 HuntFrames。可以使用上一版已写入的地点样本。按账号角色配置、安装别名、角色别名、职业和地图隔离。未配置采集、数据库不存在、角色不符或没有完整记录时直接从现场开始。无需导入客户文件，不另存地点库。重置清除对应训练记录后，下次启动无法再从这些记录恢复。

每个进程最多两个恢复任务同时读取，每次最多扫描该配置最近 2048 帧，压缩数据累计不超过 4 MiB。高频采集时实际覆盖时间可能短于 15 分钟。记录断档、调查不完整、选怪尚未结束、起步信息缺失等情况不补猜。恢复结果只包含已确认的有限期失败经历，保留原始时间。按运行编号和选怪序号去重。旧目标、战斗进度、预测值和阻塞计数不作为新会话状态继续使用。角色实际行动无需等待读取结束。到达时仅在会话、地图及发布代次仍匹配时一次性合并。已选中的当前目标不重选。

日志 hunt.place.restore 可检查扫描帧数、压缩字节数、拒绝数、恢复数、是否达到扫描帧上限和读取耗时。隔离测试中用 20 个并发请求回放同一测试库，每次扫描 2048 条重复构造帧，合计 40960 帧的一次耗时为 379 毫秒。该值仅用于检查后台读取上限，不代表多账号真实游戏的 CPU、内存或延迟。另已验证异常记录、旧时间、别名隔离、异步读取期间继续学习、恢复后选怪和禁用条件。

## 后续逃生路段

1.0.45.1225 起，自由挂机开启 V3 采集和 WOWWOW_HUNT_ESCAPE=1 后，从第二段开始复用当前寻路候选和已发布的调查。首段仍由下节单独评估。只采集当前规划风险为零、不穿追兵且能拉开距离的普通路线。采集不要求已有模型。Retreat.Leg.Choice 按逃生编号和 Number 区分每一段。记录起步血量百分比、追兵数、最近距离、原路线、可选的备选路线、模型版本和是否改选。比较时按职业、血量、追兵数、最近距离是否小于 4 码、路长、历史覆盖、预计最小距离增益是否达 16 码分组。

Ms 是本段观察毫秒数，Drop 是观察到的最大净掉血百分点，ActualGain 是观察结束与开始时最近追兵的距离差。到达后追兵减少或距离增加至少 2 码记 separated，否则记 held。两次新鲜快照确认安全脱战才记 safe。发现新追兵（含等量换怪）、掉血至少 10 个百分点、卡路或死亡分别记 added、damaged、blocked、died。每段按首个确定结果结算一次。只有 safe 和 separated 算成功。缺少结局的 moving、观察超过 7 秒、换代、信息不全或无法解释的中断不参与成功率训练。新增追兵和死亡仅表示时间上相关。一次逃生中可同时有失败路段和最终安全脱战。

```powershell
& $tool legs .\local.db
& $tool coverage .\local.db hunt-leg-v1
& $tool train-all .\local.db B C .\round-leg
& $tool stage .\round-leg hunt-leg-v1 .\trial-leg
& $tool review .\feedback.db .\trial-leg\hunt-leg-v1.json
```

通过独立验证后可用 -HuntLegCandidate 嵌入候选。默认只观察。Adaptive 未冻结且显式设置 WOWWOW_APPLY_LEG_MODEL=1 时才允许改选。两条路线均需至少 20 条支持，备选失败率不高于 30% 且至少低 10 个百分点，规划评分最多差 2，预计增益最多少 1.5 码。移动前再次核对追兵、血量和路线，复查失败后同一段按原策略重新规划。performance 与 field-review 显示 LegDecisions 和 LegSwitches。对照整场脱战率、耗时和死亡率复核，避免仅优化单段表现。

离线测试覆盖连续路段、重复与冲突记录、追兵替换、掉血、卡路、死亡、中断、快照换代和重新规划。三组模拟来源各 120 段用于复验训练、验证及最终测试流程。真实客户触发率、控制机开销和生存改善仍待实测。

## 逃生首段与已清路线

1.0.44.1225 起，在自由挂机、已启用 V3 采集并开启 WOWWOW_HUNT_ESCAPE=1 时，利用原有世界和怪物调查快照记录近期安全位置。不开启逃生时没有这类路线样本。无需先有模型。最多保留 32 个位置和 12 个击杀地点，最长 45 秒。确认击杀后，还要在六码内观察到完整、无危险、已脱战的调查才记为近期清理。发现新威胁时移除相应区域的记录。死亡、换会话、换发布代次、坐飞行交通或位置大幅跳变都会清空。该历史只用于比较路线，不改变当前怪物的避让半径。

只评估首次逃生起步。沿可行路线约每两码采样一次，检查三维距离和楼层。覆盖不到一半为陌生路线，至少一半为近期走过，满足覆盖条件且经过近期清理点时另分一组。没有可用证据时沿用原流程。候选必须通过原有地形和避障检查，当前路径风险为零，不能穿过追兵，拉开距离的效果最多少 1.5 码，路线评分最多差 2。移动前复查新发布，途中复查追兵和风险。旧路记忆不保证将来不刷新。

Retreat.Trail 保存 Original 和可选的 Alternative。Samples、Covered、Cleared、AgeMs、Length 依次表示采样数、历史覆盖数、是否经过清理点、最旧匹配点的年龄和线路长度。Support 和 Risk 是训练支持量与预测失败率。Switched 只在实际采用备选时为真。训练按逃生编号合并跨帧记录，只用采用路线的起步特征，对应最终是否安全脱战。死亡、受阻放弃、超时计为失败。缺少结局、缺少历史路线的旧数据不会被当作成功。未走的候选没有实际结果。不能由这些观测断定路线与脱战结果存在因果关系。

```powershell
& $tool coverage .\local.db hunt-trail-v1
& $tool train-all .\local.db B C .\round-trail
& $tool stage .\round-trail hunt-trail-v1 .\trial-trail
& $tool review .\feedback.db .\trial-trail\hunt-trail-v1.json
& $tool performance .\feedback.db
```

单项训练命令为 train-trails。独立验证后用 -HuntTrailCandidate 指定试用目录中的模型。该模型与原有 hunt-retreat-v1 分开打包和复核。默认只记录建议。仅在自适应模式、学习未冻结且显式设置 WOWWOW_APPLY_TRAIL_MODEL=1 时允许改选。两种路线在对应职业、血量、追兵数和距离分组中都要至少 20 条有效训练记录，备选失败率最多 30% 且至少低 10 个百分点。移除该变量后重启可恢复只观察。performance 中的 TrailDecisions、TrailSwitches、ClearedRoutes 与 TrailSwitchRate 分别统计有证据的决策、改选、采用清理路线和改选比例。

模拟验证覆盖只有击杀尚未复查、旧路只走过、刷新、过期、跨会话、调查不完整、追兵穿越、移动前风险变化、原策略与模型选择、同次逃生跨记录分段和独立客户留验。未增加设备读取入口。真实刷新间隔、收益及多开开销仍需现场复核。

## 连续确认脱战

1.0.60.1226 起，开启持续逃生时，Policy.ConfirmRetreat 标记客户端采用连续确认。逃生期间保留移动优先级，不发起新的随机面板操作。原有攻击、拾取、召宠、吃喝等普通流程等逃生结束再评估。

1. 核对同一会话、同一代的两组正式发布。版本顺序必须为第一次角色状态、第一次怪物调查、第二次角色状态、第二次怪物调查，严格递增。两次核对之间至少 700 毫秒，最多 3 秒。对象实例变化不足以证明有新数据。
2. 核对角色和宠物脱战、无追兵、所在地没有已知危险。调查不完整、未识别接触、位置缺失、血量异常、掉血、最大血量变化及宠物更换会中断确认。换代丢弃旧的逃生上下文。连续等待超过确认窗口仍无可靠证据时标记 unknown。未观察到的两次采样之间仍可能发生短暂变化。
3. 宣告安全前记录 Retreat.Clearance，包含四个发布版本、间隔毫秒和宠物数量，不写宠物标识。新策略的 safe 记录缺少确认信息、顺序错误或超过记录帧版本时拒绝导入。确认内容用于核对顺序，不能从中复原现场。
4. 安全后先复查周围再考虑恢复。复查不完整时本轮暂停普通操作，最长保留 3 秒的专门复查期。确认再次受袭后可以重新进入撤退，不必等上次成功后的冷却结束。

`TrainHunt retreats feedback.db` 的 confirmedSafe 和 `TrainHunt performance feedback.db` 的 ConfirmedSafe 都是成功记录中附带上述确认信息的数量。旧版成功记录仍参与原有统计和训练，不回填确认信息。两种客户端的成功率差异可能来自确认方式变化。

离线验证覆盖重复调查副本、交叉版本、短暂掉血后回血、宠物更换、未识别接触、会话换代、恢复检查不完整、再次遇袭、记录篡改和新旧格式并存。三组模拟客户各 64 次成功脱战，确认数与输入一致。实际游戏中的采样频率、误判和恢复效率仍需实测。

## 比较剩余生存时间与成功脱战耗时

1.0.59.1226 起，hunt-retreat-v1 额外保存 SafeTimes。按职业、起步血量档和追兵数量分组，仅使用成功脱战且耗时大于零、不超过 45 秒的训练记录。血量分界为 15%、25%、35%、45%、55%、65%。每组沿用客户权重限制，至少 20 条有效成功样本才估算平均耗时。死亡、超时、卡住及结局未知不作为快速脱战样本。旧版全结局损血和耗时预测保留原分组。

先运行 `TrainHunt safe-time feedback.db hunt-retreat-v1.json hunt-pressure-v1.json`，承压模型也可换用 hunt-pressure-v2。按角色、场景和原策略对照模型在历史承压窗口上的判断。urgent 表示可能来不及脱战，reserve 表示预留时间超过一秒，pressure 表示已达到原有高风险门槛，unknownTime 和 unknownPressure 表示缺少证据，belowThreshold 表示低于试用风险门槛。Severe 为观察窗口内确认死亡或掉血至少 15 个百分点的次数。提前撤退等导致结果无法确认时计入 Unknown。这是离线重算，不能据此认定实际触发了撤退或证明撤退收益。

试用包需嵌入独立验证过的撤退和承压模型。仅在 Adaptive、采集开启、战斗学习有效、WOWWOW_HUNT_ESCAPE=1、WOWWOW_APPLY_PRESSURE_MODEL=1 时可额外设置 WOWWOW_APPLY_SAFE_TIME=1。默认关闭，移除最后一个开关重启即可恢复原判断。旧撤退模型无 SafeTimes 时开关无效。

- 试用范围为血量至少 45% 且低于 65%，承压预测风险至少 50% 且低于 70%，承压分组至少 20 条样本。至少两只怪攻击角色，或有精英且角色正被攻击。原来达到 70% 的承压判断和低血量撤退继续独立工作。
- 按最近 1 至 3.5 秒净掉血速度估算，至少每秒掉 4 个百分点。剩余血量百分比除以每秒损失百分点，若不超过成功脱战估计加 1 秒，则请求提前逃生。该估计假定当前掉血速度不变。调查年龄最多 1 秒，随后必须在 500 毫秒内取得更新的同会话调查，核对代次、角色与宠物追兵、精英、高等级威胁和总数。该步骤只在符合试用条件时增加一次提前调查。
- performance 中 TimeTriggers 计入 PressureTriggers。实际触发时记录起步承压证据、宠物状态和成功脱战预测。field-review 对照发布的两份模型复算。验证、留验与回传报告中的 Successful 表示成功脱战数，SafeSeconds.Count 表示其中能复核时间预测的数量。两者差值为未覆盖的成功记录。

离线测试已覆盖同职业成功样本、死亡和留验隔离、开关关闭、旁路、换代、过期调查、追兵变化、样本不足、剩余时间充足和篡改承压分数。模拟三客户回放验证了提前触发条件。真实触发比例、药水影响、误逃与存活收益还需实测。

### 复核实际提前撤离耗时

```powershell
.\TrainHunt.exe safe-time-evidence .\release\hunt-release.json .\series .\after.db
```

使用同一客户包里的承压和撤离模型，核对发布凭据、模型文件及两份训练记录。训练根目录需覆盖两份模型的轮次。只统计带 TimeTrigger 的实际撤离，按撤离编号合并多帧，按首次记录时间减去当时已持续的毫秒数估算起点。排除缺少来源、客户版本不同、发布前开始或模型版本不同的记录。复算承压分数、样本数、撤离失败概率和耗时预测。

SurvivalSeconds 用起步血量百分比除以每秒净损血百分点估计。MarginSeconds 是这个时间减去成功脱战预测耗时。LateSafe 统计成功脱战但实际耗时超过该估计的次数。药水、治疗和途中威胁变化都可能影响这个估计。MeanSafeErrorSeconds 是成功记录的实际耗时减去预测耗时的平均值，MeanSafeAbsoluteErrorSeconds 取每次误差绝对值再平均。死亡、卡住、超时和未结束记录单列，未知结局不填实际耗时。

返回 3 表示需要人工复核。初筛要求至少两名独立客户，职业在两份模型中均经过训练和最终测试，每组至少 20 次且全部确认脱战，无重叠退路试用，实际耗时未超过估计生存时间，平均低估不超过 1 秒。任一模型训练来源重合或历史不完整都会影响独立性。文件或预测校验失败返回 1。该报告只衡量已触发的撤离，实际收益还需试用对照。

## 逃生预测与复核

1.0.58.1226 起，使用新版工具训练的 hunt-retreat-v1 可同时估算本次逃生的血量降幅和持续秒数。模型沿用起步血量档和追兵数，不增加调查。按客户在同一分组内的有效权重计算平均值，至少 20 条有效训练记录才输出。预测降幅最多为起步血量。两项数值在起步时固定，只供复盘，不改变逃跑方向、技能或停止条件。

实际 DropPoints 为起步血量百分比减本次逃生观测到的最低血量百分比。例如从 30% 降至 16% 算 14 个百分点。它不等于累计受到的伤害。Seconds 是到安全、死亡、卡路或超时为止的总秒数。逃生很快失败也可能耗时很短，需要结合失败率一起看。重复记录按同一逃生事件合并，未知或未结束的事件不计入误差。

- `stage` 生成的 trial.json 中 ValidationCosts 和 FinalCosts 分别对应验证客户和独立留验客户。风险模型仍按原有失败率预测标准筛选，这两项附加估计暂不参与控制和发布门槛。
- `review` 和 `field-review` 的 Calibration.RetreatCosts 核对实际发布模型及客户写入的预测值。Episodes 为逃生次数。NoPrediction 和 Unfinished 分别表示无预测、无明确结局，可能重叠。MissingFraction 表示缺少任一项的比例。只有两项都存在才计入 Count。旧版风险模型没有数值预测，复核时不补造。
- MeanPrediction 和 MeanActual 是同批预测和实际值的平均数。Bias 为预测减实际，正数代表高估。MeanAbsoluteError 为平均绝对误差，RootMeanSquaredError 为均方根误差，后者对大偏差更敏感。

离线验证包括起步预测固定、中途掉血、结局合并、篡改预测、样本不足、旧模型兼容。三组模拟客户各 128 次，分别用于训练、验证和最终测试。人为设置的最终测试偏差为平均绝对误差 1 个血量百分点和 2 秒，报表与预期一致。这些数值不能推断真实客户精度。

从 1.0.28.1225 起，可用 1.0.27.1225 及后续版本的撤退记录训练 `hunt-retreat-v1`。只使用起跑时血量百分比和追兵数量，预测按现有策略撤退时未能确认安全的风险。成功记为 0，死亡、卡路、超时记为 1，未知结局不参加拟合和评分。同一事件的多帧只算一次。若起始特征、客户归属、模型预测或结局冲突，训练会报错。该值不能解释为死亡概率，也不能证明提早逃生会更好。

```powershell
& $tool train-retreats .\local.db customerB .\retreat-001.json
& $tool verify .\local.db customerB .\retreat-001.json
& $tool check .\retreat-001.json
# 发布后，拿这版新采集的数据单独导入另一份库
& $tool review .\new-observations.db .\retreat-001.json
```

留验客户 customerB 不能同时以另一别名进入训练集。通过独立验证后，发布脚本可选传入 `-HuntRetreatCandidate`。开启逃生且战斗学习模式为 Adaptive 或 Shadow 时，在起跑时预测一次，随后把同一预测与模型版本写入本次撤退记录。模型只做旁路预测，不能改变移动。未指定候选时不附带逃生模型。

## 智能选怪

从 1.0.29.1225 起，自由挂机开启智能选怪、未开启抢怪、战斗学习及 V3 采集开启时，首次主动提名目标会记录本次选择。沿用现有三个候选的规划上限。只记录通过优先级、可达性、距离与转向限制的方案。单个候选也能提供实战结果。无模型且未启用偏好比较时，能直接出手就只记录首选。自卫、途中换怪、清理挡路的低级怪、部分怪物快照和有未确认阵营的目标时跳过模型评分。

每个候选记录目标相对等级、是否精英、是否主动、目标附近主动或精英怪数、其中高风险数、走到射程之前可能经过的怪数、距离、预计步行距离和是否可直接出手。角色按职业和起始血量比例分组。样本按同次运行的临时编号与确认击杀关联。只对实际选择的目标结算。

在提名后 30 秒内，死亡或观察到相对起始血量损失达到最大生命值的 20% 记为高损失。没有观察到高损失且明确击杀同一目标记为低损失。更换目标、仅击杀其他怪物、序号跳跃、观察间隔超过 6 秒、缺血量、超时或中断，证据不够的样本记为未知。中间回血会影响观测，指标衡量的是采样时的净损失。

```powershell
& $tool targets .\local.db
& $tool train-targets .\local.db customerB .\target-001.json
& $tool verify .\local.db customerB .\target-001.json
& $tool check .\target-001.json
& $tool targets .\new-observations.db
& $tool review .\new-observations.db .\target-001.json
```

targets 按客户、职业、模型版本列出 choices 提名数、labelled 可结算数、highLoss 高损失数、unknown 未知数、multiple 有多个候选的次数、suggested 模型建议改选次数和 applied 实际采用次数。原始采集版本的模型显示为 none。日志 `hunt.free.target` 的 targetSelected 为 0 时保留原选择，targetRisk 为空表示没有足够预测证据。

独立验证后可向发布脚本传入 `-HuntTargetCandidate`。Adaptive 默认允许选怪介入，设置 `WOWWOW_APPLY_TARGET_MODEL=0` 并重启即可回到旁路。仅在原目标和备选各自分组至少有 20 条训练样本、预测高损失风险至少下降 5 个百分点、不增加周边及沿途风险数量时允许改选。用户设置的优先级和原有避障检查仍然生效。模型只见过已执行方案的结果，离线分数无法证明改选后的实际收益。

## 多怪承受能力

1.0.30.1225 默认在 V3 采集时复用同一会话中已发布且早于当前人物快照的怪物列表。间隔至少 1 秒才形成下一条承压记录，怪物列表超过 1.5 秒、跨会话、重复发布、存在未决阵营、怪物等级或品级不明时跳过。没有数据不代表周围安全。老版本只有附近怪物数量的记录不参与本项训练。

记录正在打人物和打宠物的怪物数量、精英数、高等级怪数、有没有宠物、职业、当前血量比例，以及近 1 至 3.5 秒的净掉血速度。目标的掉血速度按前一次观测的剩余血量计算，换怪时清空。其他玩家、宠物、治疗都可能影响这两个数，不能将其视为个人技能伤害。缺少可比前帧时按未知分组。

训练预测当前局面下接下来约 4 至 6 秒内有无死亡或观测到净掉血至少 15 个百分点。各段时间不重叠。换会话、缺帧、间隔超过 3.5 秒、最大血量变化或模型提前撤退导致观察中断时按未知处理。该概率反映当前策略下的短期风险，不能证明主动多拉怪能提高收益。

```powershell
& $tool pressure .\local.db
& $tool train-pressure .\local.db customerB .\pressure-001.json
& $tool verify .\local.db customerB .\pressure-001.json
& $tool check .\pressure-001.json
# 发布后单独收集新数据，复核预测及撤退结果
& $tool review .\new-observations.db .\pressure-001.json
& $tool retreats .\new-observations.db
```

pressure 按客户、职业、宠物、怪物组合和模型版本汇总。onPlayer 和 onPet 是攻击人物和宠物的数量，elites 和 high 是其中精英、高等级怪的数量，会有重叠。labelled 为可结算段数，highLoss 为高损失段数，rates 为有前后观测的段数，supported 为当前模型分组至少有 20 条训练样本的段数。窗口条数不等于独立战斗次数。

默认不额外扫描。站桩战斗缺少新怪物列表时，可在试验进程设置 `WOWWOW_PRESSURE_SURVEY=1`，对正在攻击角色一方的当前目标至多每 1.25 秒补一次扫描。已开启战斗移位时不补扫。控制机开销需另行实测。

发布脚本用 `-HuntPressureCandidate` 指定已验证的模型。Adaptive 默认允许压力模型介入，仍要求 V3 开启、自由挂机且持续逃生有效。试验参数为血量 45% 至不足 65%、净掉血每秒至少 4 个百分点、当前分组至少 20 条样本、预测高损失风险至少 70%。还要求有怪正在攻击人物，至少两只攻击人物或有精英，且重新核对威胁组成一致。设置 `WOWWOW_APPLY_PRESSURE_MODEL=0` 可只保留预测。retreats 中的 pressureTrigger 标明提前撤退所用的模型版本。

### 多怪承压第二版

`train-support` 对应 hunt-pressure-v2，可沿用 `-HuntPressureCandidate` 构建参数。新记录增加自家宠物存活和已确认死亡数量、最低血量百分比，以及战斗中配置的人物血量维护技能状态。宠物消失、归属其他人或尚未加载不会当作宠物死亡。仅复用已发布的同会话维护快照，不额外读取技能栏。维护快照超过一秒、只配置快捷键或技能槽未核实时保留未知。自身冷却与公共冷却重叠时记录自身冷却。就绪表示采样时的技能状态，不能代替发键前的检查。

pressure 输出的 resources 依次为宠物和技能状态。legacy 为缺少第二版字段的旧记录，第二版训练及两版对比均跳过这些记录。当前技能特征仅覆盖配置为战斗中人物血量维护的技能，不包含全部职业保命技能、背包药水数量、治疗量或释放成功率。

## 离线验证

测试入口为 Wow.Tests 的“战斗学习 V3”。覆盖重复发布、同会话隔离、空观测、账号筛选、备份和压缩文件交叉导入、冲突回滚、留验隔离、退化模型拒绝和 20 个模拟写入端并发写入 1280 条。另以三组模拟输入验证发布版训练工具，重复导入新增零条，训练 32 个窗口，独立验证 16 个窗口，未结算 24 条。模拟结果只证明流程可用。尚未进行游戏实测和真实客户效果验证。

2026-12-25 第二轮增加普通怪与精英接近、掉头、会话切换、预测版本错配及死亡结算验证。合成巡逻样本复训结果与候选文件一致。在额外模拟客户的 16 个窗口上对比两版预测，反向比较时正确返回退化代码 3。

保护包 1.0.25.1225 使用自包含运行时。保护后启动探针和解压后的 `--verify-combat-model` 通过，huntTraining 为 3，huntShadow 为空，原战斗和连招模型分别含 176 和 162 个样本。最终归档补齐上版的授权公钥与机器码工具，492 个相对路径与上版一致。首次验证未部署到实际客户。

第三轮在模拟场景验证普通巡逻怪连续接近、精英威胁、战斗技能等待反馈、出现新追兵、目标死亡、会话变化、无路和关闭功能。模拟客户训练集与留验集各 50 条的出口模型可复现。控制器测试验证了旁路保留原路线、主动模式采用建议路线及移位后避免立即追返。1.0.26.1225 保护后启动检查通过。没有真实客户训练和游戏实测结论。

第四轮 1.0.27.1225 已通过保护启动探针。模拟场景覆盖连续逃生、所有方向都有风险、途中增援、无路、死亡、超时、旧人物版本、旧怪物列表、部分列表、宠物未脱战、追兵返回和切换角色。训练工具验证了重复导入、未知结局与错误成功记录。尚未实机验证。

第五轮 1.0.28.1225 通过 12 组定向回归和保护启动探针。发布版工具用模拟客户 A 的 50 次撤退训练，独立客户 B 的 50 次撤退验证，另外 4 次未知结局排除。复训结果逐字节一致。该组人为构造的样本不能用于评价实际挂机效果。

第六轮 1.0.29.1225 验证智能选怪数据采集、留验客户隔离、确认击杀归属、模型建议与实际采用、不同职业和部分观测回退。模拟样本按客户各 52 次，训练和独立验证各 50 次，4 次未知排除。带测试模型和不带测试模型的两套保护构建分别通过启动探针。面向客户的采集包不含模拟候选。

第七轮 1.0.30.1225 已验证同一会话的新旧快照隔离、换目标清空速度、宠物分担、短时掉血后恢复、死亡、缺帧和模型提前撤退的结算。模拟两只、三只、四只普通怪和三只普通加一只精英。训练和独立验证各 160 段，另有 8 段未结算。18 组定向回归通过，带模拟模型和不带模拟模型的保护构建均通过启动探针。没有真实客户收益结论。

第八轮 1.0.31.1225 验证同一客户的重叠分批补传、不同别名复用安装编号的拒收、来源排除与三客户分组、取消导出、模型改动拒绝及七项批量训练。每个模拟客户 360 条唯一观测，两个文件重叠 60 条。每组 120 个有效承压窗口。只有第二版承压模型通过本次模拟筛选。22 组定向回归通过。两套保护构建分别验证有模型和无模型启动，模拟模型未加入客户采集包。

## 1.0.32.1225 实际挂机表现对照

新版会把挂机方式、已载入的挂机模型版本、允许模型介入的开关、移位、逃生和补扫设置记在 Policy。完整怪物列表和不完整列表用 SurveyComplete 区分。复用当前已经发布的观测，不增加游戏读取。旧数据可导入，未知配置的观测只做单独统计。

用同一客户别名，分别导入升级前和升级后的独立时间段。两个库都只保存在开发端。

```powershell
.\TrainHunt.exe import before.db A .\before.jsonl.gz
.\TrainHunt.exe import after.db A .\after.jsonl.gz
.\TrainHunt.exe performance before.db
.\TrainHunt.exe field-compare before.db after.db
```

- 每行是一组 JSON。匹配时要求同一客户、安装、角色、职业、地图、学习模式、挂机方式及避怪配置，前段结束必须早于后段开始。对每一对符合条件的版本和策略分别输出。多组共用基线时不能直接相加。未知角色、未知策略、时间重叠或无有效时长不配对。无匹配时命令返回非零。
- ObservedMs 只累加同一运行中序号连续、发布版本递增、间隔在 0 至 6 秒内、击杀计数未回退的时段。时长为零时每小时指标为空。按确认击杀增量和存活转死亡或灵魂的次数计算，两次观察之间无法观察到的变化可能漏计。KillRateChange 和 DeathRateChange 为后段减前段，每小时计。死亡跑尸、拾取、整备及恢复都占用有效时长。PhaseMs 按区间起始阶段近似分摊。CareMs、移动、死亡和低血量时长可能重叠。低血量使用存活且血量已知时低于 45% 的时长。
- TargetChanges、ExitChanges、PressureTriggers 记录模型改变选怪、出口或触发提前撤退的次数。SafeDurationMs 只汇总确认脱战成功的耗时。Unresolved 包含没有结局和结局未知的撤退。
- AdditionalPursuers 统计前一帧已被追击时新出现的追击者。仅在相邻两帧都存活、怪物列表完整且威胁标识齐全时计入 PursuitObservedMs。观察时长为零表示缺少证据。主动拉怪或怪物重新加入也可能计入，不能据此断定误引。
- Cycles 从一次选怪记录到下一次选怪，按期间观测到的最高同时追击数量分为一只、多只和未知，观测到精英时另列。UnfinishedCycles 记录因缺帧或未出现下次选怪等未结算周期。配合文末的 efficiency 报表检查连续拉怪和补给。不能用完结周期代替全时段指标。
- 先检查样本量、时长、缺失、配置、等级装备变化和路线差异。前后对照只描述实际观测，无法单独确认原因。未设置自动放行阈值，不能用短时样本决定全面开启。

第九轮使用三组模拟数据验证导入、客户隔离、训练、独立测试和前后对照。每组 360 条观测，120 段共 480 秒。另为 A 构造 120 次确认击杀增量，核对每小时差值为 900。该差值仅用于验算。死亡转灵魂、缺帧、长间隔、未完成选怪周期、时间重叠和逆序比较均有回归测试。22 组定向回归通过，带与不带模拟承压模型的保护构建通过启动探针。

### 2026-12-25 控制机采集开销离线对照

Release 测试程序运行 `Wow.Tests.exe --bench-hunt-training 20 on`，路数改为 1、5、20，开关分别用 off 和 on。每个组合独立启动三次，取各项中位数。单进程加速回放 90 秒，每路每秒 20 帧，战斗中每秒更新一次 24 只怪的列表，每路独立队列并发写同一新库。关采集时仍生成相同快照。每轮核对输入校验和与导出条数。

| 路数 | 写入条数 | 进程 CPU 毫秒 关 / 开 | 峰值工作集 MiB 关 / 开 | 开启后库文件 KiB | 采样帧同步调用 P95 微秒 关 / 开 |
|---|---:|---:|---:|---:|---:|
| 1 | 90 | 0 / 172 | 74.9 / 74.8 | 196 | 0.1 / 24.6 |
| 5 | 450 | 47 / 266 | 74.7 / 74.8 | 592 | 0.1 / 17.7 |
| 20 | 1800 | 16 / 734 | 74.8 / 113.8 | 2080 | 0.1 / 20.1 |

CPU 时间从回放起算至异步队列完成，短时测量受计时粒度与后台调度影响。峰值工作集包含测试进程启动。库大小含建表开销，关闭采集时无写入。同步调用只计 Survey 和 Observe，包含冷启动的单次最大值中位数约 4 毫秒。20 路开启时回放耗时约 56 毫秒，从开始到排空写队列约 1.53 秒。导出不在计时内。本次未覆盖游戏进程、设备读取、寻路、技能推理、真实多进程调度及长时间保留清理，不能用来承诺控制机带号数量。

## 1.0.33.1225 选怪后额外追击

选怪时预测附近怪物加入追击的概率。适用于原本没有追兵的自由挂机选怪。技能意图和主动聚怪仍需单独采集。旧版文件可继续导入。未记录意图的旧样本在此任务中标记为未知。

- Intended 是本次运行内主动指定的怪物代号。0 表示没有主动目标，缺失表示无法核对。哪怕主动选中的怪物开始反击，转入自卫后仍记住原来的主动意图。换目标、重置和会话切换不会继承上一只怪的意图。
- ThreatSide 区分追角色和追本地宠物。PetAttacking 表示该次观测时本地宠物处于战斗且以它为目标。前一帧宠物已经攻击该怪只算相关证据，无法证明宠物先手。无原始角色名或游戏对象编号。
- performance 统计已有追兵持续出现的观测次数、主动目标加入、其他追人、其他追宠及来源未知。PetAttackingBeforeArrival 可以与其他类别重叠。额外追击表示观察到了非选定目标加入，不能直接算成操作失误。
- 训练从主动选怪开始，要求初始列表可靠、包含选中怪且没有追兵。必须观测到选中怪追击本方，在最初 10 秒内另一只怪同时或随后追击角色或宠物记为正例。确认击杀所选怪且附近列表足够新，或连续观察至 10 秒仍只有该怪追击，记为负例。缺帧、换目标、缺少先后证据、怪物列表不全、有效列表相隔超过 2.5 秒、死亡或提前撤退均可能使结果未知。观察不到追击的远程秒杀也不能充当安全样本。按原因核对覆盖率，留意早期中断带来的样本偏差。
- `adds` 按客户、职业、地图和结算原因统计。Added 为 null 的样本不进入训练。特征沿用选怪当时的角色状态、目标特征、周围及沿途危险，不使用结果字段。训练、独立验证、最终测试及预测复查使用同一套结算逻辑。选怪模型每个分组至少 20 条训练样本才参与排序，缺少支持的分组按训练总体概率计入离线误差。

```powershell
.\TrainHunt.exe adds local.db
.\TrainHunt.exe coverage local.db hunt-target-adds-v1
.\TrainHunt.exe train-all local.db B C round-002
.\TrainHunt.exe stage round-002 hunt-target-adds-v1 trial-002
.\TrainHunt.exe review feedback.db trial-002\hunt-target-adds-v1.json
```

选怪损血模型与额外追击模型预测的事件不同，不能直接比较预测误差。两个模型共用一个选怪入口，每个包通过 `-HuntTargetCandidate` 指定其中一个。Adaptive 默认允许额外追击模型改选，设置 `WOWWOW_APPLY_ADDS_MODEL=0` 可禁用。旧版损血选怪开关不授权额外追击模型改选。已有战斗、宠物战斗或观测到追兵时跳过额外追击排序。候选仍受原有优先级、路径和避障限制。

第十轮运行 22 组定向回归。新增主动目标反击转自卫、宠物仇恨、持续追击、未知意图、乱序断档、击杀归属、模型旁路与主动改选等测试。三组模拟客户各 120 次选怪，其中 60 次干净击杀、30 次新增追人、30 次新增追宠。仅新任务通过这批人工数据的独立验证和保留测试，不能据此判断真实收益。

## 1.0.34.1225 技能反馈和选怪结果关联

开启战斗学习和挂机采集后，已有战斗学习模块会把已提交的技能反馈交给同会话的挂机记录器。数据随下一次正式世界快照写入原有数据库和压缩导出包。无需客户额外导出战斗库来查看这些摘要。不改变发键、技能顺序或怪物选择。原有完整连招训练仍用战斗训练数据。

```powershell
.\TrainHunt.exe skills local.db
.\TrainHunt.exe pulls local.db
```

- Skills 中 Battle 为随机战斗编号，Step 从 0 开始，Token 仅在本次运行内有效。Spell 为技能编号。Proactive 表示结算时可以核对该战斗的主动目标，无法匹配时为空。Purpose 来自实际技能分支，区分 opening、openingThrow、gapThrow、finishingThrow、builder、finisher、melee、priority 和 unknown。普通优先级技能没有推测为控制或逃生。Intervened 沿用连招学习的改选标记。
- Feedback 区分 confirmed、no_effect、interrupted、stale_feedback、kill_pending 和 unresolved。角色击杀时尚未确认的技能单独归类。反馈不新于上次重试时不确认。记录输入回执、重试次数、未确认重试次数、技能提交相对战斗开始的毫秒数、反馈耗时和距离。每帧最多挂接 8 条。切换会话、采集代次、运行编号，或结束前没有新的发布快照时，未发送的事件可能缺失。原战斗步骤上限仍为每场 128 条。
- TargetLossPercent 和 PlayerLossPercent 是输入前后净减少的生命上限百分比，负数表示净回血。上限缺失或变化时为空。该值可能含普攻、持续效果、治疗或其他单位影响，无法确认单技能独立伤害。Mixed 只表示截至反馈当时已发现的战斗排除条件。
- skills 按客户、职业、地图、技能、用途及主动意图汇总。Confirmed 统计技能反馈。CleanConfirmed 还要求有肯定回执、无重试、未标记混杂。均值只包含后者中各字段可观测的部分，分别列出分母。混杂、未确认、重复重试和采集缺失都可能影响比较。不能据此直接决定技能收益。
- pulls 以一次选怪为单位，要求同一运行、同一目标、同一战斗的第 0 步技能，且主动意图、回执和确认均成立。只在追击结算依据的怪物观测时间晚于携带反馈的帧时计入 afterFeedback。Added 和 Clean 复用选怪后额外追击的定义。没有首步、目标不符、换战斗、顺序不清、技能证据不足或结局不明均列入 Unknown。没有关联技能不能推断为走过去近战。该表仅做结果关联，技能反馈没有加入选怪时的输入。
- 客户端导出确认框已补充技能编号、反馈和血量变化的提示。技能记录不包含按键名和游戏对象编号。导入旧文件时缺失的技能不会补造。

第十一轮在隔离库验证了技能分支、反馈新鲜度、不同目标、重试、未确认击杀、净回血、切换采集代次、压缩导出与数据库重复导入。模拟三组客户各 120 次远程起手，分别关联 60 次额外追击及 60 次无额外追击。额外追击模型经过独立验证和保留测试。未用模拟数据证明实际打怪收益。

## 1.0.35.1225 盗贼投掷后的单目标等待试验

默认关闭。第一阶段只使用角色当前已站稳的位置。仍由战斗模块决定是否投掷，等待逻辑不发技能、不额外选怪。等待只替代原来的短时近战追击。不会把怪物拉到新指定的营地。

1. 先收集 1.0.33 及以后的自由挂机选怪样本。用 train-all 和 stage 按独立客户验证 hunt-target-adds-v1，保护构建时通过 -HuntTargetCandidate 加入。确认试验目标和控制机开销后，仅给小范围试验进程设置 WOWWOW_PULL_WAIT=1。需要开启采集、自适应学习、自由挂机、智能选怪、盗贼投掷起手，关闭抢怪。冻结、回执不肯定、重试或未确认投掷时跳过。无需启用模型改选开关。
2. 仅在首步投掷已确认、选怪时有足够样本、额外追击预测不超过 25%、角色血量至少 75% 且未低于选怪时、没有已知其他追兵、站位安全且确认为普通目标追人时才开始。上述阈值是试验设置。仍然每轮优先处理危险、目标归属和恢复。等待期间约每 350 毫秒补查附近怪物，抵达时复核。未可靠取得列表、出现危险、角色移动或掉血即退出。600 毫秒未靠近半码、怪物反向远离或等待达到 2.5 秒时交还原追击逻辑。额外扫描有控制机成本，尚未在实机多开测量。
3. 收回压缩文件后，按原流程导入，用 waits 查看实际等待结局。每个试验用随机编号关联开始和结束。模型输入只使用职业、怪物模板编号与初始距离所在的 5 码区间。进入 2.5 码内且复查通过为 arrived。停住、远离及超时为 stopped 或 timeout。unsafe、interrupted、缺记录和 veto 不推断成成功或失败。模型只估计可判定样本中原地等不到怪的风险。不能用它证明等待一定更划算。
4. 用 train-all 训练 hunt-pull-v1，经 stage 独立测试后把模型文件传给 -HuntPullCandidate，同时传入 -HuntTargetCandidate 对应的额外追击模型。保护包会校验两份模型。试验中默认只记录新预测，至少 20 条同组训练记录才输出风险。额外设置 WOWWOW_APPLY_PULL_MODEL=1 后，估计失败概率达到 60% 时跳过等待。没有可用预测时仍遵循原试验门槛。撤掉新版模型开关重启可恢复旁路，撤掉 WOWWOW_PULL_WAIT 重启可关闭整个等待试验。历史回放无法观察被否决方案的真实结局。

```powershell
.\TrainHunt.exe waits local.db
.\TrainHunt.exe coverage local.db hunt-pull-v1
.\TrainHunt.exe train-all local.db B C round-003
.\TrainHunt.exe stage round-003 hunt-pull-v1 trial-wait
.\TrainHunt.exe review feedback.db trial-wait\hunt-pull-v1.json
```

第十二轮通过 23 组定向回归，覆盖等待开关、缺失回执、血量恶化、怪物靠近与退走、角色偏移、抵达同时新增追兵、观测不全、模型旁路和否决。模拟三组客户各 120 次选怪和另 120 次等待，分别验证额外追击和等待模型。两种保护构建均通过启动探针，客户采集包未带模拟模型。

## 1.0.36.1225 投掷后移动到相对安全的位置

默认关闭。使用上一节的试验配置并额外设置 WOWWOW_PULL_MOVE=1。仅自由挂机的盗贼单目标投掷起手可以进入试验，仍需已有额外追击模型和主动等待开关。原位置存在现实危险时，交由自卫、战斗移位和撤退逻辑处理。人物静止等待与移动拉怪可分开回退。

- 从当前位置到周围主动怪或精英警戒圈边界的最小水平距离称为安全余量，以码计，按配置过滤楼层。原位安全、余量至多 6 码且目标距离至少 10 码时，在约 5 码范围的八个方向筛选候选，要求余量至少增加 2 码。通过局部寻路检查地形、路线、视野和怪物警戒圈。路径不超过 8 码，排除门、跳跃、跨地图及异常路线。跟随怪物的方向按直线近似，实际路径仍可能改变。
- 在安全候选中比较余量和路程。若开启等待预测介入，也参考候选位置至目标的估计距离和等待失败概率。没有更好的路线时只走原有等待流程。移动前复查角色和怪物列表，移动中每轮检查目标、血量和会话，约每 300 毫秒复查周边，行动超时为 1.8 秒。多引怪、掉血、监测失效或风险上升会中断。到达后复查实际位置，下一轮重新判断是否还要等。本次战斗最多尝试一次移动，不会补发起手技能。
- Shift 保存随机移动及战斗编号、怪物模板、起点和终点余量、路线长度、目标坐标、有效候选数、预测、耗时和结果。shifts 按同一次移动配对，performance 和 field-compare 中的 PullShiftEvents 统计原始事件。arrived 为成功，added、damaged、blocked、timeout 为失败，unsafe、interrupted、缺帧、缺开头及模型否决均为未知。到达后是否等到怪由 waits 另外统计。
- hunt-shift-v1 只用职业、怪物模板、起点余量、计划增加的余量和路线长度。部署时通过 -HuntShiftCandidate 指定经验证的模型，并通过 -HuntTargetCandidate 指定 hunt-target-adds-v1。等待预测 -HuntPullCandidate 可选。默认仅记录移动模型建议。设置 WOWWOW_APPLY_SHIFT_MODEL=1 后，分组训练样本至少 20 条、预测失败概率至少 60% 时否决本次移位，继续检查原地等待。取消此开关可保留采集。取消 WOWWOW_PULL_MOVE 可完全停止主动移位试验。更改环境变量后重启试验进程。

```powershell
.\TrainHunt.exe shifts local.db
.\TrainHunt.exe coverage local.db hunt-shift-v1
.\TrainHunt.exe train-all local.db B C round-004
.\TrainHunt.exe stage round-004 hunt-shift-v1 trial-shift
.\TrainHunt.exe review feedback.db trial-shift\hunt-shift-v1.json
```

第十三轮离线验证包括安全到达并继续等待、换地图、掉血、额外追兵、路线被阻、视野受限、候选过长、超时和模型否决。三组模拟客户各 120 次选怪、120 次等待及另 120 次移动。三项模型独立训练和留验。未用模拟结论代替真实挂机试用。

## 1.0.37.1225 增援前的承压预测

已有承压模型观察当前敌人。hunt-capacity-v1 预测再加入一只已观察到的怪后，角色发生明显损血或死亡的风险。首版仅记录和离线分析。没有新增设备读取、切换目标、释放技能或主动拉怪。不需要先装模型才能积累训练案例。

- 采集时沿用已发布的血量、怪物列表和战斗状态。需要增援前有完整列表、可识别的当前目标和 1 至 4 只追兵，以及至少两次观测形成的输出和承伤信息。缺少列表会影响覆盖率。已有的 WOWWOW_PRESSURE_SURVEY=1 可在试验账号补扫，增加的多开成本需另测。
- 当前追兵都还在时，仅匹配 2.5 秒内恰好多出一只、先前已可见且身份和等级品质一致的怪。普通、精英、高等级普通、高等级精英四类分开。高等级按记录中的等级差设置判断。模型在增援前冻结输入，使用职业、血量分段、已有追兵构成、宠物和维护技能状态、近期承伤及目标净损血速度。不会拿加入后的血量作为预测输入。
- 观察加入后约 4 秒。死亡或相对加入前损失至少 15 个最大生命值百分点为不利结果。稳定样本还需看到至少 1 秒多人同时追击。掉血后恢复不能抹掉先前损失。后续又来其他怪、资料不完整、提前撤退和观察过短等单独记为未知。无法确认谁先动手，不能将自然增援观察直接解释成主动多拉一只的收益。
- 按客户独立训练和留验，使用 -HuntCapacityCandidate 将通过 stage 的文件嵌入保护试用包。自适应和旁路模式都可以记录四类风险。每种分组至少 20 条训练记录才显示概率。新角色不会继承其他角色的近期成功次数。本地证据限同一运行、角色、地图、血量上限和同类情况的最近 8 场战斗，重复增援最多算一场，有损失优先保留。切换运行、生命上限变化或死亡会清空近期证据。
- performance 的 CapacityChecks 按帧统计还有哪些因素阻止进一步考虑普通怪。capacity 只统计能匹配增援的案例。consider 表示通过初步评估，仍需检查具体目标、路线、技能、用户上限和原战斗收尾。试验筛选要求当前血量至少 80%、无精英或高等级追兵、具备有效输出及支援、预测风险不高于 25%、至少 5 场本角色同类历史且近期无失败。其余原因包括承压过高、支援不足、模型或本地证据缺失、历史损失。未开放自动连拉。

```powershell
.\TrainHunt.exe capacity local.db
.\TrainHunt.exe coverage local.db hunt-capacity-v1
.\TrainHunt.exe train-all local.db B C round-005
.\TrainHunt.exe stage round-005 hunt-capacity-v1 trial-capacity
.\TrainHunt.exe review feedback.db trial-capacity\hunt-capacity-v1.json
```

第十四轮以三组模拟客户分别验证每组 60 次新增普通怪和 60 次新增精英。单独测试增援后死亡、净损血后恢复、短暂出现、目标替换、额外增援、记录断档、跨运行和同一战斗重复计数。模拟命中率不代表实际挂机效果。

## 保护包升级与挂机记录保留

在临时目录使用 1.0.36.1225 和 1.0.37.1225 两个保护包及本地测试签名。首次升级故意传入不匹配的启动检查编号，验证恢复旧版。第二次正常升级并确认不能重复安装。两次操作后均核对配置和 config/combat-learning.db 摘要。升级前、回退后和升级成功后各用当前测试程序的 CombatLearningStore 写入一条模拟记录。最后一次性导出，首次导入新增三条，重导重复三条，来源为一个安装实例和一个角色。

用同一隔离输出下的两个测试程序复验。前两个参数为保护包解压目录，最后一个参数为测试程序路径。

```powershell
& "$bin/Wow.Updater.Tests/debug/Wow.Updater.Tests.exe" --upgrade-hunt-client $old $new "$bin/Wow.Tests/debug/Wow.Tests.exe"
```

此项覆盖安装器自动回滚和当前写入器连续使用，同一测试程序负责三次写入。旧版与新版分别在游戏中采集、已成功上线后的模型降级以及实机收益需另外验证。

1.0.38.1225 将学习端接收已发布战斗帧的方法改名为 RecordPublishedCombat，避免与采集端 ObserveCombat 混淆。保留原有架构检查。全量回归首次跑完时通过 1422/1428，修正方法名和界面用例的线程上下文后，原来失败的六项连同相关用例在同一进程复验通过 40/40。没有重新执行完整的 1428 项。

## 1.0.39.1225 增援后的收尾预测

V3 新增可选 TargetMaximum。Provider 沿用同一次 16 字节生命值读取，先校验当前值和上限，再随 HuntWorld.Target 一起发布。记录器从同一帧取 TargetHealth 和 TargetMaximum。旧数据缺上限时继续用于原任务，跳过收尾训练。没有新增设备读取。

首轮只观察站定攻击原定目标、仅有一只普通威胁且目标剩余血量不超过 40% 的情况。使用增援前的承压特征和目标剩余血量分组，区间上限依次为 10%、20%、40%。只在已经观察到的普通怪自然加入后结算。模型输入不含后续目标身份、增援结果或击杀时间。

- 四秒内确认击杀原目标、确认后仍观察到新增追兵且观察期内未出现明显损血或死亡，记为及时收尾。新怪刚加入时原目标已死、击杀了其他怪、追兵消失、记录不完整等情况保留为未知。
- 四秒后原目标仍在攻击且存活、确认用时超过四秒、净损血达到自身上限的 15% 或死亡，记为失败。四秒按采样确认时间计算，会受采样间隔影响。
- finishes 报表按客户、职业、地图和剩余血量分组。OverlapMs 为可观测到的重叠时长下限总和，零表示无法量出正的下限。KillDelayMs 为从发现增援到确认原击杀的总毫秒数，分母用 Confirmed。performance 内的 FinishChecks 按观察帧计数。
- 发布参数为 -HuntFinishCandidate。相同条件至少有 20 条训练证据才报告风险。风险不高于 25% 时仍须通过承压模型和本角色经验检查。consider 仅代表值得进一步考察，尚未触发主动拉怪。

```powershell
.\TrainHunt.exe finishes local.db
.\TrainHunt.exe coverage local.db hunt-finish-v1
.\TrainHunt.exe train-all local.db B C round-006
.\TrainHunt.exe stage round-006 hunt-finish-v1 trial-finish
.\TrainHunt.exe review feedback.db trial-finish\hunt-finish-v1.json
```

三组模拟客户各含 60 次及时收尾和 60 次未能及时击杀。测试也覆盖死亡、损血、击错目标、血量上限变化、缺失追兵和缺失旧字段。人工构造的分组只验证数据链路，无法证明实战收益。

## 连续拉怪试验

1.0.40.1225 默认关闭。客户采集包不含模拟模型。只在隔离试用进程设置 WOWWOW_PULL_WAIT=1 和 WOWWOW_CHAIN_LIMIT=2。清除后者并重启进程可独立关闭。开关对该控制进程内所有满足条件的账号生效，尚无按账号的数量配置。2 指原目标加一只普通怪，无法限制自然增援。

试用包需带已验证的 hunt-target-adds-v1、hunt-capacity-v1、hunt-finish-v1。需启用挂机采集和自适应学习、自由挂机、智能选怪、鼠标左键选怪、盗贼技能与唯一前置技能投掷 2764。抢怪、冻结学习、整备、撤离、使用宠物等场景不新增目标。模型覆盖和本角色经验不足时沿用原流程。

1. 本角色同类压力下最近最多八场中至少五场安全且无损失记录。原定目标血量在 20% 以内，单只普通怪、零连击点、无待确认技能，承压和收尾预测风险分别不超过 25%。只消费本次已发布世界关联的建议。
2. 核验原怪和候选都能投影、可见且在范围内。候选须符合原有等级、名字、归属、危险区等限制。检查沿线其他主动怪和巡逻风险。误引预测采用已有选怪模型，至少二十条同组证据，风险不超过 25%，先比较风险再比较距离。该模型训练自普通选怪，战斗中应用效果仍需单独评估。
3. 只尝试一次精确选择，等同会话同代次较新世界确认。重新观察附近怪物，若发生掉血、新增威胁、误选、旧快照或其他异常则取消投掷。挂机时世界快照给出存活状态，技能快照的 PlayerLife 可以为空。技能发出前由 Provider 重新核验目标、按键和技能可用性。未收到设备回执不重发。
4. 确认施法结束后尝试点回仍在攻击角色的原怪，等新快照确认。切回异常交由既有防守、失锁恢复和击杀确认处理。不会将投掷本身记为击杀。这个试验没有主动拉第三只的操作。

本地运行 `TrainHunt.exe chains local.db`。每个试验按匿名编号关联。Sent 为提交，Acknowledged 为设备回执，CastObserved 为后续观察到投掷读条，Pursued 为追击，Overlap 为两怪同时追击，OriginalKilled 为确认原目标击杀。Control 记录最后观察的控制阶段。observedFinish 需要观察到开始选择、施法、两只追击、切回和原目标击杀，并通过提交后四秒观察。采样遗漏、断档或反馈不足时单独计数。不能据此推断投掷一定造成了追击，也不能用这一项代替完整周期收益。

主动拉怪期间截断自然增援和普通选怪误引标签。performance 额外统计 ChainEvents 和 ChainArrivals。用 field-compare 核对相同客户、角色、配置和地图的前后表现。模拟回放覆盖误选、旧版本、代次切换、危险增援、冷却、极限距离及回执丢失。三组模拟客户共十八条试验，覆盖观察到收尾、未提交、意外增援、未确认、断档和死亡。尚未实机试用。

## 多怪掉血和完整周期对比

1.0.41.1225 沿用怪物扫描中已经校验的当前生命值和上限。Provider 给附近怪物快照标记发布版本，记录器只将完整调查内追击单位的 Health 和 Maximum 写入 V3。SurveyVersion 必须早于该条世界发布。旧数据缺失字段时仍能导入。没有增加设备读取。

```powershell
.\TrainHunt.exe packs local.db
.\TrainHunt.exe efficiency local.db
.\TrainHunt.exe coverage local.db hunt-pack-v1
.\TrainHunt.exe train-all local.db B C round-007
.\TrainHunt.exe stage round-007 hunt-pack-v1 trial-pack
.\TrainHunt.exe review feedback.db trial-pack\hunt-pack-v1.json
```

**多怪掉血模型**　打包选项为 -HuntPackCandidate。默认只做旁路评分。起点为战斗中两到五只追击单位，输入包括职业、宠物、移动、血量区间、怪物数量、精英和距离分组。all5 表示全部在五码内，two5 和 two10 分别表示至少两只在五或十码内，其余归入 spread。评分至少需要二十条同组训练记录。

按同一场战斗中不同版本的怪物调查配对。间隔一至三点五秒，单位身份、归属、等级、上限等均需一致。至少两只平均每秒各净损失自身生命上限的 2% 时标记 multiple。未达标、角色净损血达到 15%、死亡或撤离为不利结果。换怪、击杀后消失、观测不完整和记录中断等单列为未知。最后一条记录可以作为下一个区间起点，因此可能同时有一个已结算区间和一个无后续的未知区间。

TotalLoss 累加每只怪下降的百分比点数，不能当作角色伤害。FeedbackSpell 仅表示区间内收到一条满足条件的本场技能确认。宠物、持续伤害或其他角色也可能导致掉血，不据此判定技能为群攻。三组模拟客户各 120 个已结算区间，用于验证训练、独立留验和报告分组。尚未验证主动聚怪或实战收益。

**完整周期对比**　efficiency 按来源、角色、客户端、职业、地图、规则和策略分组。single 为只观测到一只追击怪，otherMultiple 为未记录主动连续拉怪的多怪周期。chainOverlap、chainExtra、chainUnverified、chainNotSent 分别表示观察到两只追击、还有其他追兵、缺乏重叠证据和没有投掷提交记录。精英单独统计。先看 allChainAttempts，包含失败尝试，不要把它和分项重复相加。有精英混入总组时不计算与普通单怪的差值。

对比项减去同组单怪基线。保留周期数、总时长、确认击杀、死亡、拾取、恢复、整备、战斗及多怪时长。ObservedCombatFraction 是按调查有效期估计的覆盖比例。NetDropsPercent 为相邻可比帧中角色血量下降的百分点累计，不能还原治疗抵消的伤害。Supplies 记录药水和食品的累计请求以及观察到资源改善或光环的次数。只对计数连续的完整周期计算补给频率，SupplyCoverage 不满时不计算补给差值。实际库存扣减、经验值、金币收益未知。观测差异不能证明某战术一定更优。

## 两只追击怪的站位试验

1.0.42.1225 默认关闭。客户采集包未嵌入模拟模型。先用客户授权导出的数据训练、独立留验和旁路复核。验证通过后，单独制作带 -HuntPackCandidate 的试验包。在试验进程设置 WOWWOW_PACK_LIMIT=2，启用自适应、自由挂机、智能选怪和导航，关闭抢怪。关闭试验可移除变量后重启。基础调查不足时不会动作，按需单独评估 WOWWOW_PRESSURE_SURVEY=1 的采集成本。

角色必须有至少三场不同的历史战斗，在两只追击怪都靠近时观察到同时掉血。只保留本轮最多八场，换会话、地图、等级或生命上限等会清空。当前必须无宠物、静止、生命至少 80%、每秒净损血不超过 1%、原目标生命超过 20%，且有完整的近期压力和支援状态。两只普通怪都在攻击角色，主目标在 2.5 码内，第二只在 5 到 10 码间。two10 和 all5 各至少有 20 条同组样本，靠近后预测的不利概率最多 30% 且至少低 15 个百分点。这些是初始试验参数，观测相关性不能证明移动本身会改善结果。

每场最多发起一次。最多规划四个站位，选可以维持主目标近战距离、两只都可见、避开其他怪物和巡逻路线的短路。路径不超过五码，试移限时 1.8 秒。起步前、移动中和到达后复查同会话的新发布。新增追兵、掉血、路线失效、状态变化都会中止。不会切换目标、主动拉第三只怪或指定群攻技能。

```powershell
.\TrainHunt.exe formations feedback.db
.\TrainHunt.exe efficiency feedback.db
```

Formation 记录匿名目标编号、两种距离的样本量和预测、本角色达标场次、候选数量、站位、路长、耗时和结果。arrived 表示到达并复核两只怪都在五码内，alreadyClose 表示途中已接近。两类均要在后续 2.5 秒内再次观察到同一对追兵，再按多怪掉血窗口计算 multiple 或 limited。缺帧、换怪、未完成单列。performance 的 FormationEvents 记录阶段数，formations 汇总动作结果。efficiency 的 formationAttempts 含失败试移，Single 字段在该组使用相同精英分类的 otherMultiple 作对照。连续拉怪与试移同时出现时单列 chainAndFormation。

离线验证覆盖门槛不足、换代、重复授权、视线遮挡、错图、掉血、第三只怪加入、阻塞、超时、到达后怪物离开、训练数据往返和完整周期比较。客户实机的触发比例、额外读取开销、伤害来源和收益尚未验证。

## 逃生途中追兵变化（1.0.61.1226）

开启逃生后，每段起步和后续约 450 毫秒一次的复核沿用现有怪物快照。规划和复核使用相同的追兵相交判定，覆盖正式单位和已知位置的阵营未决目标。普通路线允许规划时已经知道且避不开的追兵，看到它离开路线后撤销这次放行。模型改道仍要求避免穿过追兵。追兵切入剩余路线、宠物的追兵转向本人、新增追兵、沿途风险上升，或同一段内血量较起点下降至少 10 个百分点且血量上限不变，都会中断并重算。10 个百分点是待实测的初始值。

客户导出仍使用挂机数据。导入后运行 `TrainHunt.exe retreats feedback.db`。按客户、结果和触发模型分组，每个逃生编号只算一次。tracked 是带 Pursuit 的场次，旧数据无此字段。withPet、redirected、cutOff、damageStops、riskStops 分别表示观察到追宠物、追宠物后转打本人、追兵新切入路线、掉血重算、风险升高重算的场次。同一场可以命中多项。前三项在原始 Pursuit 内按不同追兵计数，后两项按触发次数计数。追兵身份只在该场内存中使用。只有同会话、完整且版本递增并晚于世界快照的调查才用于识别转向。这些事后统计只供复盘，不能冒充逃生开始时已知的训练特征。

离线覆盖旧追兵和阵营未决追兵切入、重复发布、转向、掉血、路径新增危险、无法绕行及新旧数据混合导入。真实改道频率、脱战成功率和多账号开销待实测。

## 逃生回血药

1.0.62.1226 起，试用自由挂机持续逃生（`WOWWOW_HUNT_ESCAPE=1`）时，角色仍在战斗、有追兵、完整调查晚于世界快照且生命低于用户设置的阈值，才在规划逃生路段前检查回血药。按护理配置顺序选择可用的本人回血药，只接受战斗中或始终生效的快捷键规则。不会打开背包、吃喝、回蓝或给宠物用药。进入逃生保留原有动作间隔。没有可用药时每秒最多发起一次额外护理检查，读取使用 150 毫秒取消预算。发键前复用 Provider 对角色、生命、施法、按键和规则的复核。每次逃生最多提交一次发键请求，拒绝后也不重复，继续规划移动。

复盘时运行 `TrainHunt.exe retreats feedback.db`。potionAttempts、potionSent 和 hpRose 分别统计有提交请求、发键返回成功、成功发键后四秒内观察到回血的逃生场次。Retreat.Potion.Before 是请求时角色生命百分比，Rise 是相同血量上限下后续新世界快照首次观察到的正增量，单位为百分点。未观察到上升时为 null。回血可能来自其他来源，不能据此判定物品消耗或训练药水的独立疗效。旧数据无该对象。

离线覆盖战斗前刚用药、拒绝发键、已回血、施法中、按键不可用、角色不符、过期或重复反馈、无效规则、调查不完整和新旧数据导入。待实测按键延迟、逃生收益和多开开销。

战斗记录优先复用 Provider 已发布的同会话、同代次怪物调查。调查版本须早于当前世界版本，年龄按发布时间计算，最多 1500 毫秒。即使承压监测关闭或未生成结果，仍可记录周围怪物。

试验进程开启 WOWWOW_PRESSURE_SURVEY=1 后，每次补采返回时记录 hunt.pressure.survey。elapsedMs 为等待耗时，publication 为发布版本，complete 表示调查完整且无未识别接触对象，units 为怪物数量。

本地运行 TrainHunt survey-cost <workers目录>，默认目录为 %LOCALAPPDATA%\WOWwow\workers。按目录排序输出账号序号。Calls 为去重后的返回次数，NewSurveys 合并连续相同发布版本，Complete 为其中完整调查数，Missing 为未返回版本的次数，Invalid 为损坏记录数。CallsPerMinute 按首末记录间隔计算，包含停机时间。耗时分位数采用最近秩。

surveys 按组以挂机轮次和调查发布版本去重。DistinctSurveys 统计独立调查，DistinctComplete 统计完整调查，DistinctCompleteThreats 统计至少一帧发现追兵的完整调查。UnversionedFrames 记录有列表但缺少版本的帧。跨阶段复用的调查会在各阶段分别计数。

新训练的 hunt-loss-v1 和 hunt-loss-v2 写入 SurveyKeyVersion=1。调查不完整或完整性未知时，已见追兵数作为下限单独分组。没有发现附近危险时，环境模型将不完整调查归入 partial。旧模型缺少版本字段时沿用原分类进行预测和复验。

TrainHunt survey-compare <单来源数据库> 按完整挂机轮次的开始时间排序，前半训练，后半评估。拒绝多来源和切分边界时间重叠。OldBrier 和 NewBrier 分别使用旧、新调查分类，Baseline 使用训练集固定概率，越低越好。该命令只输出诊断结果，发布仍需独立客户留验。

ByRun 和 ByPhase 分别按时间轮次和阶段显示新分类的预测误差。ExcessError 为该组相对固定概率的平方误差总差，正数表示误差增加。TrainingFight 和 FightByHealth 按最大生命值显示训练和验证期的战斗损血情况。相邻窗口可能重叠。

HealthVariants 对照两种最大生命值分组。exact 按数值分组，doubling 采用 2 的幂为边界，例如 256 至 511 和 512 至 1023。Supported 和 FightSupported 表示在训练期有对应分组的验证窗口数，缺少对应分组时使用训练期固定概率。无战斗窗口时，战斗误差和平均预测为空。此对照只用于诊断。

TrainHunt train-health <dataset.db> <留验客户> <新候选.json> 和 train-environment-health 使用倍增区间训练基础、环境损血候选，写入 SurveyKeyVersion=2。使用 verify 复验和 compare 比较时按模型文件选择分组版本。客户包须使用支持版本 2 的客户端构建。原单项训练命令沿用版本 1。

批量训练对两个损血模型分别比较版本 1 与 2。版本 2 通过验证且误差更低，或版本 1 未通过时，选择版本 2。误差相同时保留版本 1。回放、升级比较和最终留验按各模型的分组版本计算。最终留验失败时拒绝生成试验包。

surveys 的 EligibleRiskFrames 统计存活且有生命值的帧，MissingRiskPredictions 统计其中没有旁路损血预测的帧。RiskPredictions 按模型修订号列出已标注窗口、损血事件和未知结果，使用与训练相同的后续观察窗口。采集包未内置候选时，缺少预测符合预期。

TrainHunt readiness <dataset.db> 在确定留验名单前检查全部模型。每行列出来源、已标注数、风险事件数和未知数。CanSplit 表示安装标识完整，且存在两个各含正反结果的独立留验来源，剩余训练来源合计也有两种结果。实际训练仍需验证场景覆盖、预测差异和误差改善。名单确定后应保留最终留验数据独立。

TrainHunt readiness-inbox <dataset.db> <客户目录> 在临时副本上合并客户子目录中的导出文件，先输出逐批预览，再输出全部模型的训练条件。数据库路径可指向尚未创建的文件。任一批次被拒绝时返回 1，停止输出模型报告。原库和客户文件保持原样。

客户端和训练工具统一以未压缩 JSON 的 UTF-8 字节数限制单帧，最大 128 KiB。导入按块读取压缩文件，支持首行 BOM、LF、CRLF 和末行无换行。旧客户端读取超过 16 KiB 的帧时需要更新。

单帧校验失败时，写入线程跳过该帧并记录 hunt.training.rejected，批次内其他有效帧继续写入。surveys 的 SequenceGaps 和 MissingSequenceNumbers 统计同一轮内部的断档次数和缺失序号数量，归入缺口后的第一帧所在阶段。导出范围截断、保留期清理或采集丢失均可能影响记录完整性。首尾缺失无法由序号断档推断。

写入队列满时，后台写入线程按批汇总 hunt.training.queue_dropped 的 count。关闭时 hunt.training.closed 的 dropped 包含所有类型的丢帧，不能与前者相加。单队列突发提交 256 帧，实测写入 128 帧、丢弃 128 帧。20 路各自独立队列的 90 秒加速回放完整导出 1800 帧，采集开启时同步调用 P95 为 27.5 微秒。单次离线测量不代表实际带号能力。

队列扩至 256 帧后，写满一批 64 帧时直接处理积压。单队列突发 256 帧全部写入，512 帧写入 256 帧并告警丢弃 256 帧。20 路回放完整导出 1800 帧，单次排空耗时 1.15 秒，采集调用 P95 为 21.3 微秒。

surveys 的 Searches 按有搜索记录的帧计数，按调查是否完整和是否存在可选目标拆分。CompleteWithChoice 和 CompleteWithMultipleOptions 分别统计完整且有目标的搜索中，同帧记录了选怪决策和多个候选的次数。异步决策可能出现在后续帧，搜索统计不能直接代替有结果的选怪窗口。

Search.SurveyIssue 记录搜索当时的调查缺失原因。partial 表示列表不完整，contacts 表示存在未识别接触对象，both 表示两者同时存在。旧记录原因显示 unknown。PartialWithMultipleCandidates 和 CompleteWithMultipleCandidates 统计搜索阶段至少有两只可选怪的次数，尚未经过路线和候选排序筛选。

自由挂机完整搜索中，至少两只怪符合初筛时，Search.Selection 记录本次规划结果。single 和 multiple 表示进入评分的候选数量，retained 表示已有目标，priority 表示优先目标，clearance 表示清理挡路怪，inactive 表示评分条件未满足，unreachable 表示未选出可达目标，unscored 表示其余未评分情况。MultipleCandidateSelections 汇总这些状态，旧记录或其他模式显示 unknown。该字段记录规划阶段，实际选择仍以 Choice 为准。

TrainHunt approach-contacts <dataset.db> 统计连续记录中首次观察到主动目标变化至同一目标进入战斗的时间。按起始调查完整度分组，要求起点未战斗，终点的战斗、交战目标和当前目标一致。目标变更或解除、撤退或死亡、记录中断分别计数。耗时只统计已确认窗口，起点受采样间隔影响。该报告用于诊断接近耗时。

Replaced 由 Switched、Released 和 OtherEngagement 相加。三者分别表示主动目标变为另一只怪、主动目标解除且没有交战目标、出现其他交战目标。这个分类只反映记录中的目标变化，具体原因需结合运行事件。

ApproachChangeReason 记录上一帧主动目标发生变化时的控制器事件，要求同会话、同代次且原目标匹配。ChangeReasons 汇总移动中换怪、重新选怪、自卫、接近无进展、选择超时、路线阻塞、危险怪、主动怪群及挡路怪优先级变化。缺少直接证据时保留 unknown。训练数据只保存原因类别。

PlannedApproach 在主动选怪时记录直线距离、预计步行距离、直接出手和绕行状态。缺少步行估计时 Walk 为空。approach-contacts 的 PlannedWalk 按预计步行距离分组，ObservedDistance 使用起始帧中目标与角色的三维直线距离。按 10、20、40 码划分区间，边界值归入较远一组。统计只使用确认交战的耗时。

TrainHunt approach-compare <单来源数据库> 按完整轮次时间顺序前半拟合、后半验证，分别对照直线距离和预计步行距离。仅使用已确认交战且有对应距离的窗口。BaselineMae 为训练期中位耗时的平均绝对误差，DistanceMae 为非负斜率线性拟合的平均绝对误差，单位为秒。样本不足或距离无变化时保留空值。换怪、解除和未知结果未纳入耗时拟合。

TrainHunt approach-success <单来源数据库> 使用相同时间切分，分别检验最终确认交战和 10 秒内确认交战。换怪、解除、其他交战和中断计为未确认，未知结果及缺少距离的窗口单列。距离区间按 10、20、40 码划分，使用训练期固定概率和 20 个等效样本平滑。Brier 越低越好。10 秒为离线诊断窗口。

TrainHunt approach-validate <dataset.db> <留验客户> 使用其他客户拟合，在指定客户上验证接近时间和交战概率。要求安装来源完整且身份隔离，拒绝单来源及未知客户。使用筛选数据集时应排除最终留验客户。结果供候选特征复核。

TrainHunt approach-chains <dataset.db> 从首次记录到主动接近开始，合并交战前连续换怪，按换怪次数统计。击杀要求已确认交战、击杀计数增加一次且最后击杀目标匹配。解除目标、撤退、死亡或转入其他交战会结束跟踪。断档、击杀归属不明等情况计入未知。两个耗时中位数分别基于已确认交战和击杀的记录。分组差异不能单独证明换怪收益。

TrainHunt switch-cost <dataset.db> 汇总移动中完成切换且符合主动接近起点条件的记录。PreviousWalk 为旧目标剩余步行估计，PlannedApproach.Walk 为新目标步行估计。Comparable 仅计两值都有的记录，MeanSaved 为旧值减新值的均值，单位为码。即时切换可能缺少旧值。交战耗时从换怪后的首次记录开始，估计差值不能直接代表实际节省距离。

TrainHunt retain-cost <dataset.db> 汇总移动中比较后继续追原目标的记录。RetainedApproach 记录原目标剩余步行估计和通过筛选的备选路线步行估计，同一接近期间只从首次记录的比较开始计时。与 switch-cost 的差异受目标和路线选择影响，不能直接解释为切换收益。

TrainHunt switch-compare <dataset.db> 只统计有双方成本的比较。DecisionCost 为候选步行估计加当次排序使用的转向及折返代价。按来源、职业、地图、调查完整度、原目标剩余距离及成本差分组。GainBand 为原目标剩余估计减候选成本，以 0、3、10 码为边界。未观察到某组交战时其耗时为空。该报告用于核对场景覆盖。

RetainedOutcomes 和 SwitchedOutcomes 追踪决策后最多 30 秒的结果。击杀要求计数增加一次且目标匹配。死亡、撤退单列，断档、再次换怪、超时及归属不明计为未知。ObservedLosses 统计曾观察到生命值下降至少 10 个百分点的窗口。ExtraAttackers 表示完整新调查中发现当前目标以外的攻击者，不能据此推断由换怪引起。调查缺失或结果未知时，未观察到额外攻击者归入 ThreatUnknown。

TrainHunt switch-validate <dataset.db> <留验客户> 用其他客户的记录拟合安全击杀概率。死亡、撤退、损血达到阈值或发现额外攻击者计为风险。确认击杀且有完整调查支持无额外攻击者、未观察到上述风险时计为安全击杀。其余结果保留未知。BothActionsSupported 统计训练中同场景两种选择都有标签的验证记录数。预测误差按实际执行的选择计算，缺少对应分组时回退训练期固定概率。该诊断无法证明未执行选择的收益。

TrainHunt train-switch-risk <dataset.db> <留验客户> <新候选.json> 训练 hunt-switch-risk-v1，预测已执行选择的风险。要求安装身份隔离、训练和验证均有两种结果，同一场景两种动作各有至少 20 个有效训练样本且在验证中均出现。verify 可按原字节复现。该候选目前用于离线验证。

客户端 Shadow 和 Adaptive 模式可旁路记录 SwitchRisk。Keep 与 Change 分别保存保留和换怪的样本支持数和风险预测，支持不足 20 时风险为空。review 按模型修订号核对两份预测，仅对实际执行且支持充分的选择计分。该模型暂无动作控制。

批量训练包含 hunt-switch-risk-v1。缺少安装标识时仅该模型记为样本不足。最终留验也要求同一场景中有两种受支持的实际选择。保护打包使用 SwitchRisk 槽位和 HuntSwitchRiskCandidate 参数，核对客户端返回的模型修订号。回传策略记录 SwitchRiskModel。

声明 SwitchRiskModel 的记录若具备完整比较成本，必须包含对应修订号的 SwitchRisk。缺失或版本不符会拒绝导入。field-review 按发布清单和客户回传复核预测。

TrainHunt switch-advice <dataset.db> <model.json> 复算回传预测，按实际选择和预测风险较低的动作分组。LowerRisk 为 keep、switch、tie 或 unsupported。MeanRiskGap 是执行动作预测风险减另一动作预测风险，正数表示实际选择的风险预测较高。只统计已执行动作的结果。

试验开关 WOWWOW_APPLY_SWITCH_RISK=1 默认关闭。自适应自由挂机开启智能选怪、流畅导航和训练采集时，已通过路线复核的移动中换怪可由模型建议保留原目标。要求完整调查、生命值至少 60%、原路线安全、无追兵、双方各至少 20 个有效样本、保留风险不超过 35% 且换怪风险至少 65%。Policy.ApplySwitchRisk 标记试验，RetainedApproach.ModelVeto 标记实际介入。试验策略样本排除在该模型的常规训练之外，保留回传复验。

SwitchSurveyComplete 保存决策时的调查完整性，旧记录回退到帧的 SurveyComplete。介入后首个匹配的世界快照会立即记录该事件，避免被常规采样间隔合并。回传复算使用决策时的调查状态。

TrainHunt switch-effects <dataset.db> <model.json> 只统计试验开关开启时的记录，核对预测及实际介入条件。veto 表示模型保留原目标，keep 表示常规保留，switch 表示实际换怪。一次接近多次比较时优先统计首次模型介入，重复介入只记一次。结果按所选动作统计，不推断另一动作收益。

同时设置 WOWWOW_APPLY_SWITCH_RISK=1 和 WOWWOW_SWITCH_TRIAL=1 时，符合介入条件的机会按随机编号分为保留和正常换怪两组。每个会话两次分组至少间隔 30 秒。未满足分组条件时沿用正常选择。TrainHunt switch-trials <dataset.db> <model.json> 只统计有分组编号的回传，复核编号、动作及模型预测。实际收益须结合两组样本量和未知结果分析。

TrainHunt switch-trial-summary <dataset.db> <model.json> 按已记录分组编号统计两组结果。Unlinked 表示缺少连续记录，仍计入分组总数和未知数。RiskDifference 为保留组风险率减换怪组风险率，仅使用已知结果。MinimumDifference 和 MaximumDifference 分别把未知结果按最有利和最不利于保留组的情况计算，属于缺失结果范围。任一组无分组记录时不计算差值。

Policy.ApplySwitchRisk 为 true 的策略期间，全部模型的常规训练、筛选、最终留验与 readiness 均排除相应窗口。回传复验和专项试验报告仍可使用这些记录。当前批量训练包含 26 个模型。

TrainHunt surveys <dataset.db> 的 Exposure 按起始帧所在阶段汇总连续观测区间。仅统计存活起点、同轮同策略、序号连续、发布版本递增且间隔大于零至 6 秒的记录。clear 和 threat 要求带发布版本、调查完整、年龄至多 750 毫秒、单位列表无截断且威胁计数一致。clear 表示当时未发现正在威胁己方的单位，周边仍可能存在主动怪。其余归为 unknown。DurationMs 是相邻帧时间差之和。CombatStarts 和 EscapeStarts 统计状态切换，HealthDrops 按血量百分比下降计数，HealthObserved 是两端均有血量的区间数。PhaseChanges 记录下一阶段。统计用于检查采集覆盖，不能单凭先后顺序判定引怪原因。

surveys 的 OutOfCombatEnvironment 按阶段、轮次和调查发布版本取首次记录，限存活、未战斗、未逃跑、有血量且调查年龄在 750 毫秒内的起点。complete 与 partial 区分列表完整性，attacker 表示已有威胁，其余使用环境模型的危险分类。partial/partial 表示未识别出具体危险且调查不完整。部分调查可能包含 Provider 合并的历史单位字段。Labelled 统计有结果的窗口，Losses 统计约 4 至 6 秒后血量下降至少 10 个百分点或期间死亡的窗口，Unknown 表示结果不足。不同调查的窗口可能重叠。

部分怪物调查中，Provider 对本轮未出现、仍保留在发布列表中的单位设置 CarriedUnits。训练帧以单位令牌记录 Carried=true，保留原位置用于复盘。三次观测中任何一次沿用该单位均不能计算其速度。环境模型跳过这些单位的位置，surveys 的 partial/carried 表示含沿用单位且没有识别出其他具体危险。原有 Threats 仍表示发布列表中的防守目标数。标记仅描述整只单位缺席，不能判断本轮出现的单位是否沿用阵营、目标等个别字段。旧版记录无法追溯该标记。

部分调查的 InheritedFaction 和 InheritedTarget 分别表示本轮出现的单位沿用阵营或攻击目标。Threats 保留发布列表的防守目标总数。存在沿用单位或目标且有防守目标时，ConfirmedThreats 从截断前的列表统计本次确认指向己方的数量，允许为零。新版掉血风险分组优先使用此值，缺失时兼容旧记录。环境分类跳过沿用目标的单位，沿用阵营的普通怪不凭旧敌对标记判定危险，精英仍按等级类别识别。surveys 的 partial/inherited 表示存在沿用字段且未识别出其他具体危险。

新版所有部分调查都写入 ConfirmedThreats，零表示未确认追兵。surveys 的 PartialEvidence 沿用 OutOfCombatEnvironment 的非战斗去重窗口，按优先顺序区分 untracked（缺少确认数）、inherited-threat（追兵含沿用目标）、inherited-fields（明细中有沿用单位或字段）、truncated（明细截断）和 observed（已列明细无沿用标记）。observed 仍属于部分调查，可能有未识别接触。

2026-12-26 · 挂机技能事件新增 SkillMode 和 SelectionSource，TrainHunt skills 按模式和来源分组。Manual、Enhanced、Automatic 分别表示手动、智能增强、AI 全自动。configured 来自用户列表，discovered 来自启动时自动补入。旧记录或来源无法确认时为空。Intervened 单独记录模型改招。V3 导出、备份导入去重及投掷来源统计已用模拟样本验证。

### 2026-12-26 日常 Debug 版的本地观察模型

日常 Debug 构建默认内嵌 Core/Hunting/Daily 下的 HuntLoss.json 和 HuntExit.json。显式设置对应 Candidate 时优先使用指定文件，可用 `-p:UseDailyHuntModels=false` 关闭这两个默认值。日常构建后执行 `--verify-combat-model`，按资源文件摘要核对模型版本。隔离构建可指定 `-p:VerifyDailyModels=true` 执行相同自检。Release 仍通过 New-Release.ps1 的独立客户验证和试用凭据选择模型。

使用 TrainHunt import 将本机 V3 记录导入独立数据集。命令 `TrainHunt train-local <dataset.db> <family> <new-file.json>` 要求单来源，按整次运行的时间顺序划分前后两段，拒绝两段时间重叠、缺少正反结果、无区分度或未优于基线的候选。输出仅用于本机观察，不生成客户版试用凭据。

本轮使用 23 次运行、5929 帧，前 11 次训练，后 12 次验证。掉血模型 hunt-loss-v1 版本 48073066D6AD59A4，训练 2387 个窗口，验证 2820 个窗口，Brier 0.05967，基线 0.06230。危险区出口模型 hunt-exit-v1 版本 A38B85DE63A1DEB5，训练 8 个样本，验证 15 个样本，Brier 0.29699，基线 0.32000。样本有限，未开启出口接管或战斗撤退。采集器只为与实际加载版本匹配的策略记录掉血预测。日常快捷方式对应的程序已通过启动自检，隔离回归 38/38 通过，尚未重启验证实机预测。
