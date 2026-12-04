$ErrorActionPreference = 'Stop'
& "$PSScriptRoot\.venv\Scripts\python.exe" "$PSScriptRoot\scripts\configure_codex.py" --remove
if ($LASTEXITCODE -ne 0) { throw 'MCP removal failed' }
Write-Output 'Codex registration removed. Project, original software, backups, data and any running collection are retained.'
