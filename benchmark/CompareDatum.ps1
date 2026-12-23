param(
    [Parameter(Mandatory)][string]$Baseline,
    [string]$Candidate = "$PSScriptRoot/bin/Release/net10.0/AuroraScript.dll",
    [switch]$ScriptTypes,
    [switch]$ContextPool,
    [switch]$CallFrames,
    [switch]$Dispatch,
    [switch]$Numeric,
    [switch]$Binary,
    [ValidateRange(3, 99)][int]$Pairs = 5,
    [ValidateRange(0, 1000)][double]$LimitPercent = 10
)
$ErrorActionPreference = 'Stop'
$bin = "$PSScriptRoot/bin/Release/net10.0"
$root = Join-Path $PSScriptRoot "../artifacts/datum-$([guid]::NewGuid())"

function Get-DatumMedian($values) {
    $sorted = @($values | Sort-Object)
    $mid = $sorted.Count -shr 1
    ($sorted[$mid] + $sorted[$sorted.Count - 1 - $mid]) / 2
}

foreach ($side in 'before','after') {
    $dir = New-Item -ItemType Directory -Path "$root/$side" -Force
    Copy-Item "$bin/Benchmark.*", "$bin/BenchmarkDotNet*.dll" -Destination $dir.FullName
    $dll = if ($side -eq 'before') { $Baseline } else { $Candidate }
    Copy-Item -LiteralPath $dll -Destination "$dir/AuroraScript.dll"
}

$probe = if ($Binary) { '--binary-probe' } elseif ($Numeric) { '--numeric-probe' } elseif ($Dispatch) { '--dispatch-probe' } elseif ($CallFrames) { '--frame-probe' } elseif ($ContextPool) { '--context-probe' } elseif ($ScriptTypes) { '--type-probe' } else { '--datum-probe' }
Write-Host "Probe binaries and samples in $root"
for ($i = 1; $i -le $Pairs; $i++) {
    $order = if ($i % 2) { 'before','after' } else { 'after','before' }
    foreach ($side in $order) {
        $log = "$root/$side/$i.jsonl"
        dotnet "$root/$side/Benchmark.dll" $probe > $log
        if ($LASTEXITCODE) { throw "$probe failed in $log" }
    }
}

function Read-DatumSamples($side) {
    foreach ($i in 1..$Pairs) {
        Get-Content "$root/$side/$i.jsonl" | ConvertFrom-Json
    }
}

$before = @(Read-DatumSamples before)
$after = @(Read-DatumSamples after)
if (!$before.Count -or $before.Count -ne $after.Count) { throw 'Missing probe samples' }
$failed = @()
foreach ($name in ($before.name | Sort-Object -Unique)) {
    $a = @($before | Where-Object name -eq $name)
    $b = @($after | Where-Object name -eq $name)
    if ($a.Count -ne $Pairs -or $b.Count -ne $Pairs) { throw "Missing samples for $name" }
    if (($Numeric -or $Binary) -and @(@($a.expected) + @($b.expected) | Sort-Object -Unique).Count -ne 1) { throw "Different results for $name" }
    $delta = Get-DatumMedian @(for ($j = 0; $j -lt $Pairs; $j++) { 100 * ($b[$j].ns / $a[$j].ns - 1) })
    $oldBytes = Get-DatumMedian $a.bytes
    $newBytes = Get-DatumMedian $b.bytes
    if ($delta -gt $LimitPercent -or $newBytes -gt $oldBytes) { $failed += $name }
    '{0,-16} {1,7:F3} -> {2,7:F3} ns/op  {3,6:F1}%  {4} -> {5} B/call' -f $name,
        (Get-DatumMedian $a.ns), (Get-DatumMedian $b.ns), $delta, $oldBytes, $newBytes
}
if ($failed) { throw "Check for regressions in $($failed -join ', ')" }
