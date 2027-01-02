$ErrorActionPreference = "Stop"
$output = Join-Path $PSScriptRoot "..\..\.artifacts\HardwareInfo"
New-Item -ItemType Directory -Force -Path $output | Out-Null
& "$env:windir\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /define:TESTPROFILE /target:winexe /optimize+ /platform:anycpu /codepage:65001 /r:System.Management.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll "/out:$output\HardwareTest.exe" "$PSScriptRoot\HardwareInfo.cs" "$PSScriptRoot\TestProfile.cs"
exit $LASTEXITCODE
