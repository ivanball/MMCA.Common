#Requires -Version 7.2
<#
.SYNOPSIS
    Fails when a NuGet package in a restored solution graph, direct or transitive, carries a licence
    that is not on a reviewed allow-list.

.DESCRIPTION
    Reads the resolved graph with `dotnet list package --include-transitive --format json`, then the
    licence of every package id and version from its .nuspec in the NuGet global packages folder (no
    network, no secrets). A package's licence key is:
      - its SPDX expression (<license type="expression">), for example MIT or "MIT OR Apache-2.0";
      - file:<id> for a licence shipped as a file inside the package (<license type="file">);
      - url:<licenseUrl> for a package that only declares the deprecated licenseUrl;
      - none:<id> when the nuspec declares no licence at all.
    The allow-list holds one entry per line: an exact licence key, or package:<id> to accept a
    reviewed package whatever its key. '#' starts a comment. Fails CLOSED: a missing allow-list, a
    failed `dotnet list`, an unreadable nuspec or an empty graph is an error, never a pass. A stale
    allow-list entry (matching no package) is reported as a warning, not a failure, so one repository
    can share a list with another.

.PARAMETER Solution
    The solution, solution filter or project whose graph is scanned. It must already be restored.

.PARAMETER AllowList
    Path to the allow-list file.

.PARAMETER ReportPath
    Where to write the per-package report (id, version, licence key, verdict). Optional.

.PARAMETER NoRestore
    Pass --no-restore to `dotnet list` (read the caller's restore as-is).
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Solution,
    [Parameter(Mandatory)] [string] $AllowList,
    [string] $ReportPath = '',
    [switch] $NoRestore
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Write-Failure([string] $message) {
    if ($env:GITHUB_ACTIONS -eq 'true') { Write-Host "::error::$message" } else { Write-Host "ERROR: $message" }
}

if (-not (Test-Path -LiteralPath $AllowList -PathType Leaf)) {
    Write-Failure "allow-list '$AllowList' does not exist: the licence scan cannot run, so it fails closed"
    exit 1
}

$allowedKeys = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::Ordinal)
$allowedPackages = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
foreach ($raw in Get-Content -LiteralPath $AllowList) {
    $line = ($raw -replace '#.*$', '').Trim()
    if ($line.Length -eq 0) { continue }
    if ($line.StartsWith('package:', [System.StringComparison]::Ordinal)) {
        [void] $allowedPackages.Add($line.Substring(8).Trim())
    } else {
        [void] $allowedKeys.Add($line)
    }
}

$listArgs = @('list', $Solution, 'package', '--include-transitive', '--format', 'json')
if ($NoRestore) { $listArgs += '--no-restore' }
$json = & dotnet @listArgs 2>&1 | Out-String
if ($LASTEXITCODE -ne 0) {
    Write-Host $json
    Write-Failure "dotnet list package exited ${LASTEXITCODE}: the licence scan did not run, so it fails closed"
    exit 1
}

try {
    $graph = $json | ConvertFrom-Json -Depth 32
} catch {
    Write-Host $json
    Write-Failure "dotnet list package did not print a JSON report: the licence scan did not run, so it fails closed"
    exit 1
}

$packages = @{}
foreach ($project in @($graph.projects)) {
    if (-not ($project.PSObject.Properties.Name -contains 'frameworks')) { continue }
    foreach ($framework in @($project.frameworks)) {
        foreach ($set in 'topLevelPackages', 'transitivePackages') {
            if (-not ($framework.PSObject.Properties.Name -contains $set)) { continue }
            foreach ($package in @($framework.$set)) {
                $packages["$($package.id)/$($package.resolvedVersion)"] = [pscustomobject]@{
                    Id = $package.id
                    Version = $package.resolvedVersion
                }
            }
        }
    }
}

if ($packages.Count -eq 0) {
    Write-Failure "the restored graph of '$Solution' holds no package: the licence scan would verify nothing, so it fails closed"
    exit 1
}

$globalPackages = (& dotnet nuget locals global-packages --list) -replace '^global-packages:\s*', ''
$globalPackages = $globalPackages.Trim()
if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $globalPackages -PathType Container)) {
    Write-Failure "could not locate the NuGet global packages folder ('$globalPackages'), so it fails closed"
    exit 1
}

function Get-LicenseKey([string] $id, [string] $version) {
    $folder = Join-Path $globalPackages $id.ToLowerInvariant() $version.ToLowerInvariant()
    $nuspec = Join-Path $folder "$($id.ToLowerInvariant()).nuspec"
    if (-not (Test-Path -LiteralPath $nuspec -PathType Leaf)) {
        $nuspec = Get-ChildItem -LiteralPath $folder -Filter '*.nuspec' -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty FullName
    }
    if (-not $nuspec) { return $null }

    [xml] $doc = Get-Content -LiteralPath $nuspec -Raw
    $metadata = $doc.package.metadata
    $license = $metadata.ChildNodes | Where-Object { $_.LocalName -eq 'license' } | Select-Object -First 1
    if ($license) {
        $type = $license.GetAttribute('type')
        if ($type -eq 'expression') { return $license.InnerText.Trim() }
        if ($type -eq 'file') { return "file:$id" }
    }
    $url = $metadata.ChildNodes | Where-Object { $_.LocalName -eq 'licenseUrl' } | Select-Object -First 1
    if ($url -and $url.InnerText.Trim().Length -gt 0) { return "url:$($url.InnerText.Trim())" }
    return "none:$id"
}

$rows = foreach ($package in $packages.Values | Sort-Object Id, Version) {
    $key = Get-LicenseKey $package.Id $package.Version
    if ($null -eq $key) {
        Write-Failure "no .nuspec for $($package.Id) $($package.Version) under '$globalPackages': restore first; the licence scan fails closed"
        exit 1
    }
    $allowed = $allowedKeys.Contains($key) -or $allowedPackages.Contains($package.Id)
    [pscustomobject]@{ Id = $package.Id; Version = $package.Version; License = $key; Allowed = $allowed }
}

if ($ReportPath) {
    $dir = Split-Path -Parent $ReportPath
    if ($dir) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }
    $rows | ForEach-Object { "{0}`t{1}`t{2}`t{3}" -f $_.Id, $_.Version, $_.License, ($(if ($_.Allowed) { 'allowed' } else { 'DISALLOWED' })) } |
        Set-Content -LiteralPath $ReportPath
}

$summary = $rows | Group-Object License | Sort-Object Name | ForEach-Object { "{0,5}  {1}" -f $_.Count, $_.Name }
Write-Host "Licence keys across $($rows.Count) package versions:"
$summary | ForEach-Object { Write-Host $_ }

$stale = @($allowedKeys | Where-Object { $k = $_; -not ($rows | Where-Object { $_.License -eq $k }) }) +
    @($allowedPackages | Where-Object { $p = $_; -not ($rows | Where-Object { $_.Id -eq $p }) } | ForEach-Object { "package:$_" })
foreach ($entry in $stale) {
    if ($env:GITHUB_ACTIONS -eq 'true') { Write-Host "::warning::allow-list entry '$entry' matches no package in this graph" } else { Write-Host "WARNING: allow-list entry '$entry' matches no package in this graph" }
}

$disallowed = @($rows | Where-Object { -not $_.Allowed })
if ($env:GITHUB_STEP_SUMMARY) {
    $lines = @('### Licence scan', '', "$($rows.Count) package versions, $($disallowed.Count) disallowed.", '', '| Count | Licence |', '| ---: | --- |')
    $lines += $rows | Group-Object License | Sort-Object Name | ForEach-Object { "| $($_.Count) | ``$($_.Name)`` |" }
    $lines | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY
}

if ($disallowed.Count -gt 0) {
    foreach ($row in $disallowed) {
        Write-Failure "$($row.Id) $($row.Version) carries licence '$($row.License)', which is not on the allow-list ($AllowList)"
    }
    Write-Failure "$($disallowed.Count) package version(s) carry a licence that is not on the reviewed allow-list. Review the licence, then add its key (or package:<id> for a reviewed file or URL licence) with the reason, or drop the dependency"
    exit 1
}

Write-Host "Licence scan passed: every one of $($rows.Count) package versions carries an allow-listed licence."
