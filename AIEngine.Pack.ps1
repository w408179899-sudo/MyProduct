param(
    [switch]$Offline,
    [string]$Destination,
    [string]$Version = ("1.0.0-local." + [DateTime]::UtcNow.ToString('yyyyMMddHHmmssfff'))
)
$ErrorActionPreference = 'Stop'
function Invoke-PackageDotnet {
    & dotnet @args
    if ($LASTEXITCODE -ne 0) { throw "dotnet failed ($LASTEXITCODE) $args" }
}
Push-Location $PSScriptRoot
try {
    if ($Version -notmatch '^\d+\.\d+\.\d+-local\.\d+$') { throw 'Expected a local package version' }
    if (!$Destination) { $Destination = "artifacts/packages/$Version" }
    if (Test-Path -LiteralPath $Destination) { throw 'Choose a new package directory' }
    $root = (New-Item -ItemType Directory -Path $Destination).FullName
    $feed = (New-Item -ItemType Directory -Path "$root/feed").FullName
    $consumer = (New-Item -ItemType Directory -Path "$root/consumer").FullName
    $restore = @()
    if ($Offline) { $restore = @('--source',"$HOME/.nuget/packages",'-p:NuGetAudit=false') }
    Invoke-PackageDotnet restore AIEngine.sln --locked-mode @restore -v:q
    Invoke-PackageDotnet build AIEngine.sln --no-restore -c Release -v:q
    foreach ($project in 'Core','Host','Runtime','Data','Adapters.Wow') {
        Invoke-PackageDotnet pack "AIEngine.$project" -c Release --no-build --no-restore "-p:PackageVersion=$Version" --output $feed -v:q
    }
    $packs = @(Get-ChildItem -LiteralPath $feed -Filter '*.nupkg')
    if ($packs.Count -ne 5) { throw 'Missing SDK package' }
    $packs | ForEach-Object { [ordered]@{file=$_.Name; sha256=(Get-FileHash -LiteralPath $_.FullName).Hash} } |
        ConvertTo-Json | Set-Content -Encoding utf8 -LiteralPath "$root/packages.json"
    $template = Get-Content AIEngine.Consumer/Consumer.csproj.in -Raw -Encoding UTF8
    [IO.File]::WriteAllText("$consumer/Consumer.csproj",$template.Replace('@VERSION@',$Version))
    Copy-Item AIEngine.Consumer/Program.cs $consumer
    $external = if ($Offline) { "$HOME/.nuget/packages" } else { "https://api.nuget.org/v3/index.json" }
    $escaped = [Security.SecurityElement]::Escape($external)
    [IO.File]::WriteAllText("$consumer/NuGet.Config",@"
<configuration>
  <packageSources><clear/><add key="engine" value="../feed"/><add key="dependencies" value="$escaped"/></packageSources>
  <packageSourceMapping>
    <packageSource key="engine"><package pattern="AIEngine.*"/></packageSource>
    <packageSource key="dependencies"><package pattern="*"/></packageSource>
  </packageSourceMapping>
</configuration>
"@)
    $config = @('--configfile',"$consumer/NuGet.Config",'--packages',"$root/restore")
    if ($Offline) { $config += '-p:NuGetAudit=false' }
    Invoke-PackageDotnet restore "$consumer/Consumer.csproj" @config -v:q
    Invoke-PackageDotnet build "$consumer/Consumer.csproj" --no-restore -c Release -v:q
    $bin = "$consumer/bin/Release/net8.0"
    $references = @(Get-ChildItem -LiteralPath $bin -Filter 'AIEngine.*.dll' | Sort-Object Name | Select-Object -ExpandProperty Name)
    if (($references -join ',') -ne 'AIEngine.Core.dll,AIEngine.Host.dll') { throw 'Unexpected engine dependency' }
    $proof = Invoke-PackageDotnet "$bin/Consumer.dll" "$root/ledger" | ConvertFrom-Json
    if ($proof.level -ne 'Off' -or $proof.Done -ne 1 -or $proof.Selected -ne 'first') { throw 'Consumer failed' }
    Write-Output "PASS local SDK $Version $feed"
} finally { Pop-Location }
