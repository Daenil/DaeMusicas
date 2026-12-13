# Compila o programa para dist\DaeMusicas
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$dist = Join-Path $root 'dist'

dotnet publish (Join-Path $root 'src\DaeMusicas\DaeMusicas.csproj') -c Release -o (Join-Path $dist 'DaeMusicas') --nologo
if ($LASTEXITCODE -ne 0) { throw 'A compilacao do programa falhou.' }
"Pronto: $dist"
