# 人物画像与每日决策

`DecisionPlanning` 是独立的 .NET 8 类库。每个角色持有自己的画像、每日计划、执行状态和历史，多个角色可以共用一个只读活动目录。它不引用 Wow、设备、UI 或实时采集库。现有 Worker、作息、账号和游戏业务不受影响。

## 先看离线结果

在仓库根目录运行以下 PowerShell 命令。仿真器只接受新目录或空目录，以免把不同实验的日志混在一起。

```powershell
$root = ".artifacts/decision"
dotnet build DecisionPlanning.Tests -c Release --artifacts-path $root -warnaserror
dotnet "$root/bin/DecisionPlanning.Tests/release/DecisionPlanning.Tests.dll"
dotnet build DecisionPlanning.Simulator -c Release --artifacts-path $root -warnaserror
$sim = "$root/bin/DecisionPlanning.Simulator/release/DecisionPlanning.Simulator.dll"
$run = "$root/$(Get-Date -Format yyyyMMdd-HHmmss)"
dotnet $sim $run
Invoke-Item "$run/index.html"
```

默认从 2026-12-23 开始模拟 100 人、20 个活动和 90 天。页面可以切换人物，查看全周期分布、最后一天的计划和执行记录。报告可直接本地打开。

| 文件 | 用途 |
| --- | --- |
| `scenario.json` | 完整输入，可以编辑画像、业务目录、初始条件和天数 |
| `days.jsonl` | 所有角色每天一行，包含预算、计划、每段实际时长、原因和结果 |
| `first-persona.jsonl` | 首个角色的详细事件，含候选分数、排除原因、下发和反馈 |
| `states/0001.json` 等 | 按输入顺序保存的最终状态，加载时校验人物 ID |
| `summary.json` | 群体和各人物选择次数、分布、熵及计划达成分钟数 |
| `index.html` | 离线报告，数据内嵌，相关 JSON 链接指向同目录 |

复现时用 `dotnet $sim "$run-replay" "$run/scenario.json"`。固定 .NET 版本、种子、输入和反馈顺序可复现选择。只调整候选注册顺序不会影响抽样。要查看其他人物的详细日志，可以把该人物放在配置的第一位再运行。

## 增加第 21 项业务

在复制出的 `scenario.json` 的 `Activities` 数组中追加一项，保留原画像。再次运行时把新文件作为第二个参数。示例使用全新兴趣维度 `gardening`。

```json
{
  "Id": "园艺",
  "Category": "production",
  "Module": "garden",
  "Interests": { "gardening": 1 },
  "MinMinutes": 5,
  "MaxMinutes": 18,
  "EnergyPerHour": 12,
  "CanPause": true,
  "DayEnd": "Resume",
  "Repeatable": true,
  "Enabled": true,
  "Priority": "Normal",
  "Requires": [],
  "Provides": ["flowers"]
}
```

- `Category`、`Module`、`Id` 分别表达分类、模块、活动方案。ID 全目录唯一，区分大小写，供存档、路由、画像覆盖和日志使用。上线后应保持 ID 含义稳定。模拟数据使用中文 ID，正式业务可用 `craft.alchemy` 等稳定标识。
- 目录、画像和 `Situation` 按实际保留的键进行序号比较（`StringComparer.Ordinal`）。例如只要求 `repair` 时，`REPAIR` 不会参与。宿主创建集合时也应区分大小写，已经合并的键无法恢复。中文和完整的表情字符均可用，空白 ID、截断的代理项、空需求元素和无效拦截理由会在调度前被拒绝。
- `Interests` 的值为 1～100 的相对权重。画像兴趣为 0～100，缺少的维度按 50 处理。画像的 `Overrides` 可按活动 ID 单独指定兴趣。兴趣 0 仍可能被选中，彻底禁用请用 `Enabled=false` 或 `Situation.Blocked`。
- `Requires` 全部满足才可选。`Provides` 声明能力，若命中 `Goals` 中尚未满足的目标会加权。决策库不会自行把能力变成事实，也不会自动执行一串依赖任务。模拟执行器只在完成时将产出合入当天的事实。下一天重置模拟环境。
- `Normal` 参与计划和抽选。`Maintenance`、`Safety` 只有出现在 `Required` 中才参与，安全优先于维护。必要业务允许超出普通预算，最高级别无法执行时阻止普通业务。未知的必要业务会阻塞并记录 ID，已识别的安全请求仍拥有优先权。
- 正式新增业务还需在宿主注册同 ID 的执行器，并把业务条件和结果映射到下方协议。当前只提供通用注册目录和模拟执行器，不包含游戏执行器、动态 DLL 加载或桌面配置入口。

## 画像与计划

`Persona.Generate(id, seed)` 为一个稳定的角色 ID 生成初始画像。年龄、性别、标签仅作描述。耐心影响时长、厌倦增长和恢复意愿，好奇心影响尝试新活动的权重，重复容忍度影响近七个自然日的重复偏好，计划执行力影响计划预算和计划内权重。每日时间范围用 `MinDailyMinutes`、`MaxDailyMinutes` 指定。由宿主选择本地日期和上线时段。

每日抽取预算、心情和初始精力，按权重无放回抽取计划，一般分配预算的 65%～90%。若第一项的最短时长超过预留后的额度且当天能做，允许占用预留时间。实际下发时重新检查条件、计算权重和时长。计划顺序不锁定，临时出现的活动可当天入选。实际执行累计分钟数影响精力、厌倦和剩余预算。负的 `EnergyPerHour` 表示恢复精力。近期记忆只记录过去七个自然日，累计分钟和完成次数长期保留。

## 暂停、跨天与恢复

每个活动通过 `DayEnd` 声明跨天处理方式。只有已经安全交还的工作才能走这些规则。运行中或等待确认的工作会锁住切日，直到收到确定结果。超过 24 小时仍可按累计分钟结算。

| DayEnd | 行为 |
| --- | --- |
| `Cancel` | 默认值。切日时结束未完成的意向，记录 `rollover.cancel`。移出目录的暂停活动同样处理。 |
| `Resume` | 保留原 WorkId 和累计分钟。条件暂时不满足时等待，恢复前重新判断条件。 |
| `Reevaluate` | 切日时根据新一天的条件、需求和时间预算判断。仍可执行就保留，否则取消。 |
| `Finish` | 仍有效时禁止切日。普通活动交还后优先收尾，必要业务可先执行。必要业务耗尽预算后仍允许原工作收尾。 |

已经安全暂停的 `Finish` 活动如果被禁用、从目录移除，或者属于必要业务且已从 `Required` 撤销，下一次调度或切日会结束原意向并记录原因。活动从可重复改成每天一次时，如果当天已经完成过，暂停的后续工作也会结束，已用时间照常保留。撤销需求不会启动失败冷却。仍有需求但暂时缺少条件或被 `Blocked` 拦截时继续保留。未交还控制权的任务，包括待确认任务，不会自动取消。

复用旧进度时只扣本日新增时间。恢复目标按最新的最短、最长时长和预算重新计算。若已经达到新上限，候选原因是 `resume_limit_reached`，不会重复下发或擅自认定成功。需要放弃时，宿主可调用 `engine.CancelPaused(engine.State.Day!.Paused[id], reason)`，必须提供当前暂停凭据。只有已安全暂停的任务可以这样处理。

报告中的跨天保留和取消按每次切日统计。最后一天的暂停任务保留在最终存档，单独计数。`days.jsonl` 的 `Carried`、`Cancelled` 和每段的 `WorkId` 可用于对账。保留意向后仍需重新参加调度。

## 宿主调用约定

每个角色使用一个串行调用方、一个独立存档和一个日志文件。以下示例可用于本地构造引擎，`activities` 为宿主提供的活动描述列表。

```csharp
var catalog = new ActivityCatalog(activities);
using var log = new DecisionLog(logPath);
var state = File.Exists(path) || File.Exists(path + ".bak")
    ? DecisionFiles.Load(path, personaId, log.Write)
    : new PlannerState(Persona.Generate(personaId, seed));
var engine = new DecisionEngine(catalog, state, log.Write, s => DecisionFiles.Save(path, s));
if (engine.State.Day?.Pending is null)
    engine.OpenDay(date, situation);
var decision = engine.Next(situation);
```

1. 每次提供当前角色的 `Situation`。后续接入游戏时，业务事实和反馈只能来自 Provider 发布的同会话正式快照。游戏侧仍负责发键前核验、会话校验和新发布结果确认。决策层不会做设备采集或发键。
2. 只有 `Start / Continue / Resume` 返回可执行的 `Ticket`。宿主按 `ActivityId` 路由。`WorkId` 标记一件工作，暂停恢复后不变，`DispatchId` 每次下发递增。执行器自行持久化业务内部进度。调度器只持有调度信息。
3. 调用 `engine.Report(ticket, outcome, elapsedMinutes, reason)`。分钟数是同一个 WorkId 从开始到现在的累计值，包括暂停前的进度。重复上报同一累计值不会重复计时。完成时至少为 1 分钟。目标时长是意向，允许实际执行超时。结果按实际分钟记账。
4. `Running` 表示业务持有控制权。`Confirming` 表示已提交待核实，只能继续确认或报告已确定的成功、失败。重启后读到 `Running` 时，引擎会设置 `RequiresReconciliation`，此时 `Next` 返回 `Wait / await_reconciliation`。宿主应使用 `State.Day.Pending.Ticket` 核实原工作，禁止用取消、暂停或超时解除等待。成功保存 `Confirming` 后转为 `await_confirmation`，只有保存确定的 `Completed` 或 `Failed` 才能结束等待并允许切日。
5. `Yielded` 表示已安全暂停，须支持暂停、有新增进度且未到目标时长。此时才能重新选择或切换。模拟器每 20 分钟提供一次可切换机会。安全和防御动作若要求即时响应，应在宿主执行层保持独立保护。
6. `Completed` 结束本次工作。不可重复的活动当天不再启动。普通活动 `Failed / Cancelled` 后当天抑制。安全与维护活动按 `RetryDelaySeconds` 冷却，默认 30 秒，可配置 1～86400 秒。绝对 UTC 截止时间随存档保留，重启、切日均不会提前解锁。冷却后需再次满足 `Required` 和业务条件才能启动新工作。可注入 `TimeProvider` 做确定性测试。`Idle / Blocked` 等待条件变化，`End` 表示普通预算已用尽。
7. 有持久化需求时传入 `checkpoint`。每次变更先写临时文件并替换存档，再返回新状态。写入失败抛异常且不下发新任务，反馈保存失败时只重试保存该反馈。恢复后对已有待办核实结果，不重放操作。存档损坏、版本不兼容或角色不符应停止并排查，不能静默新建。每个角色只允许一个写入方。
8. 同一凭据重复报告相同状态与累计分钟时不再存档。阶段、进度或最终结果变化时照常保存。仅原因变化时只更新日志。引擎日志写入异常保存在 `LastLogError`，不改变业务状态。加载日志回调失败不会掩盖原始加载异常。只传不含账号凭据的 ID 和原因。

### 开日和派发写盘失败

`HasPendingCheckpoint` 表示当前引擎还有待确认的写入或切日步骤。回调抛错可能发生在文件替换之后。请保留当前引擎，使用最新条件重试 `OpenDay` 或 `Next`。引擎会先完成原修订的保存，计划沿用首次开日的结果。切日撤回旧凭据时若写入中断，下一次 `Next` 会先处理目标日期。

只有从 `Next` 成功返回的凭据可以交给执行器。派发重试会重新检查优先级、需求、前置条件和拦截。仍符合条件时交付原凭据，不会因为其他任务刚结束冷却就重抽。若条件已变化导致不再可执行，先撤回未交付的凭据，保留之前的暂停工作、时间和冷却，再按新条件选择。撤回会占用一个调度序号，不会计入实际执行次数。进程重启后若磁盘仍为 `Running`，执行结果必须由宿主核实。

### 反馈写盘失败

在同一个引擎中，`Report` 保存失败后会保留反馈，`Next` 返回 `Wait / await_reconciliation`。宿主可用原凭据、原结果和原累计分钟再次调用 `Report`。已收到 `Completed / Failed / Cancelled / Yielded` 时，只允许原样重试。失败冷却按首次收到结果时计算。

若未保存的是 `Running` 或 `Confirming`，允许收到后续合法反馈，累计分钟不能倒退。引擎先记住新反馈，再按顺序重试存档。例如第 10 分钟的确认写入失败，第 12 分钟收到完成结果，即使此时仍无法写盘，也会保留完成结果。后续应用同一凭据重试第 12 分钟的完成反馈，迟到的失败反馈会被拒绝。

取消暂停任务的写入也按此顺序处理。取消 A 的回调报错后，可以用原凭据重试 `CancelPaused`。若执行中的 B 先返回结果，引擎会先保存 A 的取消和原冷却截止时间，再保存 B 的反馈。没有执行中的任务时，下一次调度或切日前会先完成待写的取消。待写期间不能另行取消其他任务。自动失效待写时，同一凭据的手动取消会被拒绝并记录 `cancellation_kind_mismatch`，宿主应继续重试原调度。多个有效的 `Finish` 阻止切日时，按工作序号从小到大报告。

已经尝试写盘的内容可能已落盘，重试时须原样保存。尚未尝试写入的同阶段进度会合并，每个角色最多保留 4 份待写状态。只有最后一份也保存成功才记录恢复。待写状态只在当前引擎内存中保留，进程重启后仍需根据业务凭据和实际结果核实。

## 日志排查

| 事件或字段 | 含义 |
| --- | --- |
| `checkpoint.loaded`、`checkpoint.rejected` | 文件恢复成功或被拒绝。错误日志标识缺失的关键字段或不一致的活动，不输出存档正文。 |
| `checkpoint.backup` | 主档加载失败且存在备份时，记录备份可读且角色匹配（`available`）、角色不符（`wrong_persona`）或不可用（`unusable`）。 |
| `checkpoint.failed` | 保存回调失败，记录本次尝试写入的凭据。引擎保留最近一次确认写入成功的状态。 |
| `day.open_pending`、`dispatch.pending` | 分别记录待写的开日日期、未交付或正在撤回的派发凭据。此时手动取消其他工作会收到 `schedule_write_pending`。 |
| `dispatch.withdrawn` | 未交付凭据已撤回。按凭据和原因检查优先级、拦截条件或日期变化。 |
| `result.reason_changed` | 重试时已完成、失败、取消或交还的反馈理由发生变化，只补记新原因，不再重复统计结果。 |
| `paused.cancel_pending`、`result.unsaved` | 分别记录待写的取消凭据和最新反馈。两者可能属于不同任务。`conflicting_result` 表示后续反馈与待写结果矛盾，`result_write_pending` 表示应先完成待写操作。 |
| `Revision`、`Sequence` | 分别表示当前已提交的状态修订号和调度序号。一次下发后的多次进度提交会共用同一调度序号。 |
| `recovery.required`、`recovery.recorded` | 记录核实原因（`restored_dispatch` 或 `result_write_failed`），以及后续确认阶段或确定结果已保存。 |
| `paused.invalidated`、`rollover.cancel` | 同日调度或跨日处理失效任务。通过原凭据和 `disabled`、`removed`、`not_required`、`repeat_limit_changed` 定位原因。 |
| `decision.Wait / Blocked / Idle / End` | 首次等待、阻塞、空闲或预算用尽时记录，原因或候选变化立即记录，相同状态持续轮询时每 60 秒最多再记一次。 |
| `decision.reject`、`decision.reject_summary` | 拒绝过期反馈或取消请求时，`Ticket` 记录请求实际携带的凭据，`Sequence` 仍是引擎当前调度序号。相同凭据和原因在 60 秒内合并，进度更新不会重置计数。每次无效调用仍会抛出异常。 |
| `decision.hold_summary` | 等待原因或候选变化时，按原原因和原候选汇总重复轮询。切日时按原日期汇总，包括预算耗尽后的重复轮询。 |
| `decision.recovered` | 同日调度或反馈推进，记录之前的等待原因。跨天仍需重新检查条件，单纯切日不会产生恢复事件。 |
| `SuppressedPolls`、`SkippedReports` | 上一段合并的重复轮询和重复反馈次数，分别在后续调度日志与反馈日志中汇总。为零时省略。 |

## 版本与复现

版本 5 兼容版本 1～4 的画像和在途任务。日期和抑制标记必填，版本 2 起必须提供冷却表。加载、引擎恢复和文件保存前校验任务计数与时间。发现矛盾时拒绝操作，不以空档覆盖原档。

`Recent` 的日期必须位于当前日之前的七个自然日内，严格递增，允许跳日。手工构造 `PlannerState` 时，存档字典应使用默认键比较器或 `StringComparer.Ordinal`，值比较器保持默认。存档和场景文件默认读取 UTF-8，也支持带 BOM 的 UTF-8、UTF-16 和 UTF-32。非法编码、同一对象内解码后重复的 JSON 键会被拒绝。可在仓库根目录运行 `node DecisionPlanning.Simulator/test-scenario-files.mjs` 检查场景文件入口。

版本 5 引入 `Revision`，每次提交新状态加一，包括开日、下发、进度、暂停、取消和结算。旧档以现有 `Sequence` 为初始修订号，首次成功保存后升级为版本 5。相同修订号、相同内容的重复保存不会轮换备份。修订号倒退、同号不同内容、派发序号或日期倒退都会被拒绝。每个角色仍须串行写入，不能用修订号代替多进程写入控制。

版本 4 起的 `Checksum` 是对存档内容按原字段顺序计算的 SHA-256 校验值。单条冷却记录丢失、日期被改成另一个合法日期或字段重排都会导致校验失败。它用于发现意外损坏，无法鉴别主动修改后重算校验值或在程序外直接替换整份文件。版本 1～3 没有这项校验。

替换主档前会检查已有文件和人物 ID，将上一份有效存档保留为同路径加 `.bak`。主档损坏或只剩备份时停止调度，保留现场。备份可能早于最后一次业务提交，需先核实业务结果和最新进度，禁止自动回退或重新派发。

每项活动的开始次数等于完成次数、未成功结束次数与未结束工作数之和。版本 3 起独立记录已结束工作累计分钟 `ClosedMinutes`，加上当前在途工作的累计分钟，必须等于当日已用分钟加跨天带入的分钟。版本 1、2 没有独立的已结束分钟数，迁移时只能根据已有计数和时间推算，无法追溯识别所有历史错误。

新版按人物 ID、种子、用途、日期和完整调度序号分别生成随机种子，避免相邻序号产生强关联。旧存档中的画像与当日计划继续有效，新生成的画像和未来抽样可能与旧版本不同。重放对比请使用相同程序版本。

## 统计口径

每次实际下发计一次，包含继续和恢复。计划达成按每项实际分钟与计划分钟取小后求和，再除以计划总分钟数。它衡量时间分配，不代表业务成功率。

群体熵对全体选择计数。个体平均熵按各人物下发次数加权。群体熵减去个体平均熵得到互信息。一步条件熵只统计同一天同一人物相邻的两次选择，不能直接解释为长期熵率。平均 JS 散度对有选择记录的不同人物两两等权计算。没有样本时相应统计量输出 0，解读时同时查看样本数。
