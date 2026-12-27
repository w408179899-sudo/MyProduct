param(
    [Parameter(Mandatory)] [version]$Version,
    [string]$OutputDirectory,
    [string]$ProductName = 'WOWwow',
    [ValidatePattern('^[A-Za-z0-9][A-Za-z0-9._-]{0,60}$')] [string]$PackageId = 'WOWwow',
    [ValidatePattern('^[A-Za-z0-9][A-Za-z0-9._-]{0,60}$')] [string]$ExecutableName = 'WOWwow.Hardware',
    [ValidatePattern('^[A-Za-z0-9][A-Za-z0-9._-]{0,60}$')] [string]$UpdaterName = 'Wow.Updater',
    [string[]]$RuntimeAssets = @(),
    [string]$DataRoot,
    [string]$LicenseServerUrl,
    [switch]$RequireAuthorization,
    [string]$SigningKey,
    [ValidatePattern('^[a-fA-F0-9]{40}$')] [string]$Commit,
    [string]$UpdateManifestUrl,
    [string]$UpdatePublicKey,
    [string]$ConfuserArchive,
    [string]$ReactorConsole,
    [switch]$ReactorEvaluation,
    [switch]$SelfContained,
    [string]$HuntLossCandidate,
    [string]$HuntExitCandidate,
    [string]$HuntRetreatCandidate,
    [string]$HuntTargetCandidate,
    [string]$HuntPressureCandidate,
    [string]$HuntPullCandidate,
    [string]$HuntShiftCandidate,
    [string]$HuntCapacityCandidate,
    [string]$HuntFinishCandidate,
    [string]$HuntRouteLossCandidate,
    [string]$HuntClearanceCandidate,
    [string]$HuntPatrolCandidate,
    [string]$HuntAreaCandidate,
    [string]$HuntCycleCandidate,
    [string]$HuntApproachCandidate,
    [string]$HuntSwitchRiskCandidate,
    [string]$HuntReturnCandidate,
    [string]$HuntRespawnCandidate,
    [string]$HuntPlaceCandidate,
    [string]$HuntLegCandidate,
    [string]$HuntTrailCandidate,
    [string]$HuntPackCandidate,
    [string[]]$HuntTrainingDirectory = @(),
    [string]$HuntPreviousRelease,
    [string]$HuntRollbackFrom,
    [string[]]$HuntRollbackSlots = @(),
    [string[]]$HuntPreviousTrainingDirectory = @(),
    [string]$HuntTrialRoot,
    [string[]]$HuntTrialModels = @(),
    [string]$CustomerAssetsDirectory,
    [string]$SequencePlan,
    [string]$SequenceRollbackFrom,
    [string]$StableModelBundle,
    [switch]$WithoutStableModels
)

$ErrorActionPreference = 'Stop'

function Assert-EmbeddedCombatModel {
    param([string]$AppHostPath, [string]$BaselinePath)

    $start = [Diagnostics.ProcessStartInfo]::new($AppHostPath, '--verify-combat-model')
    $start.WorkingDirectory = [IO.Path]::GetDirectoryName($AppHostPath)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $process = [Diagnostics.Process]::Start($start)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit(20000)) {
            $process.Kill()
            throw 'The protected combat model check timed out after 20 seconds.'
        }
        if ($process.ExitCode -ne 0) {
            throw "The protected combat model check failed ($($process.ExitCode)). $($stderr.GetAwaiter().GetResult())"
        }
        $report = ConvertFrom-Json -InputObject $stdout.GetAwaiter().GetResult() -ErrorAction Stop
        if ($report.shippedModelsHash -cne $expectedStableHash) { throw 'The embedded stable model bundle differs from the reviewed file.' }
        $expected = (Get-FileHash -LiteralPath $BaselinePath -Algorithm SHA256).Hash
        $sequenceHash = $expectedSequenceHash
        if ($report.huntSurveyKeyVersion -ne $expectedSurveyKeyVersion -or
            $report.huntTraining -ne 3 -or $report.huntShadow -cne $expectedHuntRevision -or
            $report.huntExit -cne $expectedExitRevision -or $report.huntRetreat -cne $expectedRetreatRevision -or
            $report.huntTarget -cne $expectedTargetRevision -or $report.huntPressure -cne $expectedPressureRevision -or
            $report.huntPull -cne $expectedPullRevision -or $report.huntShift -cne $expectedShiftRevision -or
            $report.huntRouteLoss -cne $huntRevisions.RouteLoss -or
            $report.huntClearance -cne $huntRevisions.Clearance -or
            $report.huntPatrol -cne $huntRevisions.Patrol -or
            $report.huntArea -cne $huntRevisions.Area -or
            $report.huntCycle -cne $huntRevisions.Cycle -or
            $report.huntApproach -cne $huntRevisions.Approach -or
            $report.huntSwitchRisk -cne $huntRevisions.SwitchRisk -or
            $report.huntReturn -cne $huntRevisions.Return -or
            $report.huntRespawn -cne $huntRevisions.Respawn -or
            $report.huntPlace -cne $huntRevisions.Place -or
            $report.huntLeg -cne $huntRevisions.Leg -or
            $report.huntTrail -cne $huntRevisions.Trail -or
            $report.huntPack -cne $expectedPackRevision -or
            $report.huntFinish -cne $expectedFinishRevision -or
            $report.huntCapacity -cne $expectedCapacityRevision) {
            throw 'Hunt training or embedded shadow model mismatch.'
        }
        if ($report -isnot [PSCustomObject] -or $report.model -cne 'rogue-linear-v2' -or
            $report.evolution -cne 'combat-policy-v1' -or $report.onlineRoundTrip -ne 1 -or
            $report.guidedRoundTrip -ne 1 -or
            $report.sequence -cne 'combat-sequence-v1' -or $report.sequenceSamples -le 0 -or
            $report.sequencePatterns -le 0 -or $report.sequenceSha256 -ine $sequenceHash -or
            ($report.samples -isnot [int] -and $report.samples -isnot [long]) -or $report.samples -le 0 -or
            $report.sha256 -ine $expected) {
            throw 'The published combat models are missing, invalid, or differ from the training artifacts.'
        }
        Write-Verbose "Verified $($report.model) with $($report.samples) samples and SHA256 $expected."
    }
    finally { $process.Dispose() }
}

$repo = Split-Path -Parent $PSScriptRoot
$versionText = '{0}.{1}.{2}.{3}' -f $Version.Major,$Version.Minor,
    [Math]::Max(0,$Version.Build),[Math]::Max(0,$Version.Revision)
if ($SigningKey -and -not $Commit) { throw 'A 40-character commit identifier is required for signed updates.' }
if ([bool]$UpdateManifestUrl -ne [bool]$UpdatePublicKey) { throw 'Specify both the update URL and its public key.' }
if ($ExecutableName -ieq $UpdaterName) { throw 'Client and updater filenames must differ.' }
if ($ConfuserArchive -and $ReactorConsole) { throw 'Choose one release protection tool.' }
if ($ReactorEvaluation -and -not $ReactorConsole) { throw 'Specify the Reactor console executable.' }
if ($ReactorEvaluation -and $SigningKey) { throw 'Evaluation output is for local checks and cannot be signed for release.' }
$resolvedSigningKey = if ($SigningKey) { (Resolve-Path -LiteralPath $SigningKey).Path }
$resolvedPublicKey = if ($UpdatePublicKey) { (Resolve-Path -LiteralPath $UpdatePublicKey).Path }

if (-not $OutputDirectory) { $OutputDirectory = Join-Path $repo "artifacts\$PackageId-$versionText" }
if (-not [IO.Path]::IsPathRooted($OutputDirectory)) { $OutputDirectory = Join-Path $repo $OutputDirectory }
$output = [IO.Path]::GetFullPath($OutputDirectory)
if (-not $output.StartsWith($repo.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Choose an output directory under this workspace.'
}
for ($parent = Split-Path -Parent $output; $parent.Length -ge $repo.Length; $parent = Split-Path -Parent $parent) {
    if ((Test-Path -LiteralPath $parent) -and ((Get-Item -LiteralPath $parent).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'The output path cannot pass through a junction or symbolic link.'
    }
}
if (Test-Path -LiteralPath $output) { throw 'Choose a new output directory.' }
$work = Join-Path $output 'private-protection-output'
$runtime = Join-Path $work 'staged-installation'
$build = Join-Path $work 'build'
$project = Join-Path $repo 'Wow\Wow.csproj'
$buildOptions = @("-p:Version=$versionText", "-p:WowExecutableName=$ExecutableName", "-p:WowUpdaterName=$UpdaterName")
$expectedStableHash = $null
if ($WithoutStableModels -and $StableModelBundle) { throw 'Choose a stable bundle or omit it.' }
$dailyStable = Join-Path $repo '.artifacts\model-center\stable.zip'
if (!$WithoutStableModels -and !$StableModelBundle -and (Test-Path -LiteralPath $dailyStable -PathType Leaf)) {
    $StableModelBundle = $dailyStable
}
if ($StableModelBundle) {
    if ($SequencePlan -or $SequenceRollbackFrom -or $HuntTrialRoot -or $HuntPreviousRelease -or
        @($PSBoundParameters.Keys | Where-Object { $_ -like 'Hunt*Candidate' }).Count) {
        throw 'Explicit model selection or rollback requires -WithoutStableModels to avoid a conflicting overlay.'
    }
    $expectedStableHash = (Get-FileHash -LiteralPath $StableModelBundle -Algorithm SHA256).Hash
    [void][IO.Directory]::CreateDirectory($work)
    $reviewedBundle = Join-Path $work 'stable-models.zip'
    Copy-Item -LiteralPath $StableModelBundle -Destination $reviewedBundle
    $buildOptions += "-p:StableModelBundle=$reviewedBundle"
}
$sequenceProof=$null
$expectedSequenceHash=(Get-FileHash -LiteralPath (Join-Path $repo 'Wow\Core\Skills\RogueSequences.json')).Hash
if ($SequencePlan -or $SequenceRollbackFrom) {
    $sequenceProof=& (Join-Path $PSScriptRoot 'Stage-CombatSequence.ps1') -WorkDirectory $work -Plan $SequencePlan -RollbackFrom $SequenceRollbackFrom
    $expectedSequenceHash=$sequenceProof.Selected
    $buildOptions += "-p:CombatSequenceCandidate=$(Join-Path $work 'sequence\selected.json')"
}
# Verify the exact stage output against a separate receipt retained with the private run.
# The protected host check below independently checks what actually got embedded.
$huntSlots = [ordered]@{
    Loss = @('hunt-loss-v1','hunt-loss-v2')
    Exit = @('hunt-exit-v1')
    Retreat = @('hunt-retreat-v1')
    Target = @('hunt-target-v1','hunt-target-adds-v1')
    Pressure = @('hunt-pressure-v1','hunt-pressure-v2')
    Pull = @('hunt-pull-v1')
    Shift = @('hunt-shift-v1')
    Capacity = @('hunt-capacity-v1')
    Finish = @('hunt-finish-v1')
    RouteLoss = @('hunt-route-loss-v1')
    Clearance = @('hunt-clearance-v1')
    Patrol = @('hunt-patrol-v1')
    Area = @('hunt-area-v1','hunt-area-v2')
    Cycle = @('hunt-cycle-v1')
    Approach = @('hunt-approach-v1')
    SwitchRisk = @('hunt-switch-risk-v1')
    Return = @('hunt-return-v1')
    Respawn = @('hunt-respawn-v1')
    Place = @('hunt-place-v1')
    Leg = @('hunt-leg-v1')
    Trail = @('hunt-trail-v1')
    Pack = @('hunt-pack-v1')
}
if ($HuntTrialModels.Count -and !$HuntTrialRoot) { throw 'Use -HuntTrialRoot with -HuntTrialModels.' }
if ($HuntTrialRoot) {
    if ($HuntTrainingDirectory.Count -ne 1) { throw 'Specify one private training round for the selected trials.' }
    $privateRound = (Resolve-Path -LiteralPath $HuntTrainingDirectory[0]).Path
    $trialRoot = (Resolve-Path -LiteralPath $HuntTrialRoot).Path
    $selection = ConvertFrom-Json -InputObject (Get-Content -LiteralPath (Join-Path $privateRound 'private-final-models.json') -Raw)
    $results = ConvertFrom-Json -InputObject (Get-Content -LiteralPath (Join-Path $trialRoot 'results.json') -Raw)
    $selection = @($selection)
    $results = @($results)
    if (!$selection.Count -or $results.Count -ne $selection.Count) { throw 'Incomplete final test results.' }
    $roundManifest = Join-Path $privateRound 'private-training.json'
    $roundHash = (Get-FileHash -LiteralPath $roundManifest -Algorithm SHA256).Hash
    $roundInfo = Get-Content -LiteralPath $roundManifest -Raw | ConvertFrom-Json
    $snapshot = Join-Path $privateRound 'private-samples.sqlite'
    if ((Get-FileHash -LiteralPath $snapshot -Algorithm SHA256).Hash -cne $roundInfo.Snapshot -or
        (Test-Path -LiteralPath "$snapshot-wal") -or (Test-Path -LiteralPath "$snapshot-journal")) {
        throw 'Training snapshot changed.'
    }
    foreach ($slot in $huntSlots.Keys) {
        if (Get-Variable -Name "Hunt${slot}Candidate" -ValueOnly) { throw 'Use one trial selection method.' }
    }
    $chosen = @()
    for ($index=0; $index -lt $results.Count; $index++) {
        $item = $results[$index]
        $model = $selection[$index]
        $slots = @($huntSlots.Keys | Where-Object { $huntSlots[$_] -ccontains $model })
        if ($slots.Count -ne 1 -or $item.Model -cne $model) { throw 'Unexpected final test selection.' }
        if ($null -eq $item.Trial) {
            if (!$item.Rejected) { throw 'Missing final test outcome.' }
            continue
        }
        if ($item.Rejected -or $item.Trial.Round -cne $roundHash -or $item.Trial.Model -cne $model) {
            throw "Inconsistent result for $model."
        }
        if ($HuntTrialModels.Count -and $HuntTrialModels -cnotcontains $model) { continue }
        $parameter = "Hunt$($slots[0])Candidate"
        if (Get-Variable -Name $parameter -ValueOnly) { throw "Multiple models share $($slots[0])." }
        $trialDirectory = Join-Path $trialRoot $model
        $trialFile = Join-Path $trialDirectory 'trial.json'
        $verified = Get-Content -LiteralPath $trialFile -Raw | ConvertFrom-Json
        if ($verified.Version -cne $item.Trial.Version -or $verified.Round -cne $roundHash) {
            throw "Trial result changed for $model."
        }
        Set-Variable -Name $parameter -Value (Join-Path $trialDirectory "$model.json")
        $chosen += $model
    }
    if (!$chosen.Count -or ($HuntTrialModels.Count -and $chosen.Count -ne $HuntTrialModels.Count)) {
        throw 'Requested model is missing, repeated or rejected.'
    }
}
$rollbackChanges = @()
$rollbackModels = @{}
if ([bool]$HuntRollbackFrom -ne [bool]$HuntRollbackSlots.Count -or ($HuntRollbackFrom -and !$HuntPreviousRelease)) {
    throw 'Specify the current release, rollback source and model slots together.'
}
if ($HuntRollbackFrom) {
    $rollbackFile = (Resolve-Path -LiteralPath $HuntRollbackFrom).Path
    $rollback = Get-Content -LiteralPath $rollbackFile -Raw | ConvertFrom-Json
    if ($rollback.Format -ne 1 -or !$rollback.Models.Count -or
        [IO.Path]::GetFileName($rollback.Archive) -cne $rollback.Archive -or $rollback.Archive -notlike '*.zip') {
        throw 'Invalid rollback receipt.'
    }
    $rollbackZip = Join-Path (Split-Path -Parent $rollbackFile) $rollback.Archive
    if ((Get-FileHash -LiteralPath $rollbackZip -Algorithm SHA256).Hash -cne $rollback.ArchiveSha256) {
        throw 'Rollback archive changed.'
    }
    foreach ($item in $rollback.Models) {
        if (!$huntSlots.Contains($item.Slot) -or $huntSlots[$item.Slot] -cnotcontains $item.Model -or
            $rollbackModels.ContainsKey($item.Slot)) { throw 'Invalid rollback slot.' }
        $rollbackModels.Add($item.Slot,$item)
    }
}
$previousSlots = @{}
$previousRounds = @()
if ($HuntPreviousTrainingDirectory.Count -and !$HuntPreviousRelease) { throw 'Specify -HuntPreviousRelease.' }
if ($HuntPreviousRelease) {
    $priorReceipt = (Resolve-Path -LiteralPath $HuntPreviousRelease).Path
    $previous = Get-Content -LiteralPath $priorReceipt -Raw | ConvertFrom-Json
    if ($previous.Format -ne 1 -or (!$previous.Models.Count -and !$previous.Rollback.Count) -or
        [IO.Path]::GetFileName($previous.Archive) -cne $previous.Archive -or
        $previous.Archive -notlike '*.zip') { throw 'Invalid previous release.' }
    $previousZip = Join-Path (Split-Path -Parent $priorReceipt) $previous.Archive
    if ((Get-FileHash -LiteralPath $previousZip -Algorithm SHA256).Hash -cne $previous.ArchiveSha256) {
        throw 'Previous archive changed.'
    }
    if ($HuntRollbackFrom) {
        if ([version]$versionText -le [version]$previous.Client -or [version]$rollback.Client -ge [version]$previous.Client -or
            ($previous.PreviousArchiveSha256 -and $previous.PreviousArchiveSha256 -cne $rollback.ArchiveSha256)) {
            throw 'Expected an earlier rollback source and a newer client version.'
        }
        foreach ($slot in $HuntRollbackSlots) {
            if ($huntSlots.Keys -cnotcontains $slot -or $HuntRollbackSlots.Count -ne @($HuntRollbackSlots | Select-Object -Unique).Count -or
                (Get-Variable -Name "Hunt${slot}Candidate" -ValueOnly)) { throw 'Invalid or conflicting rollback selection.' }
        }
    }
    foreach ($old in $previous.Models) {
        if (!$huntSlots.Contains($old.Slot) -or $huntSlots[$old.Slot] -cnotcontains $old.Model -or
            $previousSlots.ContainsKey($old.Slot)) { throw 'Invalid previous model slot.' }
        $previousSlots.Add($old.Slot,$old)
        $oldTrial = ConvertFrom-Json -InputObject $old.TrialJson
        $oldBytes = [Text.Encoding]::UTF8.GetBytes($old.TrialJson)
        $sha = [Security.Cryptography.SHA256]::Create()
        try { $oldProof = [BitConverter]::ToString($sha.ComputeHash($oldBytes)).Replace('-','') }
        finally { $sha.Dispose() }
        if ($oldProof -cne $old.TrialSha256 -or $oldTrial.Model -cne $old.Model -or
            $oldTrial.Version -cne $old.Version) { throw 'Previous trial changed.' }
        $verifiedRound = $null
        foreach ($round in $HuntPreviousTrainingDirectory) {
            $manifest = Join-Path $round 'private-training.json'
            if (!(Test-Path -LiteralPath $manifest -PathType Leaf) -or
                (Get-FileHash -LiteralPath $manifest -Algorithm SHA256).Hash -cne $oldTrial.Round) { continue }
            $proof = Join-Path $round "validated-$($old.Model).sha256"
            $modelPath = Join-Path $round "$($old.Model).json"
            $snapshot = Join-Path $round 'private-samples.sqlite'
            $history = Get-Content -LiteralPath $manifest -Raw | ConvertFrom-Json
            if ([IO.File]::ReadAllText((Resolve-Path -LiteralPath $proof).Path) -cne $oldProof -or
                (Get-FileHash -LiteralPath $modelPath -Algorithm SHA256).Hash -cne $oldTrial.ModelSha256 -or
                (Get-FileHash -LiteralPath $snapshot -Algorithm SHA256).Hash -cne $history.Snapshot -or
                (Test-Path -LiteralPath "$snapshot-wal") -or (Test-Path -LiteralPath "$snapshot-journal")) {
                throw "Previous training evidence changed for $($old.Model)."
            }
            $verifiedRound = $round
            break
        }
        if (!$verifiedRound) { throw "Missing previous training round for $($old.Model)." }
        $previousRounds += $verifiedRound
        $parameter = "Hunt$($old.Slot)Candidate"
        if ($HuntRollbackSlots -ccontains $old.Slot) {
            $restore = $rollbackModels[$old.Slot]
            if ($restore -and ($restore.TrialSha256 -ceq $old.TrialSha256 -or $restore.Model -cne $old.Model)) {
                throw "No compatible rollback change for $($old.Slot)."
            }
            $rollbackChanges += [PSCustomObject]@{Slot=$old.Slot; From=$old.Version; To=$restore.Version}
            if (!$restore) { continue }
            $restoredTrial = ConvertFrom-Json -InputObject $restore.TrialJson
            $restoredRound = @($HuntPreviousTrainingDirectory | Where-Object {
                $manifestPath=Join-Path $_ 'private-training.json'
                (Test-Path -LiteralPath $manifestPath -PathType Leaf) -and
                    (Get-FileHash -LiteralPath $manifestPath -Algorithm SHA256).Hash -ceq $restoredTrial.Round
            })
            if ($restoredRound.Count -ne 1 -or $restoredTrial.Model -cne $restore.Model -or
                $restoredTrial.Version -cne $restore.Version) { throw 'Missing rollback evidence.' }
            $restoredManifest = Get-Content -LiteralPath (Join-Path $restoredRound[0] 'private-training.json') -Raw | ConvertFrom-Json
            $restoredSnapshot = Join-Path $restoredRound[0] 'private-samples.sqlite'
            if ((Get-FileHash -LiteralPath $restoredSnapshot -Algorithm SHA256).Hash -cne $restoredManifest.Snapshot -or
                (Test-Path -LiteralPath "$restoredSnapshot-wal") -or (Test-Path -LiteralPath "$restoredSnapshot-journal")) {
                throw 'Rollback snapshot changed.'
            }
            $modelPath=Join-Path $restoredRound[0] "$($restore.Model).json"
            $oldBytes=[Text.Encoding]::UTF8.GetBytes($restore.TrialJson)
            $previousRounds += $restoredRound[0]
        }
        if (!(Get-Variable -Name $parameter -ValueOnly)) {
            $carry = Join-Path $work "retained-$($old.Slot)"
            [void][IO.Directory]::CreateDirectory($carry)
            [IO.File]::WriteAllBytes((Join-Path $carry 'trial.json'),$oldBytes)
            $retained = Join-Path $carry "$($old.Model).json"
            Copy-Item -LiteralPath $modelPath -Destination $retained
            Set-Variable -Name $parameter -Value $retained
        }
    }
}
if ($rollbackChanges.Count -ne $HuntRollbackSlots.Count) { throw 'Unknown rollback slot in the current release.' }
$huntTrials = @()
$huntRevisions = @{}
$expectedSurveyKeyVersion = $null
foreach ($slot in $huntSlots.Keys) {
    $parameter = "Hunt${slot}Candidate"
    $candidate = Get-Variable -Name $parameter -ValueOnly
    if (!$candidate) { continue }
    $file = (Resolve-Path -LiteralPath $candidate).Path
    $trialDirectory = Split-Path -Parent $file
    $trialFile = Join-Path $trialDirectory 'trial.json'
    if (!(Test-Path -LiteralPath $trialFile -PathType Leaf)) { throw "Missing trial.json for $slot. Use TrainHunt stage first." }
    $trialBytes = [IO.File]::ReadAllBytes($trialFile)
    $trial = [Text.Encoding]::UTF8.GetString($trialBytes) | ConvertFrom-Json
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $trialHash = [BitConverter]::ToString($sha.ComputeHash($trialBytes)).Replace('-','') }
    finally { $sha.Dispose() }
    $hash = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash
    if ($trial -isnot [PSCustomObject] -or $trial.Model -isnot [string] -or
        $huntSlots[$slot] -cnotcontains $trial.Model -or $trial.Format -ne 3 -or
        $trial.Mode -cne 'shadow' -or $trial.Round -cnotmatch '^[A-F0-9]{64}$' -or
        $trial.ModelSha256 -cne $hash -or $trial.Version -cne $hash.Substring(0,16) -or
        $trial.FinalTest -lt 2 -or $trial.Covered -lt 2 -or $trial.Error -ge $trial.Baseline) {
        throw "Unverified or mismatched $slot candidate."
    }
    if ($previousSlots.ContainsKey($slot)) {
        $old = $previousSlots[$slot]
        if ($HuntRollbackSlots -ccontains $slot) {
            if ($trialHash -cne $rollbackModels[$slot].TrialSha256) { throw 'Rollback trial changed.' }
        } elseif ($trialHash -cne $old.TrialSha256) {
            $upgrade = $trial.Upgrade
            $oldTrial = ConvertFrom-Json -InputObject $old.TrialJson
            if ($trial.Model -cne $old.Model -or !$upgrade.Improved -or
                $upgrade.PreviousVersion -cne $old.Version -or $upgrade.PreviousModel -cne $oldTrial.ModelSha256 -or
                $upgrade.PreviousPackage -cne $previous.ArchiveSha256) {
                throw "Use stage-upgrade against the previous release for $slot."
            }
        }
    }
    $rounds = @($HuntTrainingDirectory) + $previousRounds
    if (!$rounds.Count) {
        $parent = Split-Path -Parent $trialDirectory
        $rounds = @($parent) + @(Get-ChildItem -LiteralPath $parent -Directory | ForEach-Object { $_.FullName })
    }
    $verified = $false
    foreach ($round in $rounds) {
        $manifest = Join-Path $round 'private-training.json'
        $proof = Join-Path $round "validated-$($trial.Model).sha256"
        if (!(Test-Path -LiteralPath $manifest -PathType Leaf) -or !(Test-Path -LiteralPath $proof -PathType Leaf)) { continue }
        if ((Get-FileHash -LiteralPath $manifest -Algorithm SHA256).Hash -cne $trial.Round) { continue }
        if ([IO.File]::ReadAllText((Resolve-Path -LiteralPath $proof).Path) -ceq $trialHash) {
            $verified = $true
            break
        }
    }
    if (!$verified) { throw "Missing or changed private receipt for $slot. Check -HuntTrainingDirectory and stage output." }
    $huntTrials += [PSCustomObject]@{
        Slot=$slot; Model=$trial.Model; Version=$trial.Version
        TrialSha256=$trialHash; TrialJson=[Text.Encoding]::UTF8.GetString($trialBytes)
    }
    if ($slot -ceq 'Loss') {
        $lossModel = Get-Content -LiteralPath $file -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($lossModel.PSObject.Properties['SurveyKeyVersion']) {
            $expectedSurveyKeyVersion = $lossModel.SurveyKeyVersion
        }
    }
    $huntRevisions[$slot] = $trial.Version
    $modelCopy = Join-Path $work "$parameter.json"
    [void][IO.Directory]::CreateDirectory($work)
    Copy-Item -LiteralPath $file -Destination $modelCopy
    if ((Get-FileHash -LiteralPath $modelCopy -Algorithm SHA256).Hash -cne $hash) { throw "Candidate changed during staging." }
    $buildOptions += "-p:$parameter=$modelCopy"
}
if (($HuntShiftCandidate -or $HuntPullCandidate) -and
    !($huntTrials | Where-Object { $_.Model -ceq 'hunt-target-adds-v1' })) {
    throw "A shift or pull candidate needs a hunt-target-adds-v1 candidate."
}
$expectedHuntRevision = $huntRevisions.Loss
$expectedExitRevision = $huntRevisions.Exit
$expectedRetreatRevision = $huntRevisions.Retreat
$expectedTargetRevision = $huntRevisions.Target
$expectedPressureRevision = $huntRevisions.Pressure
$expectedPullRevision = $huntRevisions.Pull
$expectedShiftRevision = $huntRevisions.Shift
$expectedPackRevision = $huntRevisions.Pack
$expectedFinishRevision = $huntRevisions.Finish
$expectedCapacityRevision = $huntRevisions.Capacity
$wallFile = Join-Path $work 'BuiltInWalls.json'
New-Item -ItemType Directory -Path $work -Force | Out-Null
& (Join-Path $PSScriptRoot 'Merge-RadarWalls.ps1') -RadarDirectory (Join-Path $env:LOCALAPPDATA 'WOWwow\config\radar-maps') -Destination $wallFile
$buildOptions += "-p:RadarWallFile=$wallFile"
if (-not $ReactorConsole) { $buildOptions += '-p:WowFreeReleaseProtection=true' }
$bundleRuntime = $SelfContained.IsPresent.ToString().ToLowerInvariant()
& dotnet publish $project -c Release -r win-x64 --self-contained $bundleRuntime --artifacts-path $build -o $runtime @buildOptions
if ($LASTEXITCODE -ne 0) { throw 'WOWwow publish failed.' }

# Check the actual managed assembly before either protection tool rewrites its metadata.
$clientMetadata = [Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes((Join-Path $runtime "$ExecutableName.dll")))
foreach ($marker in 'DmaAuctionScan', 'AuctionScanSettings', 'CreateScanPage', 'IAuctionBrowseSource') {
    if ($clientMetadata.Contains($marker)) { throw "Local auction scanner found in published client ($marker)." }
}
$clientMetadata = $null

if ($ReactorConsole) {
    $reactor = (Resolve-Path -LiteralPath $ReactorConsole).Path
    $main = Join-Path $runtime "$ExecutableName.dll"
    $libraries = 'Wow.Runtime.dll','Hardware.KmBox.dll','Hardware.Dma.dll' | ForEach-Object { Join-Path $runtime $_ }
    $arguments = @('-file', $main, '-files', ($libraries -join ';'),
        '-targetfile', (Join-Path $work '<AssemblyFileName>'), '-target_runtime', 'dotnet',
        '-obfuscation', '1', '-obfuscate_public_types', '0', '-exclude_fields', '1', '-exclude_properties', '1',
        '-exclude_events', '1', '-exclude_enums', '1', '-exclude_serializable_types', '1',
        '-mapping_file', '1', '-stringencryption', '1', '-virtualization', '1',
        '-virtualization_protect_other_features', '0', '-declarative_protection', '1', '-suppressildasm', '0',
        '-nodialog', '-logfile', (Join-Path $work 'reactor.log'))
    if (-not $ReactorEvaluation) { $arguments += '-licensed' }
    & $reactor @arguments
    if ($LASTEXITCODE -ne 0) { throw 'Reactor failed. See the private protection log.' }
    foreach ($original in @($main) + $libraries) {
        $protected = Join-Path $work ([IO.Path]::GetFileName($original))
        if ((Get-FileHash -LiteralPath $original).Hash -eq (Get-FileHash -LiteralPath $protected).Hash) {
            throw "Reactor did not change $original."
        }
        Copy-Item -LiteralPath $protected -Destination $original
    }
}
else {
    & (Join-Path $PSScriptRoot 'Protect-Release.ps1') -RuntimeDirectory $runtime -WorkDirectory $work `
        -ExecutableName $ExecutableName -ToolArchive $ConfuserArchive
}

Get-ChildItem -LiteralPath $runtime -Recurse -File -Filter '*.pdb' |
    ForEach-Object { Remove-Item -LiteralPath $_.FullName }
$product = [ordered]@{
    productName = $ProductName
    packageId = $PackageId
    clientExecutable = "$ExecutableName.exe"
    clientAssembly = "$ExecutableName.dll"
    installerExecutable = "$UpdaterName.exe"
    runtimeAssets = @($RuntimeAssets)
    dataRoot = if ($DataRoot) { $DataRoot } else { $null }
    requireAuthorization = $RequireAuthorization.IsPresent
    licenseServerUrl = if ($LicenseServerUrl) { $LicenseServerUrl } else { $null }
}
[IO.File]::WriteAllText((Join-Path $runtime 'product.json'), ($product | ConvertTo-Json), [Text.UTF8Encoding]::new($false))
if ($CustomerAssetsDirectory) {
    $assets = (Resolve-Path -LiteralPath $CustomerAssetsDirectory).Path
    $publicKey = Join-Path $assets 'config\license-public.pem'
    if ([IO.File]::ReadAllText($publicKey).Trim() -notmatch '^-----BEGIN PUBLIC KEY-----\s+[a-zA-Z0-9+/=\s]+-----END PUBLIC KEY-----$') {
        throw 'Expected a public license key.'
    }
    [void][IO.Directory]::CreateDirectory((Join-Path $runtime 'config'))
    Copy-Item -LiteralPath $publicKey -Destination (Join-Path $runtime 'config\license-public.pem')
    Copy-Item -LiteralPath (Join-Path $assets 'Get-WOWwow-Machine-Code.cmd') -Destination $runtime
}
Assert-EmbeddedCombatModel -AppHostPath (Join-Path $runtime "$ExecutableName.exe") `
    -BaselinePath (Join-Path $repo 'Wow\Core\Skills\RogueBaseline.json')
$installer = Join-Path $runtime "$UpdaterName.exe"
if ($RuntimeAssets.Count -gt 0) {
    & $installer --status $runtime | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Invalid runtime asset configuration.' }
    foreach ($asset in $RuntimeAssets) {
        if (-not (Test-Path -LiteralPath (Join-Path $runtime $asset) -PathType Leaf)) {
            throw "The published build is missing runtime asset $asset."
        }
    }
}
if ($UpdateManifestUrl) {
    & $installer --configure-feed $runtime $UpdateManifestUrl $resolvedPublicKey
    if ($LASTEXITCODE -ne 0) { throw 'Update feed configuration failed.' }
}
if (-not $ReactorConsole) {
    $probe = Join-Path $repo 'Wow.Updater.Tests\Wow.Updater.Tests.csproj'
    & dotnet run --project $probe -c Release --artifacts-path $build -- --probe-protected-client $runtime
    if ($LASTEXITCODE -ne 0) { throw 'The protected installation failed verification.' }
}
if ($SigningKey) {
    & $installer --package $runtime (Join-Path $output 'feed') $versionText $Commit $resolvedSigningKey
    if ($LASTEXITCODE -ne 0) { throw 'Signed update packaging failed.' }
}
Move-Item -LiteralPath $runtime -Destination (Join-Path $output 'installation')
if (-not $ReactorEvaluation) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zipName = "$PackageId-$versionText-win-x64.zip"
    $zip = Join-Path $work $zipName
    [IO.Compression.ZipFile]::CreateFromDirectory((Join-Path $output 'installation'), $zip)
    if ($huntTrials.Count -or $rollbackChanges.Count) {
        $receipt = [ordered]@{
            Format=1
            Client=$versionText
            Archive=$zipName
            ArchiveSha256=(Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash
            CreatedUtc=[DateTime]::UtcNow.ToString('o')
            Models=$huntTrials
        }
        if ($HuntPreviousRelease) { $receipt.PreviousArchiveSha256=$previous.ArchiveSha256 }
        if ($rollbackChanges.Count) {
            $receipt.RollbackSourceSha256=$rollback.ArchiveSha256
            $receipt.Rollback=$rollbackChanges
        }
        $json = ConvertTo-Json -InputObject $receipt -Depth 10
        [IO.File]::WriteAllText((Join-Path $output 'hunt-release.json'),$json)
    }
    if ($sequenceProof) {
        $sequenceProof.Format=1
        $sequenceProof.Client=$versionText
        $sequenceProof.Archive=$zipName
        $sequenceProof.ArchiveSha256=(Get-FileHash -LiteralPath $zip).Hash
        $sequenceProof.CreatedUtc=[DateTime]::UtcNow.ToString('o')
        [IO.File]::WriteAllText((Join-Path $output 'sequence-release.json'),(ConvertTo-Json -InputObject $sequenceProof))
    }
    Move-Item -LiteralPath $zip -Destination (Join-Path $output $zipName)
}
Write-Output $output
