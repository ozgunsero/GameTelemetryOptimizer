<#
  Tek dosyalık release exe'si üretir:  release\GameTelemetryOptimizer-v<sürüm>-win-x64.exe
  .NET kurulu olmayan Windows 10/11 x64 bilgisayarlarda doğrudan çalışır.
  release\ klasöründeki diğer dosyalara (ör. before-after.html) dokunulmaz; yalnızca önceki exe değiştirilir.

  Kullanım (depo kökünde):  .\build-release.ps1
#>
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$releaseDir = Join-Path $root 'release'
$staging = Join-Path $root 'obj\release-staging'

# Sürüm tek yerden: Directory.Build.props
$version = ([xml](Get-Content (Join-Path $root 'Directory.Build.props') -Raw)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1

if (Test-Path $staging) { Remove-Item $staging -Recurse -Force }

# Proje net10 + net11 hedeflediği için hedef açıkça verilir (LTS sürümü: net10.0).
# DebugType=none komut satırından verilir ki alt projelerin .pdb dosyaları da çıktıya düşmesin.
dotnet publish (Join-Path $root 'src\GameOptimizer.App') -f net10.0-windows -p:PublishProfile=SingleFile `
    -p:DebugType=none -p:DebugSymbols=false "-p:PublishDir=$staging\" -nologo -v q
if ($LASTEXITCODE -ne 0) { throw "dotnet publish başarısız (kod $LASTEXITCODE)" }

$files = Get-ChildItem $staging -File
if ($files.Count -ne 1) { throw "Tek dosya bekleniyordu, $($files.Count) dosya oluştu: $($files.Name -join ', ')" }

New-Item -ItemType Directory -Force $releaseDir | Out-Null
Get-ChildItem $releaseDir -Filter 'GameTelemetryOptimizer*.exe' -File | Remove-Item -Force
$target = Join-Path $releaseDir "GameTelemetryOptimizer-v$version-win-x64.exe"
Move-Item $files[0].FullName $target
Remove-Item $staging -Recurse -Force

$hash = (Get-FileHash $target -Algorithm SHA256).Hash
Write-Host ""
Write-Host "Release hazır: $target"
Write-Host ("Boyut : {0:N1} MB" -f ((Get-Item $target).Length / 1MB))
Write-Host "SHA256: $hash"
