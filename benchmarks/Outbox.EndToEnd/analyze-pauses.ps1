#requires -Version 7.2
<#
.SYNOPSIS
Lists internal gaps between first inbox handler entries in a completed raw E2E report.
.EXAMPLE
./benchmarks/Outbox.EndToEnd/analyze-pauses.ps1 -ReportPath arm.json | Export-Csv pauses.csv -NoTypeInformation
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $ReportPath,
    [ValidateRange(1, [double]::MaxValue)]
    [double] $MinimumGapMs = 1000
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Find-EventBoundary([System.Collections.Generic.List[double]] $Times, [double] $Boundary, [bool] $AfterEqual) {
    $start = 0
    $end = $Times.Count
    while ($start -lt $end) {
        $middle = ($start + $end) -shr 1
        if ($Times[$middle] -lt $Boundary -or ($AfterEqual -and $Times[$middle] -eq $Boundary)) {
            $start = $middle + 1
        }
        else {
            $end = $middle
        }
    }
    return $start
}

$document = Get-Content -LiteralPath $ReportPath -Raw | ConvertFrom-Json -AsHashtable
if (-not $document['results']) { throw 'Expected a completed raw E2E report with per-message timestamps.' }

$stages = [ordered] @{
    scheduled = 'scheduledAtMs'; offered = 'offeredAtMs'; producerCommits = 'producerCommitAtMs'
    brokerReceives = 'brokerReceivedAtMs'; decoded = 'decodeFinishedAtMs'; firstHandlerEntries = 'firstHandlerAtMs'
    businessCommits = 'businessCommitAtMs'; settlements = 'acknowledgedAtMs'
}
$series = @{}
foreach ($stage in $stages.Keys) {
    $times = [System.Collections.Generic.List[double]]::new($document['results'].Count)
    foreach ($row in $document['results']) {
        $timestamp = $row[$stages[$stage]]
        if ($null -ne $timestamp) { $times.Add($timestamp) }
    }
    $times.Sort()
    $series[$stage] = $times
}

$trace = $document['dispatchTrace']
$origin = if ($trace -and $trace['measurementStartedUtc']) { [DateTimeOffset] $trace['measurementStartedUtc'] }
$batches = if ($trace) { $trace['batches'] }
$window = $document['report']['measurementWindowSeconds']
$entries = $series['firstHandlerEntries']
for ($index = 1; $index -lt $entries.Count; $index++) {
    $start = $entries[$index - 1]
    $end = $entries[$index]
    if ($end - $start -lt $MinimumGapMs) { continue }

    $phase = if ($null -eq $window) { 'burst' }
        elseif ($start -ge $window * 1000) { 'drain' }
        elseif ($end -gt $window * 1000) { 'crosses-offer-end' }
        else { 'offer-window' }
    $waiting = 0
    foreach ($row in $document['results']) {
        if ($row['producerCommitAtMs'] -le $start -and $row['firstHandlerAtMs'] -gt $start) { $waiting++ }
    }

    $gap = [ordered] @{
        phase = $phase; startMs = $start; endMs = $end; durationMs = $end - $start
        startUtc = $(if ($origin) { $origin.AddMilliseconds($start).ToString('o') })
        endUtc = $(if ($origin) { $origin.AddMilliseconds($end).ToString('o') })
        committedAwaitingEntryAtStart = $waiting
    }
    foreach ($stage in $stages.Keys) {
        $times = $series[$stage]
        $gap[$stage] = if ($times.Count) {
            (Find-EventBoundary $times $end $false) - (Find-EventBoundary $times $start $true)
        }
    }
    $longestClaim = $null
    $longestPublish = $null
    foreach ($batch in $batches) {
        $claimStart = $batch['claimStartedAtMs']
        $claimEnd = $batch['claimCompletedAtMs']
        if ($null -ne $claimStart -and $null -ne $claimEnd -and $claimStart -lt $end -and $claimEnd -gt $start) {
            $longestClaim = [Math]::Max([double] $longestClaim, $claimEnd - $claimStart)
        }
        $publishStart = $batch['publishStartedAtMs']
        $publishEnd = $batch['publisherCompletedAtMs']
        if ($null -ne $publishStart -and $null -ne $publishEnd -and $publishStart -lt $end -and $publishEnd -gt $start) {
            $longestPublish = [Math]::Max([double] $longestPublish, $publishEnd - $publishStart)
        }
    }
    $gap['longestSampledClaimMs'] = $longestClaim
    $gap['longestSampledPublishMs'] = $longestPublish
    [pscustomobject] $gap
}
