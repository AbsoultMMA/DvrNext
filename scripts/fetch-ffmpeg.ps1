param([string]$Version = "8.1")
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$dest = Join-Path $root "third_party\ffmpeg\win-x64"
$bin = Join-Path $dest "bin"
if (Test-Path (Join-Path $bin "ffmpeg.exe")) { Write-Host "FFmpeg já está em $bin"; exit 0 }
$work = Join-Path $root "third_party\ffmpeg\.fetch"
if (Test-Path $work) { Remove-Item -Recurse -Force $work }
New-Item -ItemType Directory -Force $work | Out-Null
$url = "https://github.com/FFmpeg-Builds/FFmpeg-Builds/releases/download/latest/ffmpeg-n$Version-latest-win64-lgpl-shared-$Version.zip"
$zip = Join-Path $work "ffmpeg.zip"
Write-Host "Baixando $url"
curl.exe -L --fail --retry 3 --silent --show-error -o $zip $url
if ($LASTEXITCODE -ne 0) { throw "Falha ao baixar o FFmpeg." }
Expand-Archive -LiteralPath $zip -DestinationPath (Join-Path $work "extract") -Force
$sourceBin = Get-ChildItem (Join-Path $work "extract") -Recurse -Directory -Filter bin | Select-Object -First 1
if (-not $sourceBin) { throw "Pacote FFmpeg inesperado: pasta bin não encontrada." }
New-Item -ItemType Directory -Force $bin | Out-Null
Copy-Item (Join-Path $sourceBin.FullName "ffmpeg.exe") $bin -Force
Copy-Item (Join-Path $sourceBin.FullName "ffprobe.exe") $bin -Force
Copy-Item (Join-Path $sourceBin.FullName "*.dll") $bin -Force
$license = Get-ChildItem (Join-Path $work "extract") -Recurse -File -Filter "LICENSE.txt" | Select-Object -First 1
if ($license) { Copy-Item $license.FullName (Join-Path $dest "LICENSE.txt") -Force }
Remove-Item -Recurse -Force $work
Write-Host "FFmpeg $Version (LGPL shared) instalado em $bin"
