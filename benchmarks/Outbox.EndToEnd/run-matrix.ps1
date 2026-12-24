#requires -Version 7.2
<#
.SYNOPSIS
Runs the local outbox-to-inbox benchmark matrix and saves the command, log, and JSON for every arm.
.EXAMPLE
pwsh -File benchmarks/Outbox.EndToEnd/run-matrix.ps1 -Profile Smoke
.EXAMPLE
./benchmarks/Outbox.EndToEnd/run-matrix.ps1 -Profile Rabbit -OfferedRate 1500,3000
.EXAMPLE
./benchmarks/Outbox.EndToEnd/run-matrix.ps1 -Profile Full -Stage Brokers -PlanOnly
.EXAMPLE
./benchmarks/Outbox.EndToEnd/run-matrix.ps1 -Profile RabbitBatching -OfferedRate 3000,4500 -InboxCap 4,8 -DispatcherBatches 1,4 -Rounds 5 -P99BudgetMs 100
.NOTES
Use the same quiet host for all arms of a timing comparison. Smoke is a functional check. Use PowerShell call syntax
as in the second example for an array of offered rates. A supplied rate adds a paced block after the
burst controls. The benchmark services use the repository's fixed loopback ports and stay running.
#>
[CmdletBinding()]
param(
    [ValidateSet('Smoke', 'Rabbit', 'RabbitBatching', 'Kafka', 'Full')]
    [string] $Profile = 'Smoke',
    [ValidateSet('All', 'Brokers', 'Storage', 'Producer')]
    [string] $Stage = 'All',
    [ValidateRange(1, 100)]
    [int] $Rounds,
    [int] $Seed = 20261204,
    [ValidateRange(1, 1000000)]
    [int[]] $OfferedRate,
    [ValidateRange(1, [int]::MaxValue)]
    [int] $P99BudgetMs,
    [ValidateRange(1, 1000000)]
    [int] $Messages,
    [ValidateRange(1, 86400)]
    [int] $WindowSeconds,
    [ValidateRange(1, 1000)]
    [int[]] $InboxCap,
    [ValidateRange(1, 256)]
    [int[]] $InboxWorkers,
    # Match OutboxOptions.MaxConcurrentBatches, also enforced by the benchmark binary.
    [ValidateRange(1, 16)]
    [int[]] $DispatcherBatches,
    [ValidateSet('npgsql', 'ef', 'ef-pooled', 'ef-raw', 'ef-pooled-raw', 'ef-empty', 'ef-pooled-empty')]
    [string[]] $Inbox,
    [ValidateSet(1, 3, 5, 10)]
    [int[]] $ProducerBatch,
    # Producer workers of every arm; without it 4.
    [ValidateRange(1, 256)]
    [int] $Producers,
    [ValidateSet('single', 'split')]
    [string[]] $OutboxLayout,
    [ValidateSet('array', 'batch', 'copy')]
    [string[]] $OutboxWriter,
    [ValidateSet('mark-processed', 'delete-message', 'delete-inline')]
    [string[]] $OutboxCompletion,
    [ValidateSet('dispatch-source', 'no-reset-on-close', 'async-dispatch-commit', 'commit-with-insert',
        'claim-with-save', 'batch-publish', 'wake-mode', 'publisher-connection', 'publish-parallelism')]
    [string[]] $CompareOption,
    [ValidateRange(1, 60000)]
    [int] $PollMs,
    [ValidateRange(0, 10000)]
    [int] $Warmup,
    [string] $OutputRoot = (Join-Path $PSScriptRoot 'bin/matrix'),
    [switch] $IncludeTuned,
    [switch] $IncludeBurst,
    [switch] $PlanOnly,
    [switch] $NoBuild,
    [string] $BinaryDirectory,
    # Provenance supplied by the session that built the private benchmark snapshot.
    [ValidatePattern('^[0-9a-f]{40,64}(-dirty)?$')]
    [string] $SnapshotSourceCommit,
    [string[]] $ResumeFrom,
    # Labels a diagnostic whose PostgreSQL and RabbitMQ services use tmpfs.
    [switch] $InMemoryDiagnostic,
    # Runs before every case with the case, never under -PlanOnly. A throw fails that case and the matrix goes on.
    # It runs in this script's scope: $script: there is this script's, and its names shadow the caller's.
    [scriptblock] $BeforeEachCase
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false

$resumeEligible = -not ($BeforeEachCase -or $InMemoryDiagnostic)
if ($ResumeFrom -and -not $resumeEligible) {
    throw '-ResumeFrom requires a matrix with the standard services and no per-case setup.'
}
if ($BinaryDirectory -and -not $NoBuild) { throw '-BinaryDirectory requires -NoBuild.' }
if ($SnapshotSourceCommit -and -not $BinaryDirectory) { throw '-SnapshotSourceCommit requires -BinaryDirectory.' }
if ($Stage -ne 'All' -and $Profile -ne 'Full') { throw '-Stage requires -Profile Full.' }
if ($IncludeTuned -and ($Profile -ne 'Full' -or $Stage -notin 'All', 'Brokers')) {
    throw '-IncludeTuned requires the Full broker screen.'
}
if ($Profile -eq 'Smoke' -and $OfferedRate) { throw 'Smoke has its own paced case. Use another profile to supply rates.' }
$batching = $Profile -eq 'RabbitBatching'
if ($batching) {
    if ($Messages -and -not $IncludeBurst) { throw '-Messages sets the burst cohort and requires -IncludeBurst with RabbitBatching.' }
    if ($IncludeBurst -and -not $Messages) { $Messages = 60000 }
    if (-not $OfferedRate) { $OfferedRate = 1500, 3000, 4500, 6000 }
    if (-not $WindowSeconds) { $WindowSeconds = 60 }
    if (-not $InboxCap) { $InboxCap = 1, 4, 8, 16 }
    if (-not $DispatcherBatches) { $DispatcherBatches = 1, 2, 4 }
    if (-not $Inbox) { $Inbox = 'npgsql' }
    if (-not $ProducerBatch) { $ProducerBatch = 5 }
    if (-not $OutboxLayout) { $OutboxLayout = 'single' }
    if (-not $OutboxWriter) { $OutboxWriter = 'array' }
    if (-not $OutboxCompletion) { $OutboxCompletion = 'mark-processed' }
    if ('commit-with-insert' -in $CompareOption -and 'copy' -in $OutboxWriter) {
        throw 'CommitWithInsert requires the Array or Batch writer.'
    }
    foreach ($rate in $OfferedRate) {
        $cohort = [long] $rate * $WindowSeconds
        if ($cohort -gt 1000000) { throw "The $rate/s cohort exceeds the harness limit of 1,000,000 messages." }
    }
}
elseif ($WindowSeconds -or $InboxCap -or $InboxWorkers -or $DispatcherBatches -or $Inbox -or $ProducerBatch -or $Producers -or
    $OutboxLayout -or $OutboxWriter -or $OutboxCompletion -or $CompareOption -or $PollMs -or $IncludeBurst) {
    throw 'Window, inbox, dispatcher, producer batch and count, and storage selectors require -Profile RabbitBatching.'
}
if ($P99BudgetMs -and -not $OfferedRate -and $Profile -ne 'Smoke') { throw '-P99BudgetMs requires a paced arm.' }
$isWsl = $IsLinux -and ($env:WSL_DISTRO_NAME -or [Runtime.InteropServices.RuntimeInformation]::OSDescription -match 'WSL')
$executionEvidence = if ($Profile -eq 'Smoke') { 'functional-smoke' }
    elseif ($InMemoryDiagnostic) { 'in-memory-diagnostic' }
    elseif ($isWsl) { 'wsl-screen' }
    elseif ($IsLinux) { 'linux-timing-run' }
    elseif ($IsWindows) { 'windows-screen' }
    else { 'host-screen' }
if (-not $PlanOnly -and $executionEvidence -in 'windows-screen', 'wsl-screen', 'host-screen', 'in-memory-diagnostic') {
    Write-Warning 'This is a local timing screen. Compare repeated arms with the same host, runtime, and service placement.'
}

$defaults = switch ($Profile) {
    'Smoke' { @{ rounds = 1; messages = 32; warmup = 8 } }
    'Rabbit' { @{ rounds = 5; messages = 20000; warmup = 500 } }
    'RabbitBatching' { @{ rounds = 1; warmup = 500 } }
    'Kafka' { @{ rounds = 5; messages = 5000; warmup = 500 } }
    'Full' { @{ rounds = 3; messages = 8000; warmup = 500 } }
}
if (-not $PSBoundParameters.ContainsKey('Rounds')) { $Rounds = $defaults.rounds }
if (-not $batching -and -not $PSBoundParameters.ContainsKey('Messages')) { $Messages = $defaults.messages }
if (-not $PSBoundParameters.ContainsKey('Warmup')) { $Warmup = $defaults.warmup }

function New-Arm($Name, $Lane, $Options) {
    [pscustomobject] @{ name = $Name; lane = $Lane; options = $Options }
}

function New-TuningPair($Lane, $Option, $Control, $Candidate, $Shared = @{}) {
    New-Arm 'control' $Lane ($Shared + @{ $Option = $Control })
    New-Arm 'candidate' $Lane ($Shared + @{ $Option = $Candidate })
}

$brokers = 'rabbitmq', 'rabbitmq-amqp10', 'kafka', 'kafka-dekaf', 'jetstream'
# The PostgreSQL counters of a run's loaded window (report.postgresDisk), copied by name into summary.csv.
# run-quiet-session.ps1 reads the same names.
$diskColumns = 'walSyncs', 'walSyncMs', 'walWrites', 'walWriteMs', 'walBytes', 'commits', 'writeTransactions',
    'walSyncsPerSecond', 'msPerWalSync', 'commitsPerWalSync', 'writeTransactionsPerWalSync', 'walSyncTimeRatio',
    'trackWalIoTiming', 'checkpointsInWindow', 'otherClients', 'otherDatabaseWrites', 'disturbed', 'disturbedReason'
$rabbitControl = @{
    broker = 'rabbitmq'; codec = 'json'; bytes = 8192; consumers = 8; prefetch = 256
    producers = 4; 'publish-parallelism' = 16; 'batch-size' = 100
}
$arms = @(
    switch ($Profile) {
        'Smoke' {
            $redelivery = @{ 'probe-broker-redelivery' = 1 }
            New-Arm 'rabbit-baseline' 'smoke' ($redelivery + @{ broker = 'rabbitmq'; 'probe-inbox-replay' = 1 })
            New-Arm 'amqp10-ef' 'smoke' ($redelivery + @{ broker = 'rabbitmq-amqp10'; inbox = 'ef' })
            New-Arm 'kafka-ef-pooled' 'smoke' ($redelivery + @{ broker = 'kafka'; inbox = 'ef-pooled' })
            New-Arm 'dekaf-ef-raw' 'smoke' ($redelivery + @{ broker = 'kafka-dekaf'; inbox = 'ef-raw' })
            New-Arm 'jetstream-batch' 'smoke' ($redelivery + @{ broker = 'jetstream'; 'inbox-batch' = 4 })
            New-Arm 'rabbit-paced-rollback' 'smoke' @{
                broker = 'rabbitmq'; 'offered-rate' = 80; 'producer-batch' = 4; 'probe-producer-rollback' = 1
            }
        }
        'Rabbit' {
            $control = $rabbitControl + @{ 'producer-batch' = 100 }
            foreach ($batches in 1, 4) {
                foreach ($cap in 1, 16) {
                    New-Arm "rabbit-cb$batches-cap$cap" 'rabbit-interaction' ($control + @{
                        'concurrent-batches' = $batches; 'inbox-batch' = $cap
                    })
                }
            }
            $tuned = $control + @{ 'concurrent-batches' = 4; 'inbox-batch' = 16 }
            New-Arm 'rabbit-tuned-control' 'rabbit-publisher' $tuned
            New-Arm 'rabbit-one-channel' 'rabbit-publisher' ($tuned + @{ channels = 1 })
            New-Arm 'rabbit-separate-connection' 'rabbit-publisher' ($tuned + @{ 'separate-connection' = 1 })
            New-Arm 'rabbit-quorum' 'rabbit-publisher' ($tuned + @{ 'rabbit-queue' = 'quorum' })
        }
        'RabbitBatching' {
            $comparisonLanes = if ($CompareOption) { $CompareOption | ForEach-Object ToLowerInvariant | Select-Object -Unique }
            $workerCounts = if ($InboxWorkers) { $InboxWorkers | Select-Object -Unique } else { $rabbitControl.consumers }
            $variants = @(
                if (-not $comparisonLanes) { New-Arm '' 'rabbit-batching' @{} }
                foreach ($option in $comparisonLanes) {
                    switch ($option) {
                        'dispatch-source' { New-TuningPair $option 'dispatch-data-source' 'shared' 'dedicated' }
                        'no-reset-on-close' { New-TuningPair $option 'dispatch-no-reset' 0 1 @{ 'dispatch-data-source' = 'dedicated' } }
                        'async-dispatch-commit' { New-TuningPair $option $option 0 1 @{ 'dispatch-data-source' = 'dedicated' } }
                        'publisher-connection' { New-TuningPair $option 'separate-connection' 0 1 }
                        'publish-parallelism' { New-TuningPair $option $option 16 64 }
                        'wake-mode' {
                            foreach ($mode in 'in-process', 'poll', 'listen-notify', 'wal') {
                                New-Arm $mode $option @{ 'wake-mode' = $mode }
                            }
                        }
                        default { New-TuningPair $option $option 0 1 }
                    }
                }
            )
            $storageOptions = @(
                foreach ($layout in $OutboxLayout | ForEach-Object ToLowerInvariant | Select-Object -Unique) {
                    foreach ($writer in $OutboxWriter | ForEach-Object ToLowerInvariant | Select-Object -Unique) {
                        foreach ($completion in $OutboxCompletion | ForEach-Object ToLowerInvariant | Select-Object -Unique) {
                            @{ 'outbox-layout' = $layout; 'outbox-writer' = $writer; 'outbox-completion' = $completion }
                        }
                    }
                }
            )
            foreach ($provider in $Inbox | ForEach-Object ToLowerInvariant | Select-Object -Unique) {
                foreach ($batches in $DispatcherBatches | Select-Object -Unique) {
                    foreach ($cap in $InboxCap | Select-Object -Unique) {
                        foreach ($eventsPerOperation in $ProducerBatch | Select-Object -Unique) {
                            foreach ($storage in $storageOptions) {
                                $suffix = "$($storage['outbox-layout'])-$($storage['outbox-writer'])-$($storage['outbox-completion'])"
                                $control = $rabbitControl + $storage + @{
                                    inbox = $provider; 'producer-batch' = $eventsPerOperation; 'producer-business-mode' = 'per-operation'
                                    'concurrent-batches' = $batches; 'inbox-batch' = $cap
                                }
                                if ($PollMs) { $control['poll-ms'] = $PollMs }
                                if ($Producers) { $control.producers = $Producers }
                                foreach ($workers in $workerCounts) {
                                    $armName = "rabbit-$provider-cb$batches-cap$cap-events$eventsPerOperation-$suffix"
                                    if ($workers -ne $rabbitControl.consumers) { $armName += "-workers$workers" }
                                    foreach ($variant in $variants) {
                                        $options = $control.Clone()
                                        $options.consumers = $workers
                                        foreach ($key in $variant.options.Keys) { $options[$key] = $variant.options[$key] }
                                        $name = $armName
                                        if ($variant.name) { $name += "-$($variant.name)" }
                                        New-Arm $name $variant.lane $options
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }
        'Kafka' {
            $control = @{
                broker = 'kafka'; codec = 'messagepack'; bytes = 4096; consumers = 1; 'inbox-batch' = 1
                'kafka-partitions' = 1; 'kafka-replicas' = 1; 'kafka-ordered' = 1; 'kafka-commit-ms' = 100
            }
            foreach ($cadence in 1, 16) {
                New-Arm "kafka-commit-$cadence" 'kafka-offset' ($control + @{ 'kafka-commit-every' = $cadence })
            }
            $scaling = $control + @{ 'kafka-commit-every' = 16; 'kafka-linger-ms' = 0 }
            $scaling.consumers = 8
            foreach ($partitions in 1, 4, 8) {
                $settings = $scaling.Clone()
                $settings['kafka-partitions'] = $partitions
                New-Arm "kafka-partitions-$partitions" 'kafka-partitions' $settings
            }
        }
        'Full' {
            $control = @{
                codec = 'json'; producers = 4; 'producer-batch' = 100; 'concurrent-batches' = 4
                'publish-parallelism' = 16; 'batch-size' = 100; prefetch = 256; 'inbox-batch' = 1
            }
            if ($Stage -in 'All', 'Brokers') {
                foreach ($broker in $brokers) {
                    foreach ($bytes in 512, 4096, 8192, 16384) {
                        New-Arm "$broker-${bytes}b-w8" 'broker-screen' ($control + @{
                            broker = $broker; inbox = 'npgsql'; bytes = $bytes; consumers = 8
                        })
                    }
                    foreach ($workers in 1, 16) {
                        New-Arm "$broker-8192b-w$workers" 'broker-screen' ($control + @{
                            broker = $broker; inbox = 'npgsql'; bytes = 8192; consumers = $workers
                        })
                    }
                }
                if ($IncludeTuned) {
                    foreach ($broker in $brokers) {
                        $settings = $control.Clone()
                        $settings['inbox-batch'] = 16
                        New-Arm "$broker-8192b-w8-cap16" 'broker-tuned' ($settings + @{
                            broker = $broker; inbox = 'npgsql'; bytes = 8192; consumers = 8
                        })
                    }
                }
            }
            if ($Stage -in 'All', 'Storage') {
                foreach ($broker in $brokers) {
                    foreach ($inbox in 'npgsql', 'ef', 'ef-pooled', 'ef-raw') {
                        foreach ($workers in 1, 8) {
                            New-Arm "$broker-$inbox-w$workers" 'inbox-storage' ($control + @{
                                broker = $broker; inbox = $inbox; bytes = 8192; consumers = $workers
                            })
                        }
                    }
                }
            }
            if ($Stage -in 'All', 'Producer') {
                foreach ($layout in 'single', 'split') {
                    foreach ($writer in 'array', 'batch', 'copy') {
                        New-Arm "rabbit-$layout-$writer" 'outbox-storage' ($control + @{
                            broker = 'rabbitmq'; inbox = 'npgsql'; bytes = 8192; consumers = 8
                            'outbox-layout' = $layout; 'outbox-writer' = $writer
                        })
                    }
                }
            }
        }
    }
)

$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$outputParent = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputRoot)
$stamp = [DateTimeOffset]::UtcNow.ToString('yyyyMMddTHHmmssZ')
$outputDir = [IO.Directory]::CreateDirectory((Join-Path $outputParent "$stamp-$($Profile.ToLowerInvariant())-$([guid]::NewGuid().ToString('N'))")).FullName
$composeFile = Join-Path $root 'benchmarks/compose.yml'
$projectFile = Join-Path $PSScriptRoot 'Outbox.EndToEnd.csproj'
$binaryRoot = if ($BinaryDirectory) { $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($BinaryDirectory) }
    else { Join-Path $PSScriptRoot 'bin/Release/net10.0' }
$dll = Join-Path $binaryRoot 'Outbox.EndToEnd.dll'
$manifestPath = Join-Path $outputDir 'manifest.json'
$csvPath = Join-Path $outputDir 'summary.csv'
$buildArgs = @('build', $projectFile, '-c', 'Release', '--nologo')
$composeArgs = @('compose', '--project-name', 'outbox-benchmarks', '-f', $composeFile)
$ports = [ordered] @{ pg = @(5432, 55432); rabbit = @(5672, 55672); kafka = @(39092, 39092); nats = @(4222, 44222) }
$brokerServices = @{
    rabbitmq = 'rabbit'; 'rabbitmq-amqp10' = 'rabbit'; kafka = 'kafka'; 'kafka-dekaf' = 'kafka'; jetstream = 'nats'
}

$random = [Random]::new($Seed)
$rates = @(if (-not $batching -or $IncludeBurst) { 0 }) + @($OfferedRate | Select-Object -Unique)
$plan = @(
    foreach ($rate in $rates) {
        foreach ($lane in $arms.lane | Select-Object -Unique) {
            for ($round = 1; $round -le $Rounds; $round++) {
                $shuffled = @($arms | Where-Object lane -CEQ $lane)
                for ($i = $shuffled.Count - 1; $i -gt 0; $i--) {
                    $j = $random.Next($i + 1)
                    $shuffled[$i], $shuffled[$j] = $shuffled[$j], $shuffled[$i]
                }
                foreach ($arm in $shuffled) {
                    $cohort = if ($batching -and $rate -gt 0) { $rate * $WindowSeconds } else { $Messages }
                    $options = @{ messages = $cohort; warmup = $Warmup } + $arm.options
                    if ($rate -gt 0) { $options['offered-rate'] = $rate }
                    $actualRate = if ($options.ContainsKey('offered-rate')) { $options['offered-rate'] } else { 0 }
                    if ($actualRate -gt 0) {
                        $runLimit = [math]::Max(180, [math]::Ceiling($cohort / $actualRate) + 120)
                        if ($batching) {
                            $drainLimit = [math]::Max(60, [math]::Ceiling($cohort / 1500))
                            $options['drain-timeout-seconds'] = [int] $drainLimit
                            $runLimit = [math]::Max($runLimit, $WindowSeconds + $drainLimit + 60)
                        }
                        if ($runLimit -gt 86400) { throw 'The paced cohort exceeds the supported run duration.' }
                        $options['run-timeout-seconds'] = [int] $runLimit
                        if ($P99BudgetMs) { $options['p99-budget-ms'] = $P99BudgetMs }
                    }
                    elseif ($Messages -gt 6000) {
                        # A burst commits every message before the receiver catches up. The drain limit allows a serial
                        # receiver at 100 messages per second; the harness default of 60 seconds failed the one-worker
                        # Kafka arms at 30,000 messages.
                        $drainLimit = [int] [math]::Ceiling($Messages / 100)
                        $options['drain-timeout-seconds'] = $drainLimit
                        $options['run-timeout-seconds'] = $drainLimit + 120
                    }
                    $name = "$($arm.lane)-r${round}-rate${actualRate}-$($arm.name)"
                    $raw = Join-Path $outputDir "$name.json"
                    $commandArgs = @($dll) + @(
                        foreach ($key in $options.Keys | Sort-Object) {
                            "--$key"
                            [Convert]::ToString($options[$key], [Globalization.CultureInfo]::InvariantCulture)
                        }
                    ) + @('--output', $raw)
                    [ordered] @{
                        arm = $arm.name; lane = $arm.lane; round = $round; offeredRate = $actualRate
                        options = $options; command = 'dotnet'; arguments = $commandArgs
                        log = "$name.log"; raw = "$name.json"; status = 'pending'; exitCode = $null; error = $null
                        startedUtc = $null; completedUtc = $null
                    }
                }
            }
        }
    }
)

$resumedRuns = @()
if ($ResumeFrom) {
    $plannedCases = @{}
    foreach ($case in $plan) { $plannedCases.Add($case.raw, $case) }
    $passedCases = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($path in $ResumeFrom) {
        $priorDirectory = (Resolve-Path -LiteralPath $path).ProviderPath
        $prior = Get-Content -LiteralPath (Join-Path $priorDirectory 'manifest.json') -Raw | ConvertFrom-Json -AsHashtable
        if ($prior.version -ne 1 -or $prior.planOnly -or $prior.profile -ne $Profile) {
            throw "Resume source does not contain a compatible $Profile run at $priorDirectory"
        }
        if ($prior.Contains('resumeEligible') -and -not $prior.resumeEligible) {
            throw "Resume source used in-memory or custom per-case services at $priorDirectory."
        }
        # The older WSL diagnostics had no eligibility flag but RabbitMQ was on tmpfs at series startup.
        if (-not $prior.Contains('resumeEligible')) {
            $rabbitInspection = Join-Path $priorDirectory 'docker-rabbit.json'
            if (Test-Path -LiteralPath $rabbitInspection -PathType Leaf) {
                $rabbit = Get-Content -LiteralPath $rabbitInspection -Raw | ConvertFrom-Json -AsHashtable
                if (@($rabbit)[0]['HostConfig']['Tmpfs']) { throw "Resume source used in-memory RabbitMQ at $priorDirectory." }
            }
        }
        $priorPasses = @{}
        foreach ($row in Import-Csv -LiteralPath (Join-Path $priorDirectory 'summary.csv')) {
            if ($row.status -eq 'passed') { $priorPasses[$row.raw] = $true }
        }
        $skipped = 0
        foreach ($case in $prior.cases) {
            if ($case.status -ne 'passed' -or $case.exitCode -ne 0 -or -not $priorPasses.ContainsKey($case.raw) -or
                -not $plannedCases.ContainsKey($case.raw) -or $passedCases.Contains($case.raw)) { continue }
            # The time limits only bound a run, so a passed arm stays valid when they change.
            $limits = 'run-timeout-seconds', 'drain-timeout-seconds'
            $expected = $plannedCases[$case.raw].options
            $expectedKeys = @($expected.Keys | Where-Object { $_ -notin $limits })
            if (@($case.options.Keys | Where-Object { $_ -notin $limits }).Count -ne $expectedKeys.Count -or @($expectedKeys | Where-Object {
                -not $case.options.ContainsKey($_) -or $case.options[$_] -cne $expected[$_]
            }).Count -gt 0) { continue }
            if (-not (Test-Path -LiteralPath (Join-Path $priorDirectory $case.raw) -PathType Leaf)) { continue }
            $null = $passedCases.Add($case.raw)
            $skipped++
        }
        if ($skipped) {
            $resumedRuns += @{
                directory = $priorDirectory; skipped = $skipped; binarySha256 = $prior.binary.sha256
                dependenciesSha256 = $prior.binary.dependenciesSha256; runtimeConfigSha256 = $prior.binary.runtimeConfigSha256
                composeSha256 = $prior.source.composeSha256
            }
        }
    }
    $plan = @($plan | Where-Object { -not $passedCases.Contains($_.raw) })
    Write-Host "$Profile has $($passedCases.Count) passed and $($plan.Count) remaining."
    if ($plan.Count -eq 0) { return }
}

$serviceNames = @('pg') + @($plan.options.broker | ForEach-Object { $brokerServices[$_] } | Select-Object -Unique)
$upArgs = $composeArgs + @('up', '-d', '--no-recreate', '--wait', '--wait-timeout', '120') + $serviceNames
$manifest = [ordered] @{
    version = 1; profile = $Profile; stage = $Stage; rounds = $Rounds; seed = $Seed; executionEvidence = $executionEvidence
    status = 'planned'; error = $null; startedUtc = [DateTimeOffset]::UtcNow.ToString('o'); completedUtc = $null
    roundsShuffle = 'Seeded System.Random Fisher-Yates within each lane, rate and round'
    noBuild = [bool] $NoBuild; planOnly = [bool] $PlanOnly; includeTuned = [bool] $IncludeTuned
    resumeEligible = $resumeEligible
    workingDirectory = $root; outputDirectory = $outputDir
    build = @{ command = 'dotnet'; arguments = $buildArgs; log = 'build.log' }
    services = @{ command = 'docker'; arguments = $upArgs; log = 'compose-up.log' }
    resumedRuns = $resumedRuns; source = $null; binary = $null; environment = $null; containers = @(); cases = $plan
}

function Save-Manifest {
    $manifest | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath "$manifestPath.tmp" -Encoding utf8
    [IO.File]::Move("$manifestPath.tmp", $manifestPath, $true)
}

function Write-CommandLog($Command, [string[]] $Arguments, $FileName) {
    $logPath = Join-Path $outputDir $FileName
    & $Command @Arguments *> $logPath
    $LASTEXITCODE
}

function Invoke-Checked($Command, [string[]] $Arguments, $FileName) {
    $exitCode = Write-CommandLog $Command $Arguments $FileName
    if ($exitCode -ne 0) { throw "$Command failed with exit code $exitCode. See $FileName." }
    Get-Content -LiteralPath (Join-Path $outputDir $FileName) -Raw
}

function Wait-Postgres {
    $probeArgs = $composeArgs + @('exec', '-T', 'pg', 'pg_isready', '-h', '127.0.0.1', '-U', 'postgres', '-d', 'outbox_compare')
    $wait = [Diagnostics.Stopwatch]::StartNew()
    do {
        if ((Write-CommandLog docker $probeArgs 'postgres-ready.log') -eq 0) { return }
        Start-Sleep -Seconds 1
    } while ($wait.Elapsed.TotalSeconds -lt 60)
    throw 'PostgreSQL did not become ready. See postgres-ready.log.'
}

function Read-Metric($Record, $Key, [switch] $Signed) {
    $value = $Record[$Key]
    if (($value -isnot [int] -and $value -isnot [long] -and $value -isnot [double] -and $value -isnot [decimal]) -or
        -not [double]::IsFinite($value) -or (-not $Signed -and $value -lt 0)) {
        throw "Missing or invalid numeric report field '$Key'."
    }
    $value
}

function Read-HalfP99($Window) {
    $cohort = $Window['entryLatencyByCommitCohort']
    if ($null -ne $cohort) { Read-Metric $cohort 'p99' -Signed }
}

function Read-Result($Case) {
    $path = Join-Path $outputDir $Case.raw
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Missing raw JSON $($Case.raw)." }
    # Keep event rows in the JSON document instead of allocating a PowerShell hashtable for each message.
    $stream = [IO.File]::OpenRead($path)
    try {
        $document = [Text.Json.JsonDocument]::Parse($stream)
        try {
            $root = $document.RootElement
            $reportElement = [Text.Json.JsonElement]::new()
            $resultsElement = [Text.Json.JsonElement]::new()
            if ($root.ValueKind -ne 'Object' -or -not $root.TryGetProperty('report', [ref] $reportElement) -or
                $reportElement.ValueKind -ne 'Object' -or -not $root.TryGetProperty('results', [ref] $resultsElement) -or
                $resultsElement.ValueKind -ne 'Array') {
                throw 'Expected a JSON report object and results array.'
            }
            $report = $reportElement.GetRawText() | ConvertFrom-Json -AsHashtable
            $resultCount = $resultsElement.GetArrayLength()
            $resultIds = [Collections.Generic.HashSet[guid]]::new()
            foreach ($result in $resultsElement.EnumerateArray()) {
                $idElement = [Text.Json.JsonElement]::new()
                $id = [guid]::Empty
                if ($result.ValueKind -ne 'Object' -or -not $result.TryGetProperty('messageId', [ref] $idElement) -or
                    $idElement.ValueKind -ne 'String' -or -not [guid]::TryParse($idElement.GetString(), [ref] $id) -or
                    $id -eq [guid]::Empty -or -not $resultIds.Add($id)) {
                    throw 'The raw result contains a missing, invalid or repeated message ID.'
                }
            }
        } finally { $document.Dispose() }
    } finally { $stream.Dispose() }
    $reportFields = @{
        broker = 'broker'; inbox = 'inbox'; messages = 'messages'; warmup = 'warmup'
        codec = 'codec'; bytes = 'encodedBodyBytes'; consumers = 'consumers'; prefetch = 'prefetch'
        'inbox-batch' = 'inboxBatch'; 'concurrent-batches' = 'concurrentBatches'
        'producer-batch' = 'producerBatch'; producers = 'producers'; 'publish-parallelism' = 'publishParallelism'
        'producer-business-mode' = 'producerBusinessMode'; 'inbox-business-mode' = 'inboxBusinessMode'
        'batch-size' = 'batchSize'; channels = 'channels'; 'offered-rate' = 'offeredMessagesPerSecond'
        'rabbit-queue' = 'rabbitQueue'; 'separate-connection' = 'separateConnection'
        'kafka-partitions' = 'kafkaPartitions'; 'kafka-replicas' = 'kafkaReplicas'; 'kafka-ordered' = 'kafkaOrdered'
        'kafka-commit-every' = 'kafkaCommitEvery'; 'kafka-commit-ms' = 'kafkaCommitMs'; 'kafka-linger-ms' = 'kafkaLingerMs'
        'p99-budget-ms' = 'p99BudgetMs'
        'outbox-layout' = 'outboxLayout'; 'probe-producer-rollback' = 'producerRollbackProbePassed'
        'outbox-completion' = 'outboxCompletion'
        'dispatch-data-source' = 'dispatchDataSource'; 'dispatch-no-reset' = 'dispatchNoReset'
        'async-dispatch-commit' = 'asyncDispatchCommit'; 'commit-with-insert' = 'commitWithInsert'
        'claim-with-save' = 'claimWithSave'; 'batch-publish' = 'batchPublish'; 'wake-mode' = 'wakeMode'; 'poll-ms' = 'pollMs'
        'probe-inbox-replay' = 'inboxReplayProbePassed'; 'probe-broker-redelivery' = 'brokerRedeliveryProbePassed'
    }
    if ($Case.options.ContainsKey('outbox-writer') -and $report['outboxWriter'] -ne $Case.options['outbox-writer']) {
        throw 'Reported outbox writer differs from the planned arm.'
    }
    if (-not $Case.options.ContainsKey('inbox') -and $report['inbox'] -cne 'npgsql') {
        throw 'Reported inbox differs from the direct Npgsql default.'
    }
    if ([string]::IsNullOrWhiteSpace($report['codec']) -or [string]::IsNullOrWhiteSpace($report['ackBoundary']) -or
        $report['postgresFsync'] -cne 'on' -or $report['postgresSynchronousCommit'] -cne 'on') {
        throw 'The report is missing its codec, settlement boundary or PostgreSQL durability settings.'
    }
    $dispatchSync = if ($Case.options['async-dispatch-commit'] -eq 1) { 'off' } else { 'on' }
    if ($report.Contains('dispatchSynchronousCommit') -and $report['dispatchSynchronousCommit'] -cne $dispatchSync) {
        throw 'Reported dispatcher synchronous commit differs from the planned arm.'
    }
    foreach ($option in $reportFields.Keys) {
        if ($Case.options.ContainsKey($option) -and $report[$reportFields[$option]] -cne $Case.options[$option]) {
            throw "Reported $option differs from the planned arm."
        }
    }
    if ((Read-Metric $report 'offeredMessagesPerSecond') -ne $Case.offeredRate) { throw 'Offered rate differs from the planned arm.' }
    $handlers = Read-Metric $report 'firstBusinessHandlerEntries'
    $offered = Read-Metric $report 'offeredMessages'
    $admitted = Read-Metric $report 'admittedMessages'
    $dropped = Read-Metric $report 'droppedBeforeCommit'
    $committed = Read-Metric $report 'businessCommitted'
    $duplicates = Read-Metric $report 'duplicateDeliveriesObservedThroughLastAck'
    if ($Case.options['probe-broker-redelivery'] -eq 1 -and $duplicates -lt 1) {
        throw 'The requested broker redelivery probe did not observe a duplicate.'
    }
    if ($offered -ne $Case.options.messages -or $offered -ne ($admitted + $dropped) -or $admitted -lt 1 -or
        $admitted -ne $handlers -or $admitted -ne $committed -or $admitted -ne $resultCount) {
        throw 'Offered, admitted, dropped, handled and committed counts do not reconcile with raw results.'
    }
    if ($Case.offeredRate -eq 0 -and $dropped -ne 0) { throw 'A closed-loop arm dropped work before commit.' }
    if ($report['producerCommitToFirstHandlerMs'] -isnot [Collections.IDictionary] -or
        $report['insertToBusinessCommitMs'] -isnot [Collections.IDictionary]) {
        throw 'The report is missing latency percentiles.'
    }
    $measurementSeconds = $null
    $windowEntries = $null
    $offersInWindow = $null
    $commitsInWindow = $null
    $firstHalfP99 = $null
    $secondHalfP99 = $null
    $firstBacklogPerSecond = $null
    $backlogPerSecond = $null
    if ($Case.offeredRate -gt 0) {
        $measurementSeconds = Read-Metric $report 'measurementWindowSeconds'
        if ($measurementSeconds -le 0) { throw 'The measurement window is empty.' }
        $windowEntries = Read-Metric $report 'handlerEntriesInMeasurementWindow'
        $offersInWindow = Read-Metric $report 'offersInMeasurementWindow'
        $firstHalf = $report['measuredFirstHalf']
        $secondHalf = $report['measuredSecondHalf']
        $commitsInWindow = (Read-Metric $firstHalf 'producerCommitted') + (Read-Metric $secondHalf 'producerCommitted')
        $firstHalfP99 = Read-HalfP99 $firstHalf
        $secondHalfP99 = Read-HalfP99 $secondHalf
        $firstBacklogPerSecond = Read-Metric $report 'committedToEntryBacklogSlopeInFirstHalf' -Signed
        $backlogPerSecond = Read-Metric $report 'committedToEntryBacklogSlopeInSecondHalf' -Signed
        if ($windowEntries -gt $handlers) { throw 'In-window handler entries exceed cohort handler entries.' }
    }
    if ($Case.options.ContainsKey('p99-budget-ms') -and $report['sustainableScreen'] -isnot [bool]) {
        throw 'The paced report did not evaluate its configured p99 budget.'
    }
    $budgetVerdict = if ($null -eq $report['sustainableScreen']) { 'unscored' }
        elseif ($report['sustainableScreen']) { 'meets-screen' } else { 'outside-screen' }
    if (-not $report.Contains('firstBusinessHandlerMessagesPerSecond')) {
        throw 'The report is missing its first-handler rate.'
    }
    $entryRate = $null
    if ($Case.offeredRate -gt 0 -or $null -ne $report['firstBusinessHandlerMessagesPerSecond']) {
        $entryRate = Read-Metric $report 'firstBusinessHandlerMessagesPerSecond'
    }
    $groups = 0L
    $groupMessages = 0L
    foreach ($bucket in $report['inboxGroupHistogram']) {
        $count = Read-Metric $bucket 'count'
        $size = Read-Metric $bucket 'size'
        $groups += $count
        $groupMessages += $size * $count
    }
    # Reports from an older binary lack these, and an unpaced run reports no offer-to-commit summary: empty cells.
    $producerTransaction = $report['producerTransactionMs']
    $batchSizes = $report['dispatchBatchSizes']
    $offerToCommit = $report['scheduledToProducerCommitMs']
    # The steadier figures for comparing arms on a disk with slow stretches (benchmarks/Experiments/e23-rule-check): the
    # lower quartile of the per-second commit-to-entry p99, and the seconds whose schedule-to-commit p99 is over the budget.
    $stall = $report['stall']
    $secondP99 = @()
    $slowSeconds = $null
    if ($stall -is [Collections.IDictionary]) {
        $secondP99 = @($stall['timeline'] | ForEach-Object { $_['producerCommitToFirstHandlerP99Ms'] } |
            Where-Object { $null -ne $_ } | Sort-Object)
        if ($Case.offeredRate -gt 0) {
            $slowSeconds = @($stall['timeline'] | Where-Object { $_['scheduledToProducerCommitP99Ms'] -gt $stall['stallP99BudgetMs'] }).Count
        }
    }
    $result = @{
        broker = $report['broker']; inbox = $report['inbox']; codec = $report['codec']
        bytes = (Read-Metric $report 'encodedBodyBytes'); workers = (Read-Metric $report 'consumers')
        inboxBatch = (Read-Metric $report 'inboxBatch'); dispatcherBatches = (Read-Metric $report 'concurrentBatches')
        producers = $report['producers']; producerBatch = (Read-Metric $report 'producerBatch')
        sourceCommit = $report['sourceCommit']
        producerBusinessMode = $report['producerBusinessMode']
        outboxLayout = $report['outboxLayout']; outboxWriter = $report['outboxWriter']; outboxCompletion = $report['outboxCompletion']
        dispatchDataSource = $report['dispatchDataSource']; dispatchNoReset = $report['dispatchNoReset']
        asyncDispatchCommit = $report['asyncDispatchCommit']; dispatchSynchronousCommit = $report['dispatchSynchronousCommit']
        commitWithInsert = $report['commitWithInsert']
        claimWithSave = $report['claimWithSave']; batchPublish = $report['batchPublish']; publishParallelism = $report['publishParallelism']
        wakeMode = $report['wakeMode']; pollMs = $report['pollMs']; separateConnection = $report['separateConnection']
        producerTransactions = $(if ($report.Contains('producerTransactions')) { Read-Metric $report 'producerTransactions' })
        producerBusinessRows = $(if ($report.Contains('producerBusinessRows')) { Read-Metric $report 'producerBusinessRows' })
        meanInboxGroupSize = $(if ($groups -gt 0) { $groupMessages / $groups })
        producerTransactionMeanMs = $report['producerTransactionMeanMs']
        producerTransactionP50Ms = $(if ($producerTransaction -is [Collections.IDictionary]) { Read-Metric $producerTransaction 'p50' })
        producerTransactionP99Ms = $(if ($producerTransaction -is [Collections.IDictionary]) { Read-Metric $producerTransaction 'p99' })
        meanDispatchBatchSize = $(if ($batchSizes -is [Collections.IDictionary]) { $batchSizes['meanRows'] })
        offerToCommitP99Ms = $(if ($offerToCommit -is [Collections.IDictionary]) { Read-Metric $offerToCommit 'p99' })
        offered = $offered; admitted = $admitted; dropped = $dropped; firstHandlerEntries = $handlers
        measurementSeconds = $measurementSeconds; handlerEntriesInWindow = $windowEntries; offersInWindow = $offersInWindow
        producerMessagesCommittedInWindow = $commitsInWindow; firstHalfP99Ms = $firstHalfP99; secondHalfP99Ms = $secondHalfP99
        firstHalfBacklogPerSecond = $firstBacklogPerSecond; secondHalfBacklogPerSecond = $backlogPerSecond
        sustainableScreen = $report['sustainableScreen']; budgetVerdict = $budgetVerdict
        producerPerSecond = (Read-Metric $report 'producerMessagesPerSecond')
        firstHandlerPerSecond = $entryRate
        committedPerSecond = (Read-Metric $report 'businessCommittedMessagesPerSecond')
        acknowledgedPerSecond = (Read-Metric $report 'acknowledgedMessagesPerSecond')
        firstHandlerP95Ms = (Read-Metric $report['producerCommitToFirstHandlerMs'] 'p95' -Signed)
        firstHandlerP99Ms = (Read-Metric $report['producerCommitToFirstHandlerMs'] 'p99' -Signed)
        # Nearest rank, as the harness takes its percentiles.
        firstHandlerSecondP99LowerQuartileMs = $(if ($secondP99.Count) { $secondP99[[Math]::Ceiling($secondP99.Count * 0.25) - 1] })
        slowSeconds = $slowSeconds
        insertToFirstHandlerP99Ms = $(if ($report.Contains('insertToFirstHandlerMs')) {
            Read-Metric $report['insertToFirstHandlerMs'] 'p99'
        })
        businessP95Ms = (Read-Metric $report['insertToBusinessCommitMs'] 'p95')
        businessP99Ms = (Read-Metric $report['insertToBusinessCommitMs'] 'p99')
        settlementP99Ms = $(if ($report.Contains('businessCommitToAcknowledgementMs')) {
            Read-Metric $report['businessCommitToAcknowledgementMs'] 'p99'
        })
        duplicates = $duplicates
        ackBoundary = $report['ackBoundary']; runtime = $report['runtime']
    }
    # A report from a binary older than these counters has no postgresDisk; its columns stay empty.
    $disk = $report['postgresDisk']
    foreach ($column in $diskColumns) { $result[$column] = if ($disk -is [Collections.IDictionary]) { $disk[$column] } }
    $result
}

function Save-TuningPairs($Rows) {
    $byArm = @{}
    foreach ($row in $Rows) { $byArm["$($row.lane)|$($row.round)|$($row.offeredRate)|$($row.arm)"] = $row }
    $pairs = @(
        foreach ($candidate in $Rows) {
            $candidateSuffix = if ($candidate.lane -eq 'wake-mode') { '-(poll|listen-notify|wal)$' } else { '-candidate$' }
            if ($candidate.arm -notmatch $candidateSuffix) { continue }
            $controlSuffix = if ($candidate.lane -eq 'wake-mode') { '-in-process' } else { '-control' }
            $controlArm = $candidate.arm -replace $candidateSuffix, $controlSuffix
            $control = $byArm["$($candidate.lane)|$($candidate.round)|$($candidate.offeredRate)|$controlArm"]
            if ($null -eq $control) { continue }
            $matched = $candidate.status -eq 'passed' -and $control.status -eq 'passed'
            [pscustomobject] [ordered] @{
                option = $candidate.lane; round = $candidate.round; offeredRate = $candidate.offeredRate
                control = $control.arm; candidate = $candidate.arm; controlStatus = $control.status; candidateStatus = $candidate.status
                controlEntriesPerSecond = $control.firstHandlerPerSecond; candidateEntriesPerSecond = $candidate.firstHandlerPerSecond
                entryRateDelta = $(if ($matched -and $null -ne $control.firstHandlerPerSecond -and $null -ne $candidate.firstHandlerPerSecond) {
                    $candidate.firstHandlerPerSecond - $control.firstHandlerPerSecond
                })
                controlP99Ms = $control.firstHandlerP99Ms; candidateP99Ms = $candidate.firstHandlerP99Ms
                entryP99DeltaMs = $(if ($matched) { $candidate.firstHandlerP99Ms - $control.firstHandlerP99Ms })
                controlInsertToEntryP99Ms = $control.insertToFirstHandlerP99Ms; candidateInsertToEntryP99Ms = $candidate.insertToFirstHandlerP99Ms
                insertToEntryP99DeltaMs = $(if ($matched -and $null -ne $control.insertToFirstHandlerP99Ms -and $null -ne $candidate.insertToFirstHandlerP99Ms) {
                    $candidate.insertToFirstHandlerP99Ms - $control.insertToFirstHandlerP99Ms
                })
                controlSettlementP99Ms = $control.settlementP99Ms; candidateSettlementP99Ms = $candidate.settlementP99Ms
                controlBudget = $control.budgetVerdict; candidateBudget = $candidate.budgetVerdict
                controlDrops = $control.dropped; candidateDrops = $candidate.dropped
            }
        }
    )
    if ($pairs.Count) { $pairs | Export-Csv -LiteralPath (Join-Path $outputDir 'tuning-pairs.csv') -Encoding utf8 }
}

Save-Manifest
Write-Host "Artifacts in $outputDir ($($plan.Count) arms)."
if ($PlanOnly) { return }

$rows = @(
    foreach ($case in $plan) {
        [pscustomobject] [ordered] @{
            status = 'pending'; executionEvidence = $executionEvidence; lane = $case.lane; round = $case.round; arm = $case.arm
            broker = $case.options.broker; inbox = $null; codec = $null; bytes = $null
            workers = $null; inboxBatch = $null; dispatcherBatches = $null; offeredRate = $case.offeredRate
            producers = $null; producerBatch = $null; sourceCommit = $null
            producerBusinessMode = $null; producerTransactions = $null; producerBusinessRows = $null
            outboxLayout = $null; outboxWriter = $null; outboxCompletion = $null
            dispatchDataSource = $null; dispatchNoReset = $null; asyncDispatchCommit = $null
            dispatchSynchronousCommit = $null; commitWithInsert = $null
            claimWithSave = $null; batchPublish = $null; publishParallelism = $null
            wakeMode = $null; pollMs = $null; separateConnection = $null
            meanInboxGroupSize = $null
            producerTransactionMeanMs = $null; producerTransactionP50Ms = $null; producerTransactionP99Ms = $null
            meanDispatchBatchSize = $null
            offerToCommitP99Ms = $null
            offered = $null; admitted = $null; dropped = $null; firstHandlerEntries = $null
            measurementSeconds = $null; handlerEntriesInWindow = $null; offersInWindow = $null
            producerMessagesCommittedInWindow = $null; firstHalfP99Ms = $null; secondHalfP99Ms = $null
            firstHalfBacklogPerSecond = $null; secondHalfBacklogPerSecond = $null
            sustainableScreen = $null; budgetVerdict = $null; producerPerSecond = $null; firstHandlerPerSecond = $null
            committedPerSecond = $null; acknowledgedPerSecond = $null
            firstHandlerP95Ms = $null; firstHandlerP99Ms = $null; firstHandlerSecondP99LowerQuartileMs = $null
            slowSeconds = $null; insertToFirstHandlerP99Ms = $null
            businessP95Ms = $null; businessP99Ms = $null
            settlementP99Ms = $null
            walSyncs = $null; walSyncMs = $null; walWrites = $null; walWriteMs = $null; walBytes = $null; commits = $null
            writeTransactions = $null; walSyncsPerSecond = $null; msPerWalSync = $null; commitsPerWalSync = $null
            writeTransactionsPerWalSync = $null; walSyncTimeRatio = $null
            trackWalIoTiming = $null; checkpointsInWindow = $null; otherClients = $null; otherDatabaseWrites = $null
            disturbed = $null; disturbedReason = $null
            duplicates = $null; ackBoundary = $null; runtime = $null; raw = $case.raw; incompleteReport = $null
            log = $case.log; error = $null
        }
    }
)
$rows | Export-Csv -LiteralPath $csvPath -Encoding utf8

$previousSourceCommit = $env:OUTBOX_BENCHMARK_SOURCE_COMMIT
Push-Location -LiteralPath $root
try {
    foreach ($variable in 'OUTBOX_COMPARISON_CONNECTION', 'OUTBOX_COMPARISON_AMQP', 'OUTBOX_COMPARISON_KAFKA',
        'OUTBOX_COMPARISON_NATS', 'OUTBOX_COMPARISON_RABBITMQ') {
        if (Test-Path -LiteralPath "Env:$variable") { throw "Unset $variable to use the disposable benchmark services." }
    }
    if (Get-Process -Name testhost -ErrorAction SilentlyContinue) { throw 'A test host is running.' }
    if (-not $IsWindows) {
        $processList = Get-Command ps -CommandType Application -TotalCount 1
        if (& $processList -eo args | Where-Object { $_ -match '(^|\s|[/\\])testhost(?:[.]dll)?(\s|$)' }) {
            throw 'A test host is running.'
        }
    }
    $manifest.status = 'preparing'
    Save-Manifest

    $commit = (Invoke-Checked git @('rev-parse', 'HEAD') 'git-head.txt').Trim()
    $gitStatus = Invoke-Checked git @('status', '--porcelain=v1', '--untracked-files=all') 'git-status.txt'
    $null = Invoke-Checked git @('diff', '--no-ext-diff', '--binary', 'HEAD', '--') 'git-diff.patch'
    $untracked = Invoke-Checked git @('ls-files', '--others', '--exclude-standard', '-z') 'git-untracked.txt'
    $manifest.source = @{
        commit = $commit; dirty = -not [string]::IsNullOrWhiteSpace($gitStatus); status = 'git-status.txt'
        diff = 'git-diff.patch'; runnerSha256 = (Get-FileHash -LiteralPath $PSCommandPath).Hash
        composeSha256 = (Get-FileHash -LiteralPath $composeFile).Hash
        untracked = @(
            foreach ($path in $untracked -split "`0") {
                if ($path -and (Test-Path -LiteralPath $path -PathType Leaf)) {
                    $copy = $null
                    if ($path -like 'benchmarks/Outbox.EndToEnd/*') {
                        $copy = "source-files/$path"
                        $destination = Join-Path $outputDir $copy
                        $null = [IO.Directory]::CreateDirectory((Split-Path -Parent $destination))
                        Copy-Item -LiteralPath $path -Destination $destination
                    }
                    @{ path = $path; sha256 = (Get-FileHash -LiteralPath $path).Hash; capturedCopy = $copy }
                }
            }
        )
    }
    $null = Invoke-Checked dotnet @('--info') 'dotnet-info.txt'
    $cpu = if ($IsWindows) {
        (Get-CimInstance Win32_Processor).Name
    } elseif ($IsLinux) {
        $cpuInfo = Select-String -Path /proc/cpuinfo -Pattern '^model name\s*:' | Select-Object -First 1
        if ($cpuInfo) { ($cpuInfo.Line -split ':', 2)[1].Trim() }
    } else {
        & sysctl -n machdep.cpu.brand_string
    }
    $manifest.environment = @{
        os = [Runtime.InteropServices.RuntimeInformation]::OSDescription; cpu = $cpu
        architecture = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
        logicalProcessors = [Environment]::ProcessorCount; powershell = $PSVersionTable.PSVersion.ToString()
        dotnet = 'dotnet-info.txt'; gcAndJitEnvironment = @(Get-ChildItem Env: | Where-Object Name -Match '^(DOTNET_|COMPlus_)(gc|Tiered|TC_|ReadyToRun)' | Sort-Object Name | Select-Object Name, Value)
    }
    if (-not $NoBuild) { $null = Invoke-Checked dotnet $buildArgs 'build.log' }
    $env:OUTBOX_BENCHMARK_SOURCE_COMMIT = if (-not $NoBuild) { $commit } elseif ($SnapshotSourceCommit) { $SnapshotSourceCommit }
    if (-not (Test-Path -LiteralPath $dll -PathType Leaf)) { throw "Benchmark binary missing at $dll." }
    $manifest.binary = @{
        path = $dll; sha256 = (Get-FileHash -LiteralPath $dll).Hash
        runtimeConfigSha256 = (Get-FileHash -LiteralPath ([IO.Path]::ChangeExtension($dll, '.runtimeconfig.json'))).Hash
        dependenciesSha256 = (Get-FileHash -LiteralPath ([IO.Path]::ChangeExtension($dll, '.deps.json'))).Hash
        outputFiles = @(
            Get-ChildItem -LiteralPath $binaryRoot -File -Recurse | Sort-Object FullName | ForEach-Object {
                @{ path = [IO.Path]::GetRelativePath($binaryRoot, $_.FullName); sha256 = (Get-FileHash -LiteralPath $_.FullName).Hash }
            }
        )
    }
    foreach ($prior in $resumedRuns) {
        if ($prior.binarySha256 -ne $manifest.binary.sha256 -or $prior.dependenciesSha256 -ne $manifest.binary.dependenciesSha256 -or
            $prior.runtimeConfigSha256 -ne $manifest.binary.runtimeConfigSha256 -or $prior.composeSha256 -ne $manifest.source.composeSha256) {
            throw "Resume binary or Compose configuration differs from $($prior.directory)."
        }
    }
    Save-Manifest

    $context = (Invoke-Checked docker @('context', 'show') 'docker-context.txt').Trim()
    $endpoint = (Invoke-Checked docker @('context', 'inspect', '--format', '{{(index .Endpoints "docker").Host}}', $context) 'docker-endpoint.txt').Trim()
    if ($env:DOCKER_HOST -and -not $env:DOCKER_CONTEXT) { $endpoint = $env:DOCKER_HOST }
    if ($endpoint -notmatch '^(unix|npipe)://') { throw 'Use a local Docker Engine context.' }
    $null = Invoke-Checked docker @('version') 'docker-version.txt'
    $null = Invoke-Checked docker @('compose', 'version') 'compose-version.txt'
    $null = Invoke-Checked docker ($composeArgs + @('config')) 'compose-config.yml'
    $null = Invoke-Checked docker $upArgs 'compose-up.log'
    foreach ($service in $serviceNames) {
        $ids = @(Invoke-Checked docker ($composeArgs + @('ps', '-q', $service)) "docker-$service-id.txt" |
            ForEach-Object { $_ -split '\r?\n' } | Where-Object { $_ })
        if ($ids.Count -ne 1) { throw "Expected one running Compose container for $service." }
        $container = Invoke-Checked docker @('inspect', $ids[0]) "docker-$service.json" | ConvertFrom-Json -AsHashtable
        if (-not $InMemoryDiagnostic -and $container.HostConfig['Tmpfs']) {
            throw "The benchmark service $service has tmpfs mounts. Restore the ordinary Compose services first."
        }
        $labels = $container.Config.Labels
        $internal, $external = $ports[$service]
        $bindings = @($container.NetworkSettings.Ports["$internal/tcp"])
        if ($labels['com.docker.compose.project'] -cne 'outbox-benchmarks' -or
            $labels['com.docker.compose.service'] -cne $service -or -not $container.State.Running -or
            $bindings.Count -ne 1 -or $bindings[0].HostIp -cne '127.0.0.1' -or $bindings[0].HostPort -ne $external) {
            throw "Compose labels, running state or loopback binding do not match the benchmark service $service."
        }
        $manifest.containers += @{
            service = $service; id = $container.Id; image = $container.Config.Image; imageId = $container.Image
            startedAt = $container.State.StartedAt; port = $external; inspection = "docker-$service.json"
        }
    }
    Wait-Postgres

    $manifest.status = 'running'
    Save-Manifest
    for ($i = 0; $i -lt $plan.Count; $i++) {
        $case = $plan[$i]
        $row = $rows[$i]
        $case.startedUtc = [DateTimeOffset]::UtcNow.ToString('o')
        Write-Host "[$($i + 1)/$($plan.Count)] $($case.lane) round $($case.round) $($case.arm) rate=$($case.offeredRate)"
        try {
            if ($BeforeEachCase) { $null = & $BeforeEachCase $case }
            $case.exitCode = Write-CommandLog $case.command $case.arguments $case.log
            if ($case.exitCode -ne 0) { throw "Benchmark exited with code $($case.exitCode). See $($case.log)." }
            $metrics = Read-Result $case
            foreach ($metric in $metrics.Keys) { $row.$metric = $metrics[$metric] }
            $case.status = $row.status = 'passed'
        }
        catch {
            $case.status = $row.status = 'failed'
            $case.error = $row.error = $_.Exception.Message
            $partial = $case.raw + '.incomplete.json'
            if (Test-Path -LiteralPath (Join-Path $outputDir $partial) -PathType Leaf) {
                $case.incompleteReport = $row.incompleteReport = $partial
            }
            Write-Warning "$($case.arm) failed. $($case.error)"
        }
        $case.completedUtc = [DateTimeOffset]::UtcNow.ToString('o')
        Save-Manifest
        $rows | Export-Csv -LiteralPath $csvPath -Encoding utf8
    }
    if ($CompareOption) { Save-TuningPairs $rows }
    $failed = @($plan | Where-Object status -ne 'passed').Count
    if ($failed) { throw "$failed of $($plan.Count) arms failed. See $csvPath." }
    $manifest.status = 'passed'
    Write-Host "All $($plan.Count) arms passed. Summary saved to $csvPath"
    $scored = @($rows | Where-Object { $null -ne $_.sustainableScreen })
    if ($scored.Count) {
        $metBudget = @($scored | Where-Object sustainableScreen -EQ $true).Count
        Write-Host "$metBudget of $($scored.Count) paced arms met the screen criteria."
    }
}
catch {
    $manifest.status = 'failed'
    $manifest.error = $_.Exception.Message
    throw
}
finally {
    $env:OUTBOX_BENCHMARK_SOURCE_COMMIT = $previousSourceCommit
    $manifest.completedUtc = [DateTimeOffset]::UtcNow.ToString('o')
    Save-Manifest
    Pop-Location
}
