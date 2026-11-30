param([string] $ZigPath)

$ErrorActionPreference = 'Stop'
$revision = '6b889ec8f421cbc9baccec296c582362ab917887'
$destination = Join-Path $PSScriptRoot '../Wow/Native/Casc'
$scratch = Join-Path ([IO.Path]::GetTempPath()) ('wowwow-casclib-' + [Guid]::NewGuid().ToString('N'))
$sources = Join-Path $scratch 'sources'
New-Item -ItemType Directory -Path $sources -Force | Out-Null

function Invoke-BuildCommand([string] $Command, [string[]] $Arguments) {
    & $Command @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Command exited with code $LASTEXITCODE." }
}

if (-not $ZigPath) {
    $zig = Get-Command zig.exe -ErrorAction SilentlyContinue
    if ($zig) { $ZigPath = $zig.Source }
    else {
        Invoke-BuildCommand 'npm.cmd' @('install', '--prefix', $scratch, '--no-audit', '--no-fund', '@ryoppippi/zig-win32-x64@0.14.0-dev.2456')
        $ZigPath = Join-Path $scratch 'node_modules/@ryoppippi/zig-win32-x64/zig.exe'
    }
}
$ZigPath = (Resolve-Path -LiteralPath $ZigPath).Path
Invoke-BuildCommand 'git' @('-C', $sources, 'init', '--quiet')
Invoke-BuildCommand 'git' @('-C', $sources, 'fetch', '--depth', '1', 'https://github.com/ladislav-zezula/CascLib', $revision)
Invoke-BuildCommand 'git' @('-C', $sources, 'checkout', '--quiet', '--detach', 'FETCH_HEAD')

$header = Join-Path $sources 'src/CascLib.h'
$declarations = Get-Content -LiteralPath $header -Raw
$exports = 'CascOpenStorageEx|CascCloseStorage|CascOpenFile|CascGetFileSize64|CascReadFile|CascCloseFile'
$declarations = $declarations -replace "(?m)^(bool\s+WINAPI\s+(?:$exports)\()", 'extern "C" __declspec(dllexport) $1'
Set-Content -LiteralPath $header -Value $declarations -Encoding ASCII

$object = Join-Path $scratch 'casc-c.o'
$library = Join-Path $scratch 'CascLib.dll'
Push-Location $sources
try {
    Invoke-BuildCommand $ZigPath @('cc', '-target', 'x86_64-windows-gnu', '-O2', '-w', '-Isrc', '-Isrc/zlib', '-c', 'sources-c.c', '-o', $object)
    Invoke-BuildCommand $ZigPath @('c++', '-target', 'x86_64-windows-gnu', '-O2', '-w', '-shared', '-Isrc', '-Isrc/zlib',
        '-DUNICODE', '-D_UNICODE', 'sources-cpp.cpp', $object, '-lwininet', '-lws2_32', '-o', $library)
}
finally { Pop-Location }

New-Item -ItemType Directory -Path $destination -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $sources 'LICENSE') -Destination (Join-Path $destination 'CascLib-LICENSE.txt') -Force
Copy-Item -LiteralPath $library -Destination (Join-Path $destination 'CascLib.dll') -Force
