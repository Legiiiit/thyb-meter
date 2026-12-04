param([string]$Python = '', [switch]$NoCodex)
$ErrorActionPreference = 'Stop'
$projectRoot = $PSScriptRoot
if (-not (Test-Path -LiteralPath "$projectRoot\.venv\Scripts\python.exe")) {
    if (-not $Python) { $Python = Join-Path $env:USERPROFILE 'Documents\nxmcp\.python312\python.exe' }
    if (-not (Test-Path -LiteralPath $Python)) { throw 'Pass -Python with an installed Python 3.12 executable.' }
    & $Python -c "import sys; assert sys.version_info[:2] == (3,12), 'Python 3.12 required'"
    if ($LASTEXITCODE -ne 0) { throw 'Python version check failed' }
    & $Python -m venv "$projectRoot\.venv"
    if ($LASTEXITCODE -ne 0) { throw 'venv creation failed' }
}
& "$projectRoot\.venv\Scripts\python.exe" -m pip install -r "$projectRoot\requirements.lock"
if ($LASTEXITCODE -ne 0) { throw 'Dependency install failed' }
& "$projectRoot\bridge\build.ps1"
if (-not $NoCodex) {
    & "$projectRoot\.venv\Scripts\python.exe" "$projectRoot\scripts\configure_codex.py"
    if ($LASTEXITCODE -ne 0) { throw 'Codex registration failed' }
}
Write-Output 'Installed. Launch explicitly with launch.ps1. Acquisition is not started by installation.'
