# AIEngine 开发实施与验收手册 V1.0

**派工基线 · 2027-01-01 · Windows x64 · .NET 8 · 自用**
依据 [需求 V1.2](AIEngine-产品需求与总体架构设计-V1.2.md) 与 [详细设计 V1.2](AIEngine-详细实现设计-V1.2.md)。本手册负责把需求变成可分派、可测试的工作。下文是开发要求。配套文件是参考实现与测试数据，尚未建立生产解决方案。

**第一张工单是 A01。首个可演示交付是 A01～A05。** 从一个空目录启动，导入同一份日志两次，回放出一次被确认的真实选择和一次未被采纳的影子建议。关闭 AI 后结果相同。这个演示过关前，先不安装训练框架。

| 读者 | 从这里开始 | 交付 |
|---|---|---|
| 开发负责人 | §1、§2、§12 | 明确里程碑、接口责任、依赖、验收证据 |
| 基础与数据开发 | §3～§5 | 可编译工程、字典、可回放经验库 |
| 宿主与运行时开发 | §6 | 候选、控制权、交接及故障隔离 |
| 训练与算法开发 | §7～§9 | 基准、模型、沙盒实验、可复现报告 |
| 桌面及运维开发 | §10 | 作业、可视化、备份恢复 |
| 验收与业务适配 | §11～§12 | 可执行测试、证据目录、接入结论 |

## 1. 范围、取舍和交付顺序

**交付边界**　第一次正式发布只要求沙盒演示自主学习与控制权切换。WOWwow 先做历史审计与隔离影子验证，未经授权不改变操作。原机械逻辑、旧学习逻辑、新 AI 的输出分别记录，三者只允许一个实际提交方。Roadhog 作为后续第二个业务项目。应用层不因模型不可用而失去运行能力。

**执行口径**　产品目标和权限上限遵循需求 V1.2。以下几处对详细设计里的简化夹具作工程化补充。开发时不要把两套接口并排引入同一个命名空间。

| V1.2 夹具 | 新开发采用 | 理由 |
|---|---|---|
| 5 行省略信封的日志 | [10 行完整事件](implementation-v1/golden.jsonl) 和 [清单](implementation-v1/m1.json) | 增加阶段边界、奖励、时钟和来源，不能猜终局 |
| 内存 Gate、短 ID | [Contracts.cs](implementation-v1/Contracts.cs) 作为起点。原始 ID 按字符串原样保留，外部 SDK 若需要 GUID，在适配层持久化双向映射 | 不把外部值截断或碰撞映射 |
| 单库建表 v2 | [经验库 v3](implementation-v1/001-experience.sql) 与 [宿主库 v1](implementation-v1/002-host.sql) | 训练和控制权独立恢复。两个文件分别对两个空库执行 |
| ready 布尔值 | 宿主验证并消费唯一凭据后才允许升一级 | 不能把 UI 开关当作晋升证据 |
| ML.NET、LightGBM 等候选 | 先交付无外部训练依赖的可解释基线，再做算法对照 | 先判断数据和控制权是否正确，不提前锁死算法 |

## 2. 工单与依赖

编号是提交与验收的追踪键。可一人兼任多个角色。每张工单交付代码、测试、失败样例和报告。表内路径均相对未来解决方案根目录，模块名省略 AIEngine. 前缀。按前置关系推进。

| 工单 / 负责人 | 前置 | 主要文件或类 | 可以交付的判据 |
|---|---|---|---|
| A01 基础 | 无 | AIEngine.sln、global.json、八个项目、Directory.Build.props | 冷还原及锁定还原均可构建，移除 Runtime 后 Sandbox 可启动 |
| A02 契约 | A01 | Core/Contracts.cs、SchemaCatalog.cs、ManifestValidator.cs | 标准样例全部通过，异常精确到事件和字段 |
| A03 数据 | A02 | Data/EventWriter.cs、SegmentReader.cs、Importer.cs、Migrations | 重读、断电、重复、半行和冲突矩阵通过 |
| A04 数据 | A03 | Data/Correlator.cs、ReplayService.cs、LineageStore.cs | 回放输出匹配 §5，截断任务不生成成功标签 |
| A05 宿主 | A02、A04 | Sandbox/GridHost.cs、Teacher.cs、ShadowAdvisor.cs | 恒定错误影子建议不改变机械执行序列 |
| B01 控制 | A05 | Sandbox/Host/Coordinator.cs、ControlStore.cs、ActionLedger.cs | 过期、迟到、抢占、掉电均不重复提交 |
| B02 运行时 | B01 | Runtime/ProfileFactory.cs、PolicySelector.cs、ModelHandle.cs | 画像与已学能力分离，模型切换作废旧请求 |
| C01 学习 | A04、A05 | Learning/DatasetBuilder.cs、FeatureEncoder.cs、SplitPlanner.cs | 冻结数据清单，零派生泄漏，缺失值有掩码 |
| C02 学习 | C01 | Learning/CloneTrainer.cs、TransitionTrainer.cs、Evaluator.cs | 模型导出重载后预测一致，支持拒答 |
| C03 实验 | B02、C02 | Sandbox/ExperimentRunner.cs、SearchPolicy.cs、LearningReport.cs | 五组实验可复现，能明确报告未超过机械基准 |
| D01 后台 | A03、C02 | Worker/JobRunner.cs、Registry.cs、BackupService.cs | 过期作业不能发布，回滚及恢复演练通过 |
| D02 桌面 | B02、D01 | Desktop/MainForm.cs、Views、WorkerClient.cs | 退出 UI 不退出宿主，状态来自真实回执 |
| E01 集成 | A04 | 业务适配目录下 FieldMap、HistoricalReader；先交字段审计报告 | 不支持的标签明确列出，不能补造缺失数据 |
| E02 集成 | B02、C03、D02、E01 | 宿主可选 ShadowAdapter、回放比较与架构测试 | 脱离引擎能运行，固定输入提交序列零差异，现场验证另报 |

**允许提前做的工作**　A04 完成后可以只读审计已有记录。旧数据缺关键字段时列出可训练任务和补采需求，不能为凑样本把旧记录划作有效。C03 没有证明收益时保留基准，可继续做隔离和故障测试，不自动提升接管等级。

## 3. A01 搭建工程

工作目录 `C:\D\Develop\MyCode\AIEngine`。保留 docs。所有 SDK 工程默认在独立子目录，测试输出进入独立临时目录。禁止从 docs 通配编译样例。先运行 `dotnet --list-sdks` 核实环境。本机基准 SDK 11.0.101，C# 12，目标 net8.0，桌面为 net8.0-windows。SDK 版本与目标运行时分开记录。

[projects.json](implementation-v1/projects.json) 是八个项目的完整直接依赖表。[check.py](implementation-v1/check.py) 的 make 函数给出每个 csproj 的生成规则。自检在临时目录生成，**不会**创建正式项目。正式工程用相同设置，删去临时的空入口并添加实际命令处理。

| 项目 | 项目引用 | 特殊设置 |
|---|---|---|
| Core | 无 | 只放稳定契约与无状态校验 |
| Data | Core | Microsoft.Data.Sqlite.Core 10.0.12、SQLitePCLRaw.bundle_e_sqlite3 2.1.12；进程启动时初始化一次 |
| Learning | Core、Data | 仅训练 Worker 进程加载训练依赖 |
| Runtime | Core | 只读推理，无数据库写权限 |
| Worker | Core、Data、Learning | Exe；承载命令行、作业队列 |
| Desktop | Core | WinExe、UseWindowsForms=true；管理协议 DTO 放 Core |
| Sandbox | Core、Data | Exe；可选 Runtime 通过插件加载，不静态引用 |
| Tests | Core、Data、Learning、Runtime、Sandbox | Microsoft.NET.Test.Sdk 17.12.0、xunit 2.9.3、xunit.runner.visualstudio 2.8.2，runner PrivateAssets=all |

公共构建属性写入根目录 Directory.Build.props。各项目按依赖表补充 ItemGroup、OutputType 和桌面覆盖值。NuGet 使用直接依赖精确版本和 packages.lock.json，首次还原审查后提交锁文件。升级包要重新跑离线、并发、归档重载和移除 DLL 测试。

```xml
<Project>
  <PropertyGroup>
    <TargetFramework>net8.0</TargetFramework>
    <LangVersion>12.0</LangVersion>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
    <RestorePackagesWithLockFile>true</RestorePackagesWithLockFile>
    <Deterministic>true</Deterministic>
  </PropertyGroup>
</Project>
```

在空工程目录执行一次 `dotnet new sln -n AIEngine --format sln`。将依赖表八个 csproj 加入解决方案。global.json 指定已验证 SDK 与 latestPatch。首次生成锁文件后，日常验收依次执行下列命令，任意命令非零即停止并保留标准错误。

```powershell
dotnet restore AIEngine.sln --locked-mode
dotnet build AIEngine.sln -c Release --no-restore
dotnet test AIEngine.Tests -c Release --no-build --logger "trx;LogFileName=engine.trx"
```

开发者可在测试夹具用本地缓存还原。正式还原保留依赖审计。Core 和 Runtime 的引用图不得含宿主、UI、硬件、训练框架。加载可选 Runtime 时共享 Core 类型身份，插件路径由宿主配置限定。插件缺失、入口异常或协议不兼容都返回 Disabled。物理移除测试要从单独发布目录启动实际宿主，不能仅注入空对象。

## 4. A02～A03 契约、日志与数据库

### 4.1 输入输出与兼容

以 [事件 JSON Schema](implementation-v1/event.schema.json) 为 v1 线格式，模块间 C# DTO 见 Contracts.cs。命名空间 AIEngine.Core，JSON 属性 camelCase。枚举使用显式白名单映射，拒绝数字枚举和未知字符串。离线 JSON Schema 做结构验证，运行时先用 Utf8JsonReader 检查深度、重复属性、单行长度，再解码与校验业务引用。样例 Schema 不能替代跨行检查。

| 契约 | 生产者 → 消费者 | 输入验证和持久化责任 |
|---|---|---|
| Project | 宿主 → Catalog | project、environment、schema、场景和清单引用必填。重复 id 拒绝 |
| Knowledge | Codex / 人工 → Catalog | kid、revision、kind、sourceRef、scope、status、dependencies；按来源追溯 |
| Observation | 宿主 → 投影器 | snapshot、state、valid；特征字典规定类型单位。实体或必需项缺失则不决策 |
| Action | 宿主 → 协调器 | 候选 ID 在请求内唯一，绑定参数和互斥组。参数变更重新签发请求 |
| Experience | 日志 → 导入器 | 信封与事件载荷通过两级校验，原始行摘要不得用重序列化结果替代 |
| Decision | 引擎建议 → 宿主裁决 | 建议和机械基准允许空，候选清单与实际采纳独立。记录选择概率或 null |
| Feedback | 执行确认 → 关联器 | actionId、decision、outcome、nextSnapshot、costMs，修正时带 supersedes |
| Objective | 用户 / 宿主 → 评价器 | 指标单位、方向、窗口、失败成本、预算、最小效应和独立组数；缺失禁止升权 |
| Policy | Worker → Runtime | 算法 ID、版本、特征顺序、动作映射、环境范围、依赖摘要、拒答规则 |
| Evaluation | 评价器 → 发布器 | 数据修订、候选、旧基线、主次指标、区间、硬约束和 verdict，过期结果无权发布 |

**版本细则**　v1 是本实施包内部首个完整线格式。旧设计稿载荷不能直接当成完整日志。严格校验中未知属性进入隔离，扩展发布新 Schema 并提供显式转换器。有损转换需存原 ID、原字节摘要、转换版本与缺失原因。运行期可选新字段先升级读端和 Schema 再开写端。

**业务类型**　m1 仅为固定夹具。实际采用带版本的 feature id、kind、unit、nullable、requiredFor、min、max、observedAt。枚举特征设 Other 与 Missing 两个保留值。连续动作第一版由宿主将可选参数离散为有限个合法候选，记录原值和单位。模型不得自行生成越界参数。没有合法动作时写观测及拒答诊断，不伪造一次等待或确认。动作参数、拒绝和取消细节在业务扩展契约中按版本补充，不能悄悄给 v1 添加任意属性。

### 4.2 日志写入和读取算法

1. EventWriter.TryAppend 在发布点冻结值，禁止传入可变指针或延迟求值回调。每个流一个序号生成器和有界队列。生产者只尝试入队，不等待磁盘。达到容量立刻返回 false，并将区间累计为 Gap。溢出后关探索，独立健康标记不能只依赖已满队列。
2. 首轮压测建议用 4096 条容量、单行不超过 256 KiB、总排队字节不超过 16 MiB、最多 128 行或 250 ms 刷新。均为测试起点。按最先触达者执行，超大记录隔离。写 .open，UTF-8 无 BOM，一行一条，以 LF 收尾。封口后改名，压缩只处理已封口文件。
3. SegmentReader.ReadBatch 只读取完整行。未封口半行下轮重试，已封口残行存隔离。file_generation 使用写入器生成的文件 ID，不能只用路径。文件短于已提交 offset 时冻结该代次并告警。存储字节偏移，不使用字符数。
4. Importer.ImportBatch 取得单写权，BEGIN IMMEDIATE，核对旧游标，逐行读 eid 与顺序键。同 eid 同原始摘要跳过，不同摘要或同序号异事件写 quarantine 并标记冲突范围。文件位置、错误码、摘要入库。提交事件、隔离记录和游标后再 ACK。提交前崩溃重读，提交后崩溃按游标与唯一键去重。
5. 每条连接打开时执行 foreign_keys=ON。经验库本地磁盘可启 WAL，宿主账本使用 FULL 同步策略。后台忙锁按有界退避重试，宿主提交区超时放弃新 AI 提交。不能在唯一写事务中调用模型、压缩文件或访问外部服务。

### 4.3 数据库所有权

| 库 | 表 | 读写与保留 |
|---|---|---|
| experience.db | manifests、profiles、events、cursors、quarantine | 清单和画像先登记；事件追加写。压缩归档前核对引用和摘要 |
| experience.db | datasets、splits、samples、lineage | 由构建器单事务封存；分组键落在 splits，样本通过外键复用，不得自行存第二份分组 |
| experience.db | knowledge、dependencies、revisions | 修订只增不改，失效传播按有向边并用 visited 防环 |
| experience.db | jobs、evaluations、releases | 作业租约、证据、稳定版本指针。发布操作必须绑定同一作用域 |
| host.db | control、consumed_permits、ledger、evidence | 宿主唯一写，训练器不可访问。按会话和动作核对，未决行不得随备份回退 |

新库在事务中执行相应 SQL，foreign_keys 在事务前设置，核对 user_version、foreign_key_check 和 integrity_check。发现未识别版本只读拒写。旧库迁移先备份、拷贝有效记录、比较行数和样例回放，原子切换路径。旧课程数据可迁移，活跃租约和未决操作不能重新激活。磁盘不足时先停训练，保留未决账本和必要诊断，不能静默淘汰仍被模型引用的证据。

## 5. A04～A05 首个端到端交付

### 5.1 唯一金样

从 [golden.jsonl](implementation-v1/golden.jsonl) 按项目、实例、会话、episode、流关联。以下为人工可核对的输出。

| 事件 | 应产生的事实 |
|---|---|
| ev1～ev2 | session=s、ep1、祖先 map001、场景 grid-v1 |
| ev3～ev4 | s1 的 x=0。机械 right，影子 wait，实际 right。概率 1 属于机械策略 |
| ev5～ev7 | d1 → a1 → s2，已确认，x=1。160−40=120 ms |
| ev8 | 同一动作的耗时指标再出现，只记一次。不能算成 240 ms |
| ev9～ev10 | 任务截断。局部转移可用，不生成终局成功或失败 |

重复导入后预期 10 条事件，1 个决策，1 次分歧，0 次 AI 采纳，1 条 right 转移，0 条 wait 转移，0 个完整终局。训练样本和可用于回放的记录按用途计数。关键反例为移除 ev6，先得到 0 条转移，补回后恰好 1 条。将 ev7 变化为 unknown 时只能保存未确认事实。

### 5.2 关联状态与回放

Correlator.Build(episodeKey, watermark) 以输入水位生成只读投影。按 ID 关联，不能挑时间最近的动作补洞。多个流分别保序。未命中依赖为 Pending，封口仍缺为 Incomplete。修正事件只能指向同作用域同动作的旧反馈；链循环、分叉或多个互斥终局转 Conflict。未选择动作无事实标签。新修订重建受影响分组，旧报告记 Stale，保留当时原始证据。

Teacher.Suggest 是纯函数。ShadowAdvisor 固定返回 wait，若不合法则拒答。ReplayService 分开输出「已记录事实」与「当前版本重算建议」，后者不能覆盖前者。对照比较有序的实际动作 ID、参数、提交次序和确认状态，不把墙钟绝对值或新生成的跟踪 ID 纳入差异。无引擎、正常影子、抛异常和超时四种模式分别演示。


## 6. B01～B02 运行时、权限与生命周期

### 6.1 一次决策的唯一调用链

```text
Host.Tick → CapturePublished → ListLegalCandidates → Freeze(Request)
    ├─ Teacher.Suggest(只读状态副本)
    └─ Advisor.DecideAsync(没有当前机械答案)
Coordinator.Select → Guard.Check → 重新核验正式状态与资源
    → TryClaim → 宿主执行一次 → Confirm → Feedback → EventWriter
```

- 每实例一个串行协调器，模型只读句柄可以共享。训练、推理、写日志、宿主提交使用不同执行队列。模型队列满时返回 Busy，不允许积压旧决策。单请求截止值属于宿主单调时钟。跨进程只传剩余预算，零预算直接拒绝。
- Guard.Check 只检查请求关联。调用前校验非空 ID、候选去重、目标与参数、有限数、绑定、画像和模型修订。提交前再次读取宿主最新正式状态，对目标、技能、用户停止、输入权限、资源、epoch、截止时刻逐项复查。结果不合格时只允许重新验证过的机械意图，否则暂停或重新观察。
- 影子模式不等待 AI；若建议晚到，写入独立诊断记录，不能回写真实选择。L4/L5 机械影子必须纯函数、限预算。无安全快照副本就只离线比较。旧请求完成后释放读者引用，不再抢占执行时隙。
- 操作分 instant、hold、wait、plan。并发资源按稳定 ID 排序一次性申请，不部分持有。相同资源按停止、紧急、强制、普通任务、截止时间、请求 ID 裁决。持续动作到明确终止才释放。一个计划只交出下一步，遇目标变化、预算耗尽或未决动作就重新规划。wait 记窗口，不伪造输入成功。

### 6.2 升降级与一次性凭据

级别沿用 V1.2 的 L0 关闭、L1 采集、L2 影子、L3 限定试验、L4 已验证场景主导、L5 授权范围独立决策。每场景单独记录。scope 为项目、实例、会话、场景、模型、画像与评价修订的无歧义序列化结果。

1. cap = min(用户、证据、环境、健康上限)。未知枚举立即回到 L0。若实际等级超限，立即降至 cap，epoch 加一。停止优先于任何晋升。
2. L0～L2 可按配置启动。L3 需要试验资格、预算、对照及停止条件；L4 需要实际对照通过；L5 需要独立决策与交接演练。没有已通过的证据不得因启动次数或日志数量自动晋升。
3. ControlStore.TryPromote 在同一 host.db 事务中检查可信来源、有效期、scope、from、to=from+1、期望修订及上限。插入唯一 permit 后条件更新 control。两条语句各影响 1 行才提交。同一个凭据即使换请求号也不可复用。

```sql
INSERT INTO consumed_permits(project,permit,scope,epoch)
 VALUES(:project,:permit,:scope,:epoch);
UPDATE control SET level=:target,epoch=epoch+1
 WHERE project=:project AND scope=:scope AND epoch=:epoch
 AND level=:source AND config_rev=:revision
 AND :target=:source+1 AND :target<=:cap;
```

4. 配置、模型、画像、会话变化均使旧请求失效。重连重建会话并保留本次启动画像，进程重启创建新画像。新版本按证据恢复级别，不能复制旧高级权限。

### 6.3 账本与崩溃点

ActionLedger.TryClaim 在单写事务内复查 control，以唯一请求键写 Submitting。提交事务后才调用宿主执行器。不能用数据库事务包住外部操作。每次状态转移带预期 revision，更新成功 revision 加一。重复回执按 receipt 去重，内容冲突隔离。

| 故障点 | 重启或切换后的处理 |
|---|---|
| 写账本前 | 什么也没提交。丢弃旧计划，从最新状态重新决定 |
| 写 Submitting 后、收到提交回执前 | 无法判断是否执行，置 Unknown，禁止自动重发 |
| Submitted 后断线 | 保留原动作和会话，只允许同会话可信证据核对 |
| 已收到确认但日志未写 | 从宿主 evidence 重建反馈，不能重复执行 |
| 恢复老模型或经验库 | 旧模型不能回退控制账本，未决行继续阻止冲突动作 |

关闭顺序为禁止新 AI 提交 → epoch 加一 → 取消未提交计划 → 按宿主规则终止可中断动作 → 对账 → 重建机械状态。超时只标记未知。不得承诺键鼠或其他外部动作在崩溃后严格恰好执行一次。

### 6.4 画像与模型热切换

ProfileFactory.Create 每次启动生成独立种子并存实际参数。试验环境的偏好向量为耗时、资源成本、风险三项非负数，归一化后和为 1，全零时拒绝。环境、画像和探索使用独立随机流；记录抽样结果，不能假定不同运行时的相同种子必然重放一致。

PolicySelector 先按硬约束、覆盖和质量底线筛选。将指标按训练期冻结的上下界缩放至 [0,1]，统一为越低越好，常量维度忽略。仅在主指标与最优方案差距不超过任务预登记容差的集合内按加权成本排序。平局按稳定 ID。只有一个合法方案就直接选，不为提高熵强行扰动。参数不能覆盖风险上限。质量边界或参数缺失时固定基准。

ModelHandle 在后台检查清单、版本、摘要和金样预测。安全边界原子换引用并递增 epoch，旧读者归零后释放。管理中心显示期望版本和实际版本。坏包不进入推理，全部不可用时恢复机械。角色档案与模型参数按修订隔离。

## 7. C01～C02 数据、特征与基线训练

### 7.1 样本定义

| 训练视图 | 输入 X | 标签 y | 拒绝条件 |
|---|---|---|---|
| clone-v1 | 决策前状态、候选属性、已发生的历史 | 纯机械或授权示范的合法选择 | 不知道操作者、动作不在候选内、未来信息泄漏 |
| step-v1 | 当前状态和实际确认的动作 | 同主体下一状态、持续时间 | 缺后继、未确认、跨时钟域、窗口越界、存在未解释干扰 |
| risk-v1 | 决策前状态与动作 | 预登记时间窗内确实观察到的风险事件 | 未完整观察负例窗口、定义变化、终止原因不清 |
| return-v1 | 完整任务及政策版本、分配机制 | 整场收益、资源成本、失败结果 | 截断或分配机制无法支持声明的对照 |

训练代码只读指定 dataset，不能在运行中重查「最新样本」。用 project + environmentRevision + rootId 对祖先任务分组。按任务开始时间、稳定 ID 排序，在组边界切分。沙盒首轮按独立地图组 60/20/20，业务按预先登记的时间或角色留出。划分不足三组直接 Insufficient。派生轨迹继承祖先分区，交集非空则停止整个评价。验证集用于选参，封存集只做正式报告；按封存成绩调参后必须准备新的封存集。

**特征编码**　Fit(train) 保存列顺序、类型、单位、缺失策略、类别表、训练分位点和编码版本。数值用训练集统计量，禁止全样本拟合。首版离散状态用项目定义切点，缺失占单独桶，并保留缺失位。布尔枚举分 false、true、missing；新类别落入 Other。必需字段未知时拒答。对象列表按稳定键排序，聚合前声明距离单位和观察范围。禁止把当前建议、提交后状态、奖励、终止标志、随机跟踪 ID 当输入。数值解析拒绝 NaN 与无穷大。

### 7.2 第一条可实现的模仿算法

先写 CloneTrainer.FitAsync 和只读 CountPolicy。它用于证明数据与预测通路是否正确，无须调参框架。

1. 构造 key = 场景、特征修订、离散状态、有序候选类型及参数桶。无碰撞序列化，不能按候选出现顺序学习位置。每条有效示范给真实选择的计数加一，保存独立任务数。
2. 对每个合法动作 a 计算 p(a|s) = (nₐ+1)/(Σn+K)，K 是当前合法动作数。按概率从高到低排序，同分按动作 ID。预测概率与实际试验选择概率保留在不同字段。
3. 独立组数不足、状态未见、关键字段无效或候选集合与训练不一致时返回 Uncovered，由宿主重新核验基准。只有一个候选由宿主直接裁决，另报强制选择比例。首次离线测试可用 minGroups=2，正式值来自任务配置。
4. 例：同一上下文两个合法动作，来自至少两个任务的计数 3 和 1，得到 4/6 与 2/6。将候选输入顺序反转，预测不变。清除必需特征后返回拒答。模型文件重载前后比较 ID、理由和概率，绝对误差小于 1e−9。
5. 报告总决策数、合格数、拒答率、合法率、条件一致率与包含回退后的整场收益。不要把回退机械的命中记为 AI 的独立命中。

### 7.3 一步环境预测与不确定性

TransitionTrainer 对每个 (状态桶、实际动作、环境版本) 累积样本数、均值、M2 和分类计数。新值 x 到达时先令 n 增一，δ=x−旧均值，新均值=旧均值+δ/n，M2 加 δ×(x−新均值)。n<2 时方差不可识别。预测位置用相对位移，耗时以 ms 计，二分类概率用加一平滑。记录覆盖、分组样本数及训练区间；未见组合不得输出虚假精度。

金样耗时 [100,120,140] 应得到均值 120、样本方差 400。真实验证中对照保持原位与训练均值，报告 MAE、二分类 Brier 分数及拒答率。按场景分别校准，多步推演一旦某一步误差超限，丢弃该步及以后结果。近似模拟不能授予实际业务权限。

### 7.4 第二算法接入条件

基线完成后才申请加入树模型适配。候选首选 ML.NET LightGBM，XGBoostSharp 为独立对照，在线 Bandit 留作后续。入库前在独立试验目录锁定包版本，核对原生依赖、许可证、CPU 线程、内存释放、并发读取和断网加载。对每个合法候选生成一条动作评分输入，按决策 ID 分组，不把未选动作当作真实失败。只有模仿标签可将「老师没选」作为未选类别。结果模型只能使用实际观测标签。结果不优则保留基线，不能为引入库而替换稳定模型。


## 8. C03 沙盒学习、策略库与多目标验收

### 8.1 第一组实验

使用 V1.2 的 5×3 四邻格网，起点 (0,1)，终点 (4,1)，障碍 (2,1)，左上原点。UDLR 各耗 1 步，W 等待也耗 1，非法移动立即失败，12 步尚未到达记超时。固定夹具失败或超时成本 13。教师路线 RLURRRRD 共 8 步。URRRRD 和 DRRRRU 各 6 步，只可写在测试断言，不得写入训练器或候选生成器。

| 组 | 开关与可见数据 | 预期 |
|---|---|---|
| A | 固定教师，无学习 | 成本 8，完成 1 次 |
| B | 教师执行，影子恒建议 W | 实际路线逐步等同 A，记录分歧 |
| C | 仅模仿，不探索 | 报告是否复现，不把复现等同创新 |
| D | 仅沙盒开启有界探索 | 输出首次成功轨迹、总尝试、最佳合法成本及新路线来源 |
| E | 冻结 D 的候选，再按固定与独立画像配对 | 输出两层多样性和质量变化。属性相同导致画像无影响也是有效结论 |

**关键陷阱**　教师回到起点后会采取不同动作。只看当前位置时同一状态存在两个答案。输入追加上一动作和当前步数桶，比较无历史与有历史两个版本。禁止把教师下一步、完整标准路线或封存图最短路写入特征。

**沙盒探索算法**　SearchPolicy 仅链接 Sandbox。使用模拟器提供的合法动作和逐步返回值。从起点队列开始，按稳定动作次序扩展，每个条目存当前位置、步数、父索引与到达成本。记录每个位置最低代价，允许等代价不同父边，丢弃更高代价重复环。预算到期返回未完成。到终点后沿父边恢复最多 N 条互异路径，按首次绕行方向去重。不得将这条单位代价搜索算法的结果宣称为训练提升。它仅提供沙盒候选和可达上界。真正的学习实验须另跑 D-learn，从训练地图的试验轨迹更新策略，封存测试禁搜索答案、禁继续训练。

**D-learn 首轮**　仅沙盒离散任务使用表格 Q 学习作为对照。状态用相对目标坐标、四方向可通行位及剩余步数，候选来自当前模拟器。Q 初值 0，每步回报 −1，进入失败终局回报改为使本局累计为 −13。规定达到步数上限属于任务失败；外部中断只截断，不伪造终局。训练图每个种子至多 500 局，α=0.2、γ=1、ε=0.15。以 ε 均匀探索，其余在并列最大值中均匀选择。记录行为概率 ε/K + (1−ε)×入选最大集合指示值/并列数。更新 Q←Q+α×(r+γ×max Q′−Q)，终局未来项为 0。封存图关闭探索、冻结 Q、未覆盖时回退并计数。参数是夹具起点，不用于真实环境。无改善须如实报告。

### 8.2 报表和判定

- 主指标以任务级配对差计算。成本越小越好时，差值=基准−候选。先按地图聚合，再按独立地图重抽样。固定种子重抽 2000 次，报告均值与 2.5%、97.5% 分位点。最小组数、改善值、容许损失、停止条件需在运行前冻结。单张金样地图只验证计分，不能推断泛化。
- 先检查违规、有效任务覆盖、失败率和预算，再看配对差区间下界是否高于预登记改善值。结果分 pass、fail、insufficient、stale。真实影子组不报告未执行动作的假想收益。
- 熵按共同的有效策略字典计算，归一化 H=−Σp log₂p/log₂K，零项贡献 0。两分布 JS=H₂((p+q)/2)−(H₂(p)+H₂(q))/2，H₂ 为未归一化比特熵。实例间报告全部有效实例对均值及覆盖率。K<2 或样本不足填 null。两组 50/50 对照期望组内 1、组间 0，全上对全下期望组内 0、组间 1。等待与动作改名不能创造新类别。
- 拟人评价单独建立授权示范与盲评集。屏蔽策略来源，记录场景一致性、纠错与目标连贯性、评价人分歧及弃评。无人类证据时状态为未验证，不允许拿熵或效率替代。
- 策略包保存 entry、step graph、exit、abort、最大步数和依赖。相同任务、覆盖及约束下若另一策略所有目标不差且至少一个更好，可淘汰被支配项；保留独有覆盖与回退策略。只有在证据充分且授权时才能提升执行权限。

## 9. D01 作业、研究、发布与恢复

### 9.1 作业与数据变更

使用详细设计 V1.2 第 12 节 SQL，表名及 owner、generation 与经验库 v3 一致。Ready → Running → Evaluating → Verified / Rejected。缺字段停在 WaitingForCapability，缺样本停在 WaitingForData，不靠空转轮询。所有状态条件更新先检查原状态，影响行数不是 1 就丢弃本次结果。模型比较不通过、任务执行失败与权限拒绝是三个不同事件。

| 触发器 | 合并与恢复 |
|---|---|
| 新样本、时间、误差上升、知识变更、用户任务 | 按项目、场景、主目标、数据水位、特征版本、算法配置、试验组去重。训练中只保留最高待处理水位 |
| 资源紧张 | 保存输入摘要、算法版本、轮次、随机状态，暂停。不能续训的库显式标为从头重训 |
| 瞬时 IO 失败 | 首轮夹具退避 1、2、4 秒，至多三次，再转 Paused 并报告。协议错、权限错不重试 |
| 租约过期 | 新 owner 接替并递增 generation。旧 owner 不能写检查点、发布或续租。时钟跳变时暂停接替 |
| 知识反例 | 由依赖图标记受影响模型，保留反证任务 ID，降低有效等级，等待复验 |

知识包工作流为读取许可范围 → 来源摘要与依赖图 → 候选知识 → 人工确认的目标/强制约束 → 证据验证 → 生效。删除、改名视为变更。每个假设存可证伪条件、支持组数、反例、最近验证版本和下一任务。自动研究只能创建任务和字段需求，不能自行扩大数据采集或权限。迁移到不同项目时默认只允许分享经审核的定义，未验证权重不启用。

### 9.2 发布事务

1. 生成不可变包目录 bundles/项目/模型修订。写入 manifest.json、features.json、actions.json、model、metrics.json、golden-predictions.json。记录文件长度与摘要、训练数据集、最低读端版本、适用场景、模型修订和父基线。先落临时目录，验证后同卷改名。摘要只检查内容一致性。
2. 读取绑定同一作用域、候选、数据和 expectedRevision 的 pass 报告。首次创建 releases，revision=0、current_bundle=mechanical。BEGIN IMMEDIATE 内复查证据未过期、作业租约未过期、基线未改变；分别更新作业和指针，各 1 行才提交。并发冲突立即回滚，候选重新评估。
3. 实例异步加载并做金样自测，成功后在安全边界换引用，反馈实际版本。加载失败继续旧兼容模型。回退也增加 revision，防止旧发布重新覆盖。过期结果不改变任何新实例状态。
4. 备份锁住发布写入，使用 SQLite 一致性备份及封口文件清单。恢复时从新目录核对完整性、外键、事件数、模型和回放摘要，停写切路径。失败保留原目录。恢复后废止旧租约与未完成计划，宿主未决记录始终单独核对。

## 10. D02 桌面与运维实现

本机用户范围的命名管道作为 UI 与 Worker 的管理通道。消息为 4 字节小端无符号长度加 UTF-8 JSON，首轮上限 1 MiB。只允许本机当前用户，未知方法或超长消息断开并记录。每请求带 requestId、protocol、method、project、scope、expectedRevision、args。写命令另带 commandId，成功与失败均返回 code、revision、payload、reason。重复 commandId 同内容回原结果，异内容拒绝。历史命令回执存 revisions 的独立命名域，跨库命令由目标宿主持久化。断线不重放非幂等操作。授予权限由宿主确认，Worker 不能越权。

| 页面 / 控件 | 数据、点击与刷新 | 异常及验收 |
|---|---|---|
| 项目 / 导入知识包 | ValidateManifest 预览影响范围，ApplyManifest 比较修订后提交 | 不明版本拒绝，源文件无写入 |
| 实例 / 立即停用 | GetHealth 每秒增量刷新，Disable 请求宿主撤权 | 显示交接中、待对账、已恢复。无回执显示未知，保留宿主本地停止入口 |
| 经验 / 导入、查看隔离 | ImportSegment 只接受注册文件 ID；ListQuarantine 分页 | 显示已读字节、重复、缺口、无效原因，不自动修复原日志 |
| 回放 / 查决策 | GetReplay 依决策键查快照、候选、基准、裁决、提交、确认与证据 | 缺项明确展示，重算入口只读 |
| 训练 / 开始、暂停、恢复 | SubmitJob、PauseJob、ResumeJob；每 2 秒刷新水位、进度、预算、检查点 | 不满足数据门槛显示原因，重复点击不会创建两个活跃作业 |
| 评价 / 比较、回滚 | CompareReports 显示区间与未验证项，Rollback 带期望版本和原因 | 旧页面操作返回 Conflict，重读版本，不静默重试 |
| 每日报告 / 导出 | 使用项目时区和固定水位生成 summary.json 与摘要，列出有效样本、质量、模型版本、收益、退化、成本和未解决项 | 无数据填 null，引用报告与输入清单，默认脱敏 |

UI 刷新不得叠加同一查询，关闭窗体取消订阅，后台训练继续。Worker 卡死或断线时界面不能宣布宿主已降级。运行优先模式只允许有限后台任务，资源阈值经四档压测后配置。首次压测在固定机器记录 CPU、内存、日志吞吐与推理 P50/P95/P99，热身和实测分开。正式验收填写目标并发、时限、最大内存与运行时长，缺项不可宣称性能达标。


## 11. E01～E02 宿主接入交接单

先读目标仓库 AGENTS.md 和 docs/game-data/README.md，再核对运行版本、日志版本、正式快照、控制权归属。字段审计表至少包含「来源文件/事件、原字段、协议字段、单位、有效性、时间域、允许用途、无法证实项」。不能把旧档案里的模型样本数当成本次决策已被采纳。

| WOWwow 核对入口 | 要交付的证明 |
|---|---|
| Wow/Application/Skills/CombatLearningSession.cs | 标出 Off、Collect、Shadow、Adaptive 与新协议等级的差异。禁止按枚举数值直接转换 |
| Wow/Core/Skills/RoguePlanner.cs | 纯机械答案与受学习影响的答案能否分离。不能分离就标为历史混合，不当机械教师 |
| Wow/Application/Skills/SkillRotation.Rogue.cs | 证明已提交、已确认、未确定分别来自何处。无法确认的动作不作成功标签 |
| Wow/Core/Hunting/CombatProgress.cs、ModelBundle.cs | 新旧模型存储、版本、个人档案、回退清单完全分离，不覆盖已学成果 |

业务侧只用 Provider 已发布的正式会话快照。禁止原始采集进入业务回调、状态进度、决策、反馈和发键判断。保留原宿主核验、用户配置、紧急操作优先级和未决交易处理。不得为试验额外读取无关数据或改变游戏输入。界面坐标沿用 1280×720。实验构建隔离，新增实测证据写回对应功能笔记。提交、推送、部署和游戏验证逐项报告。

E02 的交付只包括影子适配器与相同输入的离线差异报告。没有对应业务授权和验收前，适配器不得输出可执行指令。现场样本不足时写明缺口，不承诺真实收益。第二项目只复用协议与已验证类型，严禁核心项目反向引用宿主。

## 12. 程序员验收、复现与跨会话交接

### 12.1 工单验收索引

测试编号及输入见 [详细实现设计 §10](AIEngine-详细实现设计-V1.2.md)。本表给出首位责任人。涉及多个阶段的用例要在业务接入后复测。

| 工单 | 主责测试 | 必交产物 |
|---|---|---|
| A01 | T01 | 冷构建、无插件启动输出与锁文件 |
| A02 | T10 | 两套清单、字段校验错误报告和依赖图 |
| A03 | T03 | 断电重放、冲突隔离、游标对照 |
| A04 | T18、T31、T32 | 金样回放、修正链、收益去重结果 |
| A05 | T02 | 四种模式下的提交序列差异报告 |
| B01 | T07、T19、T20、T21、T28、T29、T30 | 状态转换轨迹、并发抢占、未决动作账本 |
| B02 | T04、T14、T25 | 重连、画像重抽、跨实例隔离和共享测试 |
| C01 | T16、T35 | 数据水位、特征字典、分组交集证明 |
| C02 | T15、T22 | 离线误差、拒答、冲突知识降级和重载一致性 |
| C03 | T05、T06、T09、T13、T17、T36、T37 | A～E 组数据、随机种子、区间、未验证项 |
| D01 | T08、T23、T26、T27、T33、T34、T38 | 租约竞争、发布故障、恢复校验报告 |
| D02 | T12 | 页面矩阵、断线、重复命令、四档资源曲线 |
| E01 | T24 | 字段审计、知识增量影响表 |
| E02 | T11 | 正式快照与无输入架构测试，另复测 T01、T02、T07、T10、T12、T21 |

**新建的生产命令契约**　以下入口由相应工单实现，当前文档工具没有这些产品命令。Worker 的 import、replay 分别由 A03、A04 交付，train 与 evaluate 由 C02 和 D01 衔接，Sandbox 的 run-experiment 由 C03 交付。参数在下表固定。

| 命令 | 必需参数 | 成功输出 |
|---|---|---|
| import | --project、--manifest、--input、--data-root | read、inserted、duplicate、quarantined、watermark |
| replay | --project、--session、--episode、--data-root | decisions、matches、submitted、confirmed、transitions、terminalLabels |
| train | --task、--dataset、--seed、--data-root | jobId、artifactId、inputDigest、version |
| evaluate | --candidate、--baseline、--dataset、--objective、--data-root | reportId、verdict、coverage、reason |
| run-experiment | --suite、--seed、--output | runId、groupReports、violations、verdict |

命令返回单个 JSON 到标准输出，诊断走标准错误。退出码 0 表示请求执行成功，评价结论另查 verdict；2 参数或协议错误，3 输入不完整且无法处理，4 版本冲突，5 运行错误，6 取消。导入中有隔离记录但其他行有效时仍回统计，依赖完整轨迹的任务必须检查缺口。不提供跳过授权的命令。

### 12.2 现在就能执行的文档检查

在 docs 目录运行。默认只需 Python 3.10+ 标准库。完整验证需要 jsonschema 4.25.1、本地 .NET SDK、.NET 8 运行时与目标引用包及 NuGet 缓存。脚本不自动安装包，缺依赖时明确报错。仅可信文档可运行代码块验证。

```powershell
python -X utf8 implementation-v1/check.py
python -X utf8 implementation-v1/check.py --schema --dotnet
python -X utf8 verify_v12.py --dotnet
```

[check.py](implementation-v1/check.py) 在临时目录执行建表、校验事件和重读、外键及未决账本检查；可选生成八个临时项目并运行请求绑定与原生 SQLite 冒烟测试。空入口只用于构建验证，不能计作正式工单完成。verify_v12.py 验证早期规则和 SQL 夹具。契约变更时两个版本分别保留，不覆盖历史证据。

### 12.3 每次交付的记录模板

放在未来工程 artifacts/工单号/运行号 下。只提交脱敏摘要、可重复夹具和测试代码，运行日志与模型不随源码提交。测试通过和业务目标达成要分开标记。未执行项必须注明原因。

```text
工单 / 代码修订 / 协议版本 / 机器与运行时
改动文件与不改动范围
输入清单摘要 / 种子 / 数据水位 / 旧基线
执行命令 / 退出码 / 测试编号 / 预期 / 实际 / 差异
失败注入与回滚结果 / 证据路径
性能预算与实测 / 业务指标 / 限制与剩余风险
结论（通过、未达到、证据不足、已失效）
提交、推送、部署、真实环境验证分别记录
下一张工单及未满足的前置条件
```

**下一位开发者从 A01 开始。** 先复跑文档自检，再提交工程、版本锁定和引用边界测试。当前文档没有授予修改已有业务、部署、实机执行或模型自动升权的权限。
