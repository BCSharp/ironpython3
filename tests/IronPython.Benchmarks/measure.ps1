#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Builds, checks, and measures all design variants of the buffer protocol, one after another.
.DESCRIPTION
    The variants are found by their branches: every worktree of this repository that is on a branch named buffer-protocol*.
    The baseline is measured first and last, so that a drift of the machine becomes visible.
    The machine should be otherwise idle. Use compare.ps1 to summarize the results.
.EXAMPLE
    ./measure.ps1 -Frameworks net11.0 -Filter '*.SmallBenchmarks.*bytes16*'
#>
[CmdletBinding()]
param(
    # Default: net11.0, net10.0, and on Windows also net462
    [string[]] $Frameworks,
    # Names without the common prefix, e.g. baseline, nativespan. Default: all
    [string[]] $Variants,
    [string[]] $Filter = @('*.Benchmarks.*'),
    [string] $Results = (Join-Path $PSScriptRoot 'artifacts/measure'),
    [switch] $NoBuild
)

$ErrorActionPreference = 'Stop'
$prefix = 'buffer-protocol'
$isWindowsOS = [Environment]::OSVersion.Platform -eq [PlatformID]::Win32NT
# started from another shell, a list arrives as a single string
$Frameworks = @($Frameworks | Where-Object { $_ } | ForEach-Object { $_ -split ',' })
$Variants = @($Variants | Where-Object { $_ } | ForEach-Object { $_ -split ',' })
$Filter = @($Filter | ForEach-Object { $_ -split ',' } | ForEach-Object { if ($_ -eq '*') { '*.Benchmarks.*' } else { $_ } }) # PowerShell would expand * to file names
if (-not $Frameworks) { $Frameworks = @('net11.0', 'net10.0'); if ($isWindowsOS) { $Frameworks += 'net462' } }

New-Item -ItemType Directory -Force $Results | Out-Null
$Results = (Resolve-Path $Results).Path

$worktrees = [ordered]@{}
$path = $null
foreach ($line in (git -C $PSScriptRoot worktree list --porcelain)) {
    if ($line -match '^worktree (.+)$') { $path = $Matches[1] }
    elseif ($line -match "^branch refs/heads/$prefix(-(.+))?$") {
        $name = if ($Matches[2]) { $Matches[2] } else { 'baseline' }
        if (-not $Variants -or $Variants -contains $name) { $worktrees[$name] = $path }
    }
}
if ($worktrees.Count -eq 0) { throw "No worktrees on branches $prefix* found" }

function Invoke-Benchmarks([string] $root, [string] $framework, [string[]] $arguments) {
    $bin = Join-Path $root "tests/IronPython.Benchmarks/bin/Release/$framework/IronPython.Benchmarks"
    Push-Location $root # BenchmarkDotNet builds the project that it finds in the current directory
    try {
        if ($framework -notlike 'net4*') { & dotnet "$bin.dll" @arguments }
        elseif ($isWindowsOS) { & "$bin.exe" @arguments }
        else { & mono "$bin.exe" @arguments }
    } finally {
        Pop-Location
    }
}

if (-not $NoBuild) {
    foreach ($name in $worktrees.Keys) {
        Write-Host "Building $name"
        & dotnet build (Join-Path $worktrees[$name] 'tests/IronPython.Benchmarks') --configuration Release --nologo --verbosity quiet
        if ($LASTEXITCODE -ne 0) { throw "Build of $name failed" }
    }
}

foreach ($framework in $Frameworks) {
    foreach ($name in $worktrees.Keys) {
        $output = Invoke-Benchmarks $worktrees[$name] $framework @('--check')
        if ($LASTEXITCODE -ne 0) { $output | Write-Host; throw "Self-check of $name failed on $framework" }
    }

    $runs = @($worktrees.Keys)
    if ($worktrees.Contains('baseline')) { $runs = @('baseline') + @($runs | Where-Object { $_ -ne 'baseline' }) + @('baseline-last') }
    foreach ($run in $runs) {
        $target = Join-Path (Join-Path $Results $framework) $run
        New-Item -ItemType Directory -Force $target | Out-Null
        $started = Get-Date
        Invoke-Benchmarks $worktrees[($run -replace '-last$', '')] $framework (@('--filter') + $Filter + @('--artifacts', $target)) > (Join-Path $target 'log.txt')
        $status = $LASTEXITCODE
        Write-Host ("{0:HH:mm} {1} {2}: exit code {3}, {4:0} s" -f $started, $framework, $run, $status, ((Get-Date) - $started).TotalSeconds)
        if ($status -ne 0) { throw "Benchmarks failed, see $target" }
        if (-not (Get-ChildItem (Join-Path $target 'results') -Filter '*-brief.json' -ErrorAction SilentlyContinue)) { throw "No results, see $target" }
    }
}
Write-Host "Results: $Results"
