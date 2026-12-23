param(
    [ValidateSet('Debug', 'Release')] [string]$Configuration = 'Release',
    [string]$OldClientDirectory,
    [string]$NewClientDirectory
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if ([bool]$OldClientDirectory -ne [bool]$NewClientDirectory) {
    throw 'Provide both client directories to run the signed upgrade scenario.'
}
if ($OldClientDirectory) {
    $OldClientDirectory = (Resolve-Path -LiteralPath $OldClientDirectory).Path
    $NewClientDirectory = (Resolve-Path -LiteralPath $NewClientDirectory).Path
}

Push-Location -LiteralPath $root
try {
    & dotnet restore WOWwow.sln --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Restore failed.' }
    & dotnet build WOWwow.sln -c $Configuration --no-restore --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
    foreach ($project in @('DecisionPlanning.Tests', 'Wow.Tests', 'Hardware.Dma.Tests', 'Hardware.KmBox.Tests', 'SkillScheduling.Tests')) {
        & dotnet run --project $project -c $Configuration --no-build
        if ($LASTEXITCODE -ne 0) { throw "$project failed." }
    }
    & dotnet run --project Wow.Updater.Tests -c $Configuration --no-build -- --probe-client "Wow\bin\$Configuration\net8.0-windows"
    if ($LASTEXITCODE -ne 0) { throw 'Updater tests or apphost probe failed.' }
    if ($OldClientDirectory) {
        & dotnet run --project Wow.Updater.Tests -c $Configuration --no-build -- --upgrade-client $OldClientDirectory $NewClientDirectory
        if ($LASTEXITCODE -ne 0) { throw 'Signed upgrade scenario failed.' }
    }
}
finally { Pop-Location }
