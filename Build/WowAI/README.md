# WOWwow 盗贼战斗采集与影子分析

适用 .NET 8。WOWwow 只输出观察记录，分析器在另一进程引用 AIEngine.Adapters.Wow、AIEngine.Learning 和经验库。默认从与 WOWwow 并列的 AIEngine 目录构建，验证过的引擎修订是 5a7cc59。只构建 WOWwow 或运行机械脚本无需安装 AIEngine。

## 日常 Debug 启动

直接运行 Wow/bin/Debug/net8.0-windows/WOWwow.Hardware.exe。Debug 的主窗口和授权后的账号进程自动启动并监督独立的 WowAI.exe。同一数据目录只允许一个分析器写库。关闭所有宿主后分析器随之退出。构建时 Wow.csproj 自动从同级 AIEngine 源码发布分析器到 Debug 的 AIEngine 子目录。Release、发布包、硬件管理页和普通诊断命令不会启动这个功能。

默认数据根目录为 %LOCALAPPDATA%\WOWwow\AIEngine\debug。若宿主设置了数据根目录，跟随该目录。未配置 WOW_AI_EXPORT 时启用自动模式。导出在 export，分析结果在 analysis。查看 heartbeat.json 判断后台进程运行情况，summary.json 查看最近批次。各进程的随机画像文件以实例 ID 命名。画像供观察和后续对照，不改变按键或现有偏好。无可用数据时报告为空。

- 开始训练需要至少三个独立交战根组，按时间分成训练、验证和测试。每个兼容配置共享经验。模型数据按构建、规则和技能清单分开，新构建可能需要重新积累数据。
- shadow.json 记录当前及上一影子版本。验证集至少覆盖两个已回答的独立组、回答率至少一半、命中率至少 80%。后续更新还要求训练根组增加，且同一批独立验证上的命中数、回答数、命中率均不下降。未达标保留原模型。模型摘要损坏时重新生成候选，旧版无法加载时尝试上一版本。测试集指标与影子更新条件分别记录。
- 每约 3 秒检查数据，200 条记录起合并为至少 60 秒一批，2,000 条起至少 15 分钟一批。重新启动后立即核对全量输入。仍以全量重建候选为主，数据增加后 CPU、内存和存储占用会增长。未验证长期运行容量。
- 在数据根目录的 AIEngine\debug 下创建名为 disabled 的空文件可以停用。移除后重启脚本恢复。分析器缺失时脚本独立运行。模拟故障时可查看 last-error.txt、analysis/failure.json 和 dropped。历史错误记录可能早于最新心跳。
- 此处自进化仅更新影子模型，模型学习已确认的机械示范。没有配对收益和执行授权时，不自动取得真实控制权。

## 离线验收

在 WOWwow 根目录运行，输出到全新的 .tmp/wow-ai-运行号。脚本使用模拟输入，不连接游戏。

~~~powershell
powershell -NoProfile -ExecutionPolicy Bypass -File Build/WowAI/Verify.ps1 -Regression
~~~

省略 -Regression 只做专项集成验证。可用 -EngineRoot 指向另一份引擎源码。验证脚本构建独立的主程序测试、分析器和原版 Worker，核对正常、未知及失败反馈，重复导入，损坏行，跨会话，重复证据，训练分区，影子回放和监控进程重新发现数据。

## 手动隔离批次（可选）

1. 需要绕开自动模式单独采集时，在启动 WOWwow 的进程环境中设置 WOW_AI_EXPORT 为一个可写的本地绝对目录。每轮实验用新的目录。设置只对继承该变量的新轮转实例生效。下次启动前移除变量即可关闭。无需改原有学习模式或键位。
2. 仅采集时无需启动分析器。开启影子分析时，在另一个终端运行以下命令。把路径替换为本次导出和分析目录。建议每批固定一对目录。先创建空的导出目录，再运行监控。
3. 停止分析器使用 Ctrl+C，不影响主程序。省略 --watch 可单次回放。监控按约 3 秒间隔检查变化，重新分析当前批次，重复事件由引擎去重。它在提交后给出影子建议，无法影响当次发键。

~~~powershell
$env:WOW_AI_EXPORT = 'C:\D\WowAIData\run01\export'
New-Item -ItemType Directory -Force $env:WOW_AI_EXPORT
# 在设置了变量的终端按平时方式启动 WOWwow
~~~

~~~powershell
dotnet run --project Build/WowAI -c Release -- 'C:\D\WowAIData\run01\export' 'C:\D\WowAIData\run01\analysis' --watch
~~~

## 输出和边界

- 每个导出进程使用随机实例 ID，按技能会话和交战分组。提交记录取自 TryCastAsync 返回的临发正式快照。snapshot 和 receipt 是宿主对已发生提交分配的关联 ID，acknowledged 单独记录输入回执。只有宿主原有反馈逻辑确认后才可生成转移。tick 为观察到提交返回或结算的本机时刻，测量的是返回至结算的时间，不能解释成游戏服务器耗时。
- 目前只连接 SkillRotation 的盗贼常规技能路径。投掷专用路径、其他职业、寻路、选怪及整场胜负未接入。重试合并为一次尝试，多次按键不进入训练。health 和 maximumHealth 是目标生命。自身生命、距离与切割状态保留在原始记录中，模型仅使用清单列出的特征。
- 原始记录没有按键、角色名、目标 GUID 或进程地址。legacyAdvice 是旧逻辑在本次选择时提供的技能提议，未提供时为 null。原有学习模块内部未送入决策的预测仍由原模块记录。
- summary.json 是本批次索引。各配置按宿主构建、盗贼规则和技能列表隔离。decisions.jsonl 对照纯机械、旧建议、实际提交、最终反馈和影子建议。combat-shadow.jsonl 与 manifest.json 可供 AIEngine.Worker compare-wow 独立复核。events.jsonl、experience.db 和 models 保存引擎标准事件、经验和候选模型。
- 原始记录包含提交和结果。只有未受限制、没有旧技能提议、与机械结果一致且满足时间、会话、候选、反馈等约束的单次确认进入模仿训练。每次动作只构造截断观察窗口，不产生击杀标签。交战根组不跨分区，少于三个独立根组不拟合。训练根组不参与影子回答。没有建议不表示失败。测试集一致率无法证明游戏收益。
- 数据交换仅限本人控制的本地目录，来源声明不能验证第三方导出。采集队列最多 1,024 条。队列满、写盘故障会计入 lost，异常退出可能丢失缓冲尾部。缺失不补成功，半行留待下轮。分析器整批重读，手动模式单文件上限 64 MiB，建议在小批次之间轮换目录。不要修改已导入的导出记录，发生冲突应保留原档，换空分析目录重建。
- 默认不会安装系统服务、发布执行模型或授予执行权限。
