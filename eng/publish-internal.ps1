<#
.SYNOPSIS
Packs Durable Task .NET v2 NuGet packages and pushes them to an internal Azure DevOps Artifacts feed
using local Entra ID credentials (Azure Artifacts Credential Provider).

.DESCRIPTION
Builds and packs src/dirs.proj (or a specified subset of projects) into a clean staging directory
and pushes the resulting .nupkg files to an internal Azure Artifacts feed via `dotnet nuget push`.
By default, a UTC timestamp-based VersionSuffix is applied so repeated pushes do not collide with
immutable feed versions.

.PARAMETER FeedUrl
Target Azure Artifacts NuGet v3 index URL.
Defaults to the internal `durabletask-internal` feed in the `azfunc` Azure DevOps organization.

.PARAMETER VersionSuffix
Prerelease version suffix (for example, `experimental.20261210.1445`).
Defaults to `experimental.<yyyyMMdd.HHmm>` (UTC). Pass an empty string to use the suffix in Release.props.

.PARAMETER VersionPrefix
Optional VersionPrefix override applied to all packed projects. When omitted, each project keeps
its configured VersionPrefix (from eng/targets/Release.props or the project file).

.PARAMETER Projects
Optional list of project paths (relative to the repository root) to pack instead of `src/dirs.proj`.

.PARAMETER OutputDir
Clean staging directory for generated .nupkg files. Defaults to `out/pkg-internal`.

.PARAMETER PackOnly
Build and pack the NuGet packages without pushing them to the feed.

.PARAMETER SkipDuplicate
Skip packages whose exact version already exists in the target feed. Defaults to `$true`.

.PARAMETER NoInteractive
Disable `--interactive` on `dotnet nuget push` (use only cached or environment credentials).

.EXAMPLE
.\eng\publish-internal.ps1 -PackOnly

.EXAMPLE
.\eng\publish-internal.ps1

.EXAMPLE
.\eng\publish-internal.ps1 -VersionSuffix "v2-exp.1"

.EXAMPLE
.\eng\publish-internal.ps1 -Projects src/Abstractions/Abstractions.csproj,src/Client/Core/Client.csproj,src/Worker/Core/Worker.csproj,src/AzureBlobStorage/AzureBlobStorage.csproj
#>
[CmdletBinding()]
param(
    [string]$FeedUrl = "https://pkgs.dev.azure.com/azfunc/internal/_packaging/durabletask-internal/nuget/v3/index.json",

    [string]$VersionSuffix = ("experimental." + [DateTime]::UtcNow.ToString("yyyyMMdd.HHmm")),

    [string]$VersionPrefix = "",

    [string[]]$Projects = @("src/dirs.proj"),

    [string]$OutputDir = "",

    [switch]$PackOnly,

    [bool]$SkipDuplicate = $true,

    [switch]$NoInteractive
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $repoRoot "out/pkg-internal"
} elseif (-not [System.IO.Path]::IsPathRooted($OutputDir)) {
    $OutputDir = Join-Path $repoRoot $OutputDir
}

# Start with a clean staging directory so stale packages from prior runs are never pushed.
if (Test-Path $OutputDir) {
    Remove-Item -Path $OutputDir -Recurse -Force
}
New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null

# Ensure a trailing directory separator for MSBuild PackageOutputPath.
$packageOutputPath = $OutputDir.TrimEnd('\', '/') + [System.IO.Path]::DirectorySeparatorChar

Write-Host "Repository root: $repoRoot"
Write-Host "Staging folder:  $OutputDir"
if (-not [string]::IsNullOrEmpty($VersionPrefix)) {
    Write-Host "VersionPrefix:   $VersionPrefix"
}
if (-not [string]::IsNullOrEmpty($VersionSuffix)) {
    Write-Host "VersionSuffix:   $VersionSuffix"
}

foreach ($relativeProject in $Projects) {
    $projectPath = if ([System.IO.Path]::IsPathRooted($relativeProject)) {
        $relativeProject
    } else {
        Join-Path $repoRoot $relativeProject
    }

    if (-not (Test-Path $projectPath)) {
        throw "Project file not found: $projectPath"
    }

    $packArgs = @(
        "pack",
        $projectPath,
        "-c", "Release",
        "-p:PackageOutputPath=$packageOutputPath"
    )

    if (-not [string]::IsNullOrEmpty($VersionPrefix)) {
        $packArgs += "-p:VersionPrefix=$VersionPrefix"
    }

    if (-not [string]::IsNullOrEmpty($VersionSuffix)) {
        $packArgs += "-p:VersionSuffix=$VersionSuffix"
    }

    Write-Host ""
    Write-Host "Running: dotnet $($packArgs -join ' ')"
    & dotnet @packArgs
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet pack failed for '$relativeProject' with exit code $LASTEXITCODE."
    }
}

$packages = @(
    Get-ChildItem -Path $OutputDir -Filter "*.nupkg" |
        Where-Object { -not $_.Name.EndsWith(".symbols.nupkg", [StringComparison]::OrdinalIgnoreCase) } |
        Sort-Object Name
)

if ($packages.Count -eq 0) {
    throw "No .nupkg files were produced in '$OutputDir'."
}

Write-Host ""
Write-Host "Packed $($packages.Count) package(s):"
foreach ($pkg in $packages) {
    Write-Host "  - $($pkg.Name)"
}

if ($PackOnly) {
    Write-Host ""
    Write-Host "-PackOnly specified; skipping push."
    exit 0
}

Write-Host ""
Write-Host "Pushing $($packages.Count) package(s) to $FeedUrl ..."
foreach ($pkg in $packages) {
    $pushArgs = @(
        "nuget", "push",
        $pkg.FullName,
        "--source", $FeedUrl,
        "--api-key", "az"
    )

    if ($SkipDuplicate) {
        $pushArgs += "--skip-duplicate"
    }

    if (-not $NoInteractive) {
        $pushArgs += "--interactive"
    }

    Write-Host "  Pushing $($pkg.Name)..."
    & dotnet @pushArgs
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet nuget push failed for '$($pkg.Name)' with exit code $LASTEXITCODE."
    }
}

Write-Host ""
Write-Host "Published $($packages.Count) package(s) to $FeedUrl."
