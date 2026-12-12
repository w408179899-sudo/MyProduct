param(
    [Parameter(Mandatory)] [string]$RuntimeDirectory,
    [Parameter(Mandatory)] [string]$WorkDirectory,
    [Parameter(Mandatory)] [string]$ExecutableName,
    [string]$ToolArchive
)

$ErrorActionPreference = 'Stop'
$toolHash = '4aedfb0d500a83261aa3d00c7983ad5f8406a0f7b27cf064eabf7a5b5b0417db'
if (-not $ToolArchive) {
    $cache = Join-Path (Split-Path -Parent $PSScriptRoot) 'artifacts\build-tools'
    $ToolArchive = Join-Path $cache 'ConfuserExNG-1.4.0.zip'
    if (-not (Test-Path -LiteralPath $ToolArchive)) {
        $download = Join-Path $WorkDirectory 'ConfuserExNG-1.4.0.zip'
        $toolUri = 'https://github.com/uxmanz/ConfuserExNG/releases/download/v1.4.0/ConfuserEx_bin.zip'
        & curl.exe --fail --silent --show-error --location --retry 2 --max-time 120 $toolUri --output $download
        if ($LASTEXITCODE -ne 0 -or (Get-FileHash -LiteralPath $download).Hash -ne $toolHash) {
            throw 'The ConfuserExNG download failed or did not match the pinned release.'
        }
        [void][IO.Directory]::CreateDirectory($cache)
        try { [IO.File]::Move($download, $ToolArchive) }
        catch [IO.IOException] { if (-not (Test-Path -LiteralPath $ToolArchive -PathType Leaf)) { throw } }
    }
}
if ((Get-FileHash -LiteralPath $ToolArchive).Hash -ne $toolHash) {
    throw 'The archive does not match the pinned ConfuserExNG release.'
}

$toolDirectory = Join-Path $WorkDirectory 'tool'
Expand-Archive -LiteralPath $ToolArchive -DestinationPath $toolDirectory
$tool = Join-Path $toolDirectory 'Confuser.CLI.exe'
$protectedDirectory = Join-Path $WorkDirectory 'protected'
$assemblies = @("$ExecutableName.dll", 'Wow.Runtime.dll', 'Hardware.Dma.dll', 'Hardware.KmBox.dll', 'SkillScheduling.dll')
[xml]$configuration = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'ReleaseProtection.crproj') -Raw
$project = $configuration.DocumentElement
$project.SetAttribute('baseDir', $RuntimeDirectory)
$project.SetAttribute('outputDir', $protectedDirectory)
foreach ($assembly in $assemblies) {
    $module = $configuration.CreateElement('module', $project.NamespaceURI)
    $module.SetAttribute('path', $assembly)
    [void]$project.AppendChild($module)
}
$configurationPath = Join-Path $WorkDirectory 'release.crproj'
$configuration.Save($configurationPath)

$log = Join-Path $WorkDirectory 'protection.log'
& $tool -n $configurationPath > $log
if ($LASTEXITCODE -ne 0) { throw "Release protection failed. See $log" }
foreach ($assembly in $assemblies) {
    $original = Join-Path $RuntimeDirectory $assembly
    $protected = Join-Path $protectedDirectory $assembly
    if ((Get-FileHash -LiteralPath $original).Hash -eq (Get-FileHash -LiteralPath $protected).Hash) {
        throw "Release protection did not change $assembly."
    }
    Copy-Item -LiteralPath $protected -Destination $original
}
