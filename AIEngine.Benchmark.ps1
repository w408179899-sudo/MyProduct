param(
    [ValidateRange(1,64)][int]$Agents=4,
    [ValidateRange(1,100)][int]$Hz=20,
    [ValidateRange(1,120)][int]$Warmup=3,
    [ValidateRange(1,3600)][int]$Seconds=15,
    [ValidateRange(1,8192)][int]$MaxMiB=512,
    [ValidateRange(1,5000)][int]$MaxP99Ms=10,
    [ValidateRange(1,100)][int]$MaxCpuPercent=80,
    [ValidateRange(1,1024)][int]$MaxGrowthMiB=64
)
$ErrorActionPreference = 'Stop'
function Invoke-BenchDotnet {
    & dotnet @args
    if ($LASTEXITCODE -ne 0) { throw "Process failed $args" }
}
Push-Location $PSScriptRoot
try {
    if ($Agents*$Hz*$Seconds -gt 2000000) { throw 'Limit of 2 million decisions per arm' }
    $base="artifacts/bench-$([guid]::NewGuid().ToString('N'))"
    $null=New-Item -ItemType Directory -Path $base
    $worker='AIEngine.Worker/bin/Release/net8.0/AIEngine.Worker.dll'
    $sandbox="$base/host/AIEngine.Sandbox.dll"
    $plan=[ordered]@{agents=$Agents; hz=$Hz; warmup=$Warmup; seconds=$Seconds; maxMiB=$MaxMiB; maxP99Ms=$MaxP99Ms; maxCpuPercent=$MaxCpuPercent; maxGrowthMiB=$MaxGrowthMiB; minCompletionRate=0.98; allowedDrops=0; processors=[Environment]::ProcessorCount; os=[Environment]::OSVersion.VersionString; cpu=$env:PROCESSOR_IDENTIFIER}
    $plan | ConvertTo-Json | Set-Content "$base/plan.json" -Encoding UTF8
    Invoke-BenchDotnet publish AIEngine.Sandbox -c Release --no-restore -o "$base/host" -v:q
    $null=Invoke-BenchDotnet $sandbox collect "$base/source"
    $lab=@('--project','sandbox','--data-root',"$base/source",'--dataset','benchmark')
    $null=Invoke-BenchDotnet $worker freeze @lab --manifest-id grid-off
    $model=Invoke-BenchDotnet $worker pipeline @lab | ConvertFrom-Json
    $summary=@()
    foreach($arm in 'off','log','shadow','concurrent'){
        if($arm -eq 'shadow'){ Copy-Item AIEngine.Runtime/bin/Release/net8.0/AIEngine.Runtime.dll "$base/host/" }
        $trainer=$null
        $fit=$null
        try {
            if($arm -eq 'concurrent'){
                $fitLog="$base/fit.jsonl"
                $trainer=Start-Process -FilePath dotnet -WindowStyle Hidden -ArgumentList "$worker measure-fit $lab --seconds $($Warmup+$Seconds+2)" -PassThru -RedirectStandardOutput $fitLog
                $null=$trainer.Handle
                $until=[DateTime]::UtcNow.AddSeconds(10)
                while(!(Test-Path $fitLog) -or !(Select-String -Path $fitLog -Pattern '^ready$' -Quiet)){
                    if ($trainer.HasExited -or [DateTime]::UtcNow -ge $until) { throw 'Training startup failed' }
                    Start-Sleep -Milliseconds 80
                }
            }
            $probe=Invoke-BenchDotnet $sandbox measure --mode $arm --agents $Agents --seconds $Seconds --warmup $Warmup --hz $Hz --source "$base/source" --output "$base/$arm" --bundle $model.bundle --digest $model.digest | ConvertFrom-Json
            if($trainer){
                if($trainer.HasExited){throw 'Training did not overlap the full measurement'}
                $trainer.WaitForExit()
                if($trainer.ExitCode -ne 0){throw 'Training failed'}
                $fit=Get-Content $fitLog -Tail 1 | ConvertFrom-Json
            }
            $probe | ConvertTo-Json -Depth 6 | Set-Content "$base/$arm.json" -Encoding UTF8
            $peak=($probe.peakBytes+$fit.peakBytes)/1MB
            $growth=($probe.usage[-1].workingSet-$probe.usage[0].workingSet)/1MB
            $cpu=100*($probe.cpuMs/$probe.elapsedMs+$fit.cpuMs/(1000*($Warmup+$Seconds+2)))/$plan.processors
            $rate=$probe.decisions/($Agents*$Hz*$Seconds)
            $ok=$peak -le $MaxMiB -and $growth -le $MaxGrowthMiB -and $cpu -le $MaxCpuPercent -and $probe.loopMs.p99 -le $MaxP99Ms -and $rate -ge $plan.minCompletionRate -and $probe.drops -eq 0 -and $probe.mismatches -eq 0 -and $probe.violations -eq 0
            if ($arm -in 'shadow','concurrent' -and $probe.answers -lt 1){throw 'No inference coverage'}
            $summary+=[pscustomobject]@{mode=$arm;decisions=$probe.decisions;answers=$probe.answers;p99Ms=$probe.loopMs.p99;inferenceP99Ms=$probe.inferenceMs.p99;peakMiB=$peak;growthMiB=$growth;cpuPercent=$cpu;bytesPerSecond=$probe.bytes/$Seconds;drops=$probe.drops;mismatches=$probe.mismatches;violations=$probe.violations;trainingIterations=$fit.iterations;withinBudget=$ok}
        } finally { if($trainer -and !$trainer.HasExited){Stop-Process -Id $trainer.Id} }
    }
    $summary | ConvertTo-Json -Depth 6 | Set-Content "$base/summary.json" -Encoding UTF8
    $summary | Format-Table mode,decisions,answers,p99Ms,peakMiB,growthMiB,cpuPercent,withinBudget -AutoSize
    Write-Output "Output $base"
} finally {Pop-Location}
