# Baut dist\ClaudeRand.exe und dist\ClaudeRand-Setup.exe mit dem in Windows enthaltenen C#-Compiler.
param([string]$OutDir = "$PSScriptRoot\dist")
$ErrorActionPreference = 'Stop'
$csc  = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$dist = $OutDir
New-Item -ItemType Directory -Force $dist | Out-Null

function Invoke-Csc([string[]]$Options) {
    & $csc /nologo /target:winexe /optimize+ /codepage:65001 "/win32manifest:$PSScriptRoot\app.manifest" `
        /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Web.Extensions.dll @Options | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'Bauen fehlgeschlagen.' }
}

Invoke-Csc "/out:$dist\ClaudeRand.exe", "$PSScriptRoot\ClaudeRand.cs"
Invoke-Csc "/out:$dist\ClaudeRand-Setup.exe", "/resource:$dist\ClaudeRand.exe,ClaudeRand.exe", "$PSScriptRoot\Setup.cs"
Get-ChildItem $dist -Filter *.exe | Select-Object Name, Length
