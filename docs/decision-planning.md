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
| `Finish` | 未结束时禁止切日。普通活动交还后优先收尾，必要业务可先执行。必要业务耗尽预算后仍允许原工作收尾。 |

复用旧进度时只扣本日新增时间。恢复目标按最新的最短、最长时长和预算重新计算。若已经达到新上限，候选原因是 `resume_limit_reached`，不会重复下发或擅自认定成功。需要放弃时，宿主可调用 `engine.CancelPaused(engine.State.Day!.Paused[id], reason)`，必须提供当前暂停凭据。只有已安全暂停的任务可以这样处理。

报告中的跨天保留和取消按每次切日统计。最后一天的暂停任务保留在最终存档，单独计数。`days.jsonl` 的 `Carried`、`Cancelled` 和每段的 `WorkId` 可用于对账。保留意向后仍需重新参加调度。

## 宿主调用约定

每个角色使用一个串行调用方、一个独立存档和一个日志文件。以下示例可用于本地构造引擎，`activities` 为宿主提供的活动描述列表。

```csharp
var catalog = new ActivityCatalog(activities);
var state = File.Exists(path)
    ? DecisionFiles.Load(path, personaId)
    : new PlannerState(Persona.Generate(personaId, seed));
using var log = new DecisionLog(logPath);
var engine = new DecisionEngine(catalog, state, log.Write, s => DecisionFiles.Save(path, s));
engine.OpenDay(date, situation);
var decision = engine.Next(situation);
```

1. 每次提供当前角色的 `Situation`。后续接入游戏时，业务事实和反馈只能来自 Provider 发布的同会话正式快照。游戏侧仍负责发键前核验、会话校验和新发布结果确认。决策层不会做设备采集或发键。
2. 只有 `Start / Continue / Resume` 返回可执行的 `Ticket`。宿主按 `ActivityId` 路由。`WorkId` 标记一件工作，暂停恢复后不变，`DispatchId` 每次下发递增。执行器自行持久化业务内部进度。调度器只持有调度信息。
3. 调用 `engine.Report(ticket, outcome, elapsedMinutes, reason)`。分钟数是同一个 WorkId 从开始到现在的累计值，包括暂停前的进度。重复上报同一累计值不会重复计时。完成时至少为 1 分钟。目标时长是意向，允许实际执行超时。结果按实际分钟记账。
4. `Running` 表示业务持有控制权。`Confirming` 表示已提交待核实，只能继续确认或报告已确定的成功、失败。不得将超时当作确定失败。此时 `Next` 只返回 `Wait`，重启也不重新下发。未确认之前禁止切日。
5. `Yielded` 表示已安全暂停，须支持暂停、有新增进度且未到目标时长。此时才能重新选择或切换。模拟器每 20 分钟提供一次可切换机会。安全和防御动作若要求即时响应，应在宿主执行层保持独立保护。
6. `Completed` 结束本次工作。不可重复的活动当天不再启动。普通活动 `Failed / Cancelled` 后当天抑制。安全与维护活动按 `RetryDelaySeconds` 冷却，默认 30 秒，可配置 1～86400 秒。绝对 UTC 截止时间随存档保留，重启、切日均不会提前解锁。冷却后需再次满足 `Required` 和业务条件才能启动新工作。可注入 `TimeProvider` 做确定性测试。`Idle / Blocked` 等待条件变化，`End` 表示普通预算已用尽。
7. 有持久化需求时传入 `checkpoint`。每次变更先写临时文件并替换存档，再返回新状态。写入失败抛异常且不下发新任务，反馈保存失败时只重试保存该反馈。恢复后对已有待办核实结果，不重放操作。存档损坏、版本不兼容或角色不符应停止并排查，不能静默新建。每个角色只允许一个写入方。
8. 日志写入异常保存在 `LastLogError`，不改变业务状态。连续等待同一回报时只记录一次等待事件。按需注入其他日志接收器。详细日志规模与候选数和决策次数有关，正式接入时由宿主控制采样和轮转。只传不含账号凭据的 ID 和原因。

## 版本与复现

版本 2 加载版本 1 的存档时沿用原有画像和在途任务。旧版明确抑制的失败或取消计为一次未成功结束。每项活动的开始次数须等于完成次数、未成功结束次数与当前未结束工作数之和。缺失的在途任务不能被推测成失败。加载、引擎恢复和保存前都会校验，发现矛盾即拒绝。升级后的存档请使用新版读取。

新版按人物 ID、种子、用途、日期和完整调度序号分别生成随机种子，避免相邻序号产生强关联。旧存档中的画像与当日计划继续有效，新生成的画像和未来抽样可能与旧版本不同。重放对比请使用相同程序版本。

## 统计口径

每次实际下发计一次，包含继续和恢复。计划达成按每项实际分钟与计划分钟取小后求和，再除以计划总分钟数。它衡量时间分配，不代表业务成功率。

群体熵对全体选择计数。个体平均熵按各人物下发次数加权。群体熵减去个体平均熵得到互信息。一步条件熵只统计同一天同一人物相邻的两次选择，不能直接解释为长期熵率。平均 JS 散度对有选择记录的不同人物两两等权计算。没有样本时相应统计量输出 0，解读时同时查看样本数。
