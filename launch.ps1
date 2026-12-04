$ErrorActionPreference = 'Stop'
& "$PSScriptRoot\.venv\Scripts\python.exe" "$PSScriptRoot\manage.py" launch
if ($LASTEXITCODE -ne 0) { throw 'Bridge launch failed; inspect state\launcher.log' }
