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
    $results = Join-Path $PSScriptRoot "$root/tests"
    Invoke-CheckedDotnet test AIEngine.Tests -c Release --no-build -v:q --logger 'trx;LogFileName=offline.trx' --results-directory $results
    [xml]$trx = Get-Content -LiteralPath "$results/offline.trx" -Raw -Encoding UTF8
    $cases = Import-Csv docs/acceptance.csv -Encoding UTF8
    if ($cases.Count -ne 38) { throw 'Acceptance map incomplete' }
    $evidence = foreach ($i in 1..38) {
        $case = $cases[$i-1]
        if ($case.case -ne ('T{0:D2}' -f $i)) { throw 'Invalid case order' }
        $pattern = '\.' + [regex]::Escape($case.test) + '(\(|$)'
        $runs = @($trx.TestRun.Results.UnitTestResult | Where-Object { $_.testName -match $pattern })
        if (!$runs.Count -or ($runs | Where-Object { $_.outcome -ne 'Passed' })) { throw "Missing or failed evidence $($case.test)" }
        $case | Select-Object *, @{Name='passedRelatedTests'; Expression={$runs.Count}}
    }
    $comparison = Invoke-CheckedDotnet $worker compare-wow --manifest docs/implementation-v1/wow-shadow-v1.json --input docs/implementation-v1/combat-shadow.jsonl | ConvertFrom-Json
    if ($comparison.input -ne 3 -or $comparison.exclusions.unpublished -ne 1 -or $comparison.shadow.rows -ne 2 -or
        $comparison.shadow.disagreements -ne 1 -or $comparison.shadow.differentFromMechanical -ne 0 -or
        $comparison.disabled.answered -ne 0 -or !$comparison.sameRecordedSequence) { throw 'Shadow comparison mismatch' }
    $gold = @('--data-root', "$root/gold", '--project', 'sandbox')
    $inputArgs = @('--manifest','docs/implementation-v1/m1.json','--input','docs/implementation-v1/golden.jsonl')
    foreach ($expected in 10,0) {
        $row = Invoke-CheckedDotnet $worker import @gold @inputArgs | ConvertFrom-Json
        if ($row.inserted -ne $expected -or $row.quarantined -ne 0) { throw 'Import mismatch' }
    }
    $replay = Invoke-CheckedDotnet $worker replay @gold --session s --episode ep1 | ConvertFrom-Json
    if ($replay.transitions -ne 1 -or $replay.disagreements -ne 1 -or $replay.terminalLabels -ne 0 -or $replay.samples[0].costMs -ne 120) { throw 'Replay mismatch' }
    # Use a separate, owned import process. Stop only after a complete transaction is observable.
    $crash = @('--project','sandbox','--data-root',"$root/interrupted")
    $tape = "$root/crash.jsonl"
    $base = (Get-Content docs/implementation-v1/golden.jsonl -Raw -Encoding UTF8).TrimEnd()
    $stream = New-Object IO.StreamWriter((Join-Path $PSScriptRoot $tape),$false,(New-Object Text.UTF8Encoding($false)))
    try {
        foreach ($n in 1..1000) {
            $stream.WriteLine($base.Replace('"s"',('"session'+$n+'"')).Replace('"eid":"ev',('"eid":"run'+$n+'ev')))
        }
    } finally { $stream.Dispose() }
    $resumeArgs = @('--manifest','docs/implementation-v1/m1.json','--input',$tape,'--generation','test-interrupted')
    $crashProcess = Start-Process -FilePath dotnet -ArgumentList (@($worker,'import')+$crash+$resumeArgs) -PassThru -WindowStyle Hidden -RedirectStandardError "$root/interruption-errors.txt"
    try {
        $deadline = [DateTime]::UtcNow.AddSeconds(15)
        do {
            Start-Sleep -Milliseconds 40
            if ($crashProcess.HasExited -or [DateTime]::UtcNow -gt $deadline) { throw 'No in-progress segment observed' }
        } while (!(Test-Path "$root/interrupted/experience.db-wal") -or (Get-Item "$root/interrupted/experience.db-wal").Length -lt 300000)
        $live = Invoke-CheckedDotnet $worker overview @crash | ConvertFrom-Json
        if ($live.totals.events -le 0 -or $crashProcess.HasExited) { throw 'No partial import observed' }
    } finally {
        if (!$crashProcess.HasExited) { Stop-Process -Id $crashProcess.Id }
        $crashProcess.WaitForExit()
    }
    $partial = Invoke-CheckedDotnet $worker overview @crash | ConvertFrom-Json
    $committed = $partial.totals.events
    if ($committed -le 0 -or $committed -ge 10000 -or $committed % 128 -ne 0) { throw 'Incomplete batch leaked' }
    $resumedImport = Invoke-CheckedDotnet $worker import @crash @resumeArgs | ConvertFrom-Json
    $done = Invoke-CheckedDotnet $worker import @crash @resumeArgs | ConvertFrom-Json
    $post = Invoke-CheckedDotnet $worker overview @crash | ConvertFrom-Json
    $crossing = 'session'+(1+[int][Math]::Floor($committed/10))
    $afterCrash = Invoke-CheckedDotnet $worker replay @crash --session $crossing --episode ep1 | ConvertFrom-Json
    if ($resumedImport.inserted + $committed -ne 10000 -or $resumedImport.duplicate -ne 0 -or $done.read -ne 0 -or
        $post.totals.events -ne 10000 -or $post.totals.invalid -ne 0 -or $post.totals.conflicts -ne 0 -or
        $afterCrash.transitions -ne 1 -or $afterCrash.samples[0].costMs -ne 120) { throw 'Interrupted import recovery mismatch' }
    $day = Invoke-CheckedDotnet $worker day @gold --date 2027-01-01 --zone 'China Standard Time' --output "$root/daily" | ConvertFrom-Json
    if ($day.validTransitions -ne 1 -or $day.costMs -ne 120 -or $day.watermark -ne 10 -or
        !(Test-Path "$root/daily/summary.txt") -or !(Test-Path "$root/daily/summary.json")) { throw 'Daily report mismatch' }
    Invoke-CheckedDotnet $sandbox demo "$root/demo"
    Invoke-CheckedDotnet $sandbox collect "$root/lab"
    $lab = @('--data-root', "$root/lab", '--project', 'sandbox', '--dataset', 'lab')
    Invoke-CheckedDotnet $worker freeze @lab --manifest-id grid-off
    $result = Invoke-CheckedDotnet $worker pipeline @lab | ConvertFrom-Json
    if ($result.activated -ne $false -or $result.metrics.hits -le 0) { throw 'Unexpected pipeline result' }
    $result | ConvertTo-Json -Compress
    $train = Invoke-CheckedDotnet $worker train --task clone-v1 --dataset lab --seed 17 --data-root "$root/lab" | ConvertFrom-Json
    if (!$train.jobId -or !$train.inputDigest -or $train.artifactId -ne $result.bundle) { throw 'Training contract mismatch' }
    $score = Invoke-CheckedDotnet $worker evaluate --candidate $train.artifactId --baseline mechanical --dataset lab --objective imitation --data-root "$root/lab" | ConvertFrom-Json
    if (!$score.reportId -or $score.hits -ne 38 -or $score.verdict -ne 'insufficient') { throw 'Evaluation contract mismatch' }
    Invoke-CheckedDotnet $worker evaluate @lab --digest $result.digest --partition test
    $outcomes = Invoke-CheckedDotnet $worker outcomes @lab --digest $result.digest --partition test | ConvertFrom-Json
    if ($outcomes.return.eligible -ne 4 -or $outcomes.return.answered -ne 4 -or $outcomes.risk.eligible -ne 0 -or $null -ne $outcomes.risk.brier) { throw 'Frozen task outcome mismatch' }
    Invoke-CheckedDotnet $worker transitions @lab --digest $result.digest --partition test
    $forecast = Invoke-CheckedDotnet $worker forecast @lab --digest $result.digest --partition test --limits docs/implementation-v1/grid-limits.json --horizon 12 --time-limit 0 | ConvertFrom-Json
    if ($forecast.trajectories -ne 4 -or $forecast.accepted -le 0) { throw 'Forecast partition mismatch' }
    Write-Output "Forecast $($forecast.trajectories) trajectories with $($forecast.accepted) accepted steps"
    $inbox = "$root/capability/inbox"
    New-Item -ItemType Directory -Path $inbox | Out-Null
    $manifestPath = "$root/capability/masked.json"
    $manifestText = Get-Content docs/implementation-v1/m1.json -Raw -Encoding UTF8
    $manifestText = $manifestText.Replace('"features": {','"trainingRequires":["extra"],"features":{"extra":{"type":"int","unit":"cell","knownBy":"known"},"known":{"type":"bool","unit":"flag"},')
    [IO.File]::WriteAllText((Join-Path $PSScriptRoot $manifestPath),$manifestText)
    $checkArgs = @('--data-root', "$root/capability", '--project', 'sandbox', '--input', $inbox, '--manifest', $manifestPath, '--interval', '0')
    $empty = Invoke-CheckedDotnet $worker watch @checkArgs | ConvertFrom-Json
    if ($empty.discovery.status -ne 'WaitingForData') { throw 'Empty inbox must wait' }
    $raw = Get-Content docs/implementation-v1/golden.jsonl -Raw -Encoding UTF8
    foreach ($n in 1..6) {
        $state = if ($n -le 3) { '"state":{"known":false,' } else { '"state":{"known":true,"extra":0,' }
        $episode = $raw.Replace('"state":{',$state).Replace('map001',"map$n").Replace('"s"',('"s'+$n+'"')).Replace('"eid":"ev',('"eid":"copy'+$n+'ev'))
        [IO.File]::WriteAllText((Join-Path $PSScriptRoot "$inbox/$n.jsonl"),$episode)
        if ($n -eq 3) {
            $missing = Invoke-CheckedDotnet $worker watch @checkArgs | ConvertFrom-Json
            if ($missing.discovery.status -ne 'WaitingForCapability' -or $missing.discovery.missing[0] -ne 'extra' -or
                $missing.discovery.jobId -ne $empty.discovery.jobId -or $missing.training) { throw 'Missing feature must wait' }
        }
    }
    $resumed = Invoke-CheckedDotnet $worker watch @checkArgs | ConvertFrom-Json
    $again = Invoke-CheckedDotnet $worker watch @checkArgs | ConvertFrom-Json
    if ($resumed.training.jobId -ne $empty.discovery.jobId -or !$resumed.training.artifactId -or $again.training) { throw 'Capability resume mismatch' }
    $watchArgs = @('--data-root', "$root/watch", '--project', 'sandbox', '--input', "$root/lab/events", '--manifest', "$root/lab/manifests/grid-off.json", '--interval', '0')
    $first = Invoke-CheckedDotnet $worker watch @watchArgs | ConvertFrom-Json
    $repeat = Invoke-CheckedDotnet $worker watch @watchArgs | ConvertFrom-Json
    if ($first.training.metrics.hits -ne $result.metrics.hits -or $first.quarantined -ne 0 -or $repeat.inserted -ne 0 -or $null -ne $repeat.training) { throw 'Watch restart mismatch' }
    $backup = Invoke-CheckedDotnet $worker backup --data-root "$root/lab" --project sandbox --destination "$root/archive" | ConvertFrom-Json
    Invoke-CheckedDotnet $worker restore --data-root "$root/recovered" --project sandbox --backup $backup.path
    $recovered = Invoke-CheckedDotnet $worker evaluate --data-root "$root/recovered" --project sandbox --dataset lab --digest $result.digest --partition test | ConvertFrom-Json
    if ($recovered.hits -ne 38) { throw 'Recovered model mismatch' }
    $grid = Invoke-CheckedDotnet $sandbox run-experiment --suite grid --seed 17 --output "$root/grid" | ConvertFrom-Json
    if ($grid.violations -ne 0 -or $grid.groupReports.Independent.Successes -ne 800 -or $grid.verdict -ne 'insufficient') { throw 'Grid comparison mismatch' }
    $library = "$root/grid/$($grid.runId)/strategies.json"
    if ((Get-FileHash -LiteralPath $library).Hash -ne (Get-Content "$library.sha256") -or
        $grid.groupReports.Effect.Pairs -ne 800 -or $grid.groupReports.Effect.ChangedChoices -le 0 -or
        !(Test-Path "$root/grid/$($grid.runId)/profile-pairs.json")) { throw 'Missing strategy or profile evidence' }
    $grid | ConvertTo-Json -Depth 8 -Compress
    Invoke-CheckedDotnet publish AIEngine.Sandbox -c Release --no-restore -o "$root/host" -v:q
    $hostDll = "$root/host/AIEngine.Sandbox.dll"
    if (Test-Path "$root/host/AIEngine.Runtime.dll") { throw 'Unexpected plugin dependency' }
    $off = Invoke-CheckedDotnet $hostDll handoff "$root/off" | ConvertFrom-Json
    Copy-Item AIEngine.Runtime/bin/Release/net8.0/AIEngine.Runtime.dll "$root/host/"
    $on = Invoke-CheckedDotnet $hostDll handoff "$root/on" | ConvertFrom-Json
    if ($off.rebuilds -ne 0 -or $on.rebuilds -ne 1 -or $off.mode -ne 'mechanical' -or $off.route -ne 'RLURRRRD' -or $on.mode -ne 'sandbox-trial' -or $on.route -ne 'URRRRD' -or $on.late -ne $false -or $on.final -ne 'Off') { throw 'Handoff mismatch' }
    $trialArgs = @('learned-trial','--source',"$root/lab",'--output',"$root/trials",'--bundle',$train.artifactId)
    $trained = Invoke-CheckedDotnet $hostDll @trialArgs | ConvertFrom-Json
    $alternate = Invoke-CheckedDotnet $hostDll @trialArgs --baseline recovery | ConvertFrom-Json
    foreach ($trial in $trained,$alternate) {
        if (!$trial.success -or !$trial.recovered -or $trial.activated -or $trial.policy -ne $result.digest -or
            $trial.applied -ne 3 -or $trial.mechanical -ne 5 -or $trial.transitions -ne 8 -or
            $trial.terminalLabels -ne 1 -or $trial.level -ne 'Off') { throw 'Trained handoff mismatch' }
    }
    if ($trained.savedSteps -ne 0 -or $trained.disagreements -ne 0 -or $alternate.savedSteps -ne -2 -or
        $alternate.disagreements -ne 2) { throw 'Counterpart comparison mismatch' }
    $run = $alternate.session
    $decision = Invoke-CheckedDotnet $worker trace --project sandbox --data-root "$root/trials/$run" --session $run --instance trial --episode ep --decision d0 | ConvertFrom-Json
    if ($decision.decision.payload.baseline -ne 'U' -or $decision.decision.payload.source -ne 'ai' -or
        $decision.submission.payload.action -ne 'R' -or $decision.feedback[0].payload.outcome -ne 'confirmed') { throw 'Trial replay mismatch' }
    $priorPipe = $env:AIENGINE_PIPE_INSTANCE
    $env:AIENGINE_PIPE_INSTANCE = [guid]::NewGuid().ToString()
    $server = $null
    $simulation = $null
    try {
        $simulation = Start-Process -FilePath dotnet -ArgumentList "$hostDll host --instance demo --data-root $root/simulation --source $root/lab --bundle $($result.bundle)" -WindowStyle Hidden -PassThru -RedirectStandardError "$root/host-errors.txt"
        $query = @('manage','--project','sandbox','--instance','demo')
        $until = [DateTime]::UtcNow.AddSeconds(8)
        do {
            Start-Sleep -Milliseconds 200
            $health = Invoke-CheckedDotnet $worker @query --method health | ConvertFrom-Json
        } while ($health.ShadowAnswers -lt 1 -and [DateTime]::UtcNow -lt $until)
        if ($health.Level -ne 'Shadow' -or $health.Active -ne $result.digest -or $health.ShadowAnswers -lt 1) { throw "Host failed to load trained model $($health.Error)" }
        $server = Start-Process -FilePath dotnet -ArgumentList "$worker serve --data-root $root/lab" -WindowStyle Hidden -PassThru
        $null = Invoke-CheckedDotnet $worker manage --project sandbox --method overview
        Stop-Process -Id $server.Id
        $server.WaitForExit()
        Start-Sleep -Milliseconds 350
        $independent = Invoke-CheckedDotnet $worker @query --method health | ConvertFrom-Json
        if ($independent.Active -ne $health.Active -or $independent.Decisions -le $health.Decisions -or $independent.ShadowAnswers -le $health.ShadowAnswers) { throw 'Host stopped with worker' }
        $disable = @('--method','disable','--revision', $health.Epoch,'--session', $health.Session,'--command',[guid]::NewGuid().ToString())
        $receipt = Invoke-CheckedDotnet $worker @query @disable | ConvertFrom-Json
        $duplicate = Invoke-CheckedDotnet $worker @query @disable | ConvertFrom-Json
        if ($receipt.Code -ne 'OK' -or $duplicate.Revision -ne $receipt.Revision) { throw 'Host disable replay mismatch' }
        $after = Invoke-CheckedDotnet $worker @query --method health | ConvertFrom-Json
        if ($after.Level -ne 'Off' -or $after.Epoch -ne $receipt.Revision -or $after.Decisions -le $health.Decisions) { throw 'Mechanical continuation failed' }
        $knowledge = @('--data-root', "$root/recovered", '--project', 'sandbox', '--manifest-id', 'grid-off', '--source-root', '.', '--index', 'docs/implementation-v1/grid-knowledge.json')
        $preview = Invoke-CheckedDotnet $worker knowledge-preview @knowledge | ConvertFrom-Json
        if ($preview.added.Count -ne 2 -or $preview.missingFields.Count -ne 0) { throw 'Knowledge preview mismatch' }
        $applied = Invoke-CheckedDotnet $worker knowledge-apply @knowledge --digest $preview.digest | ConvertFrom-Json
        if ($applied.candidate.ready) { throw 'Unverified rules cannot be active' }
        $waiting = Invoke-CheckedDotnet $worker pipeline --project sandbox --dataset lab --data-root "$root/recovered" | ConvertFrom-Json
        if ($waiting.status -ne 'WaitingForCapability') { throw 'Expected blocked training' }
        $serveArgs = "$worker serve --data-root $root/recovered --project sandbox --manifest-id grid-off --source-root . --index docs/implementation-v1/grid-knowledge.json --segment-id gold --manifest docs/implementation-v1/m1.json --segment docs/implementation-v1/golden.jsonl"
        $server = Start-Process -FilePath dotnet -ArgumentList $serveArgs -WindowStyle Hidden -PassThru
        $endpoint = @('manage', '--project', 'sandbox')
        $registered = Invoke-CheckedDotnet $worker @endpoint --method segments | ConvertFrom-Json
        if ($registered.Id -ne 'gold') { throw 'Missing segment' }
        $receipt = Invoke-CheckedDotnet $worker @endpoint --method import-segment --scope gold --revision 0 --command ([guid]::NewGuid().ToString()) --digest $registered.Digest | ConvertFrom-Json
        if ($receipt.Code -ne 'OK') { throw 'Import not acknowledged' }
        $trace = Invoke-CheckedDotnet $worker trace --data-root "$root/recovered" --project sandbox --session s --episode ep1 --instance i1 --decision d1 | ConvertFrom-Json
        if ($trace.decision.payload.suggestion -ne 'wait' -or $trace.submission.payload.action -ne 'right') { throw 'Decision evidence mismatch' }
        $command = @('--method', 'submit', '--scope', 'lab', '--revision', '0', '--command', [guid]::NewGuid().ToString())
        $submitted = Invoke-CheckedDotnet $worker @endpoint @command | ConvertFrom-Json
        $again = Invoke-CheckedDotnet $worker @endpoint @command | ConvertFrom-Json
        if (!$submitted.Payload -or $submitted.Code -ne 'OK' -or $submitted.Payload -ne $again.Payload) { throw 'Command replay mismatch' }
        if ($waiting.jobId -ne $submitted.Payload) { throw 'Duplicate waiting job' }
        $readBack = Invoke-CheckedDotnet $worker @endpoint --method knowledge-preview | ConvertFrom-Json
        if ($readBack.Parent -ne 1) { throw 'Knowledge pipe mismatch' }
        Stop-Process -Id $server.Id
        $server.WaitForExit()
        foreach ($entry in 'grid.position','grid.route') {
            foreach ($operation in 'test','verify') {
                $current = Invoke-CheckedDotnet $worker knowledge-preview @knowledge | ConvertFrom-Json
                $review = Invoke-CheckedDotnet $worker knowledge-review @knowledge --entry $entry --operation $operation --evidence "fixture-$entry-$operation" --revision $current.parent --digest $current.digest --command ([guid]::NewGuid().ToString()) | ConvertFrom-Json
                if ($review.code -ne 'OK') { throw 'Knowledge review mismatch' }
            }
        }
        $server = Start-Process -FilePath dotnet -ArgumentList "$serveArgs --max-memory-mib 1" -WindowStyle Hidden -PassThru
        $low = Invoke-CheckedDotnet $worker @endpoint --method budget | ConvertFrom-Json
        if ($low.Allowed -or $low.Reason -ne 'memory') { throw 'Resource limit did not defer admission' }
        Start-Sleep -Milliseconds 650
        $work = Invoke-CheckedDotnet $worker @endpoint --method work | ConvertFrom-Json
        $ready = $work | Where-Object Name -eq $waiting.jobId
        if ($ready.Status -ne 'Ready') { throw 'Job consumed under pressure' }
        Stop-Process -Id $server.Id
        $server.WaitForExit()
        $server = Start-Process -FilePath dotnet -ArgumentList "$serveArgs --concurrency 2" -WindowStyle Hidden -PassThru
        $until = [DateTime]::UtcNow.AddSeconds(15)
        do {
            Start-Sleep -Milliseconds 200
            $items = Invoke-CheckedDotnet $worker @endpoint --method work | ConvertFrom-Json
            $job = $items | Where-Object Name -eq $submitted.Payload
        } while ($job.Status -ne 'Rejected' -and [DateTime]::UtcNow -lt $until)
        if ($job.Status -ne 'Rejected' -or $job.Detail -notmatch '[A-F0-9]{64}') { throw 'Scheduler did not seal candidate' }
        Invoke-CheckedDotnet AIEngine.Desktop/bin/Release/net8.0-windows/AIEngine.Desktop.dll --probe
    } finally {
        if ($server -and !$server.HasExited) { Stop-Process -Id $server.Id }
        if ($simulation -and !$simulation.HasExited) { Stop-Process -Id $simulation.Id }
        $env:AIENGINE_PIPE_INSTANCE = $priorPipe
    }
    & "$PSScriptRoot/AIEngine.Pack.ps1" -Destination "$root/sdk" -Offline:$Offline
    $revision = if (Test-Path .git) { git rev-parse HEAD } else { 'isolated-export' }
    $inputHashes = Get-ChildItem docs/implementation-v1 -File -Filter '*.json*' | ForEach-Object {
        [ordered]@{ file=$_.Name; sha256=(Get-FileHash -LiteralPath $_.FullName).Hash }
    }
    [ordered]@{
        revision=$revision; protocol=1; sdk=(dotnet --version); architecture=$env:PROCESSOR_ARCHITECTURE
        seed=17; tests=$trx.TestRun.ResultSummary.Counters.passed; evidence=$evidence
        interruptedImport=@{committed=$committed; recovered=$resumedImport.inserted; confirmed=$afterCrash.confirmed}; inputs=$inputHashes; importWatermark=$day.watermark; evaluation=$score; outcomes=$outcomes; gridVerdict=$grid.verdict; profiles=$grid.groupReports.Effect; strategyDigest=(Get-FileHash -LiteralPath $library).Hash
        disabled=$off; trial=$on; learnedTrial=$trained; alternateTrial=$alternate; offlineShadow=$comparison
        scope='Related tests only. No live deployment, benchmark rerun, human validation or promotion.'
    } | ConvertTo-Json -Depth 10 | Set-Content -Encoding UTF8 "$root/acceptance.json"
    Write-Output "PASS $root"
} finally { Pop-Location }
