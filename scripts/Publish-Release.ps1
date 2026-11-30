<#
.SYNOPSIS
    Publishes the newest built GoTweaks package as a release on dawnofwar911/GoTweaks,
    which the widget's and helper's update checks read.

.DESCRIPTION
    Versioning is automatic: every package build bumps the build number in
    Package.appxmanifest (the wapproj pre-build step), so the newest AppPackages folder
    carries the next version. This script:
      1. finds that folder (or -PackageFolder),
      2. zips the full installer folder and takes the bare .msixbundle,
      3. creates GitHub release v<version> with both assets (needs the GitHub CLI 'gh',
         signed in once with 'gh auth login'),
      4. commits the bumped Package.appxmanifest so the repo's version matches the release.

    The update check takes the first .msixbundle (helper) / .zip (widget) asset, so asset
    names follow the same pattern as upstream releases.

.EXAMPLE
    .\scripts\Publish-Release.ps1
    .\scripts\Publish-Release.ps1 -Notes "CPU temp always pushed; FM27 profile fix"
#>
[CmdletBinding()]
param(
    [string]$PackageFolder,
    [string]$Notes = "",
    [string]$Repo = "dawnofwar911/GoTweaks",
    [switch]$NoCommit
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot

if (-not (Get-Command gh -ErrorAction SilentlyContinue)) { throw "GitHub CLI 'gh' not found. Install it (winget install GitHub.cli) and run 'gh auth login'." }

if (-not $PackageFolder) {
    $appPackages = Join-Path $repoRoot 'XboxGamingBarPackage\AppPackages'
    $PackageFolder = Get-ChildItem $appPackages -Directory |
        Where-Object { $_.Name -match '^XboxGamingBarPackage_[\d.]+_(Debug_)?Test$' } |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1 -ExpandProperty FullName
    if (-not $PackageFolder) { throw "No built package folder under $appPackages - build the package first." }
}

$bundle = Get-ChildItem $PackageFolder -Filter '*.msixbundle' | Select-Object -First 1
if (-not $bundle) { throw "No .msixbundle in $PackageFolder" }
if ($bundle.Name -notmatch '_([\d.]+)_') { throw "Could not parse version from $($bundle.Name)" }
$version = $Matches[1]
$tag = "v$version"

$existing = gh release view $tag --repo $Repo 2>$null
if ($LASTEXITCODE -eq 0) { throw "Release $tag already exists on $Repo - build again to get a new version." }

$out = Join-Path $repoRoot "dist\$tag"
New-Item -ItemType Directory -Force -Path $out | Out-Null
$zip = Join-Path $out ((Split-Path $PackageFolder -Leaf) + '.zip')
Write-Host "Zipping $PackageFolder" -ForegroundColor Cyan
Compress-Archive -Path (Join-Path $PackageFolder '*') -DestinationPath $zip -Force
Copy-Item $bundle.FullName -Destination $out -Force

if (-not $Notes) { $Notes = "GoTweaks $version (dawnofwar911 fork) built from $(git -C $repoRoot rev-parse --short HEAD)." }
Write-Host "Creating release $tag on $Repo" -ForegroundColor Cyan
gh release create $tag (Join-Path $out $bundle.Name) $zip --repo $Repo --title "GoTweaks $version" --notes $Notes
if ($LASTEXITCODE -ne 0) { throw "gh release create failed" }

if (-not $NoCommit) {
    git -C $repoRoot add XboxGamingBarPackage/Package.appxmanifest
    git -C $repoRoot commit -m "Release $tag" 2>$null | Out-Null
    git -C $repoRoot push 2>$null | Out-Null
}
Write-Host "Published $tag. The widget and helper will offer it as an update." -ForegroundColor Green
