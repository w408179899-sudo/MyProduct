# 项目知识包

项目按 project 和 manifest 隔离。可从 [格网索引](implementation-v1/grid-knowledge.json) 起步。索引由开发者编写，列出知识假设、来源和反例条件。引擎只读取清单点名的文件、计算内容摘要和核对依赖，不执行代码，不将源码正文复制进模型。源码语义尚需开发者解释。

## 桌面操作

先构建 Release，在仓库根目录执行以下命令。每次示范使用新目录，避免影响已登记项目。

~~~powershell
$w = 'AIEngine.Worker/bin/Release/net8.0/AIEngine.Worker.dll'
$root = "artifacts/knowledge-$([guid]::NewGuid())"
dotnet AIEngine.Sandbox/bin/Release/net8.0/AIEngine.Sandbox.dll collect $root
$binding = @('--project','sandbox','--manifest-id','grid-off','--data-root',$root,'--source-root','.','--index','docs/implementation-v1/grid-knowledge.json')
dotnet $w knowledge-preview @binding
dotnet $w serve @binding
~~~

在另一窗口运行桌面端，选择 sandbox 并打开「知识包」。一个服务实例只接受启动时配置的项目、清单、目录和索引。没有这些参数时知识导入不可用。现有的训练和查询功能仍可使用。

1. 预览来源、字段、单位、缺失字段及受影响模型。检查改名、删除和新增项，点击「应用差异」。操作仅登记候选和失效范围。
2. 先复核上游条目。选择条目，填写试验任务 ID，点击「开始验证」。查阅实测或测试记录，使用独立报告 ID 记录通过。证据 ID 是人工核对后的引用，工具不会自动证明报告真实有效。
3. 如果发现反例，填入反例 ID 并登记。下游条目变为 Stale。补充测试后依次重验。没有来源、缺字段、依赖未验证时无法通过。
4. 训练与版本页显示 WaitingForCapability。全部依赖复验后原作业恢复为 Ready，Worker 调度重训。暂停中的任务仍需手动恢复。导入或修改知识不能增加任何宿主权限。

## 变更规则

- 索引路径和 sourceRef 只能是根目录内的相对路径，用正斜杠。来源只支持 cs、md、lua、ts、py。拒绝重解析点、父目录、绝对路径、隐藏路径和部分敏感名称。使用独立的受信任源码目录，不要在说明、索引、证据 ID 中放入凭据。索引上限 256 KiB，单文件上限 8 MiB。
- 同名字段必须匹配清单单位。未注册动作拒绝。缺字段列入缺口。逐条记录文件摘要、修订、验证、反例和依赖。条目按依赖图失效，同一清单下 clone-v1 共享一个特征空间，保守地同时撤销该清单的模型指针和回滚指针。其他清单、其他项目保持原状。目录没有后台源码监听，文件变化要重新预览和应用；预览与确认之间内容变化会拒绝确认。
- observation 可选 range，例如 `{"feature":"x","minimum":0,"maximum":4}`，要求 features 声明该数值字段的单位。此规则经过复验后，新导入的有效 Observation 超出闭区间会记录 event 引用并自动进入 Disputed。该机制只核对观测值，不推断技能成功或因果。自然语言反例仍需人工登记。
- 新包保存知识修订。已生成的候选或已通过的旧报告不能跨修订发布。撤销注册表不等于正在运行的宿主已停用；实际控制权属于宿主。
- 命令行应用使用 `knowledge-apply @binding --digest <预览摘要>`。每次复核前重新预览，执行 `knowledge-review @binding --entry <条目ID> --operation test|verify|dispute --revision <parent> --digest <digest> --evidence <证据ID> --command <GUID>`。同内容同命令 ID 可查询原回执。修改内容须重新审批。当前状态可用 `knowledge @binding` 查看。
- 一键验证使用合成证据 ID，检查重复提交、Worker 停止和恢复。程序测试不能用作真实行为假设的验证报告。
