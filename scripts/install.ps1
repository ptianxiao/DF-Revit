# Builds the add-in and installs it for this Windows user. A running Revit offers to load a new
# manifest straight away. Once loaded it holds the files open, so close Revit before reinstalling.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$addins = Join-Path $env:APPDATA 'Autodesk\Revit\Addins\2026'
$target = Join-Path $addins 'DFRevit'

dotnet build (Join-Path $root 'src\DFRevit.Addin') -c Release
if ($LASTEXITCODE -ne 0) { throw 'The build failed.' }

New-Item -ItemType Directory -Force $target | Out-Null
$output = Join-Path $root 'src\DFRevit.Addin\bin\Release\net10.0-windows'
Copy-Item (Join-Path $output 'DFRevit.*') $target -Force
Copy-Item (Join-Path $output 'Microsoft.CodeAnalysis*.dll') $target -Force
Copy-Item (Join-Path $root 'src\DFRevit.Addin\DFRevit.addin') $addins -Force
Write-Host "Installed to $target."
