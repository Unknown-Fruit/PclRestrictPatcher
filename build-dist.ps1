<#
.SYNOPSIS
    Builds PclRestrictPatcher and assembles the distributable dist/ folder plus a zip.
    Shared by CI and the local release script.

.PARAMETER OutDir
    Output folder; defaults to <repo root>\dist.

.EXAMPLE
    .\build-dist.cmd
#>
param(
    [string]$OutDir = (Join-Path $PSScriptRoot 'dist')
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$proj = Join-Path $root 'PclRestrictPatcher\PclRestrictPatcher.csproj'

Write-Host '== 1/4 build ==' -ForegroundColor Cyan
dotnet build $proj -c Release -v q -nologo
if ($LASTEXITCODE -ne 0) { throw 'build failed' }

# read the version straight from the csproj instead of parsing msbuild output
$version = ([xml](Get-Content -Raw $proj)).Project.PropertyGroup.Version |
    Where-Object { $_ } | Select-Object -First 1
if (-not $version) { $version = '0.0.0' }
Write-Host "   version: $version"

$binDir = Join-Path $root 'PclRestrictPatcher\bin\Release'

Write-Host '== 2/4 assemble dist ==' -ForegroundColor Cyan
if (Test-Path $OutDir) { Remove-Item $OutDir -Recurse -Force }
$srcDir = Join-Path $OutDir 'src'
New-Item -ItemType Directory -Path $srcDir -Force | Out-Null

Copy-Item (Join-Path $binDir 'PclRestrictPatcher.exe') $OutDir
Copy-Item (Join-Path $binDir 'Mono.Cecil.dll') $OutDir
Copy-Item (Join-Path $root 'README.md') $OutDir
Copy-Item (Join-Path $root 'LICENSE') $OutDir
foreach ($f in 'Program.cs', 'ModpackPatch.cs', 'EntryPatch.cs', 'PclRestrictPatcher.csproj') {
    Copy-Item (Join-Path $root "PclRestrictPatcher\$f") $srcDir
}

Write-Host '== 3/4 package zip ==' -ForegroundColor Cyan
$zip = Join-Path $root "PclRestrictPatcher-v$version.zip"
if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path (Join-Path $OutDir '*') -DestinationPath $zip -CompressionLevel Optimal
Write-Host ("   {0}  ({1:N0} KB)" -f (Split-Path $zip -Leaf), ((Get-Item $zip).Length / 1KB))

Write-Host '== 4/4 done ==' -ForegroundColor Green
Write-Host "   dist : $OutDir"
Write-Host "   zip  : $zip"
