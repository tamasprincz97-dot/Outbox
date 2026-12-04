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
.NOTES
Use a quiet Linux host for timing profiles. Smoke is a functional check. Use PowerShell call syntax
as in the second example for an array of offered rates. A supplied rate adds a paced block after the
burst controls. The benchmark services use the repository's fixed loopback ports and stay running.
#>
[CmdletBinding()]
param(
    [ValidateSet('Smoke', 'Rabbit', 'Kafka', 'Full')]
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
    [ValidateRange(0, 10000)]
    [int] $Warmup,
    [string] $OutputRoot = (Join-Path $PSScriptRoot 'bin/matrix'),
    [switch] $IncludeTuned,
    [switch] $PlanOnly,
    [switch] $NoBuild
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false

if ($Stage -ne 'All' -and $Profile -ne 'Full') { throw '-Stage requires -Profile Full.' }
if ($IncludeTuned -and ($Profile -ne 'Full' -or $Stage -notin 'All', 'Brokers')) {
    throw '-IncludeTuned requires the Full broker screen.'
}
if ($Profile -eq 'Smoke' -and $OfferedRate) { throw 'Smoke has its own paced case. Use another profile to supply rates.' }
if ($P99BudgetMs -and -not $OfferedRate -and $Profile -ne 'Smoke') { throw '-P99BudgetMs requires a paced arm.' }
$executionEvidence = if ($Profile -eq 'Smoke') { 'functional-smoke' }
    elseif ($IsLinux) { 'linux-timing-run' }
    elseif ($IsWindows) { 'windows-screen' }
    else { 'host-screen' }
if (-not $PlanOnly -and -not $IsLinux -and $Profile -ne 'Smoke') {
    Write-Warning 'This run records screening evidence. Use a quiet Linux run to decide timing gates.'
}

$defaults = switch ($Profile) {
    'Smoke' { @{ rounds = 1; messages = 32; warmup = 8 } }
    'Rabbit' { @{ rounds = 5; messages = 20000; warmup = 500 } }
    'Kafka' { @{ rounds = 5; messages = 5000; warmup = 500 } }
    'Full' { @{ rounds = 3; messages = 8000; warmup = 500 } }
}
if (-not $PSBoundParameters.ContainsKey('Rounds')) { $Rounds = $defaults.rounds }
if (-not $PSBoundParameters.ContainsKey('Messages')) { $Messages = $defaults.messages }
if (-not $PSBoundParameters.ContainsKey('Warmup')) { $Warmup = $defaults.warmup }

function New-Arm($Name, $Lane, $Options) {
    [pscustomobject] @{ name = $Name; lane = $Lane; options = $Options }
}

$brokers = 'rabbitmq', 'rabbitmq-amqp10', 'kafka', 'kafka-dekaf', 'jetstream'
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
            $control = @{
                broker = 'rabbitmq'; codec = 'json'; bytes = 8192; consumers = 8; prefetch = 256
                producers = 4; 'producer-batch' = 100; 'publish-parallelism' = 16; 'batch-size' = 100
            }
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
$dll = Join-Path $PSScriptRoot 'bin/Release/net10.0/Outbox.EndToEnd.dll'
$manifestPath = Join-Path $outputDir 'manifest.json'
$csvPath = Join-Path $outputDir 'summary.csv'
$buildArgs = @('build', $projectFile, '-c', 'Release', '--nologo')
$composeArgs = @('compose', '--project-name', 'outbox-benchmarks', '-f', $composeFile)
$ports = [ordered] @{ pg = @(5432, 55432); rabbit = @(5672, 55672); kafka = @(39092, 39092); nats = @(4222, 44222) }
$brokerServices = @{
    rabbitmq = 'rabbit'; 'rabbitmq-amqp10' = 'rabbit'; kafka = 'kafka'; 'kafka-dekaf' = 'kafka'; jetstream = 'nats'
}

$random = [Random]::new($Seed)
$plan = @(
    foreach ($rate in @(0) + @($OfferedRate | Select-Object -Unique)) {
        foreach ($lane in $arms.lane | Select-Object -Unique) {
            for ($round = 1; $round -le $Rounds; $round++) {
                $shuffled = @($arms | Where-Object lane -CEQ $lane)
                for ($i = $shuffled.Count - 1; $i -gt 0; $i--) {
                    $j = $random.Next($i + 1)
                    $shuffled[$i], $shuffled[$j] = $shuffled[$j], $shuffled[$i]
                }
                foreach ($arm in $shuffled) {
                    $options = @{ messages = $Messages; warmup = $Warmup } + $arm.options
                    if ($rate -gt 0) { $options['offered-rate'] = $rate }
                    $actualRate = if ($options.ContainsKey('offered-rate')) { $options['offered-rate'] } else { 0 }
                    if ($actualRate -gt 0) {
                        $runLimit = [math]::Max(180, [math]::Ceiling($Messages / $actualRate) + 120)
                        if ($runLimit -gt 86400) { throw 'The paced cohort exceeds the supported run duration.' }
                        $options['run-timeout-seconds'] = [int] $runLimit
                        if ($P99BudgetMs) { $options['p99-budget-ms'] = $P99BudgetMs }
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

$serviceNames = @('pg') + @($plan.options.broker | ForEach-Object { $brokerServices[$_] } | Select-Object -Unique)
$upArgs = $composeArgs + @('up', '-d', '--no-recreate', '--wait', '--wait-timeout', '120') + $serviceNames
$manifest = [ordered] @{
    version = 1; profile = $Profile; stage = $Stage; rounds = $Rounds; seed = $Seed; executionEvidence = $executionEvidence
    status = 'planned'; error = $null; startedUtc = [DateTimeOffset]::UtcNow.ToString('o'); completedUtc = $null
    roundsShuffle = 'Seeded System.Random Fisher-Yates within each lane, rate and round'
    noBuild = [bool] $NoBuild; planOnly = [bool] $PlanOnly; includeTuned = [bool] $IncludeTuned
    workingDirectory = $root; outputDirectory = $outputDir
    build = @{ command = 'dotnet'; arguments = $buildArgs; log = 'build.log' }
    services = @{ command = 'docker'; arguments = $upArgs; log = 'compose-up.log' }
    source = $null; binary = $null; environment = $null; containers = @(); cases = $plan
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

function Read-Result($Case) {
    $path = Join-Path $outputDir $Case.raw
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Missing raw JSON $($Case.raw)." }
    $raw = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json -AsHashtable
    if ($raw -isnot [Collections.IDictionary] -or $raw['report'] -isnot [Collections.IDictionary] -or
        $raw['results'] -isnot [array]) { throw 'Expected a JSON report object and results array.' }
    $report = $raw['report']
    $reportFields = @{
        broker = 'broker'; inbox = 'inbox'; messages = 'messages'; warmup = 'warmup'
        codec = 'codec'; bytes = 'encodedBodyBytes'; consumers = 'consumers'; prefetch = 'prefetch'
        'inbox-batch' = 'inboxBatch'; 'concurrent-batches' = 'concurrentBatches'
        'producer-batch' = 'producerBatch'; producers = 'producers'; 'publish-parallelism' = 'publishParallelism'
        'batch-size' = 'batchSize'; channels = 'channels'; 'offered-rate' = 'offeredMessagesPerSecond'
        'rabbit-queue' = 'rabbitQueue'; 'separate-connection' = 'separateConnection'
        'kafka-partitions' = 'kafkaPartitions'; 'kafka-replicas' = 'kafkaReplicas'; 'kafka-ordered' = 'kafkaOrdered'
        'kafka-commit-every' = 'kafkaCommitEvery'; 'kafka-commit-ms' = 'kafkaCommitMs'; 'kafka-linger-ms' = 'kafkaLingerMs'
        'p99-budget-ms' = 'p99BudgetMs'
        'outbox-layout' = 'outboxLayout'; 'probe-producer-rollback' = 'producerRollbackProbePassed'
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
    if ($offered -ne $Messages -or $offered -ne ($admitted + $dropped) -or $admitted -lt 1 -or
        $admitted -ne $handlers -or $admitted -ne $committed -or $admitted -ne $raw['results'].Length) {
        throw 'Offered, admitted, dropped, handled and committed counts do not reconcile with raw results.'
    }
    if ($Case.offeredRate -eq 0 -and $dropped -ne 0) { throw 'A closed-loop arm dropped work before commit.' }
    $resultIds = [Collections.Generic.HashSet[guid]]::new()
    foreach ($result in $raw['results']) {
        $id = [guid]::Empty
        if ($result -isnot [Collections.IDictionary] -or -not [guid]::TryParse($result['messageId'], [ref] $id) -or
            $id -eq [guid]::Empty -or -not $resultIds.Add($id)) {
            throw 'The raw result contains a missing, invalid or repeated message ID.'
        }
    }
    if ($report['producerCommitToFirstHandlerMs'] -isnot [Collections.IDictionary] -or
        $report['insertToBusinessCommitMs'] -isnot [Collections.IDictionary]) {
        throw 'The report is missing latency percentiles.'
    }
    $measurementSeconds = $null
    $windowEntries = $null
    $offersInWindow = $null
    $firstBacklogPerSecond = $null
    $backlogPerSecond = $null
    if ($Case.offeredRate -gt 0) {
        $measurementSeconds = Read-Metric $report 'measurementWindowSeconds'
        if ($measurementSeconds -le 0) { throw 'The measurement window is empty.' }
        $windowEntries = Read-Metric $report 'handlerEntriesInMeasurementWindow'
        $offersInWindow = Read-Metric $report 'offersInMeasurementWindow'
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
    @{
        broker = $report['broker']; inbox = $report['inbox']; codec = $report['codec']
        bytes = (Read-Metric $report 'encodedBodyBytes'); workers = (Read-Metric $report 'consumers')
        inboxBatch = (Read-Metric $report 'inboxBatch'); dispatcherBatches = (Read-Metric $report 'concurrentBatches')
        offered = $offered; admitted = $admitted; dropped = $dropped; firstHandlerEntries = $handlers
        measurementSeconds = $measurementSeconds; handlerEntriesInWindow = $windowEntries; offersInWindow = $offersInWindow
        firstHalfBacklogPerSecond = $firstBacklogPerSecond; secondHalfBacklogPerSecond = $backlogPerSecond
        sustainableScreen = $report['sustainableScreen']; budgetVerdict = $budgetVerdict
        producerPerSecond = (Read-Metric $report 'producerMessagesPerSecond')
        firstHandlerPerSecond = $entryRate
        committedPerSecond = (Read-Metric $report 'businessCommittedMessagesPerSecond')
        acknowledgedPerSecond = (Read-Metric $report 'acknowledgedMessagesPerSecond')
        firstHandlerP95Ms = (Read-Metric $report['producerCommitToFirstHandlerMs'] 'p95' -Signed)
        firstHandlerP99Ms = (Read-Metric $report['producerCommitToFirstHandlerMs'] 'p99' -Signed)
        businessP95Ms = (Read-Metric $report['insertToBusinessCommitMs'] 'p95')
        businessP99Ms = (Read-Metric $report['insertToBusinessCommitMs'] 'p99')
        duplicates = $duplicates
        ackBoundary = $report['ackBoundary']; runtime = $report['runtime']
    }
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
            offered = $null; admitted = $null; dropped = $null; firstHandlerEntries = $null
            measurementSeconds = $null; handlerEntriesInWindow = $null; offersInWindow = $null
            firstHalfBacklogPerSecond = $null; secondHalfBacklogPerSecond = $null
            sustainableScreen = $null; budgetVerdict = $null; producerPerSecond = $null; firstHandlerPerSecond = $null
            committedPerSecond = $null; acknowledgedPerSecond = $null
            firstHandlerP95Ms = $null; firstHandlerP99Ms = $null; businessP95Ms = $null; businessP99Ms = $null
            duplicates = $null; ackBoundary = $null; runtime = $null; raw = $case.raw; incompleteReport = $null
            log = $case.log; error = $null
        }
    }
)
$rows | Export-Csv -LiteralPath $csvPath -NoTypeInformation -Encoding utf8

$previousSourceCommit = $env:OUTBOX_BENCHMARK_SOURCE_COMMIT
Push-Location -LiteralPath $root
try {
    foreach ($variable in 'OUTBOX_COMPARISON_CONNECTION', 'OUTBOX_COMPARISON_AMQP', 'OUTBOX_COMPARISON_KAFKA',
        'OUTBOX_COMPARISON_NATS', 'OUTBOX_COMPARISON_RABBITMQ') {
        if (Test-Path -LiteralPath "Env:$variable") { throw "Unset $variable to use the disposable benchmark services." }
    }
    if (Get-Process -Name testhost -ErrorAction SilentlyContinue) { throw 'A test host is running.' }
    if (-not $IsWindows) {
        $processList = Get-Command ps -CommandType Application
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
    $env:OUTBOX_BENCHMARK_SOURCE_COMMIT = if (-not $NoBuild) { $commit }
    if (-not (Test-Path -LiteralPath $dll -PathType Leaf)) { throw "Benchmark binary missing at $dll." }
    $binaryRoot = Split-Path -Parent $dll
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
        $rows | Export-Csv -LiteralPath $csvPath -NoTypeInformation -Encoding utf8
    }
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
