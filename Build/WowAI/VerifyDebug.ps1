param([Parameter(Mandatory=$true)][string]$HostExe, [Parameter(Mandatory=$true)][string]$Tests)
$ErrorActionPreference='Stop'
$hostPath=(Resolve-Path $HostExe).Path
$testsPath=(Resolve-Path $Tests).Path
$base=Join-Path (Resolve-Path "$PSScriptRoot\..\..").Path ('.tmp\debug-proof-'+[guid]::NewGuid().ToString('N'))
$root=Join-Path $base 'AIEngine\debug'
$analysis=Join-Path $root 'analysis'
$export=Join-Path $root 'export'
$report=Join-Path $analysis 'summary.json'
$beat=Join-Path $analysis 'heartbeat.json'
$prev=$env:WOW_AI_EXPORT
$testExport=$env:WOW_AI_TEST_EXPORT
$started=@()
function Wait-Proof([scriptblock]$Check,[string]$Name) {
    $until=[datetime]::UtcNow.AddSeconds(30)
    do {
        if (& $Check) { return }
        Start-Sleep -Milliseconds 200
    } while ([datetime]::UtcNow -lt $until)
    throw "Timeout: $Name, see $base"
}
function Read-Proof([string]$File) {
    if (Test-Path $File) { return (Get-Content $File -Raw | ConvertFrom-Json) }
}
function Start-Probe {
    Start-Process -FilePath $hostPath -WindowStyle Hidden -ArgumentList ('--verify-ai-engine "{0}"' -f $base) -PassThru
}
function Stop-Probe($Process) {
    if (!$Process.HasExited) {
        [IO.File]::WriteAllText((Join-Path $base ($Process.Id.ToString()+'.ready.stop')), 'stop')
        if (!$Process.WaitForExit(5000)) { throw "Probe did not exit: $($Process.Id)" }
    }
}
function Add-Evidence([int]$Index,[bool]$Changed) {
    $env:WOW_AI_TEST_EXPORT=Join-Path $base "test-$Index"
    dotnet $testsPath --test-filter AIEngine
    if ($LASTEXITCODE) { throw 'Host evidence failed' }
    $file=Get-ChildItem $env:WOW_AI_TEST_EXPORT -Filter *.wow.jsonl | Select-Object -First 1
    $text=[IO.File]::ReadAllText($file.FullName)
    if ($Changed) {
        $text=$text.Replace('"mechanical":1757,"skill":1757','"mechanical":6760,"skill":6760')
        if (!$text.Contains('"mechanical":6760')) { throw 'Failed to create regression fixture' }
    }
    [IO.File]::WriteAllText((Join-Path $export $file.Name),$text)
}
try {
    $env:WOW_AI_EXPORT=$null
    New-Item $base -ItemType Directory | Out-Null
    [IO.File]::WriteAllText((Join-Path $base 'probe-only'),'offline')
    $first=Start-Probe
    $started+=$first
    Wait-Proof { (Read-Proof $beat).ownerId -eq $first.Id } 'automatic startup'
    $second=Start-Probe
    $started+=$second
    Wait-Proof { @(Get-ChildItem $analysis -Filter *.profile.json).Count -eq 2 } 'two independent instances'
    foreach($p in $started) {
        if ((Get-Content (Join-Path $base "$($p.Id).ready") -Raw) -ne $export) { throw 'automatic capture disabled' }
    }
    $profiles=@(Get-ChildItem $analysis -Filter *.profile.json | ForEach-Object { (Read-Proof $_.FullName).id } | Sort-Object -Unique)
    if ($profiles.Count -ne 2) { throw 'Shared instance profile' }
    Add-Evidence 1 $false
    Wait-Proof { (Read-Proof $report).reports[0].evolution.revision -eq 1 } 'first training'
    $one=(Read-Proof $report).reports[0]
    if ($one.evolution.active.roots -ne 5 -or $one.comparison.shadow.answered -ne 5) { throw 'first shadow verification failed' }
    Stop-Probe $first
    Wait-Proof { (Read-Proof $beat).ownerId -eq $second.Id } 'supervisor failover'
    Add-Evidence 2 $false
    Wait-Proof { (Read-Proof $report).reports[0].evolution.revision -eq 2 } 'new model'
    $two=(Read-Proof $report).reports[0]
    if ($two.evolution.active.roots -ne 10 -or $two.evolution.previous.digest -ne $one.digest -or $two.digest -eq $one.digest) { throw 'invalid history' }
    Add-Evidence 3 $true
    Wait-Proof { (Read-Proof $report).reports[0].eligible -eq 27 } 'regression evaluation'
    $three=(Read-Proof $report).reports[0]
    if ($three.evolution.active.digest -ne $two.digest -or $three.evolution.trial.pass -or $three.evolution.revision -ne 2) { throw 'regression accepted' }
    $child=Get-Process -Id (Read-Proof $beat).pid
    if ($child.Path -ne (Join-Path (Split-Path $hostPath) 'AIEngine\WowAI.exe') -or (Read-Proof $beat).ownerId -ne $second.Id) { throw 'wrong probe process' }
    Stop-Process -Id $child.Id
    Wait-Proof { (Read-Proof $beat).pid -ne $child.Id -and (Read-Proof $beat).ownerId -eq $second.Id } 'analyzer restart'
    Wait-Proof { (Read-Proof $report).reports[0].inserted -eq 0 } 'idempotent restart'
    if ((Read-Proof $report).reports[0].evolution.active.digest -ne $two.digest) { throw 'lost incumbent' }
    $last=(Read-Proof $beat).pid
    [IO.File]::WriteAllText((Join-Path $root 'disabled'),'off')
    Wait-Proof { !(Get-Process -Id $last -ErrorAction SilentlyContinue) } 'disable'
    Stop-Probe $second
    $off=Start-Probe
    $started+=$off
    Wait-Proof { Test-Path "$base\$($off.Id).ready" } 'off probe'
    if ((Get-Content "$base\$($off.Id).ready" -Raw) -ne 'off') { throw 'off was not respected' }
    [ordered]@{host=$hostPath; hash=(Get-FileHash $hostPath).Hash; profiles=$profiles; initial=$one; improved=$two; regression=$three; restarted=$true; disabled=$true} | ConvertTo-Json -Depth 12 | Set-Content "$base\proof.json" -Encoding UTF8
    Write-Output "PASS automatic debug engine $base"
} finally {
    foreach($p in $started) { Stop-Probe $p }
    $env:WOW_AI_EXPORT=$prev
    $env:WOW_AI_TEST_EXPORT=$testExport
}
