param([string]$RepositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path)
$ErrorActionPreference = 'Stop'
$invariant = [System.Globalization.CultureInfo]::InvariantCulture
function Median([double[]]$Values) {
    $sorted = @($Values | Sort-Object)
    if ($sorted.Count % 2) { return $sorted[[int][math]::Floor($sorted.Count / 2)] }
    return ($sorted[$sorted.Count / 2 - 1] + $sorted[$sorted.Count / 2]) / 2
}
$sections = [System.Collections.Generic.List[string]]::new()
$sections.Add('# Saved local comparison measurements')
$sections.Add('Generated from raw sample JSON by `benchmarks/Outbox.Comparisons/summarize-results.ps1`. Every B/op value is per transaction/batch. Five sample medians and sample throughput ranges are shown; these are local observations, not confidence bounds. See [comparison methodology](comparison-2026-11-11.md) for run boundaries and limitations.')
foreach ($name in @('baseline-v1','pooled-v2','array-candidate','commandpool-candidate','copy-candidate','producer-final','broker-isolated','broker-final','publishers-final')) {
    $directory = Join-Path $RepositoryRoot "benchmarks/Outbox.Comparisons/results/$name"
    $samplePath = Join-Path $directory 'samples.json'
    if (!(Test-Path -LiteralPath $samplePath)) { continue }
    if (!(Test-Path -LiteralPath (Join-Path $directory 'environment.json'))) { continue }
    $samples = Get-Content -Raw -LiteralPath $samplePath | ConvertFrom-Json
    $groups = $samples | Group-Object Library,PayloadBytes,BatchSize
    $summary = foreach ($group in $groups) {
        $first = $group.Group[0]
        [pscustomobject]@{
            Library = $first.Library; PayloadBytes = $first.PayloadBytes; BatchSize = $first.BatchSize
            Samples = $group.Count; IterationsPerSample = $first.Iterations
            MedianMessagesPerSecond = Median $group.Group.MessagesPerSecond
            MedianMeanMilliseconds = Median $group.Group.MeanMilliseconds
            MedianP95Milliseconds = Median $group.Group.P95Milliseconds
            MedianAllocatedBytesPerOperation = Median $group.Group.AllocatedBytesPerOperation
            MinMessagesPerSecond = ($group.Group.MessagesPerSecond | Measure-Object -Minimum).Minimum
            MaxMessagesPerSecond = ($group.Group.MessagesPerSecond | Measure-Object -Maximum).Maximum
        }
    }
    foreach ($row in $summary) {
        if ($row.Library -isnot [string] -or $row.Samples -ne 5) { throw "Unexpected sample grouping in $name" }
    }
    $summary | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $directory 'summary.json') -Encoding utf8
    $sections.Add("## $name")
    $sections.Add("Raw evidence: [samples](../../benchmarks/Outbox.Comparisons/results/$name/samples.json), [environment/correctness](../../benchmarks/Outbox.Comparisons/results/$name/environment.json).")
    $lines = [System.Collections.Generic.List[string]]::new()
    $lines.Add('| Library | JSON bytes | Batch | msg/s median | sample min-max msg/s | p95 ms median | allocated B/op median |')
    $lines.Add('| --- | ---: | ---: | ---: | ---: | ---: | ---: |')
    foreach ($row in $summary | Sort-Object PayloadBytes,BatchSize,Library) {
        $lines.Add(('| {0} | {1} | {2} | {3} | {4}-{5} | {6} | {7} |' -f $row.Library,$row.PayloadBytes,$row.BatchSize,$row.MedianMessagesPerSecond.ToString('N0',$invariant),$row.MinMessagesPerSecond.ToString('N0',$invariant),$row.MaxMessagesPerSecond.ToString('N0',$invariant),$row.MedianP95Milliseconds.ToString('N3',$invariant),$row.MedianAllocatedBytesPerOperation.ToString('N0',$invariant)))
    }
    $sections.Add(($lines -join "`n"))
}
$memoryDirectory = Join-Path $RepositoryRoot 'benchmarks/Outbox.Comparisons/results/retained'
if (Test-Path -LiteralPath $memoryDirectory) {
    $memory = @(Get-ChildItem -LiteralPath $memoryDirectory -Filter retained-memory.json -Recurse | ForEach-Object { Get-Content -Raw -LiteralPath $_.FullName | ConvertFrom-Json })
    if ($memory.Count) {
        $sections.Add('## Separate-process retained-memory diagnostic')
        $sections.Add('Each observation is a fresh process, one selected producer, 40 transactions in each input scenario and a full collection outside all performance runs. Includes runtime/provider/serializer/global pool caches; does not attribute native or server resources. Total warm managed heap and increase from pre-initialization are distinct from allocated B/op.')
        $lines = [System.Collections.Generic.List[string]]::new()
        $lines.Add('| Library | observations | warm managed heap median B | managed increase median B | private memory increase median B |')
        $lines.Add('| --- | ---: | ---: | ---: | ---: |')
        foreach ($group in $memory | Group-Object Library | Sort-Object Name) {
            $warm = Median @($group.Group | ForEach-Object { $_.AfterWarmup.ManagedHeapBytes })
            $increase = Median $group.Group.ManagedHeapIncreaseBytes
            $privateIncrease = Median $group.Group.PrivateMemoryIncreaseBytes
            $lines.Add(('| {0} | {1} | {2} | {3} | {4} |' -f $group.Name,$group.Count,$warm.ToString('N0',$invariant),$increase.ToString('N0',$invariant),$privateIncrease.ToString('N0',$invariant)))
        }
        $sections.Add(($lines -join "`n"))
    }
}
$target = Join-Path $RepositoryRoot 'docs/performance/2026-10-31-library-comparison-results.md'
($sections -join "`n`n") | Set-Content -LiteralPath $target -Encoding utf8
Write-Output $target
