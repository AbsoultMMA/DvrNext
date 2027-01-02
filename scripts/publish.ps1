param([string]$Runtime = "win-x64", [string]$Version = "0.56.0")
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root
if (-not (Test-Path "third_party\ffmpeg\win-x64\bin\ffmpeg.exe")) { & (Join-Path $PSScriptRoot "fetch-ffmpeg.ps1") }
dotnet test "tests\DvrNext.Tests\DvrNext.Tests.csproj" -c Release --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "Os testes falharam; publicação cancelada." }
$out = Join-Path $root "dist\DvrNext-$Version-$Runtime"
if (Test-Path $out) { Remove-Item -Recurse -Force $out }
dotnet publish "src\DvrNext.App\DvrNext.App.csproj" -c Release -r $Runtime --self-contained true -p:DebugType=None -p:DebugSymbols=false -o $out --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "A publicação falhou." }
foreach ($name in @("README.md", "LICENSE", "THIRD-PARTY.md", "NOTICE.md")) { if (Test-Path (Join-Path $root $name)) { Copy-Item (Join-Path $root $name) $out -Force } }
if (Test-Path (Join-Path $root "docs")) { Copy-Item (Join-Path $root "docs") $out -Recurse -Force }
$zipPath = Join-Path $root "dist\DvrNext-$Version-$Runtime.zip"
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
Compress-Archive -Path (Join-Path $out "*") -DestinationPath $zipPath -CompressionLevel Optimal
$hash = (Get-FileHash $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
[IO.File]::WriteAllText("$zipPath.sha256", "$hash  $(Split-Path -Leaf $zipPath)`n")
Write-Host "Pacote: $zipPath"
Write-Host ("Tamanho: {0:N1} MB" -f ((Get-Item $zipPath).Length / 1MB))
