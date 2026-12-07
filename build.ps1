$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$output = Join-Path $root 'bin'
New-Item -ItemType Directory -Force -Path $output | Out-Null
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $compiler)) { throw 'Windows .NET Framework 4.x C# compiler not found.' }
$app = Join-Path $output 'PasteTool.exe'
$source = Join-Path $root 'PasteTool.cs'
& $compiler /nologo /target:winexe /optimize+ "/out:$app" /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:System.Web.Extensions.dll /reference:System.Net.Http.dll $source
if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }
Write-Output $app
