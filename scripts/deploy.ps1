param(
    [string]$GameDir = "D:\SteamLibrary\steamapps\common\Sultan's Game"
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$csproj = Join-Path $repoRoot "src\ModGalleryLoader\ModGalleryLoader.csproj"

if (-not (Test-Path (Join-Path $GameDir "BepInEx\interop\Game.dll"))) {
    throw "Missing $GameDir\BepInEx\interop\Game.dll. Install BepInEx 6 IL2CPP and launch the game once to generate interop assemblies."
}

Write-Host "Building ModGalleryLoader v1.0.0 against: $GameDir"
dotnet build $csproj -c Release -nr:false -p:UseSharedCompilation=false -p:GameDir="$GameDir"
if ($LASTEXITCODE -ne 0) {
    throw "dotnet build failed with exit code $LASTEXITCODE"
}

$builtDll = Join-Path $repoRoot "src\ModGalleryLoader\bin\Release\net6.0\ModGalleryLoader.dll"
$dstDir = Join-Path $GameDir "BepInEx\plugins\ModGalleryLoader"
New-Item -ItemType Directory -Path $dstDir -Force | Out-Null
Copy-Item $builtDll -Destination (Join-Path $dstDir "ModGalleryLoader.dll") -Force

Write-Host "Deployed to: $(Join-Path $dstDir 'ModGalleryLoader.dll')"
