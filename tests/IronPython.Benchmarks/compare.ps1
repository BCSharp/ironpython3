#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Prints the results of measure.ps1 for one framework as a Markdown table.
.DESCRIPTION
    Column "baseline" is the median time of an operation. The others are relative to the mean of both runs of the baseline.
    Benchmarks that the baseline cannot run are given as absolute times.
.EXAMPLE
    ./compare.ps1 net11.0
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Framework,
    [string] $Results = (Join-Path $PSScriptRoot 'artifacts/measure'),
    # Prints allocated bytes rather than times
    [switch] $Allocated
)

$ErrorActionPreference = 'Stop'
$invariant = [Globalization.CultureInfo]::InvariantCulture
$known = 'baseline', 'baseline-last', 'nativespan', 'windowed', 'parallel', 'descriptor', 'subrange', 'tensorspan'
$found = @(Get-ChildItem (Join-Path $Results $Framework) -Directory | ForEach-Object Name)
$runs = @($known | Where-Object { $found -contains $_ }) + @($found | Where-Object { $known -notcontains $_ })

$values = @{}
$rows = [Collections.Generic.List[string]]::new()
foreach ($run in $runs) {
    foreach ($file in Get-ChildItem (Join-Path $Results "$Framework/$run/results") -Filter '*-brief.json') {
        foreach ($benchmark in (Get-Content $file.FullName -Raw | ConvertFrom-Json).Benchmarks) {
            if (-not $benchmark.Statistics) { continue }
            $row = "$($benchmark.Type -replace 'Benchmarks$', '') $($benchmark.Method) $($benchmark.Parameters -replace '^\w+=', '')".Trim()
            if (-not $rows.Contains($row)) { $rows.Add($row) }
            $values["$row|$run"] = if ($Allocated) { $benchmark.Memory.BytesAllocatedPerOperation } else { $benchmark.Statistics.Median }
        }
    }
}

function Format-Time([double] $ns) {
    foreach ($unit in @(@('s', 1e9), @('ms', 1e6), @('us', 1e3))) {
        if ($ns -ge $unit[1]) { return ($ns / $unit[1]).ToString('0.0', $invariant) + ' ' + $unit[0] }
    }
    return $ns.ToString('0.0', $invariant) + ' ns'
}

"| | $($runs -join ' | ') |"
"|$('---|' * ($runs.Count + 1))"
foreach ($row in $rows) {
    $base = @('baseline', 'baseline-last' | Where-Object { $values.ContainsKey("$row|$_") } | ForEach-Object { $values["$row|$_"] })
    $mean = if ($base.Count) { ($base | Measure-Object -Average).Average } else { $null }
    $cells = foreach ($run in $runs) {
        $value = $values["$row|$run"]
        if ($null -eq $value) { '-' }
        elseif ($Allocated) { "$value" }
        elseif ($null -eq $mean -or $run -eq 'baseline') { Format-Time $value }
        else { ($value / $mean).ToString('0.00', $invariant) }
    }
    "| $row | $($cells -join ' | ') |"
}
