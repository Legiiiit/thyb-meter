$ErrorActionPreference = 'Stop'
& "$PSScriptRoot\.venv\Scripts\python.exe" "$PSScriptRoot\manage.py" status
Get-PnpDevice -Class Ports -PresentOnly -ErrorAction SilentlyContinue | Select-Object Status,FriendlyName
Get-FileHash -LiteralPath (Join-Path $PSScriptRoot '..\1.07\ThybMeterManager.exe') -Algorithm SHA256 | Select-Object Hash
