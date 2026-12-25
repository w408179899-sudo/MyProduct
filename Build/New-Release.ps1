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
    [switch]$ReactorEvaluation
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
        $expected = (Get-FileHash -LiteralPath $BaselinePath -Algorithm SHA256).Hash
        $sequenceHash = (Get-FileHash -LiteralPath (Join-Path (Split-Path -Parent $BaselinePath) 'RogueSequences.json') -Algorithm SHA256).Hash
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
$wallFile = Join-Path $work 'BuiltInWalls.json'
New-Item -ItemType Directory -Path $work -Force | Out-Null
& (Join-Path $PSScriptRoot 'Merge-RadarWalls.ps1') -RadarDirectory (Join-Path $env:LOCALAPPDATA 'WOWwow\config\radar-maps') -Destination $wallFile
$buildOptions += "-p:RadarWallFile=$wallFile"
if (-not $ReactorConsole) { $buildOptions += '-p:WowFreeReleaseProtection=true' }
& dotnet publish $project -c Release -r win-x64 --self-contained false --artifacts-path $build -o $runtime @buildOptions
if ($LASTEXITCODE -ne 0) { throw 'WOWwow publish failed.' }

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
    Move-Item -LiteralPath $zip -Destination (Join-Path $output $zipName)
}
Write-Output $output
