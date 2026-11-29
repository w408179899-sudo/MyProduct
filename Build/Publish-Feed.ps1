param(
    [Parameter(Mandatory)] [string]$ReleaseFeed,
    [Parameter(Mandatory)] [string]$WebDirectory
)

$ErrorActionPreference = 'Stop'
$source = (Resolve-Path -LiteralPath $ReleaseFeed).Path
$destination = [IO.Path]::GetFullPath($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($WebDirectory))
if ($source.TrimEnd('\') -ieq $destination.TrimEnd('\')) { throw 'Choose a distinct publishing directory.' }
$manifestPath = Join-Path $source 'latest.json'
$signed = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
$payload = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($signed.payload)) | ConvertFrom-Json
if ($payload.package -notmatch '^[A-Za-z0-9][A-Za-z0-9._-]*-update-[0-9.]+\.zip$') {
    throw 'The signed manifest contains an invalid package filename.'
}
$package = Get-Item -LiteralPath (Join-Path $source $payload.package)
if ($package.Length -ne $payload.packageSize -or (Get-FileHash -LiteralPath $package.FullName).Hash -ine $payload.packageSha256) {
    throw 'The package does not match the manifest.'
}
New-Item -ItemType Directory -Path $destination -Force | Out-Null

function Copy-Atomically([string]$SourceFile, [string]$DestinationFile, [switch]$Replace) {
    $temp = Join-Path $destination ('.wow-publish-' + [Guid]::NewGuid().ToString('N') + '.tmp')
    try {
        Copy-Item -LiteralPath $SourceFile -Destination $temp
        if ($Replace -and [IO.File]::Exists($DestinationFile)) {
            [IO.File]::Replace($temp, $DestinationFile, [NullString]::Value)
        }
        else { [IO.File]::Move($temp, $DestinationFile) }
    }
    finally { if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp } }
}

# A manifest is committed only after its immutable ZIP is fully available.
$published = Join-Path $destination $package.Name
if (Test-Path -LiteralPath $published) {
    if ((Get-FileHash -LiteralPath $published).Hash -ine $payload.packageSha256) {
        throw 'That version already exists with different content.'
    }
}
else { Copy-Atomically $package.FullName $published }
Copy-Atomically $manifestPath (Join-Path $destination 'latest.json') -Replace
Write-Output (Join-Path $destination 'latest.json')
