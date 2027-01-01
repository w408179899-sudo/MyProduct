param([switch]$Offline)
$ErrorActionPreference = 'Stop'
function Invoke-CheckedDotnet {
    & dotnet @args
    if ($LASTEXITCODE -ne 0) { throw "dotnet failed ($LASTEXITCODE) $args" }
}
Push-Location $PSScriptRoot
try {
    $root = "artifacts/verify-$([Guid]::NewGuid().ToString('N'))"
    $worker = 'AIEngine.Worker/bin/Release/net8.0/AIEngine.Worker.dll'
    $sandbox = 'AIEngine.Sandbox/bin/Release/net8.0/AIEngine.Sandbox.dll'
    $options = @()
    if ($Offline) { $options = @('--source', "$HOME/.nuget/packages", '-p:NuGetAudit=false') }
    Invoke-CheckedDotnet restore AIEngine.sln --locked-mode @options -v:q
    Invoke-CheckedDotnet build AIEngine.sln -c Release --no-restore -v:q
    Invoke-CheckedDotnet test AIEngine.Tests -c Release --no-build -v:q
    $gold = @('--data-root', "$root/gold", '--project', 'sandbox')
    $inputArgs = @('--manifest','docs/implementation-v1/m1.json','--input','docs/implementation-v1/golden.jsonl')
    foreach ($expected in 10,0) {
        $row = Invoke-CheckedDotnet $worker import @gold @inputArgs | ConvertFrom-Json
        if ($row.inserted -ne $expected -or $row.quarantined -ne 0) { throw 'Import mismatch' }
    }
    $replay = Invoke-CheckedDotnet $worker replay @gold --session s --episode ep1 | ConvertFrom-Json
    if ($replay.transitions -ne 1 -or $replay.disagreements -ne 1 -or $replay.terminalLabels -ne 0 -or $replay.samples[0].costMs -ne 120) { throw 'Replay mismatch' }
    Invoke-CheckedDotnet $sandbox demo "$root/demo"
    Invoke-CheckedDotnet $sandbox collect "$root/lab"
    $lab = @('--data-root', "$root/lab", '--project', 'sandbox', '--dataset', 'lab')
    Invoke-CheckedDotnet $worker freeze @lab --manifest-id grid-off
    $result = Invoke-CheckedDotnet $worker pipeline @lab | ConvertFrom-Json
    if ($result.activated -ne $false -or $result.metrics.hits -le 0) { throw 'Unexpected pipeline result' }
    $result | ConvertTo-Json -Compress
    Invoke-CheckedDotnet $worker evaluate @lab --digest $result.digest --partition test
    Invoke-CheckedDotnet $worker transitions @lab --digest $result.digest --partition test
    $watchArgs = @('--data-root', "$root/watch", '--project', 'sandbox', '--input', "$root/lab/events", '--manifest', "$root/lab/manifests/grid-off.json", '--interval', '0')
    $first = Invoke-CheckedDotnet $worker watch @watchArgs | ConvertFrom-Json
    $repeat = Invoke-CheckedDotnet $worker watch @watchArgs | ConvertFrom-Json
    if ($first.training.metrics.hits -ne $result.metrics.hits -or $first.quarantined -ne 0 -or $repeat.inserted -ne 0 -or $null -ne $repeat.training) { throw 'Watch restart mismatch' }
    Invoke-CheckedDotnet $sandbox run-experiment --suite grid --seed 17 --output "$root/grid"
    Invoke-CheckedDotnet publish AIEngine.Sandbox -c Release --no-restore -o "$root/host" -v:q
    $hostDll = "$root/host/AIEngine.Sandbox.dll"
    if (Test-Path "$root/host/AIEngine.Runtime.dll") { throw 'Unexpected plugin dependency' }
    $off = Invoke-CheckedDotnet $hostDll handoff "$root/off" | ConvertFrom-Json
    Copy-Item AIEngine.Runtime/bin/Release/net8.0/AIEngine.Runtime.dll "$root/host/"
    $on = Invoke-CheckedDotnet $hostDll handoff "$root/on" | ConvertFrom-Json
    if ($off.mode -ne 'mechanical' -or $on.mode -ne 'sandbox-trial' -or $on.late -ne $false -or $on.final -ne 'Off') { throw 'Handoff mismatch' }
    Write-Output "PASS $root"
} finally { Pop-Location }
