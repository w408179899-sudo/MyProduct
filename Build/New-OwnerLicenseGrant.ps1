param(
    [Parameter(Mandatory)] [string]$DeviceHash,
    [Parameter(Mandatory)] [string]$PrivateKey,
    [Parameter(Mandatory)] [string]$GrantFile,
    [string]$PackageId = 'WOWwow'
)

$ErrorActionPreference = 'Stop'
$project = Join-Path (Split-Path -Parent $PSScriptRoot) 'Wow.Tools\Wow.Tools.csproj'
& dotnet run --project $project -c Release -- license-grant $PackageId $DeviceHash $PrivateKey $GrantFile
if ($LASTEXITCODE -ne 0) { throw 'License grant creation failed.' }
