#requires -Version 7.2
<#
.SYNOPSIS
Runs the arms of the five-round Full, Rabbit and Kafka matrices that have no passed result under the output root.
.EXAMPLE
pwsh -File benchmarks/Outbox.EndToEnd/run-remaining.ps1 -PlanOnly
.EXAMPLE
pwsh -File benchmarks/Outbox.EndToEnd/run-remaining.ps1
.NOTES
The matrices and their settings are the ones of the run of 4 December 2026. Every earlier run folder of the same profile
under the root counts, so a second start continues where the first one stopped. The Release binary is reused:
run-matrix.ps1 refuses to resume when the binary or the Compose file differs from the one of the passed arms. Start it on
an idle machine, without a test run or another benchmark beside it.
#>
[CmdletBinding()]
param(
    [string] $Root = (Join-Path $PSScriptRoot 'bin/matrix'),
    [switch] $PlanOnly
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$matrices = @(
    @{ Profile = 'Full'; Rounds = 5; IncludeTuned = $true }
    @{ Profile = 'Rabbit'; Rounds = 5; Messages = 60000; OfferedRate = 1500, 3000 }
    @{ Profile = 'Kafka'; Rounds = 5; Messages = 30000; OfferedRate = 250, 500 }
)
$output = Join-Path $Root "remaining-$([DateTimeOffset]::UtcNow.ToString('yyyyMMddTHHmmssZ'))"
$failures = @()
foreach ($matrix in $matrices) {
    $prior = @(Get-ChildItem -LiteralPath $Root -Recurse -Filter manifest.json | Where-Object {
        $run = Get-Content -LiteralPath $_.FullName -Raw | ConvertFrom-Json -AsHashtable
        $run.profile -eq $matrix.Profile -and -not $run.planOnly -and
            (Test-Path -LiteralPath (Join-Path $_.DirectoryName 'summary.csv'))
    } | ForEach-Object DirectoryName)
    try {
        & (Join-Path $PSScriptRoot 'run-matrix.ps1') @matrix -NoBuild -PlanOnly:$PlanOnly -OutputRoot $output -ResumeFrom $prior
    }
    catch {
        # A failed arm must not keep the next matrix from running.
        $failures += "$($matrix.Profile): $($_.Exception.Message)"
        Write-Warning $failures[-1]
    }
}
if ($failures) { throw ($failures -join [Environment]::NewLine) }
