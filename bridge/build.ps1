param([string]$OutputPath)
$ErrorActionPreference = 'Stop'
$buildRoot = $PSScriptRoot
New-Item -ItemType Directory -Force -Path (Join-Path $buildRoot 'bin') | Out-Null
$compilerPath = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe'
if (-not $OutputPath) { $OutputPath = Join-Path $buildRoot 'bin\MeterBridge.exe' }
& $compilerPath /nologo /target:exe /platform:x86 /optimize+ /out:$OutputPath /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:System.Data.dll /reference:System.Core.dll /reference:System.Web.Extensions.dll /reference:System.Windows.Forms.DataVisualization.dll "$buildRoot\MeterBridge.cs" "$buildRoot\SerialReconnect.cs" "$buildRoot\ThteTransport.cs"
if ($LASTEXITCODE -ne 0) { throw 'Bridge compilation failed' }
