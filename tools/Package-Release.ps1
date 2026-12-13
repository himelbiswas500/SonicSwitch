<#
  Builds the SonicSwitch release packages into dist\release:
    SonicSwitch-<version>-win-x64-portable.zip   self-contained single-file exe (no .NET install needed)
    SonicSwitch-<version>-win-x64-lite.zip       small exe (needs the .NET 8 Desktop Runtime)
    SonicSwitch-<version>-Setup.exe              per-user installer (needs Inno Setup 6)
    SHA256SUMS.txt
  Also leaves exe\SonicSwitch.exe (the portable build) for quick use.
  Usage:  pwsh tools\Package-Release.ps1 [-SkipTests]
#>
param([string]$Configuration = "Release", [switch]$SkipTests)
$ErrorActionPreference = "Stop"
Set-Location (Split-Path $PSScriptRoot -Parent)

$proj = "src\SonicSwitch.csproj"
[xml]$xml = Get-Content $proj
$version = @($xml.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ })[0]
if (-not $version) { throw "No <Version> found in $proj" }
Write-Host "Packaging SonicSwitch $version"

if (-not $SkipTests) { dotnet test tests\SonicSwitch.Tests.csproj -c $Configuration; if ($LASTEXITCODE) { throw "Tests failed" } }

Remove-Item dist -Recurse -Force -ErrorAction SilentlyContinue
dotnet publish $proj -c $Configuration -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o dist\portable
if ($LASTEXITCODE) { throw "Portable publish failed" }
dotnet publish $proj -c $Configuration -r win-x64 --self-contained false -p:PublishSingleFile=true -o dist\lite
if ($LASTEXITCODE) { throw "Lite publish failed" }

$out = New-Item -ItemType Directory -Force dist\release

# Convenience copy: the ready-to-run exe in a folder named "exe" (the zips stay in dist\release for GitHub)
Remove-Item exe -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force exe | Out-Null
Copy-Item "dist\portable\SonicSwitch.exe" "exe\SonicSwitch.exe"
function New-Zip($dir, $name) {
    $stage = Join-Path "dist\stage" $name; New-Item -ItemType Directory -Force $stage | Out-Null
    Copy-Item "$dir\SonicSwitch.exe" $stage; Copy-Item LICENSE, README.md $stage
    Compress-Archive -Path "$stage\*" -DestinationPath (Join-Path $out.FullName "$name.zip") -Force
}
New-Zip "dist\portable" "SonicSwitch-$version-win-x64-portable"
New-Zip "dist\lite"     "SonicSwitch-$version-win-x64-lite"

$iscc = "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe"
if (Test-Path $iscc) { & $iscc "/DMyAppVersion=$version" installer\SonicSwitch.iss; Move-Item "dist\installer\SonicSwitch-$version-Setup.exe" $out.FullName -Force }
else { Write-Warning "Inno Setup 6 not found: installer skipped." }

# a release must not ship symbols or build leftovers
$leftovers = Get-ChildItem dist\portable, dist\lite -Recurse -Include *.pdb, *.xml | Where-Object { $_.Name -notlike "*.xml.config" }
if ($leftovers) { Write-Warning ("Unexpected files in publish output: " + ($leftovers.Name -join ", ")) }

Get-ChildItem $out.FullName -File | Where-Object { $_.Name -ne "SHA256SUMS.txt" } | ForEach-Object {
    "{0}  {1}" -f (Get-FileHash $_.FullName -Algorithm SHA256).Hash.ToLower(), $_.Name
} | Set-Content (Join-Path $out.FullName "SHA256SUMS.txt") -Encoding ascii
Get-ChildItem $out.FullName | Select-Object Name, @{n="MB";e={[math]::Round($_.Length/1MB,1)}}
