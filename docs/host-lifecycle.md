# 沙盒宿主和后台作业

### 版本跟随与本地回退

host 命令可使用 --source 经验目录 --follow clone-v1/grid-off 跟随发布，也可用 --bundle 固定包，两种入口互斥。跟随模式每秒在后台读取一次登记指针。只读连接失败时机械循环继续。修订变化后核验清单、知识、包内容与金样，加载期间再次核对修订。旧版本在加载失败时继续服务，目标和错误写入健康状态。指针回到 mechanical 时宿主撤权，知识修订变化时停止本次订阅。停用、独立切换或本地故障回退会使原订阅失效。重新订阅需新建宿主会话。

连续三次模型异常、超时、非法选择或陈旧响应会在下个决策边界触发本地回退。超时后仍占据推理槽超过一秒也触发回退。无覆盖不计为故障。宿主亦可通过 Degrade 提交当前绑定下的退化原因。只保留一代兼容的已载入版本，兼容摘要覆盖项目、场景、清单、知识修订、特征与动作。回退递增 epoch，最高回到影子模式。没有兼容模型时回到机械。单实例故障不会改写整个项目的发布指针。仍在执行的旧推理保留原槽直至退出。

### 控制账本和交接凭据

提交前写入动作来源、完整绑定和实际等级。提交与确认是两个不同修订。异步回调使用 RecordAt 提供期望修订。Applied 表示新证据落库，Duplicate 表示重复送达同一回执。相同编号对应不同内容时保留原始证据，记录冲突摘要。Stale 和 InvalidTransition 均不得触发重发。History 用完整绑定和动作 ID 读出原请求、意图、最新状态与逐次回执，供日志中断后的只读恢复。旧版缺少状态的回执标为 Unclassified。

L5 的交接凭据指向 L4 的一次机械确认，必须在同一绑定下有更早的 AI 确认。注册和消耗时各核对一次。回执冲突或本实例存在未决动作时不得提升到 L5。L4、L5 仍需可信宿主提供的有效配对评估和有效期内的单次凭据，桌面及 Worker 均无授权入口。

### 机械状态交接

实际采纳 AI 建议时不调用原机械策略。宿主可以额外传入独立的 IMechanicalShadow 纯函数或隔离副本，只能读取本次请求。它使用独立的单个推理槽，超时只影响 LastMechanicalShadow 诊断。禁止在副本中引用原计时器、资源预算或执行器。无法隔离时不启用在线比较。

AI 提交后切回机械前，协调器检查未决记录。带内部状态的宿主实现 IMechanicalRecovery.Rebuild，通过新发布的帧重建上下文。返回 false 则等下次观察。无状态宿主直接根据帧计算。wait 候选不占用执行资源，只登记同一时钟域内的窗口，默认至请求截止，也可用参数 untilTick 缩短。AI 窗口不得超过授权，消耗一次试验预算。宿主按 WaitUntilTick 安排下一次观察，紧急停止不受它约束。重复请求不能再登记或提交。复合 plan 需先由宿主拆出本次可验证的单步。

### 多模块仲裁

单模块调用 TickAsync。多模块宿主在每个互斥决策时隙收齐申请，使用 DispatchAsync 一次提交 ModuleBatch。宿主提供当前绑定、正式快照 ID、时钟域、候选白名单及各模块的机械策略。协调器核对当前帧，排除到期请求，按安全优先级降序、阶段优先级降序、截止时刻升序、模块 ID 序数升序选一个。重复模块 ID 会使整批失效。建议器仅收到获选模块与正式候选的交集，资源仍由账本核验。每批最多一次提交，未选模块下个时隙重新申请。不同批并发时不排队，忙时返回空。

EmergencyStop 由宿主触发，先锁定停机状态，再取消本代推理。停机后必须新建协调器。急停无法撤销已提交的外部动作，未决资源仍需原宿主确认。

运行 AIEngine.Verify.ps1 后可以重现实际模型包加载、影子决策和停用。脚本把可选 Runtime DLL 放进独立的 host 发布目录。启动以下命令只运行格网模拟器，默认不开游戏或键鼠接口。

~~~powershell
$dir = (Get-ChildItem artifacts/verify-* -Directory | Where-Object {Test-Path "$($_.FullName)/host/AIEngine.Runtime.dll"} | Sort-Object LastWriteTime -Descending | Select-Object -First 1).FullName
$worker = 'AIEngine.Worker/bin/Release/net8.0/AIEngine.Worker.dll'
$trained = dotnet $worker train --task clone-v1 --seed 17 --dataset lab --data-root "$dir/lab" | ConvertFrom-Json
dotnet "$dir/host/AIEngine.Sandbox.dll" host --data-root "$dir/interactive" --instance demo --source "$dir/lab" --bundle $trained.artifactId
~~~

在另一窗口运行桌面端，项目填 sandbox，进入「实例控制」，用 demo 查询。实例控制使用本机当前用户独立管道，Worker 退出后仍能查宿主。训练报告和预算仍需另开 Worker serve。宿主进程窗口按 Ctrl+C 退出。命令行也能查看和停用。

~~~powershell
$worker = 'AIEngine.Worker/bin/Release/net8.0/AIEngine.Worker.dll'
$q = @('manage','--project','sandbox','--instance','demo')
$s = dotnet $worker @q --method health | ConvertFrom-Json
$id = [guid]::NewGuid().ToString()
dotnet $worker @q --method disable --session $s.Session --revision $s.Epoch --command $id
dotnet $worker @q --method health
~~~

停用只撤销可选模型，机械循环仍运行。命令按项目、命令 ID 保存原回执，内容不同拒绝复用。以最新 health 的会话、等级和待对账数量判断实际状态。连接超时表示未知。宿主管道只有 health、disable，不能发起动作、晋升或换包。源目录在加载时只读核验，模型变化由宿主显式调用 SwitchAsync，在安全边界重新绑定。该演示不自动订阅后续模型与知识变化。

## 调用和控制权

- 由宿主实现 IPublishedHost，提交前取正式状态复核目标、用户停止、资源和权限。模拟器用格网状态。生产宿主必须从自身可信的正式快照构造 Frame，枚举值本身不证明来源。教师为只读本地逻辑，需自行满足时限。
- 一个实例一个协调器。影子只记诊断，试验等待不超过宿主截止值和本地预算。一个推理未返回时不再排队。连续三次异常或超时后冷却五秒。忽略取消的调用只能隔离，不能强行结束。停用与切换作废旧请求，旧会话退出不能撤销后来取得控制权的会话。
- 模拟器只有在本地受信任调用方登记许可、配置修订一致、时限有效、上一等级正确时才可逐级提升。试验预算在账本事务中扣除，失败回滚，耗尽后下一次调用退回机械。更高等级需要配对评价和交接证据。证据及授权由宿主核对，演示只授权一次隔离试验。正式项目没有获得授权。
- 先登记 Submitting，再尝试一次提交。提交抛错保留 Unknown。Cancelled 必须来自明确终止回执。记录反馈使用 Submission.Scope，切换后仍可按原会话和 epoch 对账。没有回执时禁止自动重发。

## 调度

serve、watch、pipeline 支持 --max-memory-mib 512、--min-free-mib 256、--cpu-percent 80 和 --concurrency 1。上述为本地开发默认值。serve 最多开 8 个调度循环，训练领取还受同库活跃租约数限制。每个进程按自身配置执行，不共享系统级 CPU 配额。manage --method budget --project sandbox 或桌面「训练预算」显示当前读数。

采样用 Worker 工作集、数据盘可用空间、进程 CPU 占全部逻辑核的百分比和单调时钟。超限时暂缓领取，连续两个相隔至少 500 毫秒的正常样本方可恢复。训练在读分区、拟合、验证等阶段检查预算，长循环按 128 行检查。预算是协作式检查，单次序列化或磁盘写入期间可能暂时超过。时钟跳变时暂停接替。瞬时 IO 错误和训练期间的资源压力按 1、2、4 秒退避，超过三次转 Paused；实际领取还取决于轮询间隔。输入摘要在分区加载完成后产生，计数模型恢复时从头计算，不继承中间权重。
