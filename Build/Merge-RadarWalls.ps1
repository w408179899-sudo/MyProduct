param(
    [Parameter(Mandatory)] [string]$RadarDirectory,
    [Parameter(Mandatory)] [string]$Destination
)
$ErrorActionPreference = 'Stop'
$source = Join-Path $PSScriptRoot '..\Wow\Core\Radar\BuiltInWalls.json'
$sheets = [ordered]@{}

function Get-WallPoint($point) {
    if ($null -eq $point.x -or $null -eq $point.y -or $null -eq $point.z) { throw 'Missing wall coordinate.' }
    $x = [decimal]$point.x
    $y = [decimal]$point.y
    $z = [decimal]$point.z
    if ([Math]::Abs($x) -ge 17067 -or [Math]::Abs($y) -ge 17067 -or [Math]::Abs($z) -ge 20000) {
        throw 'Wall coordinate outside map bounds.'
    }
    return [ordered]@{ x = $x; y = $y; z = $z }
}

function Add-WallSheet($sheet) {
    $build = [int]$sheet.clientBuild
    $map = [uint32]$sheet.mapId
    $id = "$build-$map"
    if (!$sheets.Contains($id)) { $sheets[$id] = [ordered]@{} }
    $walls = $sheets[$id]
    foreach ($group in 'removedBuiltInWalls','walls') {
        foreach ($line in $sheet.$group) {
            $a = Get-WallPoint $line.start
            $b = Get-WallPoint $line.end
            if ($a.x -eq $b.x -and $a.y -eq $b.y) { throw "Invalid wall on $id" }
            $value = [ordered]@{ start = $a; end = $b }
            if ($a.x -gt $b.x -or ($a.x -eq $b.x -and $a.y -gt $b.y)) { $a,$b = $b,$a }
            $key = (@($a.x,$a.y,$a.z,$b.x,$b.y,$b.z) | ForEach-Object { $_.ToString('G29', [cultureinfo]::InvariantCulture) }) -join ','
            if ($group -eq 'removedBuiltInWalls') { $walls.Remove($key) }
            elseif (!$walls.Contains($key)) { $walls[$key] = $value }
        }
    }
}

foreach ($sheet in (Get-Content -LiteralPath $source -Raw -Encoding UTF8 | ConvertFrom-Json)) { Add-WallSheet $sheet }
if (Test-Path -LiteralPath $RadarDirectory -PathType Container) {
    foreach ($file in Get-ChildItem -LiteralPath $RadarDirectory -File -Filter '*.json' | Sort-Object Name) {
        if ($file.BaseName -notmatch '^\d+-\d+$') { continue }
        $sheet = Get-Content -LiteralPath $file.FullName -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($file.BaseName -ne "$($sheet.clientBuild)-$($sheet.mapId)") { throw "Mismatched map in $file" }
        Add-WallSheet $sheet
    }
}
$result = @(foreach ($id in $sheets.Keys) {
    if ($sheets[$id].Count -eq 0) { continue }
    $build,$map = $id.Split('-')
    [ordered]@{ clientBuild = [int]$build; mapId = [uint32]$map; walls = @($sheets[$id].Values) }
})
$json = ConvertTo-Json -InputObject $result -Depth 8 -Compress
[IO.File]::WriteAllText([IO.Path]::GetFullPath($Destination), $json, [Text.UTF8Encoding]::new($false))
