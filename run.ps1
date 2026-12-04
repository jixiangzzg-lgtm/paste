$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$app = Join-Path $root 'bin\PasteTool.exe'
if (-not (Test-Path $app)) { & (Join-Path $root 'build.ps1') | Out-Null }
Start-Process -FilePath $app
