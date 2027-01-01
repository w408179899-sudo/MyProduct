# AIEngine · Windows x64 离线开发版

基于 MyProduct/main 的 1cdd684。使用 [实施手册](docs/AIEngine-开发实施与验收手册-V1.0.md) 和 [协议样本](docs/implementation-v1/golden.jsonl)。本分支保留原仓库文件，开发目录用 Git 稀疏检出。引擎自有项目均以 AIEngine. 开头。

[首版交付核对与验收入口](docs/delivery-audit.md)

## 在另一个项目直接引用

在仓库根目录执行下面的命令。首次构建需可用的 NuGet 源，已有锁定依赖缓存可加 -Offline。脚本只在本机打包，不向外部包源发布。

~~~powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\AIEngine.Pack.ps1
~~~

每次生成独立的 artifacts/packages/版本 目录。feed 是本地 NuGet 源，packages.json 保存各包摘要。consumer 子目录示范一个独立的 .NET 8 队列调度程序。把 feed 和 consumer 的项目文件、Program.cs、NuGet.Config 放在另一目录下保持相对路径即可重建。离线生成的配置引用本机依赖缓存，换机器时需调整 dependencies 源。

| 引用包 | 适用场景 |
|---|---|
| AIEngine.Core | 协议、候选、画像、日志清单与独立策略图 |
| AIEngine.Host | 宿主协调器、授权、回执、未决动作和机械交接。依赖 Core 与 SQLite |
| AIEngine.Runtime | 可选推理与模型包验证 |
| AIEngine.Data | 可选日志落盘、导入、回放和经验库 |
| AIEngine.Adapters.Wow | 可选离线影子比较 |

从 [最小消费者](AIEngine.Consumer/Program.cs) 开始。只引用 Host 就能使用协调器，无需引入沙盒、训练器和 Runtime。宿主自行保留完整的机械入口并提供正式快照、最后核验和唯一执行器。Worker 与 Desktop 独立运行。示例没有授权 AI 执行，另见 [宿主生命周期](docs/host-lifecycle.md)。旧版试验代码中的 Coordinator 和 ControlStore 已移动到 AIEngine.Host 命名空间。

## 复验

Windows PowerShell，安装 global.json 对应的 .NET SDK 11.0.1xx 和 .NET 8 Desktop Runtime。在本目录执行

~~~powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\AIEngine.Verify.ps1
~~~

本机已有锁定包缓存时可加 -Offline，仅该模式关闭联网依赖审计。每次在 artifacts/verify-随机值 下隔离输出。脚本检查锁定还原、Release 构建、单元测试、金样重复导入和回放、四种机械执行路径、训练和重载、自动训练重启、独立发布目录物理拔插。grid 子目录含探索记录、Q 表和配对报告。PASS 表示程序验证通过，策略晋升需独立证据。

每次通过后可在输出目录查看 acceptance.json 和 tests/offline.trx。前者记录种子、输入摘要、数据水位、评估、拔插路线与 [T01 至 T38 证据范围](docs/acceptance.csv)。每项关联至少一项实际通过的测试。未覆盖的组合条件列在 limit 中。检查独立目录时 revision 为 isolated-export，在仓库内运行使用 HEAD，未提交的差异须另行核对。

## 运行自己的离线实验

~~~powershell
$w = 'AIEngine.Worker/bin/Release/net8.0/AIEngine.Worker.dll'
$s = 'AIEngine.Sandbox/bin/Release/net8.0/AIEngine.Sandbox.dll'
$run = "artifacts/run-$([guid]::NewGuid())"
dotnet $s collect "$run/source"
dotnet $w watch --project sandbox --data-root "$run/store" --manifest "$run/source/manifests/grid-off.json" --input "$run/source/events" --interval 0
dotnet $w reports --project sandbox --data-root "$run/store"
dotnet $w serve --data-root "$run/store"
~~~

最后一条命令维持本机当前用户的命名管道。在另一窗口执行以下命令，项目选 sandbox。关闭界面不会退出 Worker。用 Ctrl+C 停止服务。

~~~powershell
dotnet AIEngine.Desktop/bin/Release/net8.0-windows/AIEngine.Desktop.dll
~~~

watch 只扫描同项目、同清单目录的封口 *.jsonl，每个分段使用唯一文件名且封口后不可改写。间隔单位秒，0 表示单次，默认 30。独立根组不足三个时等待。新样本按组分区，训练候选、重载并评估验证集。内容相同且已有评估的自动批次跳过。每个目录只启动一个采集训练进程。手动评估使用 evaluate 或 transitions，参数见 [验证脚本](AIEngine.Verify.ps1)。模型在数据目录 models 下。Worker backup 将本数据目录的数据库、models、bundles、manifests 和 events 中的封口日志一同备份，外部输入目录需单独保存。备份以整个数据库为单位，包含所有项目。restore 要求全新目录，恢复前核对事件内容、文件清单和模型引用，未完成作业暂停。旧版本单库备份仍可读取。包含旧版未打包模型引用的库需要先迁移，缺包时完整备份会拒绝完成。

## 训练及评估命令

下面以验证脚本生成的 lab 目录为例。数据集 ID 跨项目重名时还需 --project。计数模型确定性训练，seed 记录在作业配置中。

~~~powershell
$w = 'AIEngine.Worker/bin/Release/net8.0/AIEngine.Worker.dll'
$lab = Join-Path (Get-ChildItem artifacts/verify-* -Directory | Sort-Object LastWriteTime -Descending | Select-Object -First 1).FullName lab
$t = dotnet $w train --task clone-v1 --dataset lab --seed 17 --data-root $lab | ConvertFrom-Json
dotnet $w evaluate --candidate $t.artifactId --baseline mechanical --dataset lab --objective imitation --data-root $lab
~~~

artifactId 对应整个包的摘要，digest 对应单个模型。包内包含父基线、特征和动作定义、数据集、指标和训练分区自测向量。摘要只用于一致性，模型来源仍需可信。独立评估由 CompareOutcomes 接收受信任调用方提供的任务级配对结果。检查预登记门槛、样本分组、失败、损失、覆盖与 2000 次重抽样区间。Publish 复核报告、租约、基线和数据冲突，提交注册表版本。该操作不授予宿主执行权限。

## 宿主和训练调度

[宿主演示、停用回执和训练预算](docs/host-lifecycle.md) 给出了可复跑的多进程步骤。沙盒宿主可加载真实计数模型进行影子比较，保持机械提交。试验、晋升和撤销只在隔离夹具验证。

## 桌面训练管理

打开“训练与版本”，选择 dataset 行提交。Worker serve 默认每次处理一个就绪的计数训练作业，能接续过期租约。选择 job 行暂停或恢复。暂停会立即撤销原作业写入资格，已经开始的计算可能运行到下一检查点，恢复后重新计算。Rejected 表示未晋升，查看训练报告判断原因。选择 release 行回滚需要前一版本、原因和确认，只影响注册表。管理命令按项目和命令 ID 记录回执，旧修订显示 Conflict。断线后先查最新状态。

验证脚本使用独立管道核对重复提交、调度、候选封包和桌面查询。手工隔离不同 Worker 时，可在 Worker 和桌面进程设置相同的 GUID 环境变量 AIENGINE_PIPE_INSTANCE。

## 轨迹与压测

EpisodeStart.payload 可提供 ancestor（父轨迹的 root），冻结时沿祖先合并分组，循环和冲突关系拒绝冻结。Reward.refs 使用 actionId，终局收益只记一次，等待同一任务的有效反馈。多步预测以实际动作和可选集合为条件，数值状态从预测值向前递推。未覆盖、轨迹断裂或超限会中止，不会将观测结果重新填回预测。验证脚本中的 forecast 示例使用 [数值误差上限](docs/implementation-v1/grid-limits.json) 和累计耗时上限。格网测试分区 4 条轨迹共 48 步，其中 37 步通过连续预测检查。

[四档压测记录及复跑命令](docs/load-probe.md) 包含延迟、内存、CPU、日志和适用限制。

## 源码索引和知识复验

[知识包操作说明](docs/knowledge.md) 介绍只读范围、预览、应用、证据复验和争议处理。新接入的宿主应使用 CountAdvisor.LoadForHostAsync 校验运行清单、特征单位和知识修订。只给单个文件与摘要的低层构造器用于离线测试。

## 接入约定

宿主保留机械规划、合法动作筛选、最后核验和执行。只静态引用 Core 即可提交已发布快照、候选集、会话与策略版本。可选 Runtime.CountAdvisor 加载受信任文件，核验摘要和绑定。Core.ShadowAdapter 仅用于离线比较，只返回统计。接管实验限 Sandbox，参见 [拔插夹具](AIEngine.Sandbox/Host/Handoff.cs)。宿主不得把模拟动作、历史建议或未确认操作写成成功示范。

## 本轮实测与限制

- A 系列已跑通最小闭环。金样首次插入 10 行，重复 0 行，一次分歧，一个 120 ms 转移，无终局标签。关闭、影子、异常和超时均执行 RLURRRRD。队列溢出按连续区间补记 Gap，保留最多 32 个待补记区间，无法记录的数量另见 UnrecordedDrops。完整断电矩阵待验。
- B 系列已验证运行库缺失、沙盒试用一步、撤回与迟到拒绝。画像、近效策略选择和模型引用生命周期有独立实现。未证明真实玩家风格或多实例长期差异。
- C 系列示例为 20 张地图 210 个转移。计数模仿测试集回答 38/48，38 次与示范一致，10 次拒答。一步预测覆盖 38/48，位置误差为零，耗时固定，无法证明耗时收益。Q-learning 种子 17 训练 5500 局，相关变体上完成 9/18，机械完成 18/18。平均节省 −0.389 步，描述性区间 [−0.833, 0.167]。不晋升。实验内 clone 是查表对照，独立于 Worker 的计数模型。独立泛化尚未验收。
- A～E 固定格网对照中，教师、影子和含历史的模仿路线为 8 步，无历史版本超时。搜索给出两类 6 步方案。以相同的模拟侧向成本比较 8 个实例各 100 个上下文，固定画像组内熵 1、组间 JS 0，独立画像组内熵 0.929、组间 JS 0.035，均值均为 6 步。搜索结果与 Q 学习分开报告，未做人类盲评。
- D 系列提供训练作业、版本条件发布与回退接口、经验库备份恢复、桌面查询及训练管理。自动任务只产候选，验证结果不能触发接管。已覆盖数据库作业竞争、恢复后暂停、过期回执、重复命令与模拟发布回滚。尚缺宿主联机交接、四档长稳压测和正式发布恢复。
- E 系列为历史字段审计和通用离线比较。没有修改 WOWwow、部署或游戏实测。没有完成全部手册验收项。

### 画像与多目标选择

启动画像同时保存生成器版本、配置摘要、种子和实际归一化权重。PolicyScale.Fit 从合格训练候选拟合三个成本维度的上下界。冻结后用 Choose 剔除未达标候选，按预登记的主成本容差筛选，再对剩余项按画像加权，常量列不参与区分。缺少必要尺度时只返回合格的固定基准。沙盒对照使用预先声明的合成边界，和每次实验的实际画像一起写入 profile-pairs.json。

### 策略包与画像对照

run-experiment 在每次输出目录生成 strategies.json、strategies.json.sha256 和 profile-pairs.json。策略包保留入口、状态条件、单步动作、按观察分支的后继、结束与中止标记、依赖、覆盖、成本向量和步数上限。成本各维均按越小越好计算。只对相同任务、约束、依赖、覆盖和成本维度做支配比较。保留回退策略、独有覆盖和彼此有取舍的候选。摘要用于校验内容，不能代替授权。

StrategyCursor 每次只建议一个动作，需宿主提供当前目标、可用依赖和合法集合。上次未决、反馈请求不一致、目标或条件改变、超预算以及收到停止信号都会终止本次计划。计划本身没有执行权限。沙盒先写出并重新载入策略包，再按相同场景配对运行固定与独立画像。profile-pairs.json 保存每个画像实际权重以及逐场结果。相同地图的合成情境不能当作独立地图。

### 训练包接管试验

复验脚本在独立发布目录使用本次训练的模型包执行两次限额试验。以下命令可重跑。

~~~powershell
$root = (Get-ChildItem artifacts/verify-* -Directory | Where-Object {Test-Path "$($_.FullName)/acceptance.json"} | Sort-Object LastWriteTime -Descending | Select-Object -First 1).FullName
$report = Get-Content "$root/acceptance.json" -Raw -Encoding UTF8 | ConvertFrom-Json
dotnet "$root/host/AIEngine.Sandbox.dll" learned-trial --source "$root/lab" --bundle $report.learnedTrial.bundle --output "$root/trials" --baseline recovery
~~~

只在固定格网使用三次 L3 试验授权，不改变发布指针。teacher 使用原机械路线，recovery 使用同图上的另一套合法机械策略。每次重跑建立独立目录，包含本次清单、日志、经验库与宿主账本。模型接管只认实际提交和正式反馈。输出 savedSteps 为机械单独运行步数减混合运行步数。当前模型在第一组打平，在第二组多走两步。该地图用于功能检查，不能作为独立晋升证据。

### 独立人工盲评

使用独立封存分区。事先在项目清单登记 authorizedHumanSessions 和 review。后者示例如下。只列出明确获准评审的会话、数字或布尔状态字段和中性动作名称。

~~~json
{"review":{"sessions":["sample-a","sample-b"],"fields":["x","y"],"actions":{"R":"向右","U":"向上"}}}
~~~

~~~powershell
dotnet $w review-pack --project sandbox --data-root $dataRoot --dataset $dataset --output $deck
dotnet $w review-score --project sandbox --data-root $dataRoot --dataset $dataset --deck $deck --ratings $ratings
~~~

生成前排除训练和验证会话、混合操作者、截断或关联不完整的轨迹。缺少授权人工与 AI 任一组时返回 unverified。生成成功后 reviewer 目录包含打乱的 cases.json 和评分模板 ratings.json。匿名编号与来源映射只保存在原经验库。每位评审使用独立代号，合并其评分为一个 JSON 数组。按场景一致性、纠错、目标连贯性、适应性四项分别给 1 至 5 分，弃评填 abstain=true 且四项均为 null。每个案例至少两份有效评分才汇总为 reviewed，此门槛用于判断评审流程完整性。各组先按案例再按来源平均，报告评委两两绝对分差。摘要进入同清单相关日报。评分不参与训练、发布或自动认定拟人达标。

### 特征编码与旧包

模型内的 Encoder 固定字段顺序、类型、单位、缺失规则、项目切点、训练分区的四分位点与类别表。训练仅扫描动作前状态。字符串未见类别编码为 Other，未知值为 null，布尔 false、数值 0 和缺失分开。数值默认保留原值，清单声明 `"cuts":[2,5]` 后使用小于 2、从 2 到小于 5、从 5 起三个桶。切点必须有限、严格递增，单位由清单声明。运行时拒绝未登记字段、缺失必需项、掩码矛盾和场景不一致。v1 事件只记录候选 ID，当前推理对带参数的动作拒答，需将参数桶登记为独立且稳定的动作 ID。

启用新编码后自动冻结 ID 包含编码版本。手动训练请使用新数据集 ID。旧包仍可归档和离线读取，缺少对应编码器的旧包不能通过宿主加载检查，不覆盖原模型文件。

### 风险与整场结果

清单可以预登记 `"risk":{"feature":"danger","definition":"latched","windowMs":120}`。danger 必须是同一任务中发生后保持为真的布尔值。重复切换的瞬时状态不符合此定义。以实际提交为窗口起点，只有提交前已知为假、窗口内明确观察到变真的记录可标正例。负例需要窗口结束时或之后仍为假的观察。跨时钟、截断、锁存值回退及首次阳性过晚均不能推断相应标签。未配置的清单没有风险标签。

完整任务按 policy 和 trialArm 保存一次终局结果、成本、整场奖励及实际选择概率。未闭合、未知分配概率及未审核示范不生成整场标签。清单中的 authorizedHumanSessions 仅用于声明已获许可的人工示范会话。原始日志中的 human 字样不能自动授权示范。

~~~powershell
dotnet $w outcomes --data-root $dataRoot --project sandbox --dataset lab --digest $digest --partition test
~~~

命令读取冻结分区和已保存的模型摘要。risk 按前置状态、候选与实际动作统计观察风险。return 按策略和组统计失败与耗时。概率采用加一平滑，训练独立根数量不足时拒答。报告覆盖、Brier 和时长平均绝对误差。没有风险证据时对应分数为 null。实测关联不能代替配对收益证据。

### 自动训练等待与恢复

watch 首次扫描也会登记空目录，按项目、清单与算法保存等待作业。独立轨迹根不足三个会显示 WaitingForData。清单可选增加 `"trainingRequires":["energy"]`。列表中的字段须已声明，动作前后均已知才纳入训练。缺失值仍可回放，有效零值保留。因缺少这些字段而无法得到足够样本时显示 WaitingForCapability 和 missing。知识状态未就绪也会阻止训练。清单内容变化需新 ID 和对应事件。

增加合格轨迹后，发现、冻结和原作业转为 Ready 共用一次事务。两个监视进程同时发现相同水位也只会领取一个作业。已经评价过的相同输入不重复训练。--interval 0 可用于单次扫描后退出，下次使用相同数据根恢复。

## 登记导入、隔离与决策详情

~~~powershell
dotnet $w serve --data-root artifacts/lab --segment-id demo --manifest docs/implementation-v1/m1.json --segment docs/implementation-v1/golden.jsonl
~~~

每个 Worker 启动时可登记一个已封口的 JSONL。桌面端填入清单中的项目名，点“导入日志”核对文件 ID、大小与摘要再确认。管理请求不接受路径。摘要绑定清单原文和文件内容。导入按批提交，意外中断后靠游标和事件键续读，已落库的命令回执按原命令 ID 重取。连接超时时先核对项目，界面不会自动重发。缺口事件只统计显式 Gap，序号断档由回放判定。

“隔离记录”以记录 ID 为游标，每页 100 条。选中任务后点“查决策”，可前后翻阅或输入决策 ID。先看顶部机械、建议和选择，再核对 submission 和 feedback。只有关联验证通过的转移才有 sample。以下命令可单独查询。

~~~powershell
dotnet $w trace --data-root artifacts/lab --project sandbox --instance i1 --session s --episode ep1 --decision d1
dotnet $w quarantine --data-root artifacts/lab --project sandbox --before 0
~~~

## 项目日报

在桌面端选择项目日报，指定日期及项目时区（预选系统时区），生成后可原样导出。命令行默认 UTC，可显式指定项目时区。输出目录必须尚不存在。

~~~powershell
dotnet $w day --data-root artifacts/lab --project sandbox --date 2027-01-01 --zone "China Standard Time" --output artifacts/day-20270101
~~~

summary.json 和 summary.txt 来自同一次 SQLite 只读快照。watermark 是本项目当时最大的事件行号。事件计数按本地发生日，转移与动作耗时按任务结束日回放整场，跨日不截断。无有效耗时或无配对收益证据时对应指标为 null。清单摘要关联声明的策略版本，最近 50 份相关评估按清单匹配，报告编号以摘要呈现，不能据此断言当天部署了哪个模型。导出保留项目与策略名，不包含实例、会话、逐步动作或原始观测。迟到事件会改变重新生成的结果，归档以已导出的文件为准。

## WOWwow 历史字段审计

[独立适配器与离线回放说明](docs/wow-shadow.md) 介绍 compare-wow 的清单、输入及验收结果。

使用 dotnet $w audit-wow --input 文件路径 只读审计 combat-training-v2 压缩导出。数据不进入训练库。

| 来源 | 可用事实 | 限制 |
|---|---|---|
| CombatLearningStore.Training 的 BattleId、EndedAt | 战斗标识、结束时间 | 不能恢复正式快照、会话或动作的单调时钟 |
| Steps 的 SpellId、Candidates、Baseline、Suggested | 技能 ID 与集合，实际值和基线均在集合内才能比较 | RoguePlanner 和 CombatLearningSession 的历史决策可能混合旧学习逻辑，不能证明纯机械来源或建议采纳 |
| Clean、Contested、Feedback | 仅干净无争抢且 confirmed 的步骤参与差异统计 | SkillRotation.Rogue 的待确认、已发出与最终确认分开，pending 和 kill_pending 不补成功 |
| CombatLearningSession 的 Off、Collect、Shadow、Adaptive | 前三项含义分别为关闭、采集、影子，旧 Adaptive 存在可信度判断 | 不按枚举数值映射，旧 Adaptive 不授予新引擎执行权限 |
| CombatProgress、ModelBundle | 旧模型和历史统计归原宿主 | 新模型仅写入显式数据根目录，不覆盖个人档案 |

真实固定输入比较仍缺同一正式快照下的纯机械答案、提交回执和可关联反馈。离线双行夹具验证了一个建议分歧和零提交变化，不能外推到游戏。
