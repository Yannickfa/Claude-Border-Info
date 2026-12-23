# Baut dist\ClaudeRand.exe mit dem in Windows enthaltenen C#-Compiler. Es wird nichts heruntergeladen.
param([string]$OutDir = "$PSScriptRoot\dist")
$ErrorActionPreference = 'Stop'
$csc  = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$dist = $OutDir
New-Item -ItemType Directory -Force $dist | Out-Null

& $csc /nologo /target:winexe /optimize+ /codepage:65001 "/out:$dist\ClaudeRand.exe" `
    "/win32manifest:$PSScriptRoot\app.manifest" "/win32icon:$PSScriptRoot\icon.ico" `
    /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Web.Extensions.dll `
    "$PSScriptRoot\ClaudeRand.cs" | Out-Host
if ($LASTEXITCODE -ne 0) { throw 'Bauen fehlgeschlagen.' }
Get-ChildItem $dist -Filter *.exe | Select-Object Name, Length
