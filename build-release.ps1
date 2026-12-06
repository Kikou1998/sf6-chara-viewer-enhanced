<#
.SYNOPSIS
  Builds the ready-to-run release zip: release/SF6ModViewer-<version>-win-x64.zip

.DESCRIPTION
  Publishes src/SF6Viewer.App as a self-contained single-file win-x64 program,
  then packs it the same way the original project does:
    SF6ModViewer.exe, cimgui.dll, glfw3.dll, LICENSE.txt, README.txt

.EXAMPLE
  .\build-release.ps1

.EXAMPLE
  # .NET 10 SDK not on PATH, and NuGet packages are in a local folder:
  .\build-release.ps1 -Dotnet D:\dotnet10\dotnet.exe -Source D:\nugetpkgs
#>
param(
    [string]$Dotnet = 'dotnet',
    [string]$Version = '',
    [string]$Source = '',        # optional local NuGet package folder (offline builds)
    [string]$OutDir = 'release'
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$proj = Join-Path $root 'src/SF6Viewer.App/SF6Viewer.App.csproj'

if (-not $Version) {
    [xml]$csproj = Get-Content $proj
    $Version = @($csproj.Project.PropertyGroup.Version)[0]
}
if (-not $Version) { throw 'Could not read <Version> from SF6Viewer.App.csproj' }

Write-Host "Building SF6 Mod Viewer $Version (win-x64)" -ForegroundColor Cyan

$publish = Join-Path $root 'out/publish'
Remove-Item $publish -Recurse -Force -ErrorAction SilentlyContinue

$dotnetArgs = @(
    'publish', $proj,
    '-c', 'Release',
    '-r', 'win-x64',
    '--self-contained',
    '-p:PublishSingleFile=true',
    '-p:IncludeNativeLibrariesForSelfExtract=false',
    "-p:Version=$Version",
    '-o', $publish
)
if ($Source) { $dotnetArgs += @('--source', $Source) }

& $Dotnet @dotnetArgs
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

$stage = Join-Path $root "out/SF6ModViewer-$Version-win-x64"
Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Path $stage -Force | Out-Null

Copy-Item (Join-Path $publish 'SF6Viewer.App.exe') (Join-Path $stage 'SF6ModViewer.exe')
Copy-Item (Join-Path $publish 'cimgui.dll') $stage
Copy-Item (Join-Path $publish 'glfw3.dll') $stage
Copy-Item (Join-Path $root 'packaging/README.txt') $stage
Copy-Item (Join-Path $root 'LICENSE') (Join-Path $stage 'LICENSE.txt')

New-Item -ItemType Directory -Path (Join-Path $root $OutDir) -Force | Out-Null
$zip = Join-Path $root "$OutDir/SF6ModViewer-$Version-win-x64.zip"
Remove-Item $zip -Force -ErrorAction SilentlyContinue
Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zip

$info = Get-Item $zip
Write-Host ''
Write-Host "zip:    $zip"
Write-Host ("size:   {0:N1} MB" -f ($info.Length / 1MB))
Write-Host "sha256: $((Get-FileHash $zip -Algorithm SHA256).Hash.ToLower())"
