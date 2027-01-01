# AIEngine 详细实现设计 V1.1

**工程评审稿 · 2027-01-01**　配套 [产品需求与总体架构设计 V1.1](AIEngine-产品需求与总体架构设计-V1.1.md)。本稿定义模块职责、契约样例、数据约束、状态转换和测试输入。代码块是设计样例，尚未创建 SDK 或接入业务。数值示例只用于离线夹具。

## 1. 从哪里开始写

最短开发路径为 Core 契约 → Data 事件读写 → Sandbox 机械回放 → Runtime 恒定影子建议 → 故障与交接 → 首个学习模型。第一批提交无需 ML 库，先证明加入引擎没有改变机械结果。

| 目录 / 建议类 | 输入 → 输出 | 不变量 |
|---|---|---|
| Core/Contracts、SchemaCatalog | 项目清单 → 版本化类型和字典 | 不引用数据库、UI、宿主或算法库 |
| Data/EventWriter、Importer | 已冻结事件 → JSONL → SQLite | 日志线程不持有业务对象，导入不回调操作 |
| Sandbox/GridHost、Teacher | 地图与种子 → 观测、候选、结果 | 规划器看不到封存地图答案 |
| Runtime/Advisor、ProfileFactory | 观测和画像 → 建议或拒答 | 可选依赖。只读模型与实例可变状态分离 |
| 宿主/DecisionCoordinator、ActionLedger | 请求、基准、建议、最新快照 → 唯一提交记录 | 仅宿主持有执行器，任何建议都可被拒绝 |
| Learning/DatasetBuilder、Evaluator | 已封存数据清单 → 候选包、证据 | 不直接激活模型 |
| Worker/JobRunner、Registry | 作业 → 检查点、报告、稳定版本指针 | 单项目同类写操作串行 |
| Desktop/ProjectView、ReplayView | 管理命令和只读视图 → 操作记录 | UI 退出不终止宿主，禁止 UI 直接写模型指针 |

依赖方向为 Data、Runtime 依赖 Core，Learning 使用 Core 和数据读取接口，Worker 组织 Data 与 Learning，Desktop 只经管理接口访问 Worker。宿主必需路径只用自有接口或稳定小契约。可选适配器隔离加载，注册失败使用空实现。首版先支持运行中停用和重新绑定，二进制替换放在重启后。

## 2. 配置、实例与知识包

逻辑目录按 projectId 隔离。源码内存放 AI/Project.json、Schemas、Knowledge、Objectives、TrainingTasks。运行目录存放 events、experience.db、bundles、checkpoints、reports、backups。目录名从受控映射生成，拒绝外部路径穿越。密钥、个人凭据、硬件连接信息均不进入知识包。

```json
{
  "projectId":"sandbox","schema":1,"environment":"grid-v1",
  "scenarios":["route"],"maxLevel":2,"profileGenerator":"g1",
  "features":[{"id":"x","type":"int","unit":"cell","required":true}],
  "actions":[{"id":"right","mutex":["motion"],"kind":"instant"},{"id":"wait","mutex":[],"kind":"wait"}],
  "objective":{"id":"reach-v1","primary":"completedPerMinute","direction":"max","stopOnViolation":true}
}
```

样例是 L2 的最小夹具，完整任务还需登记动作参数、允许范围、超时、结束规则和评价清单。配置层级为引擎默认 → 项目 → 场景 → 实例。硬限制只能收紧。未知必填项、单位变化、依赖缺失或主版本变化时禁用相关能力，返回字段路径和原因。

### 2.1 初始化与隔离

- 身份键依次为 ProjectId、匿名 RoleId、InstanceId、SessionId、EpisodeId。一次启动对应一个实例，重连可换会话。ProfileId 不充当角色键。
- ProfileFactory 记录生成器版本、独立种子、实际参数和配置摘要。测试固定种子，生产实例独立生成。画像、模拟环境、探索抽样使用不同随机流，回放保留实际抽样结果。参数先检查范围、相关性和冲突，不影响硬限制。
- 推荐顺序为检查许可 → 过滤不安全或超出覆盖的候选 → 找到质量容差内的方案 → 画像参与排序。探索预算由宿主控制。只有一个合格动作时没有随机选择。
- 角色档案写入使用预期修订号。并发修改失败后重读合并已确认事件，不能用另一实例的整份快照覆盖。重启时单独恢复未决账本并对账。

### 2.2 Codex 工作流

**项目接入**　输入为允许读取的源码根、业务索引、测试和字段字典。先列出知识条目及出处，再建立「文件摘要 → 知识 ID → 特征/动作 → 策略 → 模型」依赖表。输出候选包、缺失字段清单和差异报告。校验来源、引用、单位、可见权限后发布。文件删除也算变化。不能确定影响范围时标记相关域待复验。

**学习复盘**　输入为脱敏失败链、对照指标和知识冲突。输出可复验假设、所需字段、预期反例、验证范围和停止条件。用户原文与结构化解释分存。任务不能新增动作权限。以后可以封装成两项开发 Skill，当前仅为操作流程。

知识条目包含 id、kind、sourceRef、revision、scope、evidenceIds、counterexamples、lastVerified、status。状态沿 Proposed → Testing → Verified 演进，发现反例进入 Disputed，版本失效进入 Stale，经复验可恢复。已归档记录不参与推理。强制规则与注册能力使用独立配置通道，训练器无权覆盖。

## 3. C# 核心接口与权限算法

以下代码可独立编译为控制权夹具。Observation 的 Data 是冻结后的业务投影，执行对象留在宿主。候选 ID 在一次请求内唯一，绑定参数与目标；AI 只返回候选 ID。跨进程传递剩余预算，不能直接比较两个进程的单调时钟原值。

```csharp
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

public enum Level { Off, Collect, Shadow, Trial, Lead, Control }
public sealed record Observation(Guid Session, long Snapshot, long Tick, string Data);
public sealed record Request(Guid Id, long Epoch, Observation State,
    IReadOnlyList<string> Candidates, string Profile, string Policy, long Deadline);
public sealed record Advice(Guid RequestId, long Epoch, Guid Session, long Snapshot,
    string? Candidate, string Reason);
public interface IAdvisor {
    ValueTask<Advice> DecideAsync(Request request, CancellationToken cancel);
}
public static class Gate {
    public static Level Next(Level current, Level user, Level evidence,
        Level environment, Level health, bool ready) {
        var cap = Math.Min(Math.Min((int)user, (int)evidence),
                           Math.Min((int)environment, (int)health));
        return (Level)Math.Min(cap, (int)current + (ready ? 1 : 0));
    }
    public static bool Match(Request r, Advice a, long now, long liveEpoch) =>
        r.Id == a.RequestId && r.Epoch == liveEpoch && a.Epoch == liveEpoch &&
        r.State.Session == a.Session && r.State.Snapshot == a.Snapshot &&
        now < r.Deadline && a.Candidate is string id &&
        System.Linq.Enumerable.Contains(r.Candidates, id);
}
```

Gate.Match 只验证返回值与原始请求的绑定。它不能证明当前业务环境仍合法。宿主还要在提交边界验证最新正式状态、权限、资源和账本。枚举反序列化先拒绝范围外值。ready 是针对目标等级的一次性证据，不是常驻布尔配置。初始 L0～L2 可按配置直接启动。升至 L3 以上必须另有试验资格或独立收益证据。

| 转换 | 守卫与副作用 |
|---|---|
| L2 → L3 | 有候选覆盖说明、试验预算、停止条件、基准与显式权限。首次试验不得伪造历史收益 |
| L3 → L4 | 指定场景完成独立对照，收益和风险均过门槛，保留未覆盖场景的机械后备 |
| L4 → L5 | 经验证可不依赖机械答案，退出、故障恢复演练通过 |
| 任意降级 | 立即按上限收缩，增加 epoch，撤销旧意图，保留未决动作。严重故障直接 L0 |
| 故障恢复 | 新模型或新环境重新取得对应证据。过期令牌不能在每个时钟周期反复晋升 |

### 3.1 单次决策事务

1. 用户停止和紧急控制先行。宿主读取正式快照，生成候选、请求 ID、epoch 和截止时间。候选不含隐藏的机械答案。
2. 有界队列投递请求。超时立即继续宿主路径并发出取消信号，禁止同步等待不响应取消的推理。限制未完成请求数，连续超时暂时禁用该适配器。
3. L0～L2 不采纳 AI。L3 检查抽样与预算。L4/L5 允许拒答。记录原始建议、最终选择、降级原因、实际行为概率。机械影子只能用纯函数或隔离副本。
4. 在宿主串行提交区重新核对 epoch、有效期、目标、会话、能力、资源和决策去重键。最新状态变化时重新判断基准，不盲用旧动作。
5. 先登记唯一提交意图，再调用原执行器。崩溃发生在登记与确认之间时状态为 Unknown。外部输入和数据库不能原子提交，禁止声称恰好执行一次。通过对账避免自动重发。
6. 退出时冻结新增提交 → 递增 epoch → 安全取消可中断动作 → 对账 → 重建上下文 → 恢复控制。新会话无法核对旧动作时保留未知记录，不跨会话推定成功。

### 3.2 动作与计划

动作状态为 Proposed → Accepted → Submitting → Submitted → Confirmed / Failed / Unknown。提交前允许 Rejected 或 Cancelled。提交后取消只代表已请求中断，仍须确认结果。晚到确认以新事件修正 Unknown，保留原始审计轨迹，失效旧样本与后续指标。

动作声明 kind、resourceKeys、interruptible、timeout、confirmation 和 compensationPolicy。资源按固定顺序一次申请，不满足即拒绝，不持有部分锁等待。持续动作占用资源至确认结束或宿主确认安全释放；未知状态隔离冲突动作。紧急分支可以接管受控资源，不能等待训练器。互斥组内按安全优先级、业务阶段、截止时间和稳定 ID 排序。等待动作只登记时间窗。

技能定义包含 entry、steps、maxSteps、maxDuration、exit、abort、version。每一步重新观测，超过任一预算或目标失效则停止计划。多个模块不得各自持有执行器。

## 4. 日志和数据库

以需求文档 5.1 的四行 JSONL 作为初始夹具。完整事件由公共信封与 payload 组成。UTF-8 单行一事件，文件结尾半行等下次追加。事件唯一键是项目和事件 ID，顺序键为项目、实例、会话、生产流和序号。UTC 用于追踪，单调时间用于同一时钟域耗时，跨流靠引用 ID 关联。

| 事件 | 关键载荷 | 边界 |
|---|---|---|
| SessionStart、EpisodeStart | 环境、画像、版本、目标、时钟频率 | 切换不得沿用旧目标 |
| Observation | snapshot、对象、值、有效位、单位、观测年龄 | 未知保留，不填零 |
| Decision | decision、候选参数、机械与 AI 建议、采纳来源、概率、拒绝原因、截止时间 | 未计算的影子结果留空 |
| ActionSubmitted、Feedback | actionId、decision、状态、实际值、确认依据、后继观测 | 仅提交不等于成功 |
| Reward、EpisodeEnd | 作用窗口、归因引用、原始指标、终止类型、是否截断 | 未结束任务不能当完整失败 |
| Gap、SessionEnd | 丢失范围、原因、未决引用 | 缺段任务不能参与完整轨迹训练 |

### 4.1 SQLite 首批迁移样例

以下 DDL 是经验库的最小骨架。宿主的未决动作账本独立于可选经验库，二者通过 actionId 关联。

```sql
PRAGMA foreign_keys=ON;
CREATE TABLE events(
 project TEXT NOT NULL, eid TEXT NOT NULL, instance TEXT NOT NULL,
 session TEXT NOT NULL, stream TEXT NOT NULL, seq INTEGER NOT NULL CHECK(seq>=0),
 episode TEXT, kind TEXT NOT NULL, payload TEXT NOT NULL, digest TEXT NOT NULL,
 PRIMARY KEY(project,eid), UNIQUE(project,instance,session,stream,seq));
CREATE INDEX idx_episode ON events(project,instance,session,episode,stream,seq);
CREATE TABLE cursors(
 project TEXT NOT NULL, file_generation TEXT NOT NULL, offset_bytes INTEGER NOT NULL CHECK(offset_bytes>=0),
 PRIMARY KEY(project,file_generation));
CREATE TABLE quarantine(
 id INTEGER PRIMARY KEY, project TEXT NOT NULL, source_ref TEXT NOT NULL,
 reason TEXT NOT NULL, observed_digest TEXT NOT NULL);
CREATE TABLE revisions(
 project TEXT NOT NULL, scope TEXT NOT NULL, revision INTEGER NOT NULL,
 manifest TEXT NOT NULL, PRIMARY KEY(project,scope,revision));
CREATE TABLE jobs(
 id TEXT PRIMARY KEY NOT NULL, project TEXT NOT NULL, dedup TEXT NOT NULL,
 status TEXT NOT NULL, attempt INTEGER NOT NULL DEFAULT 0,
 lease_until INTEGER, checkpoint TEXT, config TEXT NOT NULL);
CREATE UNIQUE INDEX one_live_job ON jobs(project,dedup)
 WHERE status IN ('Ready','Running','Retry','Paused','Evaluating');
PRAGMA user_version=1;
```

读取完整行 → 检查 schema 和来源 → 同一事务写事件、隔离记录与已消费字节偏移 → 提交。相同 ID 同摘要为重复，相同 ID 不同摘要或顺序冲突进入隔离，不能用覆盖写隐藏冲突。轮转后按新文件代次读取，压缩只作用于已封口文件。断电后从已提交游标继续。数据缺口单列计数，无法写入时由独立健康状态关闭探索。

后续迁移增加知识依赖、策略清单、评估、画像与关联表。每次升级先用一致性备份导出数据库和版本清单，在临时副本迁移并核对行数、完整性、模型摘要、匿名角色映射与回放结果。通过后暂停写入并切换，失败保留旧目录。不得仅复制正在写入的数据库主文件。

## 5. 样本构建、认知与失败复盘

**从事件到样本**　按引用拼接决策、实际动作、结果、后继观测与任务结束。每个样本保存源事件列表、关联规则版本、标签生成版本和截断原因。训练时按决策时刻截断可见历史，禁止把未来值、机械答案或执行后字段泄漏到状态输入。

| 任务 | 可用标签与条件 | 禁止用途 |
|---|---|---|
| 模仿 | 机械或授权示范的可解释选择。规则建议与已确认执行分开建集 | 把未确认建议标成成功经验 |
| 结果预测 | 有实际确认和对应结果窗口的样本。真实失败保留 | 将未执行候选绑定真实结果 |
| 环境模型 | 时钟与实体一致的状态转移，包含自然变化和无动作区间 | 将缺段、外部干扰当作单一动作效果 |
| 策略对照 | 知道分配过程、候选覆盖、真实成本和终局的试验记录 | 用零支持、未知概率或单纯影子分歧证明新策略收益 |
| 人类评价 | 保留匿名来源、上下文、盲评和分歧。训练与评分任务隔离 | 把机械一致率当拟人评分 |

**多窗口归因**　Reward 保存 metric、value、unit、windowStart、windowEnd、scope、relatedIds、terminal、truncated。例：A 选择路线，B 移动，C 到达。B 的移动耗时属于动作，A 到 C 的总耗时属于任务。任务收益只记一份，用关联表链接三次决策，不给每步重复累加。若 B 中途人工接管，截断自动策略轨迹，保留接管前的局部标签。学习长期回报时另行登记折扣、时间单位和截断处理。

**失败复盘**　按任务回放，先判别感知缺失、执行未确认、外部干扰、策略错误候选。列出最后可信状态、关键分歧、替代假设和能推翻它的证据。缺少基础观测则停在 WaitingForData。模拟发现可行替代路径也不能单独确证真实因果。

**世界模型最小实现**　先在格网学习一步位置变化、耗时和阻塞概率。按动作、区域和地图修订分别对比「保持原状」与经验均值基准，报告位置误差、概率误差、拒答率和覆盖。对无动作区间单独拟合自然变化。使用独立真实轨迹评估第 1 至 H 步，超过误差限、支持不足或环境变更即停止延长。训练地图随机化范围有来源，封存地图不反向调参。

## 6. 训练任务、研究与发布

### 6.1 任务状态机

| 当前状态 | 转移规则 |
|---|---|
| Discovered → Analyzing | 用户目标、异常、过期知识或新增能力产生任务。保留来源和可证伪假设 |
| WaitingForData / WaitingForCapability | 缺样本则等新增有效任务，缺观测或动作则交给项目维护者。禁止自动新增采集 |
| Ready → Running | 锁定输入清单、预算、代码与配置版本，取得作业租约。空闲可放行，不重复创建任务 |
| Running → Paused / Retry | 资源超限保存检查点。瞬时故障按有上限的指数退避重试，耗尽后等待人工处理 |
| Running → Evaluating | 产出只读候选包，按预登记指标与稳定基准比较 |
| Verified / Rejected / Archived | 研究结论与部署授权分开。新反例可基于旧记录新建修订，禁止篡改历史成绩 |

去重键由场景、目标版本、数据水位、知识与特征版本、算法配置和试验组组成。多触发器合并原因。运行中新增数据仅标记一个后续水位。租约超时先核验检查点和输入摘要，再以新租约恢复。发布前再次检查所有权，过期 Worker 无权写入稳定指针。

### 6.2 策略竞争与安全发布

1. 先封存训练、验证、测试清单和时间界限。同一任务不得跨集。模型候选由验证集选择，封存测试不能重复调参。
2. 按实际主指标、最小改善、允许损失、覆盖、统计区间和停止条件评价。先验证合法性和质量，再比较有效策略分布。两个多样性指标分别报告，同时报告被排除比例与原因。
3. 对同一场景中质量合格的方案，剔除明显被其他方案全面压过且无独特覆盖价值的重复项。按策略适用范围存档，不强求所有任务一个冠军。
4. 每个候选目录写 manifest、模型文件、训练清单引用、评价报告、特征字典和依赖版本。先写临时目录、核验摘要与兼容性，再在同一卷更新版本指针，保留 previous。发布者与加载者分开记录期望和生效版本。
5. 宿主在安全边界加载候选、完成自检并替换只读引用。旧请求携带旧 epoch，释放旧句柄前等待读者退出。若加载失败则拒绝切换，若运行退化则降级并恢复兼容版本。回滚不删除新经验，不重复提交旧动作。

## 7. 管理中心和运维

- 项目页展示协议兼容、知识过期、候选缺口、数据延迟和已验证能力。画像页分开显示本次偏好、角色经验和共享模型。操作页区分批准上限与实际控制权。
- 复盘页按决策 ID 展示原始状态、合法候选、机械建议、AI 建议、实际采纳、确认与收益。无法复现时明确缺少哪个版本或样本。
- 每日按项目及时区生成 reports/日期/summary.json 与可读摘要。包含有效任务数、隔离原因、训练耗时、策略变化、成对对照结果、两层多样性、人工评价状态、降级回滚、未解决问题和任务链接。无证据标为未验证。
- 启动时配置训练并发、内存上限、队列容量、日志空间及场景截止预算。观察无 AI、仅日志、影子、并行训练四档，记录机器、并发、热身时长与采样时间。预算未设时禁用自动晋升，不在运行中自动提高上限。

## 8. 首个宿主适配与交付顺序

1. 仅在 Sandbox 运行标准事件和故障测试。建立固定地图、训练地图和封存种子组。机制已知的模拟器可以产生首次样本；学习得到的近似模拟器必须另有校准记录。
2. WOWwow 先盘点实际日志字段，明确可回放、仅可统计与不可用三类。用独立标识区分机械、既有学习与新影子，记录已启用配置。缺少合法候选时只做覆盖分析。
3. 业务适配器在现有决策边界生成最小投影。只用 Provider 正式快照和已有确认结果，原始采集不穿透，训练器无权调用执行器。架构测试锁定此边界。接入前后用同一批记录逐项比较提交序列。
4. 先验证移除可选 DLL、超时和关闭影子。业务端默认不改变任何提交。源码、隔离构建、推送、部署、实测分项记录。后续项目复用协议，以适配器提供新单位、动作和任务。

## 9. 可运行的控制权规则夹具

把本节与第 3 节两个 C# 代码块依次放进同一个空控制台项目的 Program.cs，替换模板顶层语句。该夹具验证规则组合和请求绑定，不包含宿主线程切换、真实输入、模型训练或完整 T28。目标产品为 .NET 8，初次文档检查使用本机 .NET 10 引用包。

```csharp
public static class Program {
    public static void Main() {
        var s = new Observation(Guid.NewGuid(), 7, 1, "{}");
        var r = new Request(Guid.NewGuid(), 3, s, new[]{"right"}, "p", "m", 10);
        var a = new Advice(r.Id, 3, s.Session, 7, "right", "ok");
        if (!Gate.Match(r,a,9,3) || Gate.Match(r,a,10,3) ||
            Gate.Match(r,a,9,4) || Gate.Match(r,a with {Candidate="x"},9,3) ||
            Gate.Match(r,a with {Session=Guid.NewGuid()},9,3)) throw new Exception();
        int count=0;
        for(int n=0;n<7776;n++) {
            int i=n;
            Level Take(){var v=(Level)(i%6);i/=6;return v;}
            var c=Take();var u=Take();var e=Take();var v=Take();var h=Take();
            foreach(var ready in new[]{true,false}) {
                var next=Gate.Next(c,u,e,v,h,ready);
                var expected=System.Linq.Enumerable.Min(new[]{u,e,v,h,(Level)((int)c+(ready?1:0))});
                if(next!=expected) throw new Exception();
                count++;
            }
        }
        Console.WriteLine($"levels={count}, request checks=5");
    }
}
```

## 10. 测试输入与预期结果

每次测试保存配置、版本、种子、输入摘要、实际输出及差异。以下为验收用例设计，未标记为已执行。

| 编号 | 输入或故障 | 预期输出 |
|---|---|---|
| T01 | 物理移走可选适配器和模型再启动 | 宿主可启动，固定序列与机械基准一致 |
| T02 | 影子建议与机械相反且偶发超时 | 真实提交不变，分歧与超时分别计数 |
| T03 | 重复 ID、同序号不同内容、半行、反序及崩溃重读 | 去重、隔离、补齐及重读后样本数一致 |
| T04 | 新启动、同实例重连、固定种子回放 | 仅新启动新建画像，重连保留，回放参数一致 |
| T05 | 一项合法动作与两项等频动作 | 前者不可评估，后者归一化熵为 1 |
| T06 | 只有机械记录，无独立人类证据 | 拟人性显示未验证 |
| T07 | 旧 epoch 回调、过期建议、提交后崩溃 | 旧建议零执行，未决动作零自动重发 |
| T08 | 损坏候选包、停止 Worker、稳定版退化 | 拒绝坏包、宿主不中断、实际版本切回 |
| T09 | 同地图不同决策器配对运行 | 分别报告模仿与创新，未过门槛则不晋升 |
| T10 | 网格与第二宿主不同字段 | 同一 Core 无项目类引用，两个适配器通过 |
| T11 | 非正式观测、训练器请求执行、紧急停止 | 前两者拒绝，急停不等待推理 |
| T12 | 多实例四档负载 | 对照预设资源上限，报告峰值与持续增长 |
| T13 | 两组均匀分布、两组完全分离分布 | 前者组间 JS 为 0，后者以 2 为底为 1，组内熵相反 |
| T14 | 同角色新画像 | 角色知识和已验证模型摘要不因抽样变化 |
| T15 | 新日志反驳已验证知识 | 进入 Disputed，既有硬限制不变 |
| T16 | 距离单位改变但字段名不变 | 拒绝旧模型，等待迁移和验证 |
| T17 | 全新组合分别进入沙盒和未授权业务 | 沙盒可试，业务拒绝，模拟不能直接晋升 |
| T18 | 两步共享一份终局奖励，晚到确认 | 终局计一次，关联两步，旧未知标签失效 |
| T19 | 两个动作占同一资源，取消首个 | 释放确认前第二个不得提交 |
| T20 | 两模块同刻请求并收到急停 | 先停，旧建议不得恢复执行 |
| T21 | 开关机械影子并比较内部计时和预算 | 影子无副作用，回退时重建上下文 |
| T22 | 第三步预测误差越界 | 不采信第三步及以后模拟结果 |
| T23 | 缺字段后补齐并重启 Worker | 从等待恢复单一作业，旧租约不能发布 |
| T24 | 改名一个被知识引用的源文件 | 仅受影响依赖标过期，处理删除与新增 |
| T25 | 两项目使用重名角色、事件和任务 | 无交叉读写，项目内重复才去重 |
| T26 | 一份有效备份与一份摘要错误备份 | 前者隔离还原可回放，后者不覆盖 |
| T27 | 同一水位多个触发器与资源超限 | 只运行一份，暂停及有界恢复 |
| T28 | L2 已验证到 L3、故障降 L0、复用过期令牌 | 正常升一级，故障立即降，旧令牌无效 |

**完成定义**　文档夹具可验证局部规则。只有模块实现、对应测试、证据文件和剩余风险都具备，才能把某一项标为通过。真实业务验证单独记录，不用沙盒报告替代。
