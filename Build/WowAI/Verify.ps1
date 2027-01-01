param([string]$EngineRoot = "$PSScriptRoot\..\..\..\AIEngine", [switch]$Regression)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path "$PSScriptRoot\..\..").Path
$engine = (Resolve-Path $EngineRoot).Path
$out = Join-Path $repo ('.tmp\wow-ai-' + [guid]::NewGuid().ToString('N'))
$source = Join-Path $out 'export'
$result = Join-Path $out 'analysis'
function Invoke-WowDotnet {
    & dotnet @args
    if ($LASTEXITCODE -ne 0) { throw "dotnet failed ($LASTEXITCODE)" }
}
function Get-ToolPath([string]$Name) {
    $dll = @(Get-ChildItem "$out\bin\$Name" -Recurse -Filter "$Name.dll")
    if ($dll.Count -ne 1) { throw "Missing or ambiguous $Name output" }
    return $dll[0].FullName
}
function Assert-WowResult([bool]$Ok, [string]$Reason) {
    if (!$Ok) { throw $Reason }
}
$previous = $env:WOW_AI_TEST_EXPORT
$previousExport = $env:WOW_AI_EXPORT
try {
    $env:WOW_AI_TEST_EXPORT = $source
    $env:WOW_AI_EXPORT = $null
    foreach ($project in @("$repo\Wow.Tests\Wow.Tests.csproj", "$PSScriptRoot\WowAI.csproj", "$engine\AIEngine.Worker\AIEngine.Worker.csproj")) {
        Invoke-WowDotnet build $project -c Release "-p:EngineRoot=$engine" "-p:ArtifactsPath=$out" -p:NuGetAudit=false -v:q
    }
    $tests = Get-ToolPath 'Wow.Tests'
    $adapter = Get-ToolPath 'WowAI'
    $worker = Get-ToolPath 'AIEngine.Worker'
    Assert-WowResult (!(Get-ChildItem (Split-Path $tests) -Filter 'AIEngine.*.dll')) 'Host requires engine binaries'
    $filters = @('AIEngine')
    if ($Regression) { $filters += @('盗贼','战斗学习','快照边界') }
    Invoke-WowDotnet $tests --test-filter @filters
    $a = Invoke-WowDotnet $adapter $source $result | ConvertFrom-Json
    $r = $a.reports[0]
    Assert-WowResult ($a.reports.Count -eq 1 -and !$a.activated -and !$a.malformed -and !$a.rejected -and $r.inserted -eq 72 -and $r.unknown -eq 1 -and $r.eligible -eq 9) 'unexpected imported evidence'
    Assert-WowResult ($r.score.eligible -eq 2 -and $r.score.hits -eq 2 -and $r.score.verdict -eq 'insufficient' -and $r.comparison.shadow.answered -eq 5) 'training or split mismatch'
    $d = Join-Path $result $r.manifest
    $trace = Get-Content "$d\decisions.jsonl" | ForEach-Object { ConvertFrom-Json $_ }
    Assert-WowResult (!($trace | Where-Object { $_.trainingRoot -and $_.engine })) 'Training leakage'
    $check = Invoke-WowDotnet $worker compare-wow --manifest "$d\manifest.json" --input "$d\combat-shadow.jsonl" | ConvertFrom-Json
    Assert-WowResult ($check.sameRecordedSequence -and $check.shadow.answered -eq 5 -and $check.input -eq 10 -and !$check.rejectedInputs -and !$check.shadow.differentFromMechanical) 'independent replay failed'
    $again = Invoke-WowDotnet $adapter $source $result | ConvertFrom-Json
    Assert-WowResult ($again.reports[0].inserted -eq 0 -and $again.reports[0].digest -eq $r.digest) 'restart duplicated evidence'
    $file = Get-ChildItem $source -Filter *.wow.jsonl | Select-Object -First 1
    $rows = [IO.File]::ReadAllLines($file.FullName)
    $faults = (New-Item -ItemType Directory "$out\faults").FullName
    $bad = Join-Path $faults $file.Name
    $rows[0] = $rows[0].Replace('provider-published','raw')
    $rows[3] = $rows[3] -replace '"session":"[a-f0-9]+"','"session":"11111111111111111111111111111111"'
    $rows[4] = $rows[4].Replace('"legacyAdvice":null','"legacyAdvice":1757')
    $rows[7] = $rows[7].Replace('"presses":1','"presses":2')
    $rows[9] = $rows[9].Replace('"confirmed"','"no_effect"')
    $rows[10] = $rows[10].Replace('"acknowledged":true','"acknowledged":false')
    $rows[13] = $rows[13].Replace('"origin":"provider-published"','"origin":"raw"')
    [IO.File]::WriteAllText($bad, ($rows -join "`n") + "`n" + $rows[14] + "`n{bad}`n{")
    $audit = Invoke-WowDotnet $adapter $faults "$out\excluded" | ConvertFrom-Json
    Assert-WowResult ($audit.malformed -eq 1 -and $audit.partial -eq 1 -and $audit.rejected -eq 3 -and $audit.reports[0].eligible -eq 1 -and !$audit.reports[0].digest) 'partial, duplicate or unsafe evidence admitted'
    $watch = (New-Item -ItemType Directory "$out\watch").FullName
    $report = Join-Path $out 'watch-report'
    $proc = Start-Process dotnet -WindowStyle Hidden -PassThru -ArgumentList ('"{0}" "{1}" "{2}" --watch' -f $adapter,$watch,$report)
    try {
        $limit = [DateTime]::UtcNow.AddSeconds(20)
        while (!(Test-Path "$report\summary.json") -and !$proc.HasExited -and [DateTime]::UtcNow -lt $limit) { Start-Sleep -Milliseconds 150 }
        Assert-WowResult (Test-Path "$report\summary.json") 'watch did not start'
        Copy-Item -LiteralPath $file.FullName -Destination $watch
        do {
            Start-Sleep -Milliseconds 200
            $next = Get-Content "$report\summary.json" -Raw | ConvertFrom-Json
        } while (!$next.reports.Count -and !$proc.HasExited -and [DateTime]::UtcNow -lt $limit)
        Assert-WowResult (!$proc.HasExited -and $next.reports[0].digest -eq $r.digest) 'watch did not process new data'
    } finally {
        if (!$proc.HasExited) { Stop-Process -Id $proc.Id; $proc.WaitForExit() }
    }
    Write-Output "PASS WOW AI offline integration $out"
} finally {
    $env:WOW_AI_EXPORT = $previousExport
    $env:WOW_AI_TEST_EXPORT = $previous
}
