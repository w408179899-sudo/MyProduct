# 飞行点复采

在仓库根目录使用 PowerShell。使用与当前源码匹配的本机安装目录，先确认目标游戏版本，停止该账号的自动操作。角色需站在 TaxiStation.Catalog 收录的飞行管理员 3 码内，视口 1280×720，先关闭对话和飞行地图。尚未收录的新站可以作为目的地从奥格瑞玛等已知站点采集。工具不走路、不购买机票、不更新游戏业务数据库。

~~~powershell
$dir = ".artifacts/survey-$(Get-Date -Format yyyyMMdd-HHmmss)"
$root = "Wow/bin/Debug/net8.0-windows"
$account = "路霸"
dotnet build Build/TaxiSurvey -c Release --artifacts-path "$dir/build"
if ($LASTEXITCODE) { throw "build failed" }
$tool = "$dir/build/bin/TaxiSurvey/release/Wow.Tests.dll"
$identity = @(dotnet $tool $root $account)
if ($LASTEXITCODE) { throw "preflight failed" }
$state = $identity[0] | ConvertFrom-Json
$state
~~~

先核对输出的账号、角色、游戏进程、地图与位置。layout 是编译时配置，不能用来判定目标程序实际版本。示例从奥格瑞玛出发。每轮面对飞行师按 F，有空运对话时通过 Provider 复核服务后点击，随后只悬停航点。期间不要操作键鼠。

~~~powershell
$station = 3310
foreach ($round in "first","second") {
    dotnet $tool $root $account --survey $state.ProcessId $state.Player $station > "$dir/$round.log"
    if ($LASTEXITCODE) { throw "survey failed, inspect $dir/$round.log" }
}
dotnet $tool $root $account
python Build/TaxiSurvey/export.py "$dir/first.log" "$dir/second.log" "$dir/verified.json"
if ($LASTEXITCODE) { throw "review both logs" }
~~~

末次只读检查应确认地图和对话已关闭，未乘机。原始日志含角色标识，仅保留在隔离目录。导出程序要求同一角色两轮独立采集，名称、报价、按钮范围及图框一致，光标在按钮内。导出失败保留两轮日志排查。导出成功后复核本站和目的地，将 verified.json 按日期和出发站另存到 docs/game-data/taxi-surveys，追加 taxi.md。不要把未显示的航点从历史目录中删除。报价是当时的样本，站名、票价和可购买状态在实际使用时仍需重新核对。
