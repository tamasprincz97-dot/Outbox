#requires -Version 7.2
<#
.SYNOPSIS
One unattended measurement session for an idle machine: the test suite, a functional smoke, the search for the limit
at 3,000 events per second, and the investigation of the slow Dekaf route.
.DESCRIPTION
Start it and leave the machine alone until it prints its summary. Do not click into the console window: a selection
freezes the run on Windows. Every phase saves its results as it goes, so an interrupted session keeps what finished.

Phases, in the order they run:
  Tests     Builds the solution and runs the test project for both table layouts. A failure is recorded and the
            session continues, so read the test line of the summary before trusting any timing.
  Preflight Once the services are up: preflight.txt with the facts that decide whether the numbers can be trusted (OS,
            WSL, CPUs, memory, clock source, pressure, Docker engine, file system, pg_test_fsync). Every probe is best
            effort; a failed probe writes one line and the session goes on.
  Smoke    run-matrix.ps1 -Profile Smoke: every broker route and inbox mode once. A failure stops the session.
  Ladder    The control topology (8 inbox workers, groups of up to 4, 4 dispatcher batches, 5 events per business
            transaction, 8 KiB JSON, RabbitMQ) at 1,500 to 3,500 offered events per second.
  Dispatch  The control with 1, 2 or 4 dispatcher batches at 1,500 and 3,000 events/s, for the default of
            OutboxOptions.ConcurrentBatches (1 today).
  Producer  At 3,000 events/s: more producer workers, a longer producer queue, CommitWithInsert, and 1 or 3 events
            per transaction. The earlier misses at 3,000 were offers dropped before the producer's commit.
  Topology  At 3,000 events/s: 8 or 16 inbox workers, groups of 4 or 16, 2 or 4 dispatcher batches.
  Tuning    At 3,000 events/s: eight single-option pairs against the control (see run-matrix.ps1 -CompareOption).
  Kafka     Confluent against Dekaf: a burst with ten setting variants per client, a paced pair at 1,500 events/s,
            and traced arms whose sidecars time each publish call.
  DiskProof Diagnostics, not results. The Ladder's arm at 3,000 events/s on the ordinary server (control), with
            synchronous_commit=off (async-commit), with the data directory in memory (tmpfs, compose.tmpfs.yml) and with
            8 GB shared_buffers (big-buffers, compose.bigbuffers.yml). Each round recreates PostgreSQL three times; the
            phase always leaves the ordinary server running. See docs/performance/disk-bottleneck-diagnosis-guide.md.

Three more phases run only when named in -Phase:
  DispatchCheck  The control with 1 or 2 dispatcher batches and inbox groups of up to 1 or 4, at 1,500 events/s
            (-DispatchCheckCap1Rate for the arms with groups of 1). Writes dispatchcheck-pairs.csv.
  Readiness Diagnostics, not results. The control (4 dispatcher batches, groups of up to 4) at 1,500 events/s once per
            round. Adjacent runs pair under DispatchCheck's sync-cost rule; GO when the first 6 pairs are all clean.
  MemoryLadder   Diagnostics, not results. The control topology with 8 producer workers on the tmpfs server at 3,000 to
            8,000 events/s, to see where the application limit is once the disk is out of the way. Kafka is stopped
            and RabbitMQ keeps its data in memory (compose.rabbitmem.yml) for the phase. Every run gets a fresh tmpfs
            server (PG_TMPFS_SIZE=12g, PG_MEM_LIMIT=14g, PG_MAX_WAL_SIZE=16GB): ANALYZE, CHECKPOINT, a 2 s pause, a
            check that the Docker VM has the memory the containers may use, the run, then a capacity stop once the
            tmpfs is more than 75 % full. The phase always leaves the ordinary servers running.

Every arm runs with track_wal_io_timing=on (PG_TRACK_WAL_IO_TIMING in compose.yml), and every run reports its WAL
syncs, sync time and commits in session-arms.csv.

Every run outside DiskProof and MemoryLadder gets a recreated PostgreSQL first (tmpfs under -InMemory, else the
ordinary server) with ANALYZE, CHECKPOINT and a 2 s pause, so no run starts from what an earlier one left. Those two
phases recreate their own. -SharedServer keeps one server per phase instead.

Results go to a new folder under the OutboxExperiments folder of the local application data (on Linux
~/.local/share/OutboxExperiments). session-summary.txt has one line per arm, session-arms.csv one line per run,
kafka-trace-summary.csv the publish timings.

On Windows the script keeps the machine awake while it runs. In WSL or Linux, turn sleep off yourself first; in WSL
that is the Windows host's sleep. On Linux the script expects a running Docker Engine (sudo systemctl start docker).

The script runs on Windows and inside a WSL or Linux shell. Windows and WSL results are separate screens: compare
arms only within one session's environment.
.EXAMPLE
pwsh -File benchmarks/Outbox.EndToEnd/run-quiet-session.ps1
.EXAMPLE
pwsh -File benchmarks/Outbox.EndToEnd/run-quiet-session.ps1 -Phase Smoke,Ladder,Producer
.EXAMPLE
./benchmarks/Outbox.EndToEnd/run-quiet-session.ps1 -PlanOnly
#>
[CmdletBinding()]
param(
    # Tests, Preflight, Smoke, Ladder, Dispatch, Producer, Topology, Tuning, Kafka, DiskProof, MemoryLadder,
    # DispatchCheck, Readiness. Default: all of them except MemoryLadder, DispatchCheck and Readiness.
    [string[]] $Phase = @('Tests', 'Preflight', 'Smoke', 'Ladder', 'Dispatch', 'Producer', 'Topology', 'Tuning', 'Kafka', 'DiskProof'),
    # Rounds of the phases that carry a verdict (Ladder, Dispatch, Producer, DispatchCheck, Readiness), and of DiskProof
    # and MemoryLadder.
    [ValidateRange(1, 20)]
    [int] $Rounds = 5,
    # Rounds of the screening phases (Topology, Tuning, Kafka).
    [ValidateRange(1, 20)]
    [int] $ScreenRounds = 3,
    [ValidateRange(10, 600)]
    [int] $WindowSeconds = 60,
    [string] $RunRoot,
    # The shuffle seed run-matrix.ps1 gets for every matrix phase. Without it run-matrix.ps1 uses its own default.
    [Nullable[int]] $Seed,
    # Offered rate of DispatchCheck's arms with inbox groups of up to 1; the arms with groups of 4 stay at 1,500.
    [ValidateRange(1, 1000000)]
    [int] $DispatchCheckCap1Rate = 1500,
    # Runs Dispatch, Producer, Topology, Tuning and Kafka on the tmpfs PostgreSQL and the in-memory RabbitMQ, to compare
    # variants; never production rates. Not with Ladder, DiskProof, MemoryLadder, DispatchCheck or Readiness.
    [switch] $InMemory,
    # Under -InMemory, the offered rate in place of 3,000 events/s; Dispatch keeps its 1,500 arm.
    [ValidateRange(1, 1000000)]
    [int] $InMemoryRate = 6000,
    # Reuse the ordinary PostgreSQL server, or recreate once per in-memory phase.
    [switch] $SharedServer,
    # One paced Dispatch control and one small burst per Kafka client on fresh in-memory servers.
    [switch] $Pilot,
    # Prints every arm without building, starting a service or running anything.
    [switch] $PlanOnly
)

$ErrorActionPreference = 'Stop'
# pwsh -File passes "Ladder,Kafka" as one string.
$Phase = @($Phase -split ',' | ForEach-Object Trim | Where-Object { $_ })
$unknown = @($Phase | Where-Object { $_ -notin 'Tests', 'Preflight', 'Smoke', 'Ladder', 'Dispatch', 'Producer', 'Topology', 'Tuning', 'Kafka', 'DiskProof', 'MemoryLadder', 'DispatchCheck', 'Readiness' })
if ($unknown.Count) { throw "Unknown phase: $($unknown -join ', '). Use Tests, Preflight, Smoke, Ladder, Dispatch, Producer, Topology, Tuning, Kafka, DiskProof, MemoryLadder, DispatchCheck or Readiness." }
if ($Pilot) {
    if (-not $InMemory -or $SharedServer) { throw '-Pilot requires -InMemory with fresh servers.' }
    if (-not $PSBoundParameters.ContainsKey('Phase')) { $Phase = 'Preflight', 'Dispatch', 'Kafka' }
    if (@($Phase | Where-Object { $_ -notin 'Preflight', 'Dispatch', 'Kafka' }).Count) {
        throw '-Pilot only supports Preflight, Dispatch and Kafka.'
    }
    if (-not $PSBoundParameters.ContainsKey('WindowSeconds')) { $WindowSeconds = 10 }
}
$diskOnly = @($Phase | Where-Object { $_ -in 'Ladder', 'DiskProof', 'MemoryLadder', 'DispatchCheck', 'Readiness' })
if ($InMemory -and $diskOnly.Count) {
    throw "-InMemory cannot run $($diskOnly -join ', '): those phases choose their own server or must run on disk. Name the phases in -Phase."
}
# The rate of Dispatch, Producer, Topology and Tuning.
$comparisonRate = if ($InMemory) { $InMemoryRate } else { 3000 }
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$matrix = Join-Path $PSScriptRoot 'run-matrix.ps1'
$stateRoot = Join-Path ([Environment]::GetFolderPath('LocalApplicationData', 'DoNotVerify')) 'OutboxExperiments'
if (-not $RunRoot) { $RunRoot = Join-Path $stateRoot ('quiet-' + [DateTimeOffset]::UtcNow.ToString('yyyyMMddTHHmmssZ')) }
$RunRoot = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($RunRoot)
$results = Join-Path $RunRoot 'results'
$snapshot = Join-Path $RunRoot 'snapshot'
$dll = Join-Path $snapshot 'Outbox.EndToEnd.dll'
$null = [IO.Directory]::CreateDirectory($results)
$failures = [Collections.Generic.List[string]]::new()
$rows = [Collections.Generic.List[object]]::new()
$traces = [Collections.Generic.List[object]]::new()
$preflightSummary = @()
# Readiness verdict and DispatchCheck tallies, repeated in session-summary.txt.
$pairSummary = [Collections.Generic.List[string]]::new()
# Session-wide start order of the runs in session-arms.csv.
$seq = 0
$random = [Random]::new(20261206)
$compose = @('compose', '--project-name', 'outbox-benchmarks', '-f', (Join-Path $repo 'benchmarks/compose.yml'))
# Which server the pg service runs: ordinary, tmpfs or bigbuffers (the compose.<name>.yml overrides). Only DiskProof and
# MemoryLadder change it.
$pgVariant = 'ordinary'
# ordinary or rabbitmem (compose.rabbitmem.yml); only MemoryLadder and -InMemory change it.
$rabbitVariant = 'ordinary'
# The tmpfs server and in-memory broker of MemoryLadder and -InMemory. compose.tmpfs.yml reads the variables; they are
# restored on exit, so DiskProof's tmpfs server keeps its own defaults. The RabbitMQ container limit stays at 6 GiB.
# Reserve 2 GiB for its normal workload and use the full limit when usage reaches that budget or cannot be read.
# Kafka has no limit: 1 GiB stands for its 512 MB heap and JVM overhead.
$memoryPgLimitGB = 14
$memoryRabbitGB = 2
$memoryRabbitLimitGB = 6
$memoryKafkaGB = 1
$kafkaBurstMessages = if ($Pilot) { 2000 } else { 20000 }
$memoryEnv = [ordered] @{ PG_TMPFS_SIZE = '12g'; PG_MEM_LIMIT = "$($memoryPgLimitGB)g"; PG_MAX_WAL_SIZE = '16GB' }
# -InMemory -SharedServer keeps one tmpfs server for a whole phase, where 16GB of WAL cannot fit 12g; the 4GB of
# compose.tmpfs.yml does, at the cost of a checkpoint inside most runs. A server per run keeps 16GB, as MemoryLadder.
if ($InMemory -and $SharedServer) { $memoryEnv.PG_MAX_WAL_SIZE = '4GB' }
$previousMemoryEnv = @{}
$kafkaStopped = $false
# The PostgreSQL counters of a run's loaded window (report.postgresDisk); run-matrix.ps1 copies the same names into summary.csv.
$diskColumns = 'walSyncs', 'walSyncMs', 'walWrites', 'walWriteMs', 'walBytes', 'commits', 'walSyncsPerSecond', 'msPerWalSync',
    'commitsPerWalSync', 'walSyncTimeRatio', 'trackWalIoTiming', 'checkpointsInWindow', 'otherClients', 'otherDatabaseWrites',
    'disturbed', 'disturbedReason'

function Add-Failure([string] $what, [string] $why) {
    $failures.Add("$what : $why")
    Write-Warning "$what failed. $why"
}

function Assert-Quiet {
    $pattern = 'Outbox\.EndToEnd|testhost|Outbox\.Benchmark|dotnet test'
    $commands = if ($IsWindows) {
        @(Get-CimInstance Win32_Process -Filter "Name = 'dotnet.exe' OR Name = 'testhost.exe' OR Name = 'Outbox.EndToEnd.exe'").CommandLine
    } else { @(& ps -ww -eo args) }
    # This script's own path contains the harness name.
    if (@($commands | Where-Object { $_ -match $pattern -and $_ -notmatch 'run-quiet-session' }).Count) {
        throw 'Another Outbox test or benchmark process is running on this machine.'
    }
    # Windows and WSL share the Docker services but not their process lists, so also ask PostgreSQL who is connected.
    if (docker ps --filter name=outbox-comparisons-pg --format '{{.Names}}' 2>$null) {
        $clients = docker exec outbox-comparisons-pg psql -U postgres -Atc "select count(*) from pg_stat_activity where backend_type = 'client backend' and pid <> pg_backend_pid()"
        if ($LASTEXITCODE -eq 0 -and [int] $clients -gt 0) {
            throw "$clients other connection(s) use the benchmark PostgreSQL. Another harness may be running in Windows or WSL."
        }
    }
}

function Start-Docker {
    docker info *> $null
    if ($LASTEXITCODE -eq 0) { return }
    if (-not $IsWindows) {
        throw ('Docker Engine is not running or this user cannot reach it. Start it with: sudo systemctl start docker. ' +
            'If it runs, add the user to the docker group (sudo usermod -aG docker $USER) and log in again.')
    }
    $desktop = if ($IsWindows) { Join-Path $env:ProgramFiles 'Docker/Docker/Docker Desktop.exe' }
    if (-not $desktop -or -not (Test-Path -LiteralPath $desktop)) { throw 'Docker is not running. Start it, then run this script again.' }
    Write-Host 'Starting Docker Desktop.'
    Start-Process -FilePath $desktop
    foreach ($attempt in 1..60) {
        Start-Sleep -Seconds 5
        docker info *> $null
        if ($LASTEXITCODE -eq 0) { return }
    }
    throw 'Docker Desktop did not become ready within 5 minutes.'
}

function Start-Services {
    & docker @compose up -d --no-recreate --wait --wait-timeout 120 pg rabbit kafka *> (Join-Path $RunRoot 'compose-up.log')
    if ($LASTEXITCODE) { throw "The benchmark services did not start. See $RunRoot/compose-up.log." }
    # --no-recreate also keeps a memory-backed server or broker left over from an interrupted phase; its runs would be
    # recorded as ordinary ones. compose.tmpfs.yml and compose.rabbitmem.yml are the only sources of a tmpfs mount.
    foreach ($container in 'outbox-comparisons-pg', 'outbox-comparisons-rabbit') {
        if (docker inspect -f '{{range $path, $size := .HostConfig.Tmpfs}}{{$path}}{{end}}' $container) {
            throw ("$container still keeps its data in memory. Recreate the ordinary services first: " +
                'docker compose -f benchmarks/compose.yml up -d --force-recreate --wait pg rabbit')
        }
    }
    Wait-PgReady
    # --no-recreate keeps the command line a running server was started with, so one started without sync timing is
    # recreated once here, before anything is measured.
    if ((docker exec outbox-comparisons-pg psql -U postgres -Atc 'show track_wal_io_timing') -ne 'on') {
        Write-Host 'Recreating PostgreSQL with track_wal_io_timing=on.'
        Set-PgVariant 'ordinary'
    }
    if ((docker port outbox-comparisons-pg 5432) -notcontains '127.0.0.1:55432') {
        if (-not $IsWindows) {
            throw 'PostgreSQL has no host port 55432. Find what holds it with: ss -ltnp "sport = :55432"'
        }
        throw ('PostgreSQL has no host port 55432. On Windows this usually means WinNAT reserved the port. In an administrator ' +
            'shell: net stop winnat; docker compose -f benchmarks/compose.yml up -d --force-recreate pg; net start winnat.')
    }
}

# The pg service has no health check, so --wait returns while a fresh server still runs initdb on a socket-only
# temporary server. A TCP answer means the real server is up.
function Wait-PgReady {
    foreach ($attempt in 1..120) {
        docker exec outbox-comparisons-pg pg_isready -h 127.0.0.1 -U postgres -d outbox_compare *> $null
        if ($LASTEXITCODE -eq 0) { return }
        Start-Sleep -Seconds 1
    }
    throw 'PostgreSQL did not accept TCP connections within 2 minutes.'
}

# Recreates the pg service as the ordinary server or with the compose.<variant>.yml override beside compose.yml. The
# tmpfs server, and any with -Settle, gets ANALYZE, CHECKPOINT and a 2 s pause.
function Set-PgVariant([string] $variant, [switch] $Settle) {
    # Recorded first, so a recreate that fails still sends DiskProof's finally block back to the ordinary server.
    $script:pgVariant = $variant
    if ($PlanOnly) { Write-Host "plan  recreate pg as $variant"; return }
    Write-Host "Recreating PostgreSQL as $variant."
    $override = @(if ($variant -ne 'ordinary') { '-f'; (Join-Path $repo "benchmarks/compose.$variant.yml") })
    & docker @compose @override up -d --force-recreate --wait --wait-timeout 120 pg *>> (Join-Path $RunRoot 'compose-recreate.log')
    if ($LASTEXITCODE) { throw "PostgreSQL could not be recreated as $variant. See $RunRoot/compose-recreate.log." }
    Wait-PgReady
    if ($variant -eq 'tmpfs' -or $Settle) {
        # The tmpfs server starts from a fresh initdb, so autovacuum would analyze its databases during the first run, and
        # those row writes in other databases mark the run disturbed. vacuumdb --all covers every database that allows
        # connections. The checkpoint writes those pages out before the run starts, not inside its window. The pause lets
        # the statistics settle before the first run.
        docker exec outbox-comparisons-pg vacuumdb -U postgres --all --analyze-only --quiet *>> (Join-Path $RunRoot 'compose-recreate.log')
        if ($LASTEXITCODE) { throw "ANALYZE on the fresh $variant server failed. See $RunRoot/compose-recreate.log." }
        docker exec outbox-comparisons-pg psql -U postgres -c CHECKPOINT *>> (Join-Path $RunRoot 'compose-recreate.log')
        if ($LASTEXITCODE) { throw "CHECKPOINT on the fresh $variant server failed. See $RunRoot/compose-recreate.log." }
        Start-Sleep -Seconds 2
    }
}

# Check after PostgreSQL starts, so MemAvailable and the cgroup readings describe the servers for this run.
# Subtract existing container use from the budget, since MemAvailable already accounts for it. Keep 3 GiB for
# the harness and record its current working set to help diagnose refusals.
function Assert-TmpfsMemory {
    $limits = [ordered] @{ 'outbox-comparisons-pg' = $memoryPgLimitGB; 'outbox-comparisons-rabbit' = $memoryRabbitGB }
    if (-not $kafkaStopped) { $limits['outbox-comparisons-kafka'] = $memoryKafkaGB }
    if ($PlanOnly) {
        $all = ($limits.Values | Measure-Object -Sum).Sum + 3
        Write-Host "plan  check fresh PostgreSQL after recreate: $all GiB normal budget before subtracting container use"
        return
    }
    $required = 3GB
    $parts = foreach ($container in $limits.Keys) {
        # A missing or unreadable value counts as no use, which asks for the whole limit.
        $current = docker exec $container cat /sys/fs/cgroup/memory.current 2>$null
        $known = $LASTEXITCODE -eq 0 -and "$current" -match '^\s*(\d+)\s*$'
        $used = if ($known) { [long] $Matches[1] } else { 0 }
        $budget = $limits[$container]
        if ($container -eq 'outbox-comparisons-rabbit' -and (-not $known -or $used -ge $budget * 1GB)) {
            $budget = $memoryRabbitLimitGB
        }
        $required += [math]::Max([long] 0, $budget * 1GB - $used)
        "$container $budget GiB budget, $([math]::Round($used / 1GB, 2)) GiB accounted"
    }
    $line = docker exec outbox-comparisons-pg grep '^MemAvailable:' /proc/meminfo
    if ($LASTEXITCODE -or "$line" -notmatch '(\d+)\s*kB') { throw 'Could not read MemAvailable of the Docker VM.' }
    $available = [long] $Matches[1] * 1KB
    $workingSet = (Get-Process -Id $PID).WorkingSet64
    $details = ('{0:N2} GiB available, {1:N2} GiB required, runner working set {2:N2} GiB ({3}; 3 GiB for the harness)' -f
        ($available / 1GB), ($required / 1GB), ($workingSet / 1GB), ($parts -join '; '))
    if ($available -lt $required) { throw "Docker VM memory check refused: $details." }
    Write-Host "Docker VM memory check passed: $details."
}

# Recreates the rabbit service as the ordinary broker or with compose.rabbitmem.yml. The service has no health check, so
# --wait returns as soon as the container runs; the loop waits until the broker accepts connections.
function Set-RabbitVariant([string] $variant) {
    # Recorded first, so a recreate that fails still sends MemoryLadder's finally block back to the ordinary broker.
    $script:rabbitVariant = $variant
    if ($PlanOnly) { Write-Host "plan  recreate rabbit as $variant"; return }
    Write-Host "Recreating RabbitMQ as $variant."
    # -V: a fresh anonymous volume, because the previous container's one would sit on the tmpfs path.
    $override = @(if ($variant -ne 'ordinary') { '-f'; (Join-Path $repo "benchmarks/compose.$variant.yml") })
    $renew = @(if ($variant -ne 'ordinary') { '-V' })
    & docker @compose @override up -d --force-recreate @renew --wait --wait-timeout 120 rabbit *>> (Join-Path $RunRoot 'compose-recreate.log')
    if ($LASTEXITCODE) { throw "RabbitMQ could not be recreated as $variant. See $RunRoot/compose-recreate.log." }
    $deadline = [DateTime]::UtcNow.AddSeconds(60)
    do {
        # As root the CLI writes a root-owned .erlang.cookie on a fresh volume, and the broker then fails to read it.
        docker exec -u rabbitmq outbox-comparisons-rabbit rabbitmq-diagnostics -q check_port_connectivity *> $null
        if ($LASTEXITCODE -eq 0) { return }
        Start-Sleep -Seconds 1
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "RabbitMQ ($variant) did not accept connections within 60 seconds."
}

# MemoryLadder and -InMemory: sets $memoryEnv, stops Kafka unless told to keep it, and recreates RabbitMQ in memory.
function Enter-MemoryServers([switch] $KeepKafka) {
    foreach ($name in $memoryEnv.Keys) {
        $script:previousMemoryEnv[$name] = [Environment]::GetEnvironmentVariable($name)
        [Environment]::SetEnvironmentVariable($name, $memoryEnv[$name])
    }
    if (-not $KeepKafka) {
        # Recorded first, so a failed stop still starts Kafka again on exit.
        $script:kafkaStopped = $true
        if ($PlanOnly) { Write-Host 'plan  stop kafka' }
        else {
            & docker @compose stop kafka *>> (Join-Path $RunRoot 'compose-recreate.log')
            if ($LASTEXITCODE) { throw "Kafka could not be stopped. See $RunRoot/compose-recreate.log." }
        }
    }
    Set-RabbitVariant 'rabbitmem'
}

# Restores the variables, the ordinary servers and Kafka. Each step on its own, so one failure does not skip the others.
function Exit-MemoryServers([string] $phaseName) {
    try { foreach ($name in @($previousMemoryEnv.Keys)) { [Environment]::SetEnvironmentVariable($name, $previousMemoryEnv[$name]) } }
    catch { Add-Failure $phaseName $_.Exception.Message }
    try { if ($pgVariant -ne 'ordinary') { Set-PgVariant 'ordinary' } }
    catch { Add-Failure $phaseName $_.Exception.Message }
    try { if ($rabbitVariant -ne 'ordinary') { Set-RabbitVariant 'ordinary' } }
    catch { Add-Failure $phaseName $_.Exception.Message }
    try {
        if ($kafkaStopped) {
            if ($PlanOnly) { Write-Host 'plan  start kafka' }
            else {
                & docker @compose up -d --no-recreate --wait --wait-timeout 120 kafka *>> (Join-Path $RunRoot 'compose-recreate.log')
                if ($LASTEXITCODE) { throw "Kafka did not start again. See $RunRoot/compose-recreate.log." }
            }
            $script:kafkaStopped = $false
        }
    }
    catch { Add-Failure $phaseName $_.Exception.Message }
}

# A fresh tmpfs server (ANALYZE, CHECKPOINT and a 2 s pause in Set-PgVariant), then the memory check.
function New-TmpfsServer {
    Set-PgVariant 'tmpfs'
    Assert-TmpfsMemory
}

# The recreated server before a run, without -SharedServer: tmpfs under -InMemory, else the ordinary one, both settled.
# Also the matrix hook, which runs in run-matrix.ps1's scope: its $script:pgVariant write stays there, so the session's
# variant is recorded before the phase (Start-InMemoryPhase), never here.
function New-RunServer {
    if ($InMemory) { New-TmpfsServer } else { Set-PgVariant 'ordinary' -Settle }
}

# Percent use of the PostgreSQL tmpfs; a full one crashes PostgreSQL.
function Get-TmpfsUse {
    $use = docker exec outbox-comparisons-pg df -P /var/lib/postgresql/tmpfs
    if ($LASTEXITCODE -or "$use" -notmatch '(\d+)%') { throw 'Could not read the use of the PostgreSQL tmpfs.' }
    [int] $Matches[1]
}

function Start-InMemoryPhase([string] $phaseName) {
    if (-not $InMemory) { return }
    try {
        if ($SharedServer) {
            if ($pgVariant -eq 'tmpfs') { Assert-TmpfsRoom }
            New-TmpfsServer
            return
        }

        # Size the fresh server from the largest cohort in this phase. At 360,000 events the previous run used
        # about 7 GiB of tmpfs; 10 GiB allows for growth and the container limit leaves room for shared buffers.
        $cohort = [long] $comparisonRate * $WindowSeconds
        if ($phaseName -eq 'dispatch' -and -not $Pilot) { $cohort = [math]::Max($cohort, 1500L * $WindowSeconds) }
        if ($phaseName -eq 'kafka') {
            $cohort = if ($Pilot) { $kafkaBurstMessages } else { [math]::Max($kafkaBurstMessages, 1500L * $WindowSeconds) }
        }
        $tmpfsGB = if ($phaseName -eq 'kafka' -and $cohort -le 180000) { 6 }
            elseif ($cohort -le 360000) { 10 } else { 12 }
        $script:memoryPgLimitGB = $tmpfsGB + 2
        $env:PG_TMPFS_SIZE = "$($tmpfsGB)g"
        $env:PG_MEM_LIMIT = "$($memoryPgLimitGB)g"
        # Save the variant for cleanup and reporting. The matrix hook runs in the matrix script's scope.
        $script:pgVariant = 'tmpfs'
        Write-Host "[$phaseName] PostgreSQL tmpfs $tmpfsGB GiB, container limit $memoryPgLimitGB GiB"
        # A previous phase's server may still hold data. Only the per-run check can admit or refuse a fresh server.
        if ($PlanOnly) { Assert-TmpfsMemory }
    } catch { Add-Failure "InMemory $phaseName" $_.Exception.Message; throw }
}

function Assert-TmpfsRoom {
    if ($PlanOnly) { Write-Host 'plan  capacity stop when the PostgreSQL tmpfs is more than 75 % full'; return }
    $percent = Get-TmpfsUse
    if ($percent -gt 75) {
        throw "capacity stop: an in-memory phase left the PostgreSQL tmpfs $percent % full; the session stopped there."
    }
}

function Build-Snapshot {
    # A private copy of the Release output, so a rebuild in the checkout cannot change the binary mid-session.
    $artifacts = Join-Path $RunRoot 'build'
    $head = git -C $repo rev-parse HEAD
    if ($LASTEXITCODE) { throw 'Could not identify the benchmark source commit.' }
    $status = git -C $repo status --short
    if ($LASTEXITCODE) { throw 'Could not read the benchmark source status.' }
    $head > (Join-Path $RunRoot 'build-head.txt')
    $status > (Join-Path $RunRoot 'build-status.txt')
    $env:OUTBOX_BENCHMARK_SOURCE_COMMIT = if ($status) { "$head-dirty" } else { $head }
    $project = Join-Path $PSScriptRoot 'Outbox.EndToEnd.csproj'
    dotnet build $project -c Release --nologo --disable-build-servers --artifacts-path $artifacts *> (Join-Path $RunRoot 'build.log')
    if ($LASTEXITCODE) { throw "The harness build failed. See $RunRoot/build.log." }
    $built = @(Get-ChildItem -LiteralPath (Join-Path $artifacts 'bin/Outbox.EndToEnd') -Recurse -Filter Outbox.EndToEnd.dll -File)
    if ($built.Count -ne 1) { throw 'Expected exactly one built Outbox.EndToEnd.dll.' }
    Copy-Item -LiteralPath $built[0].Directory.FullName -Destination $snapshot -Recurse
}

function Get-SnapshotHash {
    $hashes = Get-ChildItem -LiteralPath $snapshot -File -Recurse | Sort-Object FullName | ForEach-Object { (Get-FileHash -LiteralPath $_.FullName).Hash }
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($hashes -join '')))
}

function Invoke-Tests {
    $log = Join-Path $RunRoot 'tests'
    $null = [IO.Directory]::CreateDirectory($log)
    dotnet build (Join-Path $repo 'Princz.Outbox.sln') -c Release --nologo *> (Join-Path $log 'build.log')
    if ($LASTEXITCODE) { Add-Failure 'Tests' "the solution did not build, see $log/build.log"; return }
    $previous = $env:OUTBOX_TEST_LAYOUT
    try {
        foreach ($layout in 'SingleTable', 'Split') {
            Write-Host "[Tests] layout $layout"
            $env:OUTBOX_TEST_LAYOUT = $layout
            dotnet test (Join-Path $repo 'Princz.Outbox.Test/Princz.Outbox.Test.csproj') -c Release --no-build --blame-hang-timeout 5m `
                --blame-hang-dump-type none --logger trx --results-directory (Join-Path $log $layout) *> (Join-Path $log "$layout.log")
            if ($LASTEXITCODE) { Add-Failure "Tests ($layout)" "see $log/$layout.log" }
        }
    } finally { $env:OUTBOX_TEST_LAYOUT = $previous }
}

# Let the build and service startup leave the kernel's 10-second pressure average before measuring.
function Wait-QuietCpu {
    if (-not $IsLinux -or -not (Test-Path -LiteralPath /proc/pressure/cpu)) { return }
    if ($PlanOnly) { Write-Host 'plan  wait up to 120 seconds for Linux CPU PSI some avg10 below 1.0'; return }
    $wait = [Diagnostics.Stopwatch]::StartNew()
    do {
        $some = Get-Content -LiteralPath /proc/pressure/cpu -TotalCount 1
        if ($some -notmatch '^some avg10=(\d+(?:\.\d+)?)\s') { throw 'Could not read Linux CPU pressure.' }
        $pressure = [double]::Parse($Matches[1], [Globalization.CultureInfo]::InvariantCulture)
        if ($pressure -lt 1.0) {
            Write-Host ('CPU pressure some avg10={0:N2} after {1:N0} seconds' -f $pressure, $wait.Elapsed.TotalSeconds)
            return
        }
        if ($wait.Elapsed.TotalSeconds -ge 120) { break }
        Start-Sleep -Seconds 2
    } while ($true)
    throw "CPU pressure some avg10=$pressure remained at or above 1.0. No benchmark arms were started."
}

# Facts a reader needs to judge whether the session's numbers can be trusted. A failing probe writes one line.
function Invoke-Preflight {
    $file = Join-Path $RunRoot 'preflight.txt'
    $pg = 'outbox-comparisons-pg'
    $probes = [ordered] @{
        'Operating system' = {
            if ($IsWindows) { [Environment]::OSVersion.VersionString }
            else { uname -a; (Select-String -LiteralPath /etc/os-release -Pattern '^PRETTY_NAME=').Line }
        }
        'WSL' = {
            if ($IsWindows) { 'no (Windows host)' }
            elseif ((Get-Content -Raw -LiteralPath /proc/sys/kernel/osrelease) -match 'microsoft') { 'yes' } else { 'no' }
        }
        'CPUs and memory' = {
            "logical CPUs $([Environment]::ProcessorCount); memory $([math]::Round([GC]::GetGCMemoryInfo().TotalAvailableMemoryBytes / 1GB, 1)) GiB"
            if ($IsLinux) { (Select-String -LiteralPath /proc/meminfo -Pattern '^Mem(Total|Available):').Line }
        }
    }
    if ($IsLinux) {
        # Changes on every boot, so a WSL restart between two sessions shows as a different id.
        $probes['Boot id'] = { Get-Content -LiteralPath /proc/sys/kernel/random/boot_id }
        $probes['Clock source'] = { Get-Content -LiteralPath /sys/devices/system/clocksource/clocksource0/current_clocksource }
        $probes['Transparent huge pages'] = { Get-Content -LiteralPath /sys/kernel/mm/transparent_hugepage/enabled }
        $probes['Pressure'] = { foreach ($kind in 'cpu', 'io', 'memory') { Get-Content -LiteralPath "/proc/pressure/$kind" | ForEach-Object { "$kind $_" } } }
        $probes['Steal and governor (benchmarks/Outbox.Gates/host.sh check)'] = { bash (Join-Path $repo 'benchmarks/Outbox.Gates/host.sh') check }
        # Mount options (discard) and discard support of the disks that hold the root and Docker's data.
        $probes['Root mount (findmnt -no SOURCE,OPTIONS /)'] = { findmnt -no SOURCE,OPTIONS / }
        $probes['Docker root mount (findmnt -no SOURCE,FSTYPE,OPTIONS -T DockerRootDir)'] = {
            findmnt -no SOURCE,FSTYPE,OPTIONS -T (docker info --format '{{.DockerRootDir}}')
        }
        $probes['Discard support (lsblk -D)'] = { lsblk -D }
    }
    else { $probes['Mounts and discard support'] = { 'not applicable on Windows' } }
    $probes['Docker server'] = { docker version --format 'server {{.Server.Version}} {{.Server.Os}}/{{.Server.Arch}}' }
    $probes['Docker engine'] = { docker info --format 'storage driver {{.Driver}}; operating system {{.OperatingSystem}}; kernel {{.KernelVersion}}' }
    $probes['File systems'] = {
        foreach ($path in $RunRoot, $repo) {
            $type = if ($IsWindows) { [IO.DriveInfo]::new([IO.Path]::GetPathRoot($path)).DriveFormat } else { findmnt -n -o FSTYPE -T $path }
            "$path : $type"
            if ($IsLinux -and $path -like '/mnt/*') {
                "WARNING: $path is on the Windows file system. Its I/O crosses into Windows, so this session is not a Linux result. Clone and run under the Linux home directory."
            }
        }
    }
    $probes['pg_test_fsync -s 3 (PostgreSQL container, postgres user, data directory)'] = {
        $binary = @(docker exec $pg which pg_test_fsync)[0]
        if (-not $binary) { throw 'pg_test_fsync is not on the PATH of the PostgreSQL container.' }
        docker exec -u postgres $pg sh -c "$binary -s 3 -f `$PGDATA/preflight-fsync.tmp; status=`$?; rm -f `$PGDATA/preflight-fsync.tmp; exit `$status"
    }
    $probes['track_wal_io_timing (PostgreSQL container)'] = { docker exec $pg psql -U postgres -Atc 'show track_wal_io_timing' }
    # The cost of one clock read is the documented way to judge the overhead of track_wal_io_timing.
    $probes['pg_test_timing -d 3 (PostgreSQL container)'] = {
        $binary = @(docker exec $pg which pg_test_timing)[0]
        if (-not $binary) { throw 'pg_test_timing is not on the PATH of the PostgreSQL container.' }
        docker exec $pg $binary -d 3
    }
    if ($PlanOnly) { Write-Host "plan  Preflight -> $file :: $($probes.Keys -join '; ')"; return }
    Write-Host '[Preflight]'
    $lines = @(
        "Preflight $([DateTimeOffset]::UtcNow.ToString('o')) for $RunRoot"
        foreach ($name in $probes.Keys) {
            "== $name"
            try {
                $global:LASTEXITCODE = 0
                $output = @(& $probes[$name] 2>&1 | ForEach-Object { "$_".TrimEnd() } | Where-Object { $_ })
                if ($output.Count) { $output } else { 'no output' }
                if ($global:LASTEXITCODE) { "probe exited with code $global:LASTEXITCODE" }
            } catch { "probe failed: $($_.Exception.Message)" }
        }
    )
    $lines | Set-Content -LiteralPath $file
    $script:preflightSummary = @($lines | Where-Object { $_ -like 'WARNING:*' -or $_ -match '^Compare file sync methods|^\s*f(data)?sync\s+\S+ ops/sec' })
    $lines | Where-Object { $_ -like 'WARNING:*' } | ForEach-Object { Write-Warning ($_ -replace '^WARNING: ') }
}

# The same limits run-matrix.ps1 gives a paced RabbitBatching arm.
function New-PacedOptions([int] $rate) {
    $cohort = $rate * $WindowSeconds
    $drain = [math]::Max(60, [math]::Ceiling($cohort / 1500))
    @{
        'offered-rate' = $rate; messages = $cohort; 'p99-budget-ms' = 100; 'drain-timeout-seconds' = [int] $drain
        'run-timeout-seconds' = [int] [math]::Max(180, $WindowSeconds + $drain + 60)
    }
}

function Merge-Options([hashtable[]] $parts) {
    $merged = @{}
    foreach ($part in $parts) { foreach ($key in $part.Keys) { $merged[$key] = $part[$key] } }
    $merged
}

function Read-Report([string] $path) {
    # The raw file holds one row per message. Only the report object is needed here.
    $stream = [IO.File]::OpenRead($path)
    try {
        $document = [Text.Json.JsonDocument]::Parse($stream)
        try {
            $report = $document.RootElement.GetProperty('report').GetRawText() | ConvertFrom-Json
            $count = $document.RootElement.GetProperty('results').GetArrayLength()
        } finally { $document.Dispose() }
    } finally { $stream.Dispose() }
    if ($report.admittedMessages -le 0 -or $report.firstBusinessHandlerEntries -ne $report.admittedMessages -or
        $report.businessCommitted -ne $report.admittedMessages -or $count -ne $report.admittedMessages) {
        throw 'The report does not reconcile admitted, entered and committed counts.'
    }
    $report
}

function Get-Quantile($values, [double] $quantile) {
    $sorted = @($values | Where-Object { $null -ne $_ } | ForEach-Object { [double] $_ } | Sort-Object)
    if ($sorted.Count) {
        $index = [int] [math]::Floor(($sorted.Count - 1) * $quantile)
        if ($quantile -eq .5 -and $sorted.Count % 2 -eq 0) { ($sorted[$index] + $sorted[$index + 1]) / 2 }
        else { $sorted[$index] }
    }
}

function Save-Rows { $rows | Export-Csv -LiteralPath (Join-Path $RunRoot 'session-arms.csv') }

# One arm outside the matrix: the harness binary with explicit options.
function Invoke-Arm([string] $phaseName, [string] $arm, [int] $round, [hashtable] $options) {
    $directory = Join-Path $results $phaseName
    $stem = Join-Path $directory "r$round-$arm"
    $arguments = @(foreach ($key in $options.Keys | Sort-Object) { "--$key"; [string] $options[$key] })
    if ($PlanOnly) { Write-Host "plan  $phaseName r$round $arm :: $($arguments -join ' ')"; return }
    $null = [IO.Directory]::CreateDirectory($directory)
    Write-Host "[$phaseName] round $round $arm"
    $row = [ordered] @{
        phase = $phaseName; arm = $arm; rate = [int] $options['offered-rate']; round = $round; seq = $null; startedUtc = $null
        completedUtc = $null; status = 'failed'; screen = $null
        entriesPerSecond = $null; p99Ms = $null; worstHalfP99Ms = $null; dropped = $null; producerPerSecond = $null
        offerToCommitP99Ms = $null; producerTransactionMeanMs = $null; producerTransactionP99Ms = $null
        meanDispatchBatchSize = $null; durableCommitsPerWalSync = $null; durableCommitsPerMessage = $null
        stalledSeconds = $null; stallFrozenMs = $null; scheduledToBusinessCommitP99Ms = $null
        stalledScheduledToBusinessCommitP99Ms = $null; otherScheduledToBusinessCommitP99Ms = $null; pgVariant = $script:pgVariant
        producers = $options.producers; producerBatch = $options['producer-batch']; meanInboxGroupSize = $null
        sourceCommit = $env:OUTBOX_BENCHMARK_SOURCE_COMMIT
        # A DiskProof, MemoryLadder or -InMemory arm or a run without synchronous commit shows where time goes or
        # compares variants; it is never a result.
        diagnostic = ($phaseName -in 'diskproof', 'memoryladder') -or ($options['async-commit'] -eq 1) -or [bool] $InMemory
    }
    foreach ($column in $diskColumns) { $row[$column] = $null }
    try {
        $script:seq++
        $row.seq = $script:seq
        $row.startedUtc = [DateTimeOffset]::UtcNow.ToString('o')
        # A failed recreate fails this run, as in the matrix. DiskProof and MemoryLadder recreate their own.
        if (-not $SharedServer -and $phaseName -notin 'diskproof', 'memoryladder') { New-RunServer }
        & dotnet $dll @arguments --output "$stem.json" *> "$stem.log"
        $row.completedUtc = [DateTimeOffset]::UtcNow.ToString('o')
        if ($LASTEXITCODE) { throw "exit code $LASTEXITCODE, see $stem.log" }
        $report = Read-Report "$stem.json"
        $halves = @($report.measuredFirstHalf, $report.measuredSecondHalf | Where-Object { $_ -and $_.entryLatencyByCommitCohort } |
            ForEach-Object { $_.entryLatencyByCommitCohort.p99 })
        $row.status = 'passed'
        $row.screen = $report.sustainableScreen
        $row.entriesPerSecond = $report.firstBusinessHandlerMessagesPerSecond
        $row.p99Ms = $report.producerCommitToFirstHandlerMs.p99
        $row.worstHalfP99Ms = if ($halves.Count) { ($halves | Measure-Object -Maximum).Maximum }
        $row.dropped = $report.droppedBeforeCommit
        $row.producerPerSecond = $report.producerMessagesPerSecond
        $row.offerToCommitP99Ms = if ($report.scheduledToProducerCommitMs) { $report.scheduledToProducerCommitMs.p99 }
        $row.producerTransactionMeanMs = $report.producerTransactionMeanMs
        $row.producerTransactionP99Ms = if ($report.producerTransactionMs) { $report.producerTransactionMs.p99 }
        $row.meanDispatchBatchSize = if ($report.dispatchBatchSizes) { $report.dispatchBatchSizes.meanRows }
        $row.durableCommitsPerWalSync = $report.durableCommits.perWalSync
        $row.durableCommitsPerMessage = $report.durableCommits.perMessage
        $row.stalledSeconds = $report.stall.stalledSeconds
        $row.stallFrozenMs = $report.stall.frozenMs
        $row.scheduledToBusinessCommitP99Ms = $report.scheduledToBusinessCommitMs.p99
        $row.stalledScheduledToBusinessCommitP99Ms = $report.stall.scheduledToBusinessCommitInStalledSecondsMs.p99
        $row.otherScheduledToBusinessCommitP99Ms = $report.stall.scheduledToBusinessCommitInOtherSecondsMs.p99
        $groups = ($report.inboxGroupHistogram | ForEach-Object { $_.count } | Measure-Object -Sum).Sum
        if ($groups -gt 0) {
            $messages = ($report.inboxGroupHistogram | ForEach-Object { $_.count * $_.size } | Measure-Object -Sum).Sum
            $row.meanInboxGroupSize = $messages / $groups
        }
        foreach ($column in $diskColumns) { $row[$column] = $report.postgresDisk.$column }
        $sidecar = "$stem.kafka-trace.json"
        if (Test-Path -LiteralPath $sidecar) {
            $samples = @((Get-Content -Raw -LiteralPath $sidecar | ConvertFrom-Json).samples)
            foreach ($metric in 'producerCommitToPublisherCallMs', 'publisherCallToConfirmationMs', 'publisherConfirmationToReceiptMs', 'producerCommitToReceiptMs') {
                $traces.Add([pscustomobject] [ordered] @{
                    arm = $arm; round = $round; metric = $metric; samples = @($samples.$metric | Where-Object { $null -ne $_ }).Count
                    p50Ms = Get-Quantile $samples.$metric .5; p99Ms = Get-Quantile $samples.$metric .99
                    boundary = (@($samples.confirmationBoundary | Where-Object { $_ } | Select-Object -Unique) -join '+')
                })
            }
            $traces | Export-Csv -LiteralPath (Join-Path $RunRoot 'kafka-trace-summary.csv')
        }
    } catch { Add-Failure "$phaseName r$round $arm" $_.Exception.Message }
    $rows.Add([pscustomobject] $row)
    Save-Rows
}

$control = @{
    Profile = 'RabbitBatching'; Inbox = 'npgsql'; ProducerBatch = 5; InboxWorkers = 8; InboxCap = 4; DispatcherBatches = 4
    P99BudgetMs = 100; WindowSeconds = $WindowSeconds; NoBuild = $true; BinaryDirectory = $snapshot
}
# -InMemory runs 8 producer workers, as MemoryLadder; the Producer phase keeps its own counts.
if ($InMemory) { $control.Producers = 8 }

# A matrix series on top of the control. run-matrix.ps1 throws when an arm does not reconcile; the session goes on.
# $settings may set its own OutputRoot, for two series of one phase: the rows are read from every summary.csv below it.
function Invoke-Matrix([string] $phaseName, [hashtable] $settings) {
    $since = [DateTimeOffset]::UtcNow
    $call =Merge-Options $control, @{ OutputRoot = (Join-Path $results $phaseName) }, $settings
    if ($null -ne $Seed) { $call.Seed = $Seed }
    if ($InMemory) { $call.InMemoryDiagnostic = $true }
    if (-not $PlanOnly) { $call.SnapshotSourceCommit = $env:OUTBOX_BENCHMARK_SOURCE_COMMIT }
    if (-not $SharedServer) { $call.BeforeEachCase = { New-RunServer } }
    if ($PlanOnly) {
        $call.PlanOnly = $true
        Write-Host ("plan  $phaseName :: OfferedRate $($call.OfferedRate -join ','); InboxCap $($call.InboxCap -join ','); " +
            "DispatcherBatches $($call.DispatcherBatches -join ','); Seed $(if ($null -ne $Seed) { $Seed } else { 'run-matrix default' })" +
            $(if ($call.Producers) { "; Producers $($call.Producers)" }))
    }
    try { & $matrix @call } catch { Add-Failure $phaseName $_.Exception.Message }
    if ($PlanOnly) { return }
    $number = { param($text) if ("$text" -ne '') { [double] $text } }
    $utc = { param($time) if ($time) { ([DateTimeOffset] $time).ToUniversalTime().ToString('o') } }
    $new = foreach ($csv in Get-ChildItem -LiteralPath $call.OutputRoot -Recurse -Filter summary.csv -File) {
        # The manifest.json beside each summary.csv holds the start and end of every case. A series that started before
        # this call is an older run in a reused -RunRoot and is left out.
        $cases = @{}
        $manifestFile = Join-Path $csv.DirectoryName 'manifest.json'
        if (-not (Test-Path -LiteralPath $manifestFile)) { continue }
        $manifest = Get-Content -Raw -LiteralPath $manifestFile | ConvertFrom-Json
        if (-not $manifest.startedUtc -or [DateTimeOffset] $manifest.startedUtc -lt $since) { continue }
        foreach ($case in $manifest.cases) { $cases[$case.raw] = $case }
        foreach ($line in Import-Csv -LiteralPath $csv.FullName) {
            $halves = @($line.firstHalfP99Ms, $line.secondHalfP99Ms | Where-Object { $_ } | ForEach-Object { [double] $_ })
            $case = $cases["$($line.raw)"]
            [ordered] @{
                phase = $phaseName; arm = "$($line.lane) $($line.arm -replace '^rabbit-npgsql-|-single-array-mark-processed', '')"
                rate = [int] $line.offeredRate; round = [int] $line.round; seq = $null; startedUtc = & $utc $case.startedUtc
                completedUtc = & $utc $case.completedUtc; status = $line.status
                screen = $(if ($line.sustainableScreen) { $line.sustainableScreen -eq 'True' })
                entriesPerSecond = & $number $line.firstHandlerPerSecond; p99Ms = & $number $line.firstHandlerP99Ms
                worstHalfP99Ms = $(if ($halves.Count) { ($halves | Measure-Object -Maximum).Maximum })
                dropped = & $number $line.dropped; producerPerSecond = & $number $line.producerPerSecond
                offerToCommitP99Ms = & $number $line.offerToCommitP99Ms
                producerTransactionMeanMs = & $number $line.producerTransactionMeanMs
                producerTransactionP99Ms = & $number $line.producerTransactionP99Ms
                meanDispatchBatchSize = & $number $line.meanDispatchBatchSize; pgVariant = $script:pgVariant
                durableCommitsPerWalSync = & $number $line.durableCommitsPerWalSync
                durableCommitsPerMessage = & $number $line.durableCommitsPerMessage
                stalledSeconds = & $number $line.stalledSeconds; stallFrozenMs = & $number $line.stallFrozenMs
                scheduledToBusinessCommitP99Ms = & $number $line.scheduledToBusinessCommitP99Ms
                stalledScheduledToBusinessCommitP99Ms = & $number $line.stalledScheduledToBusinessCommitP99Ms
                otherScheduledToBusinessCommitP99Ms = & $number $line.otherScheduledToBusinessCommitP99Ms
                producers = & $number $line.producers; producerBatch = & $number $line.producerBatch
                meanInboxGroupSize = & $number $line.meanInboxGroupSize; sourceCommit = $line.sourceCommit
                # Readiness measures run-to-run noise and -InMemory compares variants; neither is a result.
                diagnostic = $phaseName -eq 'readiness' -or [bool] $InMemory
            } | ForEach-Object {
                foreach ($column in $diskColumns) {
                    $_[$column] = if ($column -in 'trackWalIoTiming', 'disturbed', 'disturbedReason') { $line.$column } else { & $number $line.$column }
                }
                $_
            }
        }
    }
    # seq follows the start times, not the order of the files; a case that never started gets none.
    foreach ($row in @($new | Sort-Object { if ($_.startedUtc) { [DateTimeOffset] $_.startedUtc } else { [DateTimeOffset]::MaxValue } })) {
        if ($row.startedUtc) { $script:seq++; $row.seq = $script:seq }
        $rows.Add([pscustomobject] $row)
    }
    Save-Rows
}

# disturbed is a bool from a report and the text True or False from a summary.csv.
function Test-Disturbed($row) { "$($row.disturbed)" -eq 'True' }

# Why a run drops its pair, or nothing. The pair rules were fixed when a checkpoint still marked a run disturbed, so here it
# still does. The reason of an older row already names the checkpoints.
function Get-PairDisturbance($row) {
    $reasons = @(
        if ($row.checkpointsInWindow -gt 0 -and $row.disturbedReason -notmatch 'checkpoint') { "$($row.checkpointsInWindow) checkpoint(s)" }
        if (Test-Disturbed $row) { $row.disturbedReason }
    )
    if ($reasons.Count) { $reasons -join '; ' }
}

# The gate's sync-cost rule. A pair is clean only when both runs passed, neither is disturbed or had a checkpoint in its
# window, both have msPerWalSync and |a - b| / min(a, b) <= 0.15. Runs without seq never started and are left out.
# With -ByRoundAndCap the cb1 and cb2 run of each (round, cap) form a pair, and a run without its partner gives a missing-partner pair. Without it the runs
# pair in seq order, 1-2, 3-4, ...: a failed or disturbed run keeps its slot, and an unpaired last run is left out.
function Get-RunPairs($runs, [switch] $ByRoundAndCap) {
    $number = { param($text) if ("$text" -ne '') { [double] $text } }
    $first, $second = if ($ByRoundAndCap) { 'cb1', 'cb2' } else { 'first', 'second' }
    $started = @($runs | Where-Object { "$($_.seq)" -ne '' } | Sort-Object { [int] $_.seq })
    $pairs = @(
        if ($ByRoundAndCap) {
            $started | Group-Object { [int] $_.round }, { if ($_.arm -match 'cap(\d+)') { [int] $Matches[1] } } |
                Sort-Object { $_.Values[0] }, { $_.Values[1] } |
                ForEach-Object { , @(@($_.Group | Where-Object arm -Match '\bcb1-')[0], @($_.Group | Where-Object arm -Match '\bcb2-')[0]) }
        }
        else { for ($i = 0; $i + 1 -lt $started.Count; $i += 2) { , @($started[$i], $started[$i + 1]) } }
    )
    foreach ($pair in $pairs) {
        $a, $b = $pair
        $msA = & $number $a.msPerWalSync
        $msB = & $number $b.msPerWalSync
        # A value of 0 or less means no WAL sync was timed; 0/0 would pass as clean.
        $gap = if ($null -ne $msA -and $null -ne $msB -and [math]::Min($msA, $msB) -gt 0) { [math]::Abs($msB - $msA) / [math]::Min($msA, $msB) }
        $whyA = Get-PairDisturbance $a
        $whyB = Get-PairDisturbance $b
        $status, $detail = if (-not $a -or -not $b) { 'missing-partner', "no $(if ($a) { $second } else { $first }) run" }
            elseif ($a.status -ne 'passed' -or $b.status -ne 'passed') {
                'failed-run', (@(if ($a.status -ne 'passed') { $first }; if ($b.status -ne 'passed') { $second }) -join ', ')
            }
            elseif ($null -ne $whyA -or $null -ne $whyB) {
                'disturbed', (@(if ($null -ne $whyA) { "${first}: $whyA" }; if ($null -ne $whyB) { "${second}: $whyB" }) -join '; ')
            }
            elseif ($null -eq $gap) { 'null-msPerWalSync', '' }
            elseif ($gap -gt 0.15) { 'gap>15%', '' }
            else { 'clean', '' }
        $any = @($a, $b | Where-Object { $_ })[0]
        [pscustomobject] [ordered] @{
            runRoot = $RunRoot; round = $any.round; cap = $(if ($any.arm -match 'cap(\d+)') { [int] $Matches[1] })
            "${first}Seq" = $a.seq; "${second}Seq" = $b.seq; "${first}MsPerWalSync" = $msA; "${second}MsPerWalSync" = $msB
            relativeGap = $gap; status = $status; detail = $detail
            "signOf${second}Minus${first}MsPerWalSync" = $(if ($null -ne $gap) { [math]::Sign($msB - $msA) })
            "${first}FirstHandlerP99Ms" = $a.p99Ms; "${second}FirstHandlerP99Ms" = $b.p99Ms
            "${first}WorstHalfP99Ms" = $a.worstHalfP99Ms; "${second}WorstHalfP99Ms" = $b.worstHalfP99Ms
            "${first}FirstHandlerPerSecond" = $a.entriesPerSecond; "${second}FirstHandlerPerSecond" = $b.entriesPerSecond
            "${first}OfferToCommitP99Ms" = $a.offerToCommitP99Ms; "${second}OfferToCommitP99Ms" = $b.offerToCommitP99Ms
            "${second}Dropped" = $b.dropped; "${second}Screen" = $b.screen
        }
    }
}

# Medians come from passed runs that nothing else disturbed; an arm whose runs were all disturbed keeps its line.
function Format-Arms($selected) {
    $selected | Group-Object phase, arm, rate | ForEach-Object {
        $passed = @($_.Group | Where-Object { $_.status -eq 'passed' -and -not (Test-Disturbed $_) })
        $scored = @($passed | Where-Object { $null -ne $_.screen })
        $worst = @($passed.worstHalfP99Ms | Where-Object { $null -ne $_ })
        $runsWithDrops = @($passed | Where-Object { $_.dropped -gt 0 }).Count
        $p99Suffix = if ($runsWithDrops) { '*' } else { '' }
        $withCheckpoints = @($passed | Where-Object { $null -ne $_.checkpointsInWindow })
        # Reports from before these columns have no value: '-', never 0.
        $median = { param($column, $format) $value = Get-Quantile $passed.$column .5; if ($null -ne $value) { $format -f $value } else { '-' } }
        [pscustomobject] [ordered] @{
            phase = $_.Group[0].phase; arm = $_.Group[0].arm; rate = $_.Group[0].rate; runs = $_.Group.Count
            failed = @($_.Group | Where-Object status -ne 'passed').Count
            disturbed = @($_.Group | Where-Object { Test-Disturbed $_ }).Count
            'met screen' = $(if ($scored.Count) { "$(@($scored | Where-Object screen).Count)/$($scored.Count)" } else { '-' })
            'entries/s' = '{0:N0}' -f (Get-Quantile $passed.entriesPerSecond .5)
            'p99 ms' = $(if ($passed.Count) { '{0:N1}{1}' -f (Get-Quantile $passed.p99Ms .5), $p99Suffix } else { '-' })
            'half p99 med' = $(if ($worst.Count) { '{0:N1}' -f (Get-Quantile $worst .5) } else { '-' })
            'half p99 max' = $(if ($worst.Count) { '{0:N1}' -f ($worst | Measure-Object -Maximum).Maximum } else { '-' })
            'dropped med' = $(if ($passed.Count) { '{0:N0}' -f (Get-Quantile $passed.dropped .5) } else { '-' })
            'runs with drops' = $(if ($passed.Count) { "$runsWithDrops/$($passed.Count)" } else { '-' })
            'syncs/s' = '{0:N0}' -f (Get-Quantile $passed.walSyncsPerSecond .5)
            'ms/sync' = '{0:G3}' -f (Get-Quantile $passed.msPerWalSync .5)
            'durable commits/sync' = & $median 'durableCommitsPerWalSync' '{0:N1}'
            'sched-commit p99' = & $median 'scheduledToBusinessCommitP99Ms' '{0:N1}'
            'stalled s' = & $median 'stalledSeconds' '{0:N0}'
            'runs with checkpoint' = $(if ($withCheckpoints.Count) {
                "$(@($withCheckpoints | Where-Object { $_.checkpointsInWindow -gt 0 }).Count)/$($withCheckpoints.Count)" } else { '-' })
        }
    }
}

function Write-Summary {
    $table = Format-Arms @($rows | Where-Object { -not $_.diagnostic })
    $diagnostics = @($rows | Where-Object { $_.diagnostic })
    $disturbed = @($rows | Where-Object { Test-Disturbed $_ } | Select-Object phase, arm, rate, round, disturbedReason)
    $text = @(
        "Session $RunRoot"
        "Environment: $([Runtime.InteropServices.RuntimeInformation]::OSDescription)"
        if ($InMemory) {
            "IN MEMORY (-InMemory, $InMemoryRate events/s): PostgreSQL and RabbitMQ kept their data in memory. These runs compare"
            'variants with each other; they are never production rates.'
        }
        if ($preflightSummary.Count) { 'Preflight (all facts in preflight.txt), pg_test_fsync in ops/sec:'; $preflightSummary }
        'entries/s and p99 ms are medians over the runs of an arm; p99 is producer commit to first handler entry.'
        '* At least one included run dropped offers. Latency only covers admitted messages.'
        'half p99 med/max summarize the worse half-window p99 per run. dropped med is the median number of dropped offers per run.'
        'met screen: runs with no dropped offer, no growing backlog and both half-window p99 values within 100 ms.'
        'syncs/s and ms/sync are medians of the WAL counters over the loaded part of each run. durable commits/sync counts the'
        'producer, inbox and dispatcher transactions per WAL sync, without connection resets and read-only commits.'
        'sched-commit p99 is the median p99 in ms from the scheduled offer to the durable business commit.'
        'stalled s is the median number of seconds per run with more than 100 ms of commit freezes (gaps above 8 ms); - when not measured.'
        'runs with checkpoint: runs with a checkpoint in the window. They stay in the medians.'
        'disturbed: runs during which another client or another database shared the server; the medians leave them out.'
        # Format-Table shows only the first ten columns of an object unless told to show them all.
        ($table | Format-Table -Property * -AutoSize | Out-String -Width 300)
        if ($diagnostics.Count) {
            'DIAGNOSTICS, NOT RESULTS. These arms turn synchronous commit off or change the database server (data directory'
            'in memory, 8 GB shared_buffers) to show where the time goes, or (Readiness) repeat one arm to measure the'
            'noise between runs. Never read them as rates the library reaches.'
            'See docs/performance/disk-bottleneck-diagnosis-guide.md.'
            (Format-Arms $diagnostics | Format-Table -Property * -AutoSize | Out-String -Width 300)
        }
        if ($disturbed.Count) {
            'DISTURBED RUNS, left out of every median above:'
            ($disturbed | Format-Table -AutoSize | Out-String -Width 250)
        }
        if ($pairSummary.Count) { $pairSummary }
        if ($traces.Count) { 'Kafka publish timing of the traced arms (sampled messages):'; ($traces | Format-Table -AutoSize | Out-String -Width 250) }
        if ($failures.Count) { 'FAILURES:'; $failures } else { 'No failures recorded.' }
    ) -join [Environment]::NewLine
    $text | Set-Content -LiteralPath (Join-Path $RunRoot 'session-summary.txt')
    Write-Host $text
}

$ladderRates = 3000, 4000, 5000, 6000, 8000
$pacedArms = 5 * $Rounds * ('Ladder' -in $Phase) + 6 * $Rounds * ('Dispatch' -in $Phase) + 9 * $Rounds * ('Producer' -in $Phase) + 8 * $ScreenRounds * ('Topology' -in $Phase) +
    16 * $ScreenRounds * ('Tuning' -in $Phase) + 4 * $ScreenRounds * ('Kafka' -in $Phase) + 4 * $Rounds * ('DiskProof' -in $Phase) +
    $ladderRates.Count * $Rounds * ('MemoryLadder' -in $Phase) + 4 * $Rounds * ('DispatchCheck' -in $Phase) + 1 * $Rounds * ('Readiness' -in $Phase)
$burstArms = (20 * $ScreenRounds + 6) * ('Kafka' -in $Phase)
if ($Pilot) {
    $pacedArms = [int] ('Dispatch' -in $Phase)
    $burstArms = 2 * ('Kafka' -in $Phase)
}
# DiskProof recreates PostgreSQL three times a round; MemoryLadder before every run and once more at the end, and RabbitMQ
# twice in all; -InMemory the same per phase with -SharedServer, else only at the end. About 30 seconds each: shutdown
# checkpoint, initdb on tmpfs, start. Without -SharedServer every run of the other phases gets its own, about 20 s each.
$inMemoryPhases = if ($InMemory) { @($Phase | Where-Object { $_ -in 'Dispatch', 'Producer', 'Topology', 'Tuning', 'Kafka' }).Count } else { 0 }
$recreates = 3 * $Rounds * ('DiskProof' -in $Phase) + ($ladderRates.Count * $Rounds + 1) * ('MemoryLadder' -in $Phase) +
    ($inMemoryPhases * [bool] $SharedServer + 1) * [bool] $inMemoryPhases
$ownServerArms = 4 * $Rounds * ('DiskProof' -in $Phase) + $ladderRates.Count * $Rounds * ('MemoryLadder' -in $Phase)
$runServers = if ($SharedServer) { 0 } else { $pacedArms + $burstArms - $ownServerArms }
$rabbitRecreates = 2 * ('MemoryLadder' -in $Phase) + 2 * [bool] $inMemoryPhases
# A MemoryLadder arm may drain up to its drain timeout from New-PacedOptions, which grows with the rate, where the other
# paced arms are counted with 20 s after the window.
$ladderDrain = $Rounds * ('MemoryLadder' -in $Phase) *
    ($ladderRates | ForEach-Object { (New-PacedOptions $_)['drain-timeout-seconds'] - 20 } | Measure-Object -Sum).Sum
$minutes = [math]::Ceiling(($pacedArms * ($WindowSeconds + 20) + $ladderDrain + $burstArms * 40 + ($recreates + $rabbitRecreates) * 30 + $runServers * 20) / 60)
Write-Host "Planned: $pacedArms paced and $burstArms burst arms, $recreates PostgreSQL and $rabbitRecreates RabbitMQ recreates$(if ($runServers) { ", a recreated PostgreSQL before each of $runServers runs (about 20 s each)" }), about $minutes minutes, plus tests, preflight and smoke. Results in $RunRoot"

$lease = $awake = $null
# compose.yml reads this for the pg command line. Set for the whole session, so the matrix runs' compose calls see it too.
$previousTiming = $env:PG_TRACK_WAL_IO_TIMING
$previousSourceCommit = $env:OUTBOX_BENCHMARK_SOURCE_COMMIT
$env:PG_TRACK_WAL_IO_TIMING = 'on'
try {
    if (-not $PlanOnly) {
        # Direct arms bypass run-matrix.ps1. Apply its endpoint guard before touching disposable services.
        foreach ($variable in 'OUTBOX_COMPARISON_CONNECTION', 'OUTBOX_COMPARISON_AMQP', 'OUTBOX_COMPARISON_KAFKA',
            'OUTBOX_COMPARISON_NATS', 'OUTBOX_COMPARISON_RABBITMQ') {
            if (Test-Path -LiteralPath "Env:$variable") { throw "Unset $variable to use the disposable benchmark services." }
        }
        $null = [IO.Directory]::CreateDirectory($stateRoot)
        # The same reservation file the local validation runbook uses.
        try { $lease = [IO.File]::Open((Join-Path $stateRoot 'local-benchmark.lease'), 'OpenOrCreate', 'ReadWrite', 'None') }
        catch [IO.IOException] { throw 'Another Outbox session owns the benchmark reservation.' }
        if ($IsWindows) {
            # Keep the machine awake until this process ends (ES_CONTINUOUS | ES_SYSTEM_REQUIRED). A Windows PowerShell
            # child holds the request, because Add-Type cannot compile in a PowerShell installed as a .NET tool.
            $command = 'Add-Type -Name Power -Namespace OutboxSession -MemberDefinition ''[DllImport("kernel32.dll")] public static extern uint SetThreadExecutionState(uint flags);''; ' +
                "`$null = [OutboxSession.Power]::SetThreadExecutionState([uint32] 2147483649); Wait-Process -Id $PID"
            $awake = Start-Process powershell.exe -WindowStyle Hidden -PassThru -ArgumentList '-NoProfile', '-EncodedCommand',
                ([Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($command)))
        }
        Start-Docker
        Assert-Quiet
        Build-Snapshot
        $snapshotHash = Get-SnapshotHash
        if ('Tests' -in $Phase) { Invoke-Tests }
        Start-Services
        # One global reset before anything is measured: the view keeps dropped databases' entries across restarts
        # (pg_stat_statements.save is on by default). The extension lives in outbox_compare; the reset covers every database.
        docker exec outbox-comparisons-pg psql -U postgres -d outbox_compare -c 'SELECT pg_stat_statements_reset()' *>> (Join-Path $RunRoot 'compose-up.log')
        if ($LASTEXITCODE) { Write-Warning "pg_stat_statements could not be reset. See $RunRoot/compose-up.log." }
        Assert-Quiet
    }
    else { Write-Host 'plan  reset pg_stat_statements once, before anything is measured' }

    if ($pacedArms -or $burstArms) { Wait-QuietCpu }
    if ('Preflight' -in $Phase) { Invoke-Preflight }

    if ('Smoke' -in $Phase) {
        $smoke = @{ Profile = 'Smoke'; NoBuild = $true; BinaryDirectory = $snapshot; OutputRoot = (Join-Path $results 'smoke'); PlanOnly = [bool] $PlanOnly }
        if (-not $PlanOnly) { $smoke.SnapshotSourceCommit = $env:OUTBOX_BENCHMARK_SOURCE_COMMIT }
        try { & $matrix @smoke } catch { throw "The functional smoke failed, so no timing was taken. $($_.Exception.Message)" }
    }

    if ($inMemoryPhases) {
        try { Enter-MemoryServers -KeepKafka:('Kafka' -in $Phase) } catch { Add-Failure 'InMemory' $_.Exception.Message; throw }
    }

    if ('Ladder' -in $Phase) { Invoke-Matrix 'ladder' @{ OfferedRate = 1500, 2000, 2500, 3000, 3500; Rounds = $Rounds } }

    # Only the dispatcher batch count moves; arm names carry cb1/cb2/cb4, so the summary groups per count and rate.
    if ('Dispatch' -in $Phase) {
        Start-InMemoryPhase 'dispatch'
        if ($Pilot) {
            Invoke-Matrix 'dispatch' @{ OfferedRate = $comparisonRate; DispatcherBatches = 2; Rounds = 1 }
        } else {
            Invoke-Matrix 'dispatch' @{ OfferedRate = 1500, $comparisonRate; DispatcherBatches = 1, 2, 4; Rounds = $Rounds }
        }
    }

    # 1 against 2 dispatcher batches, with and without inbox groups. Arm names carry cb and cap, so each pair is the two
    # batch counts at the same round and inbox cap. Another rate for the cap-1 arms needs a second series in its own folder.
    if ('DispatchCheck' -in $Phase) {
        if ($DispatchCheckCap1Rate -eq 1500) {
            Invoke-Matrix 'dispatchcheck' @{ OfferedRate = 1500; DispatcherBatches = 1, 2; InboxCap = 1, 4; Rounds = $Rounds }
        }
        else {
            Invoke-Matrix 'dispatchcheck' @{
                OfferedRate = $DispatchCheckCap1Rate; DispatcherBatches = 1, 2; InboxCap = 1; Rounds = $Rounds
                OutputRoot = (Join-Path $results 'dispatchcheck/cap1')
            }
            Invoke-Matrix 'dispatchcheck' @{
                OfferedRate = 1500; DispatcherBatches = 1, 2; InboxCap = 4; Rounds = $Rounds
                OutputRoot = (Join-Path $results 'dispatchcheck/cap4')
            }
        }
        # Reporting only: the registered gate rule decides, and a failed 2-batch run may fail the gate rather than call
        # for a rerun.
        if (-not $PlanOnly) {
            $pairs = @(Get-RunPairs @($rows | Where-Object phase -EQ 'dispatchcheck') -ByRoundAndCap)
            $pairs | Export-Csv -LiteralPath (Join-Path $RunRoot 'dispatchcheck-pairs.csv')
            foreach ($cap in $pairs | Group-Object cap) {
                $clean = @($cap.Group | Where-Object status -EQ 'clean')
                $wins = @($clean | Where-Object { [double] $_.cb2FirstHandlerP99Ms -lt [double] $_.cb1FirstHandlerP99Ms }).Count
                $line = ("DispatchCheck cap $($cap.Name), this session only: $($clean.Count) of $($cap.Count) pairs clean, " +
                    "2 batches lower firstHandlerP99Ms in $wins of them (dispatchcheck-pairs.csv).")
                $pairSummary.Add($line)
                Write-Host $line
            }
        }
    }

    # Diagnostics, not results: run-to-run noise of one arm, judged by DispatchCheck's sync-cost rule on adjacent runs.
    if ('Readiness' -in $Phase) {
        Invoke-Matrix 'readiness' @{ OfferedRate = 1500; DispatcherBatches = 4; InboxCap = 4; Rounds = $Rounds }
        if (-not $PlanOnly) {
            $pairs = @(Get-RunPairs @($rows | Where-Object phase -EQ 'readiness'))
            $first6 = @($pairs | Select-Object -First 6)
            $verdict = if (@($first6 | Where-Object status -NE 'clean').Count) { 'NO-GO' }
                elseif ($first6.Count -lt 6) { 'NO VERDICT (needs -Rounds >= 12)' }
                else { 'GO' }
            $lines = @(
                foreach ($pair in $pairs) {
                    $gap = if ($null -ne $pair.relativeGap) { '{0:N1} %' -f (100 * $pair.relativeGap) } else { '-' }
                    "Readiness pair seq $($pair.firstSeq)-$($pair.secondSeq): gap $gap, $($pair.status) $($pair.detail)".TrimEnd()
                }
                "Readiness: $verdict (all of the first 6 pairs clean is GO)"
            )
            $lines | ForEach-Object { $pairSummary.Add($_); Write-Host $_ }
        }
    }

    # The Ladder's arm at 3,000 events/s as explicit options, because the matrix has no selector for producer workers or
    # queue length, and DiskProof changes the server between arms.
    $rabbit = Merge-Options @{
        broker = 'rabbitmq'; codec = 'json'; bytes = 8192; inbox = 'npgsql'; consumers = 8; prefetch = 256; 'inbox-batch' = 4
        'concurrent-batches' = 4; 'batch-size' = 100; 'publish-parallelism' = 16; producers = 4; 'producer-batch' = 5
        'producer-business-mode' = 'per-operation'; warmup = 500
    }, (New-PacedOptions $comparisonRate)

    if ('Producer' -in $Phase) {
        Start-InMemoryPhase 'producer'
        $variants = [ordered] @{
            'control' = @{}
            'producers8' = @{ producers = 8 }
            'producers16' = @{ producers = 16 }
            'queue2048' = @{ 'producer-queue' = 2048 }
            'producers8-commit-with-insert' = @{ producers = 8; 'commit-with-insert' = 1 }
            'events1' = @{ 'producer-batch' = 1 }
            'events1-producers16' = @{ 'producer-batch' = 1; producers = 16 }
            'events3' = @{ 'producer-batch' = 3 }
            'events3-producers16' = @{ 'producer-batch' = 3; producers = 16 }
        }
        foreach ($round in 1..$Rounds) {
            foreach ($name in @($variants.Keys) | Sort-Object { $random.Next() }) {
                Invoke-Arm 'producer' $name $round (Merge-Options $rabbit, $variants[$name])
            }
        }
    }

    if ('Topology' -in $Phase) {
        Start-InMemoryPhase 'topology'
        Invoke-Matrix 'topology' @{ OfferedRate = $comparisonRate; InboxWorkers = 8, 16; InboxCap = 4, 16; DispatcherBatches = 2, 4; Rounds = $ScreenRounds }
    }

    if ('Tuning' -in $Phase) {
        Start-InMemoryPhase 'tuning'
        Invoke-Matrix 'tuning' @{
            OfferedRate = $comparisonRate; Rounds = $ScreenRounds
            CompareOption = 'commit-with-insert', 'dispatch-source', 'async-dispatch-commit', 'no-reset-on-close',
                'publisher-connection', 'publish-parallelism', 'claim-with-save', 'batch-publish'
        }
    }

    if ('Kafka' -in $Phase) {
        Start-InMemoryPhase 'kafka'
        $clients = [ordered] @{ confluent = 'kafka'; dekaf = 'kafka-dekaf' }
        $kafka = @{
            bytes = 8192; codec = 'json'; inbox = 'npgsql'; warmup = 500; producers = 4; 'batch-size' = 100; 'concurrent-batches' = 4
            consumers = 8; 'inbox-batch' = 16; 'publish-parallelism' = 16; 'kafka-partitions' = 1
            'drain-timeout-seconds' = 300; 'run-timeout-seconds' = 480
        }
        # The burst of the matrix of 4 December 2026 (Confluent 6,821 and Dekaf 1,989 entries per second).
        $burst = Merge-Options $kafka, @{ messages = $kafkaBurstMessages; 'producer-batch' = 100 }
        if ($Pilot) {
            foreach ($client in $clients.Keys) {
                Invoke-Arm 'kafka-burst' "$client-control" 1 (Merge-Options $burst, @{ broker = $clients[$client] })
            }
        } else {
            $variants = [ordered] @{
                'control' = @{}
                'linger1' = @{ 'kafka-linger-ms' = 1 }
                'linger5' = @{ 'kafka-linger-ms' = 5 }
                'parallel1' = @{ 'publish-parallelism' = 1 }
                'parallel4' = @{ 'publish-parallelism' = 4 }
                'parallel64' = @{ 'publish-parallelism' = 64 }
                'batch' = @{ 'batch-publish' = 1 }
                'batch-parallel64' = @{ 'batch-publish' = 1; 'publish-parallelism' = 64 }
                'partitions4' = @{ 'kafka-partitions' = 4 }
                'partitions8' = @{ 'kafka-partitions' = 8 }
            }
            foreach ($round in 1..$ScreenRounds) {
                $order = @($clients.Keys)
                if ($round % 2 -eq 0) { [Array]::Reverse($order) }
                foreach ($name in @($variants.Keys) | Sort-Object { $random.Next() }) {
                    foreach ($client in $order) {
                        Invoke-Arm 'kafka-burst' "$client-$name" $round (Merge-Options $burst, $variants[$name], @{ broker = $clients[$client] })
                    }
                }
            }
            # Traced arms are diagnostic: the sidecar times each publish call. Keep them out of rate comparisons.
            foreach ($name in 'control', 'linger1', 'batch') {
                foreach ($client in $clients.Keys) {
                    Invoke-Arm 'kafka-traced' "$client-$name" 1 (Merge-Options $burst, $variants[$name], @{ broker = $clients[$client]; 'dispatch-trace-every' = 10 })
                }
            }
            # The realistic shape: 5 events per business transaction at a fixed 1,500 events per second.
            $paced = Merge-Options $kafka, (New-PacedOptions 1500), @{
                'producer-batch' = 5; 'producer-business-mode' = 'per-operation'; 'drain-timeout-seconds' = 300; 'run-timeout-seconds' = 480
            }
            foreach ($round in 1..$ScreenRounds) {
                $order = @($clients.Keys)
                if ($round % 2 -eq 0) { [Array]::Reverse($order) }
                foreach ($name in 'control', 'linger1') {
                    foreach ($client in $order) {
                        Invoke-Arm 'kafka-paced' "$client-$name" $round (Merge-Options $paced, $variants[$name], @{ broker = $clients[$client] })
                    }
                }
            }
        }
    }

    # The last in-memory phase gets the same capacity check as the others.
    if ($inMemoryPhases) { try { Assert-TmpfsRoom } catch { Add-Failure 'InMemory' $_.Exception.Message } }

    # Diagnostics, not results: each arm removes one disk cost from the Ladder's arm at 3,000 events/s. Every round runs
    # all four arms, so drift over the session hits each of them alike. A failed recreate ends the phase; the finally
    # block always brings the ordinary server back, also after Ctrl+C.
    if ('DiskProof' -in $Phase) {
        $ordinaryArms = [ordered] @{ 'control' = @{}; 'async-commit' = @{ 'async-commit' = 1 } }
        try {
            foreach ($round in 1..$Rounds) {
                foreach ($name in @($ordinaryArms.Keys) | Sort-Object { $random.Next() }) {
                    Invoke-Arm 'diskproof' $name $round (Merge-Options $rabbit, $ordinaryArms[$name])
                }
                Set-PgVariant 'tmpfs'
                Invoke-Arm 'diskproof' 'tmpfs' $round $rabbit
                Set-PgVariant 'bigbuffers'
                Invoke-Arm 'diskproof' 'big-buffers' $round $rabbit
                Set-PgVariant 'ordinary'
            }
        }
        catch { Add-Failure 'DiskProof' $_.Exception.Message }
        finally { if ($pgVariant -ne 'ordinary') { Set-PgVariant 'ordinary' } }
    }

    # Diagnostics, not results: the Ladder's control topology with the disk out of the way, to find where the application
    # itself stops keeping up. Every run gets a fresh tmpfs server, so one run's rows and WAL never add to the next: at
    # 8,000 events/s a 60 s window writes roughly 4 GB of rows and up to about 5 GB of WAL. A tmpfs more than 75 % full
    # after a run ends the phase as a capacity stop, before a fuller one crashes PostgreSQL. Kafka is stopped and RabbitMQ
    # keeps its data in memory, so the memory limits fit the VM. A checkpoint inside a run's
    # window is recorded and shown per arm; the run stays in the medians.
    if ('MemoryLadder' -in $Phase) {
        try {
            Enter-MemoryServers
            :ladder foreach ($round in 1..$Rounds) {
                foreach ($rate in @($ladderRates) | Sort-Object { $random.Next() }) {
                    # New-TmpfsServer runs ANALYZE and a CHECKPOINT on the fresh server, pauses 2 s, checks memory.
                    New-TmpfsServer
                    Invoke-Arm 'memoryladder' "control-$rate" $round (Merge-Options $rabbit, (New-PacedOptions $rate), @{ producers = 8 })
                    if ($PlanOnly) { Write-Host 'plan  capacity stop when the PostgreSQL tmpfs is more than 75 % full'; continue }
                    $percent = Get-TmpfsUse
                    if ($percent -gt 75) {
                        Write-Warning ("MemoryLadder capacity stop: the PostgreSQL tmpfs was $percent % full after round $round " +
                            "at $rate events/s. Not a failure and not a disturbance; the remaining runs were skipped.")
                        break ladder
                    }
                }
            }
        }
        catch { Add-Failure 'MemoryLadder' $_.Exception.Message }
        finally { Exit-MemoryServers 'MemoryLadder' }
    }

    if (-not $PlanOnly -and (Get-SnapshotHash) -ne $snapshotHash) {
        Add-Failure 'Binary snapshot' 'the files changed during the session, so treat every timing of it as invalid'
    }
}
finally {
    if ($inMemoryPhases) { Exit-MemoryServers 'InMemory' }
    if (-not $PlanOnly) { Write-Summary }
    if ($lease) { $lease.Dispose() }
    if ($awake) { Stop-Process -Id $awake.Id -ErrorAction SilentlyContinue }
    $env:PG_TRACK_WAL_IO_TIMING = $previousTiming
    $env:OUTBOX_BENCHMARK_SOURCE_COMMIT = $previousSourceCommit
}
if ($failures.Count) { exit 1 }
