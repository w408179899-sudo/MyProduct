param(
    [Parameter(Mandatory)] [string]$WorkDirectory,
    [string]$Plan,
    [string]$RollbackFrom
)
$ErrorActionPreference='Stop'
if ([bool]$Plan -eq [bool]$RollbackFrom) { throw 'Select one sequence comparison plan or rollback release.' }
$directory=Join-Path $WorkDirectory 'sequence'
if (Test-Path -LiteralPath $directory) { throw 'Sequence staging requires a new directory.' }
[void][IO.Directory]::CreateDirectory($directory)
function Copy-SequenceModel([string]$Source,[string]$Destination,[string]$Hash) {
    if ($Hash -cnotmatch '^[A-F0-9]{64}$') { throw 'Invalid sequence model digest.' }
    [IO.File]::Copy($Source,$Destination,$false)
    if ((Get-FileHash -LiteralPath $Destination).Hash -cne $Hash) { throw 'Sequence model changed during staging.' }
}
$selected=Join-Path $directory 'selected.json'
$previous=Join-Path $directory 'previous.json'
$reportFile=Join-Path $directory 'comparison.json'
if ($Plan) {
    $planFile=(Resolve-Path -LiteralPath $Plan).Path
    $planRoot=[IO.Path]::GetDirectoryName($planFile)
    $planHash=(Get-FileHash -LiteralPath $planFile).Hash
    $inputs=ConvertFrom-Json -InputObject ([IO.File]::ReadAllText($planFile))
    $tools=Join-Path $directory 'trainer'
    & dotnet build (Join-Path $PSScriptRoot 'TrainRogue\TrainRogue.csproj') -c Release --artifacts-path (Join-Path $directory 'obj') -o $tools -p:NuGetAudit=false -v:q | Out-Host
    if ($LASTEXITCODE) { throw 'Failed to build the sequence validator.' }
    $trainer=Join-Path $tools 'TrainRogue.dll'
    $json=& dotnet $trainer --sequence-compare $planFile
    if ($LASTEXITCODE -ne 0) { throw 'Sequence comparison failed or requires review. Run --sequence-compare for details.' }
    $result=ConvertFrom-Json -InputObject $json
    if ($result.NeedsReview -ne $false -or $result.Unlinked -ne 0 -or $result.Customers.Count -lt 2 -or
        $result.ByStep.ChangeMs -ge 0 -or $result.ByPrefix.ChangeMs -ge 0 -or $result.ByCustomerChangeMs -ge 0 -or
        $result.Current -ceq $result.Candidate -or (Get-FileHash -LiteralPath $planFile).Hash -cne $planHash) {
        throw 'Missing or inconsistent sequence comparison.'
    }
    Copy-SequenceModel ([IO.Path]::Combine($planRoot,$inputs.Current.Model)) $previous $result.Current
    Copy-SequenceModel ([IO.Path]::Combine($planRoot,$inputs.Candidate.Model)) $selected $result.Candidate
    [IO.File]::WriteAllText($reportFile,$json)
    $proof=[ordered]@{
        Action='candidate'
        Current=$result.Current
        Selected=$result.Candidate
        TrainerSha256=(Get-FileHash -LiteralPath $trainer).Hash
        PlanSha256=$planHash
        ComparisonSha256=(Get-FileHash -LiteralPath $reportFile).Hash
    }
}
else {
    $release=(Resolve-Path -LiteralPath $RollbackFrom).Path
    $receiptFile=Join-Path $release 'sequence-release.json'
    $receipt=ConvertFrom-Json -InputObject ([IO.File]::ReadAllText($receiptFile))
    if ($receipt.Format -ne 1 -or $receipt.Action -cne 'candidate' -or
        $receipt.Archive -notmatch '^[a-zA-Z0-9._-]+\.zip$' -or
        (Get-FileHash -LiteralPath (Join-Path $release $receipt.Archive)).Hash -cne $receipt.ArchiveSha256) {
        throw 'Invalid sequence release or changed archive.'
    }
    $source=Join-Path $release 'private-protection-output\sequence'
    $original=Join-Path $source 'comparison.json'
    $result=ConvertFrom-Json -InputObject ([IO.File]::ReadAllText($original))
    if ((Get-FileHash -LiteralPath $original).Hash -cne $receipt.ComparisonSha256 -or
        $result.NeedsReview -ne $false -or $result.Current -cne $receipt.Current -or $result.Candidate -cne $receipt.Selected) {
        throw 'Invalid sequence rollback evidence.'
    }
    Copy-SequenceModel (Join-Path $source 'previous.json') $selected $receipt.Current
    Copy-SequenceModel (Join-Path $source 'selected.json') $previous $receipt.Selected
    $proof=[ordered]@{
        Action='rollback'
        Current=$receipt.Selected
        Selected=$receipt.Current
        SourceReceiptSha256=(Get-FileHash -LiteralPath $receiptFile).Hash
    }
}
return $proof
