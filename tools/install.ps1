# Compila e instala (ou atualiza) o DaeMusicas.
# Rodar em um PowerShell normal do Windows. -Force atualiza mesmo com musica tocando.
param([switch]$Force)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$app = Join-Path $env:LOCALAPPDATA 'Programs\DaeMusicas'
$exe = Join-Path $app 'DaeMusicas.exe'

$running = Get-Process DaeMusicas -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $exe }
if ($running -and -not $Force) {
    $port = 47800
    $library = Join-Path $env:APPDATA 'DaeMusicas\library.json'
    if (Test-Path -LiteralPath $library) { $port = (Get-Content -LiteralPath $library -Raw -Encoding UTF8 | ConvertFrom-Json).Settings.Port }
    $playing = $false
    try { $playing = (Invoke-RestMethod "http://127.0.0.1:$port/api/state" -TimeoutSec 2).playing } catch { }
    if ($playing) { throw 'O programa esta tocando uma musica. Pause ou use -Force.' }
}

& (Join-Path $PSScriptRoot 'build.ps1')

foreach ($process in $running) {
    Start-Process $process.Path -ArgumentList '--quit'
    $process | Wait-Process -Timeout 8 -ErrorAction SilentlyContinue
    if (-not $process.HasExited) { $process | Stop-Process -Force }
}
robocopy (Join-Path $root 'dist\DaeMusicas') $app /MIR /NFL /NDL /NJH /NJS /NP | Out-Null
if ($LASTEXITCODE -ge 8) { throw "Copia do programa falhou (robocopy $LASTEXITCODE)." }

$shell = New-Object -ComObject WScript.Shell
foreach ($folder in @([Environment]::GetFolderPath('Programs'), [Environment]::GetFolderPath('Desktop'))) {
    $link = $shell.CreateShortcut((Join-Path $folder 'DaeMusicas.lnk'))
    $link.TargetPath = $exe
    $link.WorkingDirectory = $app
    $link.Description = 'DaeMusicas - player de musicas para live'
    $link.Save()
}

if ($running) { Start-Process $exe -ArgumentList '--minimized' }
"INSTALADO em $app"
