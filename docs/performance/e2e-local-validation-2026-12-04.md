# Local Outbox end-to-end validation

December 4, 2026. Prepared from `core-review-fixes` at `cc4c65c` and its working-tree changes. The [session handoff](SESSION-SUMMARY-2026-12-04.md) records the historical runs. The commands in this document prepare the next comparison. Keep the pause on tests and timed workloads until execution is approved.

## Host, workload, and confidence

- Run the PowerShell harness on Windows with the local Docker Desktop services. `wsl --list --verbose` listed only Docker Desktop’s internal WSL2 distribution. If a regular WSL distribution becomes available, use Linux .NET and PowerShell inside it and verify access to the disposable service ports. Record Windows and WSL as separate environments. Pair control and candidate within one environment.
- Run one timed benchmark at a time. Use the same Windows reservation below for every local test, build and benchmark that can touch the benchmark services or output. Use a private, complete Release output for each source variant. Preserve failed attempts, raw per-message JSON, logs, manifests, and `summary.csv`. Record a pair as contaminated if another workload overlapped either arm. The [previous collision](e2e-matrix-results-2026-12-04.md#collision-with-the-second-session) invalidated the overlapping timings.
- Keep business operation size, inbox transaction cap, dispatcher claim size, and publish parallelism explicit. The realistic producer workload commits one business row and 1, 3, 5, or 10 events together. At a fixed event rate, business operations/s equals events/s divided by events per operation. At 3,000 events/s the corresponding operation rates are 3,000, 1,000, 600, and 300/s.
- Use producer-observed commit to first inbox handler entry as the primary p99. Inspect producer transaction start to entry for producer-side changes. The inbox completion clock includes the rest of the group and is stamped after successful commit and session disposal. RabbitMQ records acknowledgement submission. Kafka records the offset commit reply, and JetStream records the acknowledgement reply. Compare both half-window commit cohorts and backlog slopes. Inspect offer schedule lag when Windows delivers several offers close together.
- A local sustainable result must reconcile durable rows and outcomes, have zero drops, and fit the chosen p99 in both halves. At least 98% of planned events must actually be offered during the window, at least 98% of admitted events must commit during it, and first entries must reach at least 98% of in-window commits. Backlog growth in each half must stay at or below 1% of the offered rate. The initial 100 ms p99 screen is exploratory. Confirm finalists over five valid paired rounds and report the worst half-window p99 across those rounds. Label the highest passing offered rate as the **highest tested** rate. Compare latency at the same offered rate.

## Command setup

Open PowerShell 7.2 or newer in the source checkout. `-PlanOnly` emits a manifest and exits before building, starting services, or executing an arm. Keep it present throughout preparation. The snapshot path can stay empty until runtime is approved. In the Windows controller shell, acquire `$benchmarkLease = Enter-OutboxRunLease` before running a comparison and call `$benchmarkLease.Dispose()` when the full series ends. Paste separate steps into that same shell to retain their state. The sampler can run in a second terminal. In a script put the series inside `try` and dispose the lease in `finally`. For WSL on shared endpoints, coordinate with the Windows owner before starting a workload.

```powershell
$repo = 'C:/Users/tamas/source/repos/Outbox'
Set-Location -LiteralPath $repo
$matrix = './benchmarks/Outbox.EndToEnd/run-matrix.ps1'
$runRoot = Join-Path $env:LOCALAPPDATA ('OutboxExperiments/' + [guid]::NewGuid().ToString('N'))
$results = Join-Path $runRoot 'windows-results'
$variantRoot = Join-Path $runRoot 'current'
$snapshot = Join-Path $variantRoot 'snapshot'
$executing = $false # Set to $true together with removing -PlanOnly for an approved execution.
$base = @{
    Profile = 'RabbitBatching'
    Inbox = 'npgsql'
    OutboxLayout = 'single'
    OutboxWriter = 'array'
    OutboxCompletion = 'mark-processed'
    P99BudgetMs = 100
    NoBuild = $true
    BinaryDirectory = $snapshot
}
```

```powershell
function Enter-OutboxRunLease {
    $reservation = Join-Path $env:LOCALAPPDATA 'OutboxExperiments'
    $null = [IO.Directory]::CreateDirectory($reservation)
    $lockPath = Join-Path $reservation 'local-benchmark.lease'
    try { $lease = [IO.File]::Open($lockPath, 'OpenOrCreate', 'ReadWrite', 'None') }
    catch [IO.IOException] { throw 'Another Outbox session owns the Windows benchmark reservation.' }
    try {
        $other = @(Get-CimInstance Win32_Process -Filter "Name = 'dotnet.exe' OR Name = 'testhost.exe' OR Name = 'Outbox.EndToEnd.exe'" |
            Where-Object { $_.CommandLine -match 'Outbox\.EndToEnd|testhost|Outbox\.Benchmark|dotnet test' })
        if ($other.Count) { throw 'Another Outbox workload is active. Wait for it before timing.' }
        @{ pid = $PID; host = [Environment]::MachineName; startedUtc = [DateTimeOffset]::UtcNow } |
            ConvertTo-Json | Set-Content -LiteralPath (Join-Path $reservation 'local-benchmark-owner.json')
        return $lease
    } catch { $lease.Dispose(); throw }
}

# Canonical inventory: one row per file, relative path and SHA-256, sorted by path.
function Get-PinnedArmInventory([string] $dll) {
    $directory = (Get-Item -LiteralPath $dll -ErrorAction Stop).Directory.FullName
    Get-ChildItem -LiteralPath $directory -File -Recurse -ErrorAction Stop | Sort-Object FullName | ForEach-Object {
        [pscustomobject] @{
            path = [IO.Path]::GetRelativePath($directory, $_.FullName)
            sha256 = (Get-FileHash -LiteralPath $_.FullName -ErrorAction Stop).Hash
        }
    }
}

# The build manifest of a variant lives next to its snapshot directory.
function Get-BuildInventoryPath([string] $dll) {
    Join-Path (Split-Path -Parent (Split-Path -Parent $dll)) 'build-inventory.csv'
}

# Compare a binary directory with an inventory saved when it was built.
function Assert-SavedInventory([string] $dll, [string] $expectedPath, [object[]] $actual = $null) {
    if (-not (Test-Path -LiteralPath $expectedPath -PathType Leaf)) { throw "No build inventory at $expectedPath." }
    $expected = @(Import-Csv -LiteralPath $expectedPath)
    if ($null -eq $actual) { $actual = @(Get-PinnedArmInventory $dll) }
    if ($expected.Count -ne $actual.Count -or (Compare-Object $expected $actual -Property path,sha256)) {
        throw "Binary inventory of $dll differs from $expectedPath. Treat the series as invalid-artifact."
    }
}

function Assert-BuildInventory([string] $dll, [object[]] $actual = $null) {
    Assert-SavedInventory $dll (Get-BuildInventoryPath $dll) $actual
}

# Every matrix invocation records the inventory it started with. Compare each executed one with the build.
# Returns one row per manifest; previews are skipped and never throw here.
function Test-MatrixInventories([string] $outputRoot, [string] $dll) {
    $expected = @(Import-Csv -LiteralPath (Get-BuildInventoryPath $dll))
    foreach ($manifest in Get-ChildItem -LiteralPath $outputRoot -Recurse -Filter manifest.json -File) {
        $content = Get-Content -Raw -LiteralPath $manifest.FullName | ConvertFrom-Json
        if ($content.planOnly) { continue }
        $status = if ($null -eq $content.binary) {
            'failed-preflight' # The runner fills binary just before the first arm.
        } else {
            $actual = @($content.binary.outputFiles | ForEach-Object { [pscustomobject] @{ path = $_.path; sha256 = $_.sha256 } })
            if ($expected.Count -ne $actual.Count -or (Compare-Object $expected $actual -Property path,sha256)) { 'invalid-artifact' } else { 'matched' }
        }
        [pscustomobject] @{ run = $manifest.Directory.FullName; status = $status }
    }
}
```

Build each source variant in its own fresh directory. For a comparison, use isolated source copies, set `$repo` and `$variantRoot` for each one, and update `$snapshot` and `$base.BinaryDirectory` before building. Record every untracked compilation or build input from all projects referenced by the solution, including project files and linked sources, in `$untrackedInputs`. The example suggests the two folders containing the known additions in this checkout. Extend the list after reviewing the full untracked manifest, or build from an isolated tracked-only snapshot. A dirty local screen with incomplete source provenance can still retain its observed results and artifact inventory. Treat reproducibility as open until the build inputs are reconstructible. The matrix's checkout snapshot documents where the command ran. For `-NoBuild`, the build-time evidence binds the binary to the variant.

```powershell
if (Test-Path -LiteralPath $variantRoot) { throw 'Use a fresh variant directory.' }
$null = [IO.Directory]::CreateDirectory($variantRoot)
$artifacts = Join-Path $variantRoot 'build'
git -C $repo rev-parse HEAD | Set-Content (Join-Path $variantRoot 'build-head.txt')
git -C $repo status --short | Set-Content (Join-Path $variantRoot 'build-status.txt')
git -C $repo diff --binary HEAD "--output=$(Join-Path $variantRoot 'build.patch')"
git -C $repo ls-files --others --exclude-standard | Set-Content (Join-Path $variantRoot 'untracked-paths.txt')
dotnet --info | Set-Content (Join-Path $variantRoot 'dotnet-info.txt')
# Add every reviewed untracked build input outside these known directories.
$untrackedInputs = git -C $repo ls-files --others --exclude-standard -- `
    benchmarks/Outbox.EndToEnd Princz.Outbox/Outbox/BackgroundService
foreach ($file in $untrackedInputs) {
    $target = Join-Path $variantRoot "source-files/$file"
    $null = [IO.Directory]::CreateDirectory((Split-Path -Parent $target))
    Copy-Item -LiteralPath (Join-Path $repo $file) -Destination $target
}
dotnet build (Join-Path $repo 'benchmarks/Outbox.EndToEnd/Outbox.EndToEnd.csproj') -c Release --artifacts-path $artifacts
if ($LASTEXITCODE -ne 0) { throw 'End-to-end build failed.' }
$app = @(Get-ChildItem (Join-Path $artifacts 'bin/Outbox.EndToEnd') -Recurse -Filter Outbox.EndToEnd.dll -File)
if ($app.Count -ne 1) { throw 'Expected one runnable Outbox.EndToEnd DLL.' }
Copy-Item -LiteralPath $app[0].Directory.FullName -Destination $snapshot -Recurse
$snapshotDll = Join-Path $snapshot 'Outbox.EndToEnd.dll'
Get-PinnedArmInventory $snapshotDll |
    Export-Csv -LiteralPath (Get-BuildInventoryPath $snapshotDll) -NoTypeInformation
# Make the snapshot immutable for the rest of the series.
Get-ChildItem -LiteralPath $snapshot -Recurse -File | ForEach-Object { $_.IsReadOnly = $true }
```

`-NoBuild -BinaryDirectory $snapshot` pins the DLL in the commands below. Give each run its own result directory. Leave the live checkout’s `bin/Release` output available to the sessions that own it.

Each timed end-to-end harness arm must match its variant's `build-inventory.csv`. `Invoke-PinnedArm` checks this before it starts an arm and again after the arm ends. The matrix runner hashes its binary directory once per invocation, before its first arm, and stores that inventory in each `manifest.json`. After every executed matrix series, and before reading its results, run `Assert-SeriesInventory <output roots>`. It compares every executed invocation's `manifest.json` inventory with the `$base` build (or the DLL passed second), checks the snapshot with `Assert-BuildInventory`, warns about each `failed-preflight` invocation, and throws once at the end if any invocation is `invalid-artifact`, the snapshot changed, or nothing executed. Each block below ends with that call behind `if ($executing)`, so a preview with `$executing = $false` skips it. The output root must hold only invocations of that one build; where a block mixes builds under one root, check each build's subdirectories separately, as the EF block does. Plan-only manifests are ignored; a series with only previews or failed preflights fails the check. The first check shows each invocation started on the build inventory. The second, with the read-only snapshot, detects any change that persists after the invocation's start hash. A change made and undone between arms is not observable. A mismatch invalidates every pair that includes an arm from that invocation. Keep those arms in the ledger as `invalid-artifact`.

The E12 harness, the codec component driver and the FIFO lock micro builds are separate binaries without a per-arm check. Their blocks below save `Get-PinnedArmInventory` right after the build (E12, codec) or before the first run (micro, whose DLLs the operator supplies), and call `Assert-SavedInventory` after the series. For micro, the saved inventory therefore binds the run, not the build; keep each variant's build output untouched between building and that capture. A difference makes that whole series `invalid-artifact`.

`run-matrix.ps1` throws after its last arm when any arm failed to reconcile. A pace miss does not throw. Call the matrix through `Invoke-MatrixLogged` so that one failed invocation is recorded and the block continues to the next invocation, the mate and the later rounds, and still reaches its closing inventory check, as the replacement rules below require.

```powershell
# After a matrix series of the current $base build: check every executed invocation and the snapshot.
# After an executed matrix series: check every root and the snapshot, then fail once if anything is wrong.
function Assert-SeriesInventory([string[]] $outputRoots, [string] $dll = (Join-Path $base.BinaryDirectory 'Outbox.EndToEnd.dll')) {
    $rows = @(foreach ($root in $outputRoots) { Test-MatrixInventories $root $dll })
    $rows | Where-Object status -ne 'matched' | ForEach-Object { Write-Warning "$($_.status): $($_.run)" }
    $problems = @($rows | Where-Object status -eq 'invalid-artifact' | ForEach-Object { "invalid-artifact: $($_.run)" })
    try { Assert-BuildInventory $dll } catch { $problems += $_.Exception.Message }
    if (-not @($rows | Where-Object status -eq 'matched').Count) { $problems += "No executed matrix invocation under $($outputRoots -join ', ')." }
    if ($problems.Count) { throw ($problems -join [Environment]::NewLine) }
}

function Invoke-MatrixLogged([string] $label, [scriptblock] $run) {
    try { & $run }
    catch {
        Write-Warning "$label failed: $($_.Exception.Message)"
        [pscustomobject] @{ label = $label; utc = [DateTimeOffset]::UtcNow; error = $_.Exception.Message } |
            Export-Csv -LiteralPath (Join-Path $runRoot 'failed-matrix-invocations.csv') -Append -NoTypeInformation
    }
}
```

For a direct DLL arm outside the matrix, the following wrapper retains the arguments, status, log and separate JSON for each attempt. A failed arm stays in the ledger. Start only the required idle benchmark services when authorized, using the [harness README](../../benchmarks/Outbox.EndToEnd/README.md).

```powershell
function Assert-LocalBenchmarkDocker {
    $context = docker context show
    if ($LASTEXITCODE) { throw 'Could not identify the Docker context.' }
    $endpoint = docker context inspect --format '{{(index .Endpoints "docker").Host}}' $context
    if ($LASTEXITCODE) { throw 'Could not identify the Docker endpoint.' }
    if ($env:DOCKER_HOST -and -not $env:DOCKER_CONTEXT) { $endpoint = $env:DOCKER_HOST }
    if ($endpoint -notmatch '^(unix|npipe)://') { throw 'Use a local Docker Engine context.' }
}

function Wait-DirectBenchmarkServices([string] $postgres, [string] $broker, [string] $brokerKind) {
    $ready = $false
    for ($i = 0; $i -lt 30 -and -not $ready; $i++) {
        docker exec $postgres pg_isready -q -h 127.0.0.1 -U postgres -t 1 *> $null
        $ready = $LASTEXITCODE -eq 0
        if (-not $ready) { Start-Sleep -Seconds 1 }
    }
    if (-not $ready) { throw 'PostgreSQL did not reach readiness.' }
    $ready = $false
    for ($i = 0; $i -lt 6 -and -not $ready; $i++) {
        switch -Wildcard ($brokerKind) {
            'rabbitmq*' { docker exec $broker timeout 8s rabbitmq-diagnostics -q ping *> $null }
            'kafka*' { docker exec $broker timeout 8s /opt/kafka/bin/kafka-broker-api-versions.sh --bootstrap-server 127.0.0.1:39092 *> $null }
            'jetstream' { docker exec $broker wget -T 3 -qO- http://127.0.0.1:8222/healthz *> $null }
        }
        $ready = $LASTEXITCODE -eq 0
        if (-not $ready) { Start-Sleep -Seconds 1 }
    }
    if (-not $ready) { throw 'Broker did not reach readiness.' }
}

function Get-DirectBenchmarkServices([string[]] $armArgs, [string] $experimentPostgres) {
    Assert-LocalBenchmarkDocker
    foreach ($name in 'OUTBOX_COMPARISON_AMQP','OUTBOX_COMPARISON_KAFKA','OUTBOX_COMPARISON_NATS') {
        if (Test-Path "Env:$name") { throw "Unset $name so the arm uses the stock broker." }
    }
    $databaseContainer = 'outbox-comparisons-pg'
    $databasePort = '55432'
    if ($experimentPostgres) {
        $connection = [System.Data.Common.DbConnectionStringBuilder]::new()
        $connection.ConnectionString = $env:OUTBOX_COMPARISON_CONNECTION
        if ([string] $connection['Host'] -ne '127.0.0.1') { throw 'Expected experiment PostgreSQL on loopback.' }
        $databaseContainer = $experimentPostgres
        $databasePort = [string] $connection['Port']
    } elseif (Test-Path Env:OUTBOX_COMPARISON_CONNECTION) {
        throw 'Unset OUTBOX_COMPARISON_CONNECTION for stock arms.'
    }
    $mappingJson = docker inspect --format '{{json .NetworkSettings.Ports}}' $databaseContainer
    if ($LASTEXITCODE) { throw 'Could not inspect experiment PostgreSQL.' }
    $mapping = ($mappingJson | ConvertFrom-Json).'5432/tcp'
    if (-not ($mapping | Where-Object { $_.HostIp -eq '127.0.0.1' -and $_.HostPort -eq $databasePort })) {
        throw 'PostgreSQL connection port does not match the named container.'
    }
    $brokerIndex = [Array]::IndexOf($armArgs, '--broker')
    if ($brokerIndex -lt 0) { throw 'Pass an explicit broker.' }
    $brokerKind = $armArgs[$brokerIndex + 1]
    $broker = switch -Wildcard ($brokerKind) {
        'rabbitmq*' { @{ name = 'outbox-comparisons-rabbit'; inside = '5672/tcp'; port = '55672' } }
        'kafka*' { @{ name = 'outbox-comparisons-kafka'; inside = '39092/tcp'; port = '39092' } }
        'jetstream' { @{ name = 'outbox-comparisons-nats'; inside = '4222/tcp'; port = '44222' } }
        default { throw 'Unsupported benchmark broker.' }
    }
    $brokerPorts = docker inspect --format '{{json .NetworkSettings.Ports}}' $broker.name
    if ($LASTEXITCODE) { throw 'Could not inspect experiment broker.' }
    $brokerMapping = ($brokerPorts | ConvertFrom-Json).($broker.inside)
    if (-not ($brokerMapping | Where-Object { $_.HostIp -eq '127.0.0.1' -and $_.HostPort -eq $broker.port })) {
        throw 'Broker port does not match the stock endpoint.'
    }
    $services = docker inspect --format '{{.Name}} {{.Id}} {{.Image}} {{.State.StartedAt}} {{json .NetworkSettings.Ports}}' `
        $databaseContainer $broker.name
    if ($LASTEXITCODE) { throw 'Could not inspect both benchmark services.' }
    $running = @(docker inspect --format '{{.State.Running}}' $databaseContainer $broker.name)
    if ($LASTEXITCODE -or $running.Count -ne 2 -or $running -contains 'false') {
        throw 'Both benchmark services must be running.'
    }
    Wait-DirectBenchmarkServices $databaseContainer $broker.name $brokerKind
    return @{
        postgresEndpoint = "127.0.0.1:$databasePort"
        brokerEndpoint = "127.0.0.1:$($broker.port)"
        services = @($services)
    }
}

# -Historical only for the retained EF binaries below, which carry their own fixed inventory check.
function Invoke-PinnedArm([string] $dll, [string[]] $armArgs, [string] $stem, [string] $experimentPostgres = '', [switch] $Historical) {
    $null = [IO.Directory]::CreateDirectory((Split-Path -Parent $stem))
    $attempt = New-Item -Path "$stem.attempt" -ItemType Directory -ErrorAction Stop
    $raw = Join-Path $attempt.FullName 'result.json'
    $log = Join-Path $attempt.FullName 'output.log'
    $ledger = Join-Path $attempt.FullName 'attempt.json'
    $inventoryPath = Join-Path $attempt.FullName 'binary-inventory.csv'
    $inventory = $null
    $record = [ordered] @{
        dll = $dll; arguments = $armArgs; sha256 = $null; binaryInventory = $null; inventorySha256 = $null
        report = $raw; log = $log; preflightUtc = [DateTimeOffset]::UtcNow; startedUtc = $null
        postgresEndpoint = $null; brokerEndpoint = $null; services = @()
        status = 'preparing'; sustainableScreen = $null; completedUtc = $null; exitCode = $null; error = $null
    }
    $record | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $ledger -ErrorAction Stop
    try {
        $endpoints = Get-DirectBenchmarkServices $armArgs $experimentPostgres
        foreach ($key in $endpoints.Keys) { $record[$key] = $endpoints[$key] }
        $inventory = @(Get-PinnedArmInventory $dll)
        $inventory | Export-Csv -LiteralPath $inventoryPath -NoTypeInformation -ErrorAction Stop
        if (-not $Historical) {
            try { Assert-BuildInventory $dll $inventory }
            catch { $record.status = 'invalid-artifact'; throw }
        }
        $record.binaryInventory = $inventoryPath
        $record.sha256 = (Get-FileHash -LiteralPath $dll -ErrorAction Stop).Hash
        $record.inventorySha256 = (Get-FileHash -LiteralPath $inventoryPath -ErrorAction Stop).Hash
        $record.startedUtc = [DateTimeOffset]::UtcNow
        $record.status = 'running'
        $record | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $ledger -ErrorAction Stop
        & dotnet $dll @armArgs --output $raw *> $log
        $record.exitCode = $LASTEXITCODE
        $record.status = 'failed'
        if ($record.exitCode -eq 0 -and (Test-Path -LiteralPath $raw)) {
            $evidence = Get-Content -Raw -LiteralPath $raw | ConvertFrom-Json
            $report = $evidence.report
            $admitted = $report.admittedMessages
            if ($admitted -le 0 -or $report.firstBusinessHandlerEntries -ne $admitted -or
                $report.businessCommitted -ne $admitted -or @($evidence.results).Count -ne $admitted -or
                ($evidence.results | Where-Object { $null -eq $_.acknowledgedAtMs } | Select-Object -First 1)) {
                throw 'Report does not reconcile admitted IDs, entries, durable commits and settlements.'
            }
            $record.status = 'reconciled'
            $record.sustainableScreen = $report.sustainableScreen
        }
    } catch {
        $record.status = switch ($record.status) {
            'invalid-artifact' { 'invalid-artifact' }
            'preparing' { 'failed-preflight' }
            default { 'failed' }
        }
        $record.error = $_.Exception.Message
    } finally {
        if ($record.status -in 'preparing','running') { $record.status = 'interrupted' }
        if ($record.startedUtc) {
            try {
                $finalInventory = @(Get-PinnedArmInventory $dll)
                if (Compare-Object $inventory $finalInventory -Property path,sha256) {
                    $record.status = 'invalid-artifact'
                    $finalInventory | Export-Csv -LiteralPath (Join-Path $attempt.FullName 'binary-inventory-after.csv') -NoTypeInformation
                }
            } catch {
                $record.status = 'invalid-artifact'
                $record.error = $_.Exception.Message
            }
        }
        $record.completedUtc = [DateTimeOffset]::UtcNow
        $record | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $ledger -ErrorAction Stop
    }
    if ($record.status -ne 'reconciled') { Write-Warning "Arm did not reconcile. See $ledger and $log." }
}

function Invoke-OnExperimentPostgres([string] $connectionString, [scriptblock] $action) {
    $name = 'OUTBOX_COMPARISON_CONNECTION'
    $previous = [Environment]::GetEnvironmentVariable($name)
    try {
        [Environment]::SetEnvironmentVariable($name, $connectionString)
        & $action
    } finally {
        if ($null -eq $previous) {
            Remove-Item -LiteralPath "Env:$name" -ErrorAction SilentlyContinue
        } else {
            [Environment]::SetEnvironmentVariable($name, $previous)
        }
    }
}
```

The direct wrapper checks the stock broker environment, checks the PostgreSQL port against the selected local container, and records container identities, image IDs, start times and ports. Keep credentials outside the result summary. The matrix requires all `OUTBOX_COMPARISON_*` endpoint overrides to be unset. Use the scoped helper only for the direct commands that need PostgreSQL on another port.

For all direct comparisons use only `attempt.json` with `status=reconciled`. An arm qualifies at a paced rate only when `sustainableScreen=true`. A false verdict is a valid pace failure and stays in the ledger. A failed, interrupted, artifact-mismatched or contaminated arm invalidates the pair. Rerun both sides in a new GUID-suffixed result root at the same rate and settings. Keep the original pair ID and label the new attempt as a replacement. For five-pair confirmations, continue until five valid pairs exist. Never combine one arm from an interrupted pair with one from its replacement. A matched-load latency ranking at one rate, for example codec, Kafka setting or Kafka client, needs `sustainableScreen=true` on both arms of each of the five valid confirmation pairs. A fully reconciled pace miss on either side keeps its pair valid as a pace result. Record the miss and the admitted-cohort latency of both arms, but do not report a confirmed same-load p99 ranking at that rate. Step down to the next shared passing rate where the section names one, otherwise leave the ranking open.

## Inbox correctness and EF savepoint comparison

Run the focused PostgreSQL-backed tests first when authorized. Set `$validationSource` to an isolated copy of the exact source variant and reserve a fresh `$validationOutput` under `$runRoot`. Use the same variables for the later DeleteInline and retention checks. Verify the terminal save uses zero automatic savepoints, restores the prior setting, and commits tracked changes. The failure test makes a tracked uniqueness violation after an enlisted raw business write, checks both the marker and business write rolled back, and redelivers the same message in a new transaction.

```powershell
$testProject = Join-Path $validationSource 'Princz.Outbox.Test/Princz.Outbox.Test.csproj'
dotnet test $testProject -c Release --artifacts-path $validationOutput `
  --filter 'FullyQualifiedName~Commit_SavesTrackedChangesWithoutSavepoint|FullyQualifiedName~Commit_WhenTrackedSaveFails_RollsBackTheMarkerAndBusinessWritesBeforeRedelivery|FullyQualifiedName~ProcessBatchAsync_HandlerFails_RollsBackEveryMarkerAndWrite_AndTheRedeliveryRuns|FullyQualifiedName~BatchConsumer_HandsNewMessagesOverOnceInDeliveryOrder'
```

The saved Shipping probe is workstation-local evidence. It used synthetic MassTransit consume contexts and the actual sample, migrations and EF inbox repository on disposable PostgreSQL. It created and removed its own database. Its three-delivery case checked one enlisted SQL statement, three distinct markers, two shipments, and the first delivery's payload for a repeated order. The synchronized reversed pairs checked four markers and two shipments per pair. The two-way replay preserved the event and consumer IDs. An intentional SQL error left neither marker nor shipment before the successful same-ID retry. For a fresh replay, copy the saved project, point its Shipping project reference at `$validationSource`, and archive that copy with the private build's source and binary inventory. The original probe references the live checkout. Set `SHIPPING_PROBE_CONNECTION` only in a dedicated shell if the disposable PostgreSQL address changes. [Saved probe source](/C:/Users/tamas/AppData/Local/OutboxExperiments/execution-20261204T210205Z-8b19d5f6/shipping-probe-source/Program.cs)

```powershell
Assert-LocalBenchmarkDocker
docker compose --project-name outbox-benchmarks -f benchmarks/compose.yml up -d --no-recreate --wait pg
if ($LASTEXITCODE) { throw 'Benchmark PostgreSQL did not start.' }
$pgReady = $false
for ($attempt = 0; $attempt -lt 30 -and -not $pgReady; $attempt++) {
    docker exec outbox-comparisons-pg pg_isready -q -h 127.0.0.1 -U postgres -t 1
    $pgReady = $LASTEXITCODE -eq 0
    if (-not $pgReady) { Start-Sleep -Seconds 1 }
}
if (-not $pgReady) { throw 'Benchmark PostgreSQL on loopback port 55432 is unavailable.' }
# $shippingProbe is the copied project with its reference wired to $validationSource.
& dotnet run --project $shippingProbe -c Release --artifacts-path (Join-Path $validationOutput 'shipping-probe')
if ($LASTEXITCODE) { throw 'Shipping probe failed.' }
```

For RabbitMQ settlement, run the [sample services](../../samples/README.md) from the private variant on disposable sample databases, with the Orders API and Worker. Enable `Samples__OrderPlacedInboxBatch=3` and EF command logging at `Information` for Shipping. Keep its process log. Use the same three-order request as [the sample smoke](../../samples/smoke.sh#L138). A partial batch can flush after 10 ms. Confirm the shipment rows and inbox markers cover all three IDs. Count the observed set-based statements. Multiple groups demonstrate partial flushing and a three-delivery group demonstrates one business statement for all three.

```powershell
function Read-SampleSql([string] $database, [string] $sql) {
    $rows = docker exec outbox-sample-postgres psql -U postgres -d $database -v ON_ERROR_STOP=1 -Atc $sql
    if ($LASTEXITCODE) { throw "Sample SQL failed on $database." }
    return $rows
}
function Read-ShippingQueues {
    $rows = docker exec outbox-sample-rabbitmq rabbitmqctl -q list_queues --no-table-headers name messages_ready messages_unacknowledged
    if ($LASTEXITCODE) { throw 'Could not read the sample queues.' }
    return $rows | Where-Object { $_ -match '^sample\.shipping\.order-placed(?:_error|_skipped)?\s' }
}
$shippingRoot = Join-Path $runRoot ('shipping-replay-' + [guid]::NewGuid().ToString('N'))
$null = [IO.Directory]::CreateDirectory($shippingRoot)
Read-ShippingQueues | Set-Content "$shippingRoot/queues-before.txt"
$bulkBody = 1..3 | ForEach-Object { @{ customer = "bulk-$_"; total = $_ } }
$bulk = Invoke-RestMethod 'http://127.0.0.1:5080/orders/bulk' -Method Post -ContentType 'application/json' `
    -Body (ConvertTo-Json -InputObject @($bulkBody) -Compress) -TimeoutSec 10
$bulk | ConvertTo-Json | Set-Content "$shippingRoot/bulk.json"
if ($bulk.Count -ne 3) { throw 'Expected three orders in the bulk response.' }
$orderIds = @($bulk | ForEach-Object { ([guid] $_.id).ToString() })
$quotedOrders = ($orderIds | ForEach-Object { "'$_'" }) -join ','
$shipmentSql = "SELECT row_to_json(s) FROM shipments s WHERE order_id IN ($quotedOrders) ORDER BY order_id"
$markerSql = "SELECT i.message_id,i.consumer_id FROM outbox.inbox_messages i JOIN shipments s USING (message_id) WHERE s.order_id IN ($quotedOrders) ORDER BY i.message_id,i.consumer_id"
for ($i = 0; $i -lt 30; $i++) {
    $shipments = @(Read-SampleSql shipping $shipmentSql)
    $markers = @(Read-SampleSql shipping $markerSql)
    if ($shipments.Count -eq 3 -and $markers.Count -eq 3) { break }
    Start-Sleep -Seconds 1
}
if ($shipments.Count -ne 3 -or $markers.Count -ne 3) { throw 'Missing bulk shipments or inbox markers.' }
$shipments | Set-Content "$shippingRoot/shipments-before.txt"
$markers | Set-Content "$shippingRoot/markers-before.txt"
$message = [guid](Read-SampleSql shipping "SELECT message_id FROM shipments WHERE order_id = '$($orderIds[0])'")
$processedSql = "SELECT processed_on_utc IS NOT NULL FROM outbox.outbox_messages WHERE id = '$message'"
if ((Read-SampleSql orders $processedSql) -ne 't') { throw 'Wait for the selected original publish to be saved.' }
```

Before pasting the reset block, save the latest Shipping `outbox metrics` snapshot (including capture UTC and process ID) to `$shippingRoot/metrics-before.txt`. The sample emits a counter key after the first measurement. Record zero if `inbox.duplicates_detected` has never appeared in that fresh process, and keep the latest snapshot as evidence.

```powershell
if (-not (Test-Path -LiteralPath "$shippingRoot/metrics-before.txt" -PathType Leaf)) {
    throw 'Save the pre-replay duplicate counter before resetting the outbox row.'
}
$null = Read-SampleSql orders "UPDATE outbox.outbox_messages SET processed_on_utc = NULL WHERE id = '$message' AND processed_on_utc IS NOT NULL"
for ($i = 0; $i -lt 30; $i++) {
    if ((Read-SampleSql orders $processedSql) -eq 't') { break }
    Start-Sleep -Seconds 1
}
if ((Read-SampleSql orders $processedSql) -ne 't') { throw 'Worker did not save the replay outcome.' }
```

After the replayed inbox delivery settles, save `Read-SampleSql shipping $shipmentSql`, `Read-SampleSql shipping $markerSql`, and `Read-ShippingQueues` as `*-after.txt` in the same directory. Check that the corresponding shipment and marker snapshots are identical, the primary queue has zero ready and unacknowledged messages, and the error and skipped queues received no new deliveries. Capture the duplicate counter again when the replay metric appears in Shipping's `outbox metrics` snapshots, normally within ten seconds. Require a delta of exactly one from the same process, and check its log for correlated faults. The synthetic and live probes establish different boundaries.

For historical savepoint timing, the two retained binary directories each have 121 files and differ only in the EF provider DLL and PDB. The application hash is `F2BB8AD73978C434EC71FA857D8000C449988D2B8FB0D90BD11888B23C4B4F42` in both. The baseline and candidate EF provider DLL hashes are `C3723B3165EAFA62E0159F6ED3CEBC5480174628055F7B44953C8FF2FF4C694E` and `5F4FF42704127E4BCAE8905DAC6043F1FBB48E24A4F6E42F8D7C4F4A24F53DA7`. The candidate IL changes the terminal inbox savepoint policy. Its source checksum differs from the current checkout, so report it as the historical candidate. Verify these hashes before using either snapshot.

```powershell
$old = './benchmarks/Outbox.EndToEnd/bin/base-c1ce58e/Outbox.EndToEnd.dll'
$candidate = './benchmarks/Outbox.EndToEnd/bin/ef-savepoint-candidate-c1ce58e/Outbox.EndToEnd.dll'
$legacyHashes = @{
    $old = 'C3723B3165EAFA62E0159F6ED3CEBC5480174628055F7B44953C8FF2FF4C694E'
    $candidate = '5F4FF42704127E4BCAE8905DAC6043F1FBB48E24A4F6E42F8D7C4F4A24F53DA7'
}
$legacyInventory = @{}
foreach ($dll in $old,$candidate) {
    $files = @(Get-PinnedArmInventory $dll)
    $app = $files | Where-Object path -eq 'Outbox.EndToEnd.dll'
    $provider = $files | Where-Object path -eq 'Princz.Outbox.Persistence.EFCore.dll'
    if ($files.Count -ne 121 -or $app.sha256 -ne 'F2BB8AD73978C434EC71FA857D8000C449988D2B8FB0D90BD11888B23C4B4F42' `
        -or $provider.sha256 -ne $legacyHashes[$dll]) { throw "Unexpected historical EF snapshot: $dll" }
    $legacyInventory[$dll] = @($files | Where-Object path -notin 'Princz.Outbox.Persistence.EFCore.dll','Princz.Outbox.Persistence.EFCore.pdb')
}
if (Compare-Object $legacyInventory[$old] $legacyInventory[$candidate] -Property path,sha256) {
    throw 'The historical binaries differ outside the EF provider.'
}
$lines = @(Get-Content './docs/performance/data/e2e-matrix-2026-12-04/ef-arms.txt')
foreach ($round in 1..5) {
    $order = @(0..5)
    if ($round % 2 -eq 0) { [Array]::Reverse($order) }
    foreach ($index in $order) {
        $columns = $lines[$index] -split '\|'
        $label = $columns[0].Trim()
        $dll = if ($label -like 'ef new*') { $candidate } else { $old }
        $armArgs = $columns[1].Trim() -split '\s+'
        Invoke-PinnedArm $dll $armArgs (Join-Path $results "06-ef-legacy/r$round-$($label -replace ' ', '-')") -Historical
    }
}
```

This compares tracked EF at caps 1 and 16 and retains direct Npgsql as a reference. It uses the historical 100-event producer fixture. For the current-source comparison, start both isolated copies from `96b6d60`, which contains the terminal save change and the current matrix runner. Set `$efControlSource` and `$efCandidateSource` to their absolute source root paths. In the control copy, replace the savepoint comments and the block from `var database = context.Database;` through its `finally` with `await context.SaveChangesAsync(ct);` in `EFCoreInboxRepository.ProcessingSession.CommitAsync`. Preserve the transaction commit and disposal. Check `git diff --name-only HEAD` reports only `Princz.Outbox.Persistence.EFCore/Inbox/Repository/EFCore/EFCoreInboxRepository.cs` in the control and no differences in the candidate. Inspect the saved control patch to confirm that it changes only this method. Use the build procedure above with the respective source roots and separate absolute `$variantRoot` values, then set `$efControlSnapshot` and `$efCandidateSnapshot` to the two resulting absolute snapshot directories.

```powershell
$efMatrix = Join-Path $efCandidateSource 'benchmarks/Outbox.EndToEnd/run-matrix.ps1'
$efDirectories = @{ control = $efControlSnapshot; candidate = $efCandidateSnapshot }
$efRoot = Join-Path $results ('ef-current-' + [guid]::NewGuid().ToString('N'))
$efOptions = $base.Clone()
$efOptions.Remove('BinaryDirectory')
$efOptions.Inbox = 'ef'
foreach ($cap in 1,16) {
    foreach ($round in 1..5) {
        $order = if ($round % 2 -eq 1) { 'control','candidate' } else { 'candidate','control' }
        foreach ($variant in $order) {
            Invoke-MatrixLogged "ef cap$cap r$round $variant" {
                & $efMatrix @efOptions -BinaryDirectory $efDirectories[$variant] -InboxWorkers 8 -InboxCap $cap `
                    -DispatcherBatches 1 -ProducerBatch 5 -OfferedRate 750 -WindowSeconds 60 -Rounds 1 `
                    -OutputRoot (Join-Path $efRoot "cap$cap/r$round/$variant") -PlanOnly
            }
        }
    }
}
# After execution only. Two builds share $efRoot, so check each variant's directories against its own build.
if ($executing) {
    $efProblems = @(foreach ($variant in 'control','candidate') {
        $variantDirs = @(Get-ChildItem -LiteralPath $efRoot -Recurse -Directory -Filter $variant | ForEach-Object FullName)
        try { Assert-SeriesInventory $variantDirs (Join-Path $efDirectories[$variant] 'Outbox.EndToEnd.dll') }
        catch { "${variant}: $($_.Exception.Message)" }
    })
    if ($efProblems.Count) { throw ($efProblems -join [Environment]::NewLine) }
}
```

Use the directory's cap and outer round as the pair keys. The matrix labels each single-binary invocation as its own round 1. When authorized, remove `-PlanOnly` for both mates and retain the results of each invocation. Read entry and durable-commit rates, producer commit to entry p99, and entry to durable business commit p99. Any direct Npgsql or EF raw references are separate descriptive runs.

## RabbitMQ at realistic producer operation sizes

The fixed controls are 8 KiB generated JSON, AMQP 0.9.1 classic queue, prefetch 256, four producers, outbox claim cap 100, synchronous shared PostgreSQL, in-process wakeup, and publish parallelism 16. The two screens take at least 11 minutes 40 seconds of offered load, plus setup and drain.

```powershell
# 8 arms, one operation can emit 1, 3, 5, or 10 events at both rates
Invoke-MatrixLogged '01-operation-shape' {
    & $matrix @base -InboxWorkers 8 -InboxCap 4 -DispatcherBatches 1 `
        -ProducerBatch 1,3,5,10 -OfferedRate 1500,3000 -WindowSeconds 20 -Rounds 1 `
        -OutputRoot (Join-Path $results '01-operation-shape') -PlanOnly
}

# 27 arms, varied worker count, inbox cap and dispatch concurrency
Invoke-MatrixLogged '02-consumer-dispatch' {
    & $matrix @base -InboxWorkers 4,8,16 -InboxCap 1,4,16 -DispatcherBatches 1,2,4 `
        -ProducerBatch 5 -OfferedRate 3000 -WindowSeconds 20 -Rounds 1 `
        -OutputRoot (Join-Path $results '02-consumer-dispatch') -PlanOnly
}

if ($executing) { Assert-SeriesInventory @('01-operation-shape','02-consumer-dispatch' | ForEach-Object { Join-Path $results $_ }) }
```

At 3,000/s, shortlist two fully reconciled arms that meet the screen: the lowest larger-of-two-half p99 and the highest in-window entry rate. If the same arm leads both, include the next eligible arm by worst-half p99. Break ties with lower worst-half p99, then fewer workers, dispatcher batches, and a lower inbox cap in that order. If fewer than two pass at 3,000/s, rerun the `02-consumer-dispatch` grid with `-OfferedRate 1500` and a fresh output root. Keep the 3,000/s passer if there is one and fill the second spot with the lowest worst-half p99 among the other 1,500/s passers. If no 3,000/s arm passes, apply the original two-metric rule at 1,500/s. If only one finalist is available, report it as such. If none pass, report that neither tested rate met the budget and diagnose the failure. Check each finalist at 1,500, 3,000, 4,500, and 6,000 events/s in 20-second windows. A single exploratory round only advances candidates.

For confirmation, make one rate list per finalist from its passes in the four-rate sweep, highest first. Run five 60-second rounds at its highest rate. If any valid arm misses the pace criteria, step down to the next listed rate and repeat. If the list runs out, report that no tested rate confirmed. For the latency comparison, run both finalists for five valid paired rounds at the lowest rate both have passed in the sweep, reusing already matched confirmation rounds. If that rate fails for either finalist, leave the matched latency result open. Call the matrix with one exact tuple per finalist (`-InboxWorkers`, `-InboxCap`, `-DispatcherBatches`), `-ProducerBatch 5`, and `-Rounds 1`. Alternate order per round for matched arms. Passing multiple values per axis forms a Cartesian product. Use fresh result roots. A failed, missing or contaminated arm invalidates its pair for a paired effect. Keep it in the ledger and get five valid pairs before concluding. A fully reconciled arm that misses pace is a valid failure of the rate. Apply the same descending confirmation rule if only one finalist or no shared rate survives. Repeat 1, 3, 5, and 10 events per operation against both finalists at a shared passing rate to check the interaction with transaction size.

For the producer bottleneck, start with one event at 1,500/s and three at 3,000/s. Use three randomized 20-second control/candidate pairs per workload. Read drops, in-window producer commits, producer transaction p99, scheduled offer to commit p99, and insert to handler p99 before interpreting entry latency.

```powershell
$producerPair = @{ InboxWorkers = 8; InboxCap = 4; DispatcherBatches = 1; Rounds = 3; WindowSeconds = 20; CompareOption = 'commit-with-insert' }
Invoke-MatrixLogged '03-producer-1-at-1500' {
    & $matrix @base @producerPair -ProducerBatch 1 -OfferedRate 1500 `
        -OutputRoot (Join-Path $results '03-producer-1-at-1500') -PlanOnly
}
Invoke-MatrixLogged '04-producer-3-at-3000' {
    & $matrix @base @producerPair -ProducerBatch 3 -OfferedRate 3000 `
        -OutputRoot (Join-Path $results '04-producer-3-at-3000') -PlanOnly
}

if ($executing) { Assert-SeriesInventory @('03-producer-1-at-1500','04-producer-3-at-3000' | ForEach-Object { Join-Path $results $_ }) }
```

For recovery, add `-IncludeBurst -Messages 60000 -OfferedRate <common-rate>` in a fresh output directory with each finalist's exact tuple and producer shape. The runner schedules a burst and a paced companion. Report burst drain separately. Compute the after-producer rate as entries strictly after the last producer-observed commit divided by the time from that commit to the last entry in the raw report. When no entries qualify, report no observed post-producer drain and leave that rate unavailable. Include actual group size and durability reconciliation.

## Storage, wakeup, and tuning screens

Use the confirmed local baseline of eight workers, cap four, four dispatcher batches, five events per operation, and 1,500 offered events/s. For storage main effects compare each candidate with SingleTable, Array, MarkProcessed, changing one dimension at a time. Use the other storage cells to check whether a supported effect persists within a different matched layout, writer, or completion level. For tuning toggles, use each lane's matching control. Advance a contrast to five 60-second rounds when both arms reconcile and the candidate meets the pace screen with lower worst-half p99. If the candidate passes while the control misses pace at the same rate, advance it as a capacity candidate. Break ties by lower backlog growth then higher in-window entry rate. If both miss, record the miss. Use 1,500/s for the shared latency comparison and 3,000/s as the next challenged rate, recording its pace verdict independently. Neither rate establishes capacity for an untested combination.

For `-CompareOption` pairs, match `tuning-pairs.csv` columns `option`, `offeredRate`, and `round` to `summary.csv` columns `lane`, `offeredRate`, and `round`. Join once on `control = arm` and once on `candidate = arm` to read both half-window p99 values and backlog slopes. For storage, match rate, round, workload and every setting except the target. For direct wakeups, the stem identifies rate, round and mode, and the `attempt.json` arguments provide the exact settings. Join the sibling `result.json` for each mode and compare with the same-round `in-process` at 25/s or 1,500/s. The first-pass previews schedule 42 arms.

```powershell
$options = $base.Clone()
$options.Remove('OutboxLayout')
$options.Remove('OutboxWriter')
$options.Remove('OutboxCompletion')
$options.InboxWorkers = 8
$options.InboxCap = 4
$options.DispatcherBatches = 4
$options.ProducerBatch = 5
$options.WindowSeconds = 20
$options.Rounds = 1

# 18 storage arms. Keep extras off so writer, layout, and completion effects remain traceable.
Invoke-MatrixLogged '03-storage' {
    & $matrix @options -OfferedRate 1500 -OutboxLayout single,split -OutboxWriter array,batch,copy `
        -OutboxCompletion mark-processed,delete-message,delete-inline `
        -OutputRoot (Join-Path $results '03-storage') -PlanOnly
}

# Eight paired toggles, two arms each. Defaults are SingleTable, Array, MarkProcessed.
Invoke-MatrixLogged '04-tuning' {
    & $matrix @options -OfferedRate 1500 `
        -CompareOption dispatch-source,no-reset-on-close,async-dispatch-commit,commit-with-insert,claim-with-save,batch-publish,publisher-connection,publish-parallelism `
        -OutputRoot (Join-Path $results '04-tuning') -PlanOnly
}

# Preview only. The stock matrix endpoint cannot run the logical-WAL arm.
Invoke-MatrixLogged '05-wakeup' {
    & $matrix @options -OfferedRate 25,1500 -PollMs 1000 -CompareOption wake-mode `
        -OutputRoot (Join-Path $results '05-wakeup') -PlanOnly
}

# 05-wakeup stays a preview and has no executed invocation to check.
if ($executing) { Assert-SeriesInventory @('03-storage','04-tuning' | ForEach-Object { Join-Path $results $_ }) }
```

After selecting a contrast, confirm at 1,500/s for five 60-second paired rounds. Use a separate one-round 20-second challenge at 3,000/s. If an arm passes the challenge, use five fresh 60-second repetitions to assess its capacity at that rate. Use paired repetitions when both arms pass. Set `$contrastKind` to `storage` or `tuning` and configure only the selected contrast from the screen. The storage example compares Split with SingleTable. Remove `-PlanOnly` for an approved execution. A tuning round is the runner's pair. A storage round is the pair of sibling `control` and `candidate` directories, each containing exactly one matrix arm. Replace both mates if either is missing or contaminated.

```powershell
$contrastKind = 'storage'
$selectedStorage = @{
    control = @{ OutboxLayout = 'single'; OutboxWriter = 'array'; OutboxCompletion = 'mark-processed' }
    candidate = @{ OutboxLayout = 'split'; OutboxWriter = 'array'; OutboxCompletion = 'mark-processed' }
}
if ($contrastKind -notin 'storage','tuning' -or ($contrastKind -eq 'tuning' -and -not $selectedTuningOption)) {
    throw 'Select exactly one contrast kind and supply its settings.'
}
$followUpRoot = Join-Path $results ('storage-tuning-' + [guid]::NewGuid().ToString('N'))
$followUp = $options.Clone()
$followUp.Remove('WindowSeconds')
$followUp.Remove('Rounds')
foreach ($phase in @(@{rate=1500; seconds=60; rounds=5}, @{rate=3000; seconds=20; rounds=1})) {
    if ($contrastKind -eq 'tuning') {
        Invoke-MatrixLogged "tuning $selectedTuningOption $($phase.rate)" {
            & $matrix @followUp -CompareOption $selectedTuningOption -OfferedRate $phase.rate `
                -WindowSeconds $phase.seconds -Rounds $phase.rounds `
                -OutputRoot (Join-Path $followUpRoot "tuning/$selectedTuningOption/$($phase.rate)-$($phase.seconds)s") -PlanOnly
        }
        continue
    }
    foreach ($round in 1..$phase.rounds) {
        $mates = if ($round % 2 -eq 1) { 'control','candidate' } else { 'candidate','control' }
        foreach ($mate in $mates) {
            $cell = $selectedStorage[$mate]
            Invoke-MatrixLogged "storage $($phase.rate) r$round $mate" {
                & $matrix @followUp @cell -OfferedRate $phase.rate -WindowSeconds $phase.seconds -Rounds 1 `
                    -OutputRoot (Join-Path $followUpRoot "storage/$($phase.rate)-$($phase.seconds)s/r$round/$mate") -PlanOnly
            }
        }
    }
}
if ($executing) { Assert-SeriesInventory $followUpRoot }
```

- `No Reset On Close` and async outcome commits each have a dedicated-pool control. Keep producer and inbox commits synchronous. Record async dispatch as a separate outcome-durability policy because a crash may lose recent outcome commits and cause republish. Compare producer transaction start to entry for `CommitWithInsert`. It works with Array and Batch. Keep publish parallelism at 16 for the first `BatchPublish` comparison, then check the interaction with 64 in its own matched four-arm block.
- Add a 1 KiB `DeleteInline` performance cell beside 8 KiB. Keep MarkProcessed and DeleteMessage in the same comparison. Use the same single-arm settings with `--bytes 1024`, `--producer-business-mode per-operation`, `--producer-batch 5`, `--messages 30000`, and `--offered-rate 1500`, crossing only layout and completion. The current reconciliation accepts a removed `DeleteInline` row without its former size.
- For an untimed check of both branches on both layouts, run `dotnet test $testProject -c Release --artifacts-path $validationOutput --filter 'FullyQualifiedName~DeleteInline_DeletesTheRowsStoredInline_AndMarksTheRowStoredOutOfLine|FullyQualifiedName~SaveAndReadNext_WithDeleteInline_DeletesAndMarks_AndTheClaimedBatchRoutesItsOwnRows'`. These probes seed small and large incompressible payloads, exercise the projected inline decision, and check the exact retained/deleted IDs and processed status. For a new fixture with different compressibility, extend the same diagnostics fixture to export `id, octet_length(content), pg_column_size(content)` from `outbox.outbox_messages` (SingleTable) or `outbox.outbox_message_records` (Split) before dispatch. After completion, capture the same IDs from the payload table and `processed_on_utc` from the SingleTable row or Split state table. For confirmed rows at most 2,000 stored bytes, require missing payload and state. For larger rows, require a remaining payload and processed state. Require at least one confirmed fixture on each side before drawing a conclusion. This is a separate prerequisite for fixture-specific storage claims. The timed harness automatically removes the database and has no hold-for-capture option.
- Same-size and same-event codec comparisons answer different questions. The E2E direct `--codec json|messagepack --bytes 8192` path fits each codec to the same wire length by adjusting text. For the same event, pass `--payload-file $fixture` instead of `--bytes` on both arms. Use one representative scrubbed business text fixture, such as a staged order body with typical values and size. Both arms use that text inside the same benchmark event envelope. The reports carry the same `payloadFixtureSha256` and each codec's actual `encodedBodyBytes`. For a PostgreSQL storage claim, use the separate capture above with the exact serialized payloads. The existing codec comparison also runs the same logical payload through several codecs with synthetic repeated and random text. Its broker mode measures publication and decoding without PostgreSQL.

Run the six 1 KiB timing cells directly. An additional fixture-specific `DeleteInline` size-and-outcome capture remains preparation for a stored-size claim.

```powershell
$smallDll = Join-Path $snapshot 'Outbox.EndToEnd.dll'
$smallBody = @('--broker','rabbitmq','--codec','json','--bytes','1024','--inbox','npgsql',
    '--outbox-writer','array','--producer-business-mode','per-operation','--producer-batch','5',
    '--producers','4','--consumers','8','--prefetch','256','--inbox-batch','4',
    '--concurrent-batches','4','--batch-size','100','--publish-parallelism','16',
    '--warmup','500','--offered-rate','1500','--messages','30000','--p99-budget-ms','100')
$smallRoot = Join-Path $results ('storage-1k-' + [guid]::NewGuid().ToString('N'))
foreach ($layout in 'single','split') {
    foreach ($completion in 'mark-processed','delete-message','delete-inline') {
        $arm = $smallBody + @('--outbox-layout',$layout,'--outbox-completion',$completion)
        Invoke-PinnedArm $smallDll $arm (Join-Path $smallRoot "$layout-$completion")
    }
}
```

For `BatchPublish` × publish parallelism, use a separate direct block with the same `$smallBody` arguments, replacing encoded bytes `1024` with `8192` and dropping its `--publish-parallelism` pair before adding the crossed settings. The matrix's comparison lanes cannot produce this interaction in one invocation.

```powershell
$batchBody = @($smallBody)
$batchBody[[Array]::IndexOf($batchBody, '--bytes') + 1] = '8192'
$parallelIndex = [Array]::IndexOf($batchBody, '--publish-parallelism')
$batchBody = @(for ($i = 0; $i -lt $batchBody.Count; $i++) {
    if ($i -ne $parallelIndex -and $i -ne $parallelIndex + 1) { $batchBody[$i] }
})
$batchRoot = Join-Path $results ('batch-publish-interaction-' + [guid]::NewGuid().ToString('N'))
foreach ($parallelism in 16,64) {
    foreach ($batchPublish in 0,1) {
        $arm = $batchBody + @('--outbox-layout','single','--outbox-completion','mark-processed',
            '--publish-parallelism',$parallelism,'--batch-publish',$batchPublish)
        Invoke-PinnedArm $smallDll $arm (Join-Path $batchRoot "p$parallelism-batch$batchPublish")
    }
}
```

### Execute the wakeup comparison on one logical PostgreSQL instance

Create a separate disposable container on free loopback port `55435`, using the stock PostgreSQL image tag and a fixed 30-minute checkpoint timeout. The logical fixture uses its own settings. Compare wake modes only with the in-process arm on that same endpoint, since the stock Compose container also loads `postgresql.conf` and applies resource limits. Keep the existing RabbitMQ benchmark endpoint. The direct role needs permission to create the arm database and to replicate. The disposable container's `postgres` role has both. On retry, use a fresh `$wakeRoot` with the same verified owned container, or stop that exact container before launching a fresh one. Its `--rm` option removes it upon stopping.

```powershell
Assert-LocalBenchmarkDocker
$logicalName = 'outbox-e2e-wake-' + [guid]::NewGuid().ToString('N').Substring(0,8)
docker run -d --rm --name $logicalName -p 127.0.0.1:55435:5432 `
    -e POSTGRES_PASSWORD=wake_bench -e POSTGRES_DB=postgres postgres:17.11-alpine `
    -c wal_level=logical -c max_wal_senders=4 -c max_replication_slots=4 -c checkpoint_timeout=30min
if ($LASTEXITCODE) { throw 'Logical PostgreSQL did not start.' }
$wakeRoot = Join-Path $results ('05-wakeup-direct-' + [guid]::NewGuid().ToString('N'))
$null = [IO.Directory]::CreateDirectory($wakeRoot)
$ready = $false
for ($attempt = 0; $attempt -lt 30 -and -not $ready; $attempt++) {
    docker exec $logicalName pg_isready -q -h 127.0.0.1 -U postgres
    $ready = $LASTEXITCODE -eq 0
    if (-not $ready) { Start-Sleep -Seconds 1 }
}
if (-not $ready) { throw 'Logical PostgreSQL did not become ready.' }
docker inspect --format '{{.Image}} {{json .Config.Cmd}} {{json .NetworkSettings.Ports}}' $logicalName > "$wakeRoot/container.txt"
docker exec $logicalName psql -X -U postgres -d postgres -c `
    'SHOW server_version; SHOW wal_level; SHOW max_wal_senders; SHOW max_replication_slots; SHOW fsync; SHOW synchronous_commit;' > "$wakeRoot/settings.txt"
$logicalName
$wakeRoot
```

In a second terminal, set `$logicalName` and `$wakeRoot` to the printed values, then start the sampler. Wait until it has written its first timestamp before starting the arms.

```powershell
@'
SELECT sample.sample_utc, s.database, s.slot_name, s.temporary, s.active
FROM (SELECT clock_timestamp() AS sample_utc) sample
LEFT JOIN pg_replication_slots s ON true
\watch interval=1
'@ | docker exec -i $logicalName psql -X -U postgres -d postgres | Tee-Object -FilePath "$wakeRoot/slots.txt"
```

Run the arms in the original terminal while the sampler is active.

```powershell
$logicalConnection = 'Host=127.0.0.1;Port=55435;Database=postgres;Username=postgres;Password=wake_bench'
$wakeDll = Join-Path $snapshot 'Outbox.EndToEnd.dll'
$wakeFixed = @('--broker','rabbitmq','--codec','json','--bytes','8192','--inbox','npgsql',
    '--outbox-layout','single','--outbox-writer','array','--outbox-completion','mark-processed',
    '--producer-business-mode','per-operation','--producer-batch','5','--producers','4',
    '--consumers','8','--prefetch','256','--inbox-batch','4','--concurrent-batches','4',
    '--batch-size','100','--publish-parallelism','16','--warmup','500','--poll-ms','1000','--p99-budget-ms','100')
Invoke-OnExperimentPostgres $logicalConnection {
    foreach ($rate in 25,1500) {
        foreach ($mode in 'in-process','poll','listen-notify','wal') {
            $arm = $wakeFixed + @('--wake-mode',$mode,'--offered-rate',$rate,'--messages',($rate * 20))
            Invoke-PinnedArm $wakeDll $arm (Join-Path $wakeRoot "$rate-$mode") $logicalName
        }
        $trace = $wakeFixed + @('--wake-mode','wal','--offered-rate',$rate,'--messages',($rate * 20),'--dispatch-trace-every','10')
        Invoke-PinnedArm $wakeDll $trace (Join-Path $wakeRoot "$rate-wal-traced") $logicalName
    }
}
```

Stop only the sampler after the final traced companion, and stop the owned `$logicalName` when the disposable endpoint is no longer needed. Match `pg_replication_slots.database` to each arm's `report.resourceName`. Require an active temporary slot for that database in the clean WAL attempt and no watcher reconnect or replication-failure warnings in `output.log`. The clean attempt ledger includes setup and drain. For the companion, use `dispatchTrace.measurementStartedUtc` and `report.measurementWindowSeconds` to require a slot observation inside its actual measurement window. Report that as companion evidence. A query after exit cannot see the temporary slot. The periodic fallback remains enabled in every wake mode and a sampled wake has no origin field. The arm measures WAL mode with its fallback. Disconnect/restart and wake-source attribution need separate instrumented diagnostics.

When matching the Windows and PostgreSQL clocks, bracket a PostgreSQL `clock_timestamp()` read with Windows UTC immediately before and after the sampler. Use those clock bounds to qualify overlap with the traced window.

For the same-event component codec screen, build the executable and use the Python driver from the same clean, isolated checkout of `f6ce56e381da611d97e442d483a24050f7be5db9`. That published revision implements `--json-bytes` in both pieces. Set `$codecSource` to that checkout. Preserve its build and output inventory. Run the two modes serially after approval and label them as first-pass component experiments. The current-branch E2E comparison follows in its own block.

```powershell
$codecRevision = 'f6ce56e381da611d97e442d483a24050f7be5db9'
if ((git -C $codecSource rev-parse HEAD) -ne $codecRevision -or (git -C $codecSource status --porcelain)) {
    throw 'Set codecSource to a clean isolated checkout of the published codec revision.'
}
$codecProject = Join-Path $codecSource 'benchmarks/Outbox.CodecComparison/Outbox.CodecComparison.csproj'
$codecDriver = Join-Path $codecSource 'benchmarks/Outbox.CodecComparison/run-comparison.py'
$codecBuild = Join-Path $runRoot ('codec-build-' + [guid]::NewGuid().ToString('N'))
dotnet build $codecProject -c Release --artifacts-path $codecBuild
if ($LASTEXITCODE) { throw 'Codec build failed.' }
$codecApp = @(Get-ChildItem (Join-Path $codecBuild 'bin/Outbox.CodecComparison') -File -Recurse -Filter Outbox.CodecComparison.dll)
if ($codecApp.Count -ne 1) { throw 'Expected one runnable codec comparison DLL.' }
$codecDll = $codecApp[0].FullName
Get-PinnedArmInventory $codecDll | Export-Csv -NoTypeInformation -LiteralPath (Join-Path $codecBuild 'inventory.csv')

function Assert-CompleteCodecComparison([string] $outputPath) {
    $manifestPath = Join-Path $outputPath 'manifest.json'
    $result = Get-Content -Raw -LiteralPath $manifestPath | ConvertFrom-Json
    if (-not $result.completed -or @($result.records).Count -ne 60 -or
        @($result.summary).Count -ne 12 -or ($result.summary | Where-Object samples -ne 5)) {
        throw "Codec screen is incomplete. See $manifestPath."
    }
}
$codecMicro = Join-Path $runRoot ('codec-micro-' + [guid]::NewGuid().ToString('N'))
$codecBroker = Join-Path $runRoot ('codec-broker-' + [guid]::NewGuid().ToString('N'))
python $codecDriver --binary $codecDll --mode micro `
    --samples 5 --json-bytes 1024,8192 --entropy both --minimum-ms 1000 `
    --codecs json-generated,messagepack,messagepack-lz4 --output $codecMicro
if ($LASTEXITCODE) { throw "Codec micro screen failed. See $codecMicro." }
Assert-CompleteCodecComparison $codecMicro
Assert-LocalBenchmarkDocker
if (Test-Path Env:OUTBOX_COMPARISON_AMQP) { throw 'Unset the RabbitMQ endpoint override for the codec broker arm.' }
docker compose --project-name outbox-benchmarks -f benchmarks/compose.yml up -d --no-recreate --wait rabbit
if ($LASTEXITCODE) { throw 'Benchmark RabbitMQ did not start.' }
$codecPorts = docker inspect --format '{{json .NetworkSettings.Ports}}' outbox-comparisons-rabbit
if ($LASTEXITCODE -or -not (($codecPorts | ConvertFrom-Json).'5672/tcp' |
    Where-Object { $_.HostIp -eq '127.0.0.1' -and $_.HostPort -eq '55672' })) {
    throw 'Codec RabbitMQ is not bound to the stock loopback port.'
}
docker exec outbox-comparisons-rabbit rabbitmq-diagnostics -q ping
if ($LASTEXITCODE) { throw 'Benchmark RabbitMQ is not ready.' }
python $codecDriver --binary $codecDll --mode broker `
    --samples 5 --json-bytes 1024,8192 --entropy both --concurrency 16 --iterations 20000 `
    --codecs json-generated,messagepack,messagepack-lz4 --output $codecBroker
if ($LASTEXITCODE) { throw "Codec broker screen failed. See $codecBroker." }
Assert-CompleteCodecComparison $codecBroker
Assert-SavedInventory $codecDll (Join-Path $codecBuild 'inventory.csv')
```

For the same-event E2E pair, set `$fixtureSource` to one scrubbed text file of at most 16,384 file bytes. Archive it once under the run root and use that copy for screening, fallback, and confirmation. First screen at 1,500/s for 20 seconds. Before confirming, populate `$codecRate` with a rate that passed for both codecs and set `$codecRounds = 5` and `$codecSeconds = 60`. If either codec misses the first test, repeat the screen for both at 750/s. Report no shared-rate winner if neither tested rate passes for both. The same holds when a confirmation pair at `$codecRate` has a pace miss on either side: repeat the confirmation at 750/s if it was not the tested rate, otherwise leave the winner open. Each codec must also encode the envelope to 512–16,384 bytes. Change only `--codec` between arms. The script's hash checks unchanged file bytes between starts. Compare `payloadFixtureSha256` between result reports separately because the harness hashes the decoded fixture text serialized back as UTF-8 bytes.

```powershell
# Edit these three assignments for the fallback screen or confirmation.
$codecRate = 1500
$codecSeconds = 20
$codecRounds = 1
$null = [IO.Directory]::CreateDirectory($runRoot)
$fixture = Join-Path $runRoot 'same-event-fixture.txt'
$fixtureHashPath = "$fixture.sha256"
if (-not (Test-Path -LiteralPath $fixture) -and -not (Test-Path -LiteralPath $fixtureHashPath)) {
    Copy-Item -LiteralPath $fixtureSource -Destination $fixture -ErrorAction Stop
    (Get-FileHash -LiteralPath $fixture -ErrorAction Stop).Hash | Set-Content -LiteralPath $fixtureHashPath -ErrorAction Stop
}
$fixtureHash = (Get-Content -Raw -LiteralPath $fixtureHashPath -ErrorAction Stop).Trim()
if ((Get-FileHash -LiteralPath $fixture -ErrorAction Stop).Hash -cne $fixtureHash) { throw 'Archived fixture changed.' }
$codecRoot = Join-Path $results ('same-event-' + [guid]::NewGuid().ToString('N'))
$codecArm = @('--broker','rabbitmq','--payload-file',$fixture,'--inbox','npgsql',
    '--producer-business-mode','per-operation','--producer-batch','5','--producers','4',
    '--consumers','8','--prefetch','256','--inbox-batch','4','--concurrent-batches','4',
    '--batch-size','100','--publish-parallelism','16','--offered-rate',$codecRate,'--messages',($codecRate * $codecSeconds),
    '--warmup','500','--p99-budget-ms','100')
foreach ($round in 1..$codecRounds) {
    $codecOrder = if ($round % 2 -eq 1) { 'json','messagepack' } else { 'messagepack','json' }
    foreach ($codec in $codecOrder) {
        if ((Get-FileHash -LiteralPath $fixture).Hash -cne $fixtureHash) { throw 'Fixture changed between arms.' }
        Invoke-PinnedArm (Join-Path $snapshot 'Outbox.EndToEnd.dll') ($codecArm + @('--codec',$codec)) `
            (Join-Path $codecRoot "$codecRate-r$round-$codec")
    }
}
```

## Kafka and Dekaf

Both producers use `acks=all` and idempotence. Use the same one-partition, one-replica topic shape, JSON and inbox provider, stable consumer poll settings, and equal `--kafka-flush`. The stock one-node Kafka arm confirms the one replica's append. `--kafka-flush 1` is the topic's `flush.messages=1` setting. Treat it as a separate matched persistence comparison.

Start `pg` and `kafka` via benchmark Compose. The following is the 1,500/s and 3,000/s initial screen, with one operation per transaction and five events per operation. For each client and rate, compare each setting to its `control` from the same round. Rank passing variants by worst half-window p99, then fewer changed settings and lower parallelism. Compare clients at identical settings. A fully reconciled candidate that passes while its control misses is a preliminary pace improvement. If the clients have no common passing `(rate, variant)` point, screen both at 750/s and leave the matched latency ranking open if that also fails. The historical 20,000-event burst, if reproduced, stays in a separate result group.

```powershell
$dll = Join-Path $snapshot 'Outbox.EndToEnd.dll'
$kafka = @('--bytes','8192','--codec','json','--inbox','npgsql','--warmup','500',
    '--producer-business-mode','per-operation','--producers','4',
    '--batch-size','100','--concurrent-batches','4','--consumers','8','--inbox-batch','16',
    '--kafka-replicas','1','--kafka-commit-ms','100','--kafka-flush','0',
    '--drain-timeout-seconds','300','--run-timeout-seconds','480')
$variants = @(
    @{ name = 'control'; parallelism = 16; linger = 0; batch = 0 }
    @{ name = 'linger1'; parallelism = 16; linger = 1; batch = 0 }
    @{ name = 'linger5'; parallelism = 16; linger = 5; batch = 0 }
    @{ name = 'parallel64'; parallelism = 64; linger = 0; batch = 0 }
    @{ name = 'batch'; parallelism = 16; linger = 0; batch = 1 }
)
function Invoke-KafkaSettingArm([string] $broker, [hashtable] $variant, [int] $rate, [int] $seconds, [int] $eventsPerOperation, [string] $stem) {
    $arm = $kafka + @('--broker',$broker,'--producer-batch',$eventsPerOperation,'--kafka-partitions','1','--kafka-ordered','0',
        '--kafka-commit-every','0','--offered-rate',$rate,'--messages',($rate * $seconds),
        '--p99-budget-ms','100','--publish-parallelism',$variant.parallelism,
        '--kafka-linger-ms',$variant.linger,'--batch-publish',$variant.batch)
    Invoke-PinnedArm $dll $arm $stem
}
$kafkaScreenRates = 1500,3000 # Set to @(750) for the fallback screen.
$kafkaScreenRoot = Join-Path $results ('kafka-screen-' + [guid]::NewGuid().ToString('N'))
foreach ($rate in $kafkaScreenRates) {
    foreach ($variant in $variants) {
        foreach ($broker in 'kafka','kafka-dekaf') {
            Invoke-KafkaSettingArm $broker $variant $rate 20 5 (Join-Path $kafkaScreenRoot "$rate-$broker-$($variant.name)")
        }
    }
}
```

- Retain one variant per client for confirmation against its control. Use the highest rate where both passed. At that rate choose the lowest worst-half p99, then fewer changed settings, lower parallelism, and the order in `$variants`. If no pair qualifies, report any candidate-only pass as exploratory capacity evidence. For an eligible pair set `$clientBroker`, `$clientRate`, and `$candidateVariantName`, then run the confirmation block. A reconciled pace failure stays in the ledger. Repeat the two confirmed configurations at operation sizes 1, 3, 5, and 10 at the lowest shared passing rate with five 60-second rounds per size, passing that size as `eventsPerOperation` to `Invoke-KafkaSettingArm`. If fewer than two configurations pass together, report each independently until a common rate qualifies.
- Run a separate diagnostic arm with `--dispatch-trace-every 10` plus JSON output. The Kafka sidecar supplies sampled partitions, offsets, and publisher-call boundaries. Batch return is an upper bound on the time of each individual record confirmation. Delivery can precede the producer callback. Keep traced arms out of the clean throughput comparison.

```powershell
$selectedVariant = @($variants | Where-Object { $_.name -ne 'control' -and $_.name -eq $candidateVariantName })
if ($selectedVariant.Count -ne 1 -or $clientBroker -notin 'kafka','kafka-dekaf' -or $clientRate -le 0) {
    throw 'Set one qualified client, candidate, and rate.'
}
$clientRoot = Join-Path $results ('kafka-setting-pairs-' + [guid]::NewGuid().ToString('N'))
foreach ($round in 1..5) {
    $order = if ($round % 2 -eq 1) { $variants[0],$selectedVariant[0] } else { $selectedVariant[0],$variants[0] }
    foreach ($variant in $order) {
        $stem = Join-Path $clientRoot "$clientBroker/$clientRate/r$round-$($variant.name)"
        Invoke-KafkaSettingArm $clientBroker $variant $clientRate 60 5 $stem
    }
}
```

For a cross-client ranking, first select one identical variant and offered rate that passed for both clients. Use the highest shared passing rate. Prefer the control at that rate if it qualifies, otherwise choose the eligible variant with the lowest larger client half-window p99, breaking ties by the order of `$variants`. Set `$matchedKafkaRate` and `$matchedKafkaVariant` explicitly. Leave the cross-client ranking exploratory if there is no such pair, or if either client misses pace in any of the five confirmation pairs. The initial screen always runs Confluent first. Use the alternating comparison below for five valid 60-second pairs.

```powershell
$matchedKafkaRoot = Join-Path $results ('kafka-client-pairs-' + [guid]::NewGuid().ToString('N'))
$v = @($variants | Where-Object name -eq $matchedKafkaVariant)
if ($v.Count -ne 1 -or $matchedKafkaRate -le 0) { throw 'Set one shared passing Kafka variant and rate.' }
foreach ($round in 1..5) {
    $brokers = if ($round % 2 -eq 1) { 'kafka','kafka-dekaf' } else { 'kafka-dekaf','kafka' }
    foreach ($broker in $brokers) {
        Invoke-KafkaSettingArm $broker $v[0] $matchedKafkaRate 60 5 `
            (Join-Path $matchedKafkaRoot "r$round-$matchedKafkaRate-$broker-$matchedKafkaVariant")
    }
}
```

The two consumer experiments use Confluent, 4 KiB MessagePack, ordered partition processing, five events per producer transaction, and three 20-second rounds per cell. The historical matrix used a different producer fixture. Within each experiment only its listed independent variable changes. For cadence, one worker and cap one give one record per poll. Values zero and one both commit each processed record in this shape, so treat those cells as an A/A control for offset frequency. Cadence 16 changes the frequency, with the time threshold still active. Compare entry and offset-settlement latency as well as durable completion. For partition scaling, use eight workers, cap 16, and commit count 16. Repeat the scaling block at 1,500/s only for partition counts that pass at 500/s in all three rounds. Keep the matched comparison to two or more eligible counts, and label any lone count separately.

```powershell
$consumerDll = Join-Path $snapshot 'Outbox.EndToEnd.dll'
$consumerRoot = Join-Path $results ('kafka-consumer-' + [guid]::NewGuid().ToString('N'))
$consumerFixed = @('--broker','kafka','--codec','messagepack','--bytes','4096','--inbox','npgsql',
    '--producer-business-mode','per-operation','--producer-batch','5','--producers','4',
    '--batch-size','100','--concurrent-batches','4','--kafka-replicas','1','--kafka-flush','0',
    '--kafka-ordered','1','--kafka-commit-ms','100','--batch-publish','0',
    '--publish-parallelism','16','--kafka-linger-ms','0','--warmup','500',
    '--p99-budget-ms','100','--run-timeout-seconds','480','--drain-timeout-seconds','300')
foreach ($rate in 250,500) {
    foreach ($round in 1..3) {
        $counts = if ($round % 2 -eq 1) { 0,1,16 } else { 16,1,0 }
        foreach ($count in $counts) {
            $arm = $consumerFixed + @('--offered-rate',$rate,'--messages',($rate * 20),
                '--consumers','1','--inbox-batch','1','--kafka-partitions','1','--kafka-commit-every',$count)
            Invoke-PinnedArm $consumerDll $arm (Join-Path $consumerRoot "cadence/$rate-r$round-c$count")
        }
    }
}
# Change only these two values when rerunning the qualified partition counts at 1,500/s.
$partitionRate = 500
$partitionCounts = 1,4,8
foreach ($round in 1..3) {
    $order = @($partitionCounts)
    if ($round % 2 -eq 0) { [Array]::Reverse($order) }
    foreach ($count in $order) {
        $arm = $consumerFixed + @('--offered-rate',$partitionRate,'--messages',($partitionRate * 20),
            '--consumers','8','--inbox-batch','16','--kafka-partitions',$count,'--kafka-commit-every','16')
        Invoke-PinnedArm $consumerDll $arm (Join-Path $consumerRoot "partitions/$partitionRate-r$round-p$count")
    }
}
```

Keep traced companions out of those timing pairs. For each scaling count that was tested, repeat the corresponding `$arm` with `--dispatch-trace-every 10` and a new stem. Successful sidecars sample up to 512 IDs deterministically. Their counts can flag partition skew without establishing exact topic distribution. Consumer group rebalancing and multi-node Kafka durability need separate topologies.

## PostgreSQL outbox partitioning and retention

E12 compares the real SQL dispatcher and retention code with a fake publisher. Its `e2e_p99_ms` filters producer commits to the measurement window, then uses their fake-publisher receipts available when the harness reads the ledger during early settlement. This can include receipts after the measurement window and misses later receipts. Report it as p99 for the observed subset. A complete commit-cohort comparison needs additional capture beyond the standard artifacts. Capture coverage at the ledger read or recompute after settlement from joined IDs and account for every measured commit. The clock stops at fake publication. Use the [E12 pinned PostgreSQL 17 settings](../../benchmarks/Experiments/e12-split-layout/README.md#run-on-the-timed-container) in a dedicated local container. `--pg-container` names the container for provenance. Use the full Npgsql connection string in the scoped environment helper for endpoint selection. Keep the 30-second checkpoint stress setting matched and separate from any later steady-state setting.

Before a timed run, create a unique local container with the pinned settings. Save the container ID and revalidate it before each timed invocation because E12 creates or replaces fixed per-cell databases on its selected server. The isolated two-layout smoke used a dedicated container and stopped it afterward. After a timed attempt, check that `environment.json.settingMismatches` is empty before accepting a matched result.

```powershell
Assert-LocalBenchmarkDocker
$e12Name = 'outbox-e12-' + [guid]::NewGuid().ToString('N').Substring(0,8)
$e12Image = 'postgres:17-alpine@sha256:266d3c257594e195b309ae9d1805e54c788f1d7b375f56bf6c367aac6c917e7b'
$e12ContainerId = docker run -d --rm --name $e12Name -p 127.0.0.1:55434:5432 `
    -e POSTGRES_PASSWORD=outbox_compare -e POSTGRES_DB=outbox_compare `
    $e12Image `
    -c shared_preload_libraries=pg_stat_statements -c pg_stat_statements.track=all -c track_io_timing=on `
    -c checkpoint_timeout=30s -c max_wal_size=4GB -c wal_keep_size=4GB -c wal_compression=off -c wal_level=replica
if ($LASTEXITCODE -or $e12ContainerId -notmatch '^[a-f0-9]{64}$') { throw 'E12 PostgreSQL could not start.' }
function Assert-OwnedE12Server {
    Assert-LocalBenchmarkDocker
    if ($e12ContainerId -notmatch '^[a-f0-9]{64}$' -or -not $e12Image -or -not $e12Name) {
        throw 'Create the dedicated E12 server in this controller shell first.'
    }
    $inspect = docker inspect --format '{{json .}}' $e12ContainerId
    if ($LASTEXITCODE) { throw 'Could not inspect the owned E12 container.' }
    $owned = $inspect | ConvertFrom-Json
    if ($owned.Id -ne $e12ContainerId -or $owned.Name -ne "/$e12Name" -or $owned.Config.Image -ne $e12Image -or
        -not $owned.State.Running -or -not ($owned.NetworkSettings.Ports.'5432/tcp' |
            Where-Object { $_.HostIp -eq '127.0.0.1' -and $_.HostPort -eq '55434' })) {
        throw 'The owned E12 container does not match the pinned image and loopback endpoint.'
    }
}
Assert-OwnedE12Server
$e12Ready = $false
for ($attempt = 0; $attempt -lt 30 -and -not $e12Ready; $attempt++) {
    docker exec $e12Name pg_isready -q -h 127.0.0.1 -U postgres -d outbox_compare -t 1
    $e12Ready = $LASTEXITCODE -eq 0
    if (-not $e12Ready) { Start-Sleep -Seconds 1 }
}
if (-not $e12Ready) { throw 'E12 PostgreSQL did not reach readiness.' }
```

```powershell
# Set $e12Source to a clean isolated checkout of 96b6d60, which holds the E12 corrections from f9b2a47.
$e12Revision = '96b6d60b06e32e58437e383f31d440355b64f2be'
if ((git -C $e12Source rev-parse HEAD) -ne $e12Revision -or (git -C $e12Source status --porcelain)) {
    throw 'Set e12Source to a clean isolated checkout of the E12 revision.'
}
$e12Build = Join-Path $runRoot ('e12-build-' + [guid]::NewGuid().ToString('N'))
dotnet build (Join-Path $e12Source 'benchmarks/Experiments/e12-split-layout/E12.SplitLayout.csproj') -c Release --artifacts-path $e12Build
if ($LASTEXITCODE) { throw 'E12 build failed.' }
$e12App = @(Get-ChildItem (Join-Path $e12Build 'bin') -File -Recurse -Filter E12.SplitLayout.dll)
if ($e12App.Count -ne 1) { throw 'Expected one runnable E12 DLL.' }
$e12 = $e12App[0].FullName
$e12Inventory = Join-Path $e12Build 'inventory.csv'
Get-PinnedArmInventory $e12 | Export-Csv -NoTypeInformation -LiteralPath $e12Inventory
$e12DryRun = $true # Set to $false only for an approved timed run.
if ($e12DryRun) {
    $e12Label = 'outbox-e12-preview'
    $e12ModeArgs = @('--dry-run')
} else {
    Assert-OwnedE12Server
    $e12Label = $e12Name
    $e12ModeArgs = @()
}
$e12Connection = 'Host=127.0.0.1;Port=55434;Database=outbox_compare;Username=postgres;Password=outbox_compare'
$e12Root = Join-Path $results ('e12-' + [guid]::NewGuid().ToString('N'))
$null = [IO.Directory]::CreateDirectory($e12Root)
Invoke-OnExperimentPostgres $e12Connection {
    if (-not $e12DryRun) { Assert-OwnedE12Server }
    & dotnet $e12 --soak 2 --arms 'L1-U,L1-U-P,S-U,S-U-P' --reps 3 --warmup 20 `
        --drain 10000 --per-commit 10 --pg-container $e12Label `
        --output (Join-Path $e12Root '08-partition-baseline') @e12ModeArgs |
        ForEach-Object { "$(Get-Date -AsUTC -Format o) $_" } | Tee-Object -FilePath "$e12Root/baseline.log"
    if ($LASTEXITCODE) { throw 'E12 baseline command failed.' }
    if (-not $e12DryRun) { Assert-OwnedE12Server }
    & dotnet $e12 --profile standard --payloads M --arms 'L1-U-DL,L1-U-P-DL,S-U-DL,S-U-P-DL' `
        --reps 3 --window 60 --warmup 20 --drain 10000 --per-commit 10 --pg-container $e12Label `
        --output (Join-Path $e12Root '09-partition-retry') @e12ModeArgs |
        ForEach-Object { "$(Get-Date -AsUTC -Format o) $_" } | Tee-Object -FilePath "$e12Root/retry.log"
    if ($LASTEXITCODE) { throw 'E12 retry command failed.' }
}
Assert-SavedInventory $e12 $e12Inventory
```

Each preview selects four cells with three repeats. The first is a mixed-payload clean comparison. The second injects independent per-attempt failures and reports the measured window's nonempty retry-claim batch count and latency. `dead_lettered` counts retained IDs after warm-up, measurement, settlement and the separate drain workload. Treat it as a whole-cell ledger count. A window-specific dead-letter rate needs ID cohort tracking. E12 exercises the library retention implementation under a harness-owned timer and benchmark policy. It sweeps plain tables every 30 seconds and partitioned tables every 10 seconds (hard-coded in `benchmarks/Experiments/e12-split-layout/Program.cs`), with 60-second processed retention and failed retention of 60 seconds for the clean lane or 300 seconds for the failure lane. The 60-second failure window leaves time for warm-up and up to 180 seconds of settlement. Purge keeps running during settlement. Timestamped cell start and completion messages bound time through stopping purge. Exclude a failure cell if that bound can reach 300 seconds or `purged_failed` is nonzero. The final ledger reads only dead letters still present. Use the existing deterministic retention cases for pending/retry pins and expiry. After collecting the artifacts, stop only the owned container with `docker stop $e12ContainerId`.

```powershell
dotnet test $testProject -c Release --artifacts-path $validationOutput `
  --filter 'FullyQualifiedName~Retention_DropsOnlyPartitionsRetentionWouldEmpty_AndRowPurgesOnlyInsideExpiredOnes|FullyQualifiedName~CancelledDetach_IsFinalizedAndDropped_ByTheNextPurge_AndAnOldReaderOnlyDelaysIt|FullyQualifiedName~Standalone_WithPendingRows_IsReattachedAndDrained_AndEmptyOrOrphanedLeftoversAreDropped'
```

Because the purge cadence differs, every plain-versus-partitioned difference below measures layout and retention policy together. Report it as a combined effect. An isolated partition effect needs a comparison at the same purge cadence, which E12 cannot run without a code change. Compare sampled WAL per committed event, claim/insert/save p99, insert p99 during maintenance, drain, relation growth, autovacuum, and kept/dropped partitions. Require zero `commit_failures`, `settle_timed_out`, `drain_timed_out`, `lost`, `foreign`, `pending_end`, and `duplicates_unexplained` in `runs.csv`. `produced_per_s` must be within 2% of `rate_target` in both arms. Check `producer_behind_end` for missed load. For maintenance, require positive `purge_runs` and no `purge failed` for the cell. For the insert p99 during maintenance, require positive `insert_n_maint` and a finite `insert_p99_maint_ms` in both arms. Report both sample counts. Require usable `timeseries.csv` coverage for the window and exclude a WAL comparison with foreign server activity or raised `foreign_active_max`. Unresolved `sampler_error` entries leave the observation incomplete. Require positive `wal_records` and matching `wal_records.csv` coverage in both arms before comparing record-level WAL bytes. If record inspection is unavailable, divide `wal_bytes_lsn` by the measured-window event count (`produced_per_s × window_s`) for both arms and report only the LSN-derived result. Both numerators are server-wide between LSN reads bracketing the measurement window, while the denominator includes measured commits. The per-event value is approximate. The generic `wal_bytes_per_msg` can use either numerator. The inbox currently deduplicates by `(message_id, consumer_id)` and expires by processing time. Time-range partitioning by that timestamp would require it in the key and changes duplicate semantics. Hashing by message ID can preserve the key. Its retention DELETE would need to stop joining solely on the physical `ctid`, which can repeat in different child relations. An ID-range alternative needs a verified time-ordered ID and replay-age contract.

## Diagnose the 1–7 second pauses

The offline pause analyzer found a historical RabbitMQ handler gap of 1,011 ms, starting 4,243 ms into the arm. About 14,888 observed-committed IDs were waiting for entry. The interval included 400 producer commits, one broker receipt, and 96 inbox business commits with settlements. Some process work continued. The old snapshot does not have UTC trace calibration, so it cannot identify the external cause of that gap.

Keep an uninstrumented control and run the same arm separately with `dotnet-trace`, the opt-in .NET activity trace, and PostgreSQL bounds. This example selects the three-event 1,500/s arm from the first operation-shape matrix. Set `$controlRun` to the completed directory containing its manifest, `$diag` to a fresh result directory, and `$dll` to the same pinned harness. For an active-wait replay with the PostgreSQL sampler, use the `$diag` that the controller allocated in the sampler steps below, and start this block only after the first sample. This diagnostic uses the stock loopback endpoints. Resolve custom endpoints before tracing and sample the matching services. The tracer starts the child process and writes EventPipe GC events. Keep its arm separate from the timing comparison.

If the binary inventory changed or either service restarted since the original control, capture an uninstrumented replacement against the current stock containers using the selected pinned artifact. Set `$controlRun` to the fresh result directory containing its manifest. Keep that artifact and both services through the traced arm.

Run this block only after execution is approved. It is a timed arm and has no plan-only form here.

```powershell
$replacement = Join-Path $results ('pause-control-' + [guid]::NewGuid().ToString('N'))
& $matrix @base -InboxWorkers 8 -InboxCap 4 -DispatcherBatches 1 -ProducerBatch 3 `
    -OfferedRate 1500 -WindowSeconds 20 -Rounds 1 -OutputRoot $replacement
# The runner throws if the arm does not reconcile, which stops this block.
$controlRun = (Get-ChildItem -LiteralPath $replacement -Directory | Select-Object -First 1).FullName
Assert-SeriesInventory $replacement
```

```powershell
if (Test-Path -LiteralPath $diag) {
    if (Get-ChildItem -LiteralPath $diag -Force | Where-Object Name -ne 'pg-samples.txt') { throw 'Use a fresh trace directory.' }
} else {
    $null = New-Item -ItemType Directory -Path $diag -ErrorAction Stop
}
Assert-LocalBenchmarkDocker
$controlManifest = Get-Content -Raw -LiteralPath (Join-Path $controlRun 'manifest.json') | ConvertFrom-Json
$control = @($controlManifest.cases | Where-Object { $_.offeredRate -eq 1500 -and $_.options.'producer-batch' -eq 3 })
if ($control.Count -ne 1 -or $control[0].status -ne 'passed') { throw 'Expected one completed matching control arm.' }
$expectedFiles = @($controlManifest.binary.outputFiles | ForEach-Object { [pscustomobject] @{ path = $_.path; sha256 = $_.sha256 } })
$actualFiles = @(Get-PinnedArmInventory $dll)
if ($expectedFiles.Count -ne $actualFiles.Count -or (Compare-Object $expectedFiles $actualFiles -Property path,sha256)) {
    throw 'Control and diagnostic need the same complete binary inventory.'
}
if ((Test-Path Env:OUTBOX_COMPARISON_CONNECTION) -or (Test-Path Env:OUTBOX_COMPARISON_AMQP)) {
    throw 'Use the stock benchmark PostgreSQL and RabbitMQ for this diagnostic.'
}
$containerNames = @{ pg = 'outbox-comparisons-pg'; rabbit = 'outbox-comparisons-rabbit' }
foreach ($service in $controlManifest.containers) {
    $current = docker inspect --format '{{.Id}} {{.Image}} {{.State.StartedAt}}' $containerNames[$service.service]
    if ($LASTEXITCODE) { throw "Could not inspect service: $($service.service)" }
    $identity = $current -split ' ', 3
    # Compare the raw Docker text: the manifest's startedAt went through a JSON date round trip.
    $inspection = Get-Content -Raw -LiteralPath (Join-Path $controlRun $service.inspection)
    $controlStarted = [regex]::Match($inspection, '"StartedAt":\s*"([^"]+)"').Groups[1].Value
    if ($identity[0] -ne $service.id -or $identity[1] -ne $service.imageId -or
        -not $controlStarted -or $identity[2] -cne $controlStarted) {
        throw "Container identity differs from the control: $($service.service)"
    }
    $current | Add-Content -LiteralPath "$diag/container-ids.txt"
}
$armArgs = @($control[0].arguments | Select-Object -Skip 1 -SkipLast 2)
$utc = [DateTimeOffset]::UtcNow.ToString('o')
docker exec outbox-comparisons-pg psql -X -U postgres -d outbox_compare -c `
    'SHOW track_wal_io_timing; SHOW log_checkpoints; SHOW checkpoint_timeout; SHOW wal_sync_method; SHOW fsync; SHOW synchronous_commit;' > "$diag/pg-settings.txt"
if ($LASTEXITCODE) { throw 'PostgreSQL settings could not be collected.' }
function Get-DiagnosticClockBound {
    $clockBefore = [DateTimeOffset]::UtcNow
    $clockPg = docker exec outbox-comparisons-pg psql -X -At -U postgres -d outbox_compare -c 'SELECT clock_timestamp()'
    $clockAfter = [DateTimeOffset]::UtcNow
    if ($LASTEXITCODE -or -not $clockPg) { throw 'PostgreSQL clock could not be collected.' }
    @{ beforeUtc = $clockBefore; postgres = [DateTimeOffset] $clockPg; afterUtc = $clockAfter }
}
$startClockBound = Get-DiagnosticClockBound
dotnet-trace collect --profile gc-collect --show-child-io -o "$diag/gc.nettrace" -- `
    dotnet $dll @armArgs --dispatch-trace-every 4 --output "$diag/arm.json" *> "$diag/trace.log"
$traceExit = $LASTEXITCODE
@{ start = $startClockBound; end = (Get-DiagnosticClockBound) } |
    ConvertTo-Json | Set-Content -LiteralPath "$diag/clock-bound.json"
docker logs --since $utc --timestamps outbox-comparisons-pg *> "$diag/pg.log"
if ($LASTEXITCODE) { throw 'PostgreSQL logs could not be collected.' }
docker logs --since $utc --timestamps outbox-comparisons-rabbit *> "$diag/rabbit.log"
if ($LASTEXITCODE) { throw 'RabbitMQ logs could not be collected.' }
if ($traceExit -or -not (Test-Path -LiteralPath "$diag/gc.nettrace") -or -not (Test-Path -LiteralPath "$diag/arm.json")) {
    throw 'Diagnostic did not produce usable trace and report artifacts.'
}
$diagnosticReport = Get-Content -Raw -LiteralPath "$diag/arm.json" | ConvertFrom-Json
if (-not $diagnosticReport.dispatchTrace.measurementStartedUtc) { throw 'Report does not have the dispatch clock anchor.' }
& './benchmarks/Outbox.EndToEnd/analyze-pauses.ps1' -ReportPath "$diag/arm.json" |
    Export-Csv -NoTypeInformation -LiteralPath "$diag/pauses.csv"
```

For active waits, choose a fresh traced replay and start one persistent `psql` sampler against that same disposable PostgreSQL instance from another terminal. Keep the sampler and trace artifacts together under one attempt root. PostgreSQL samples from a separate attempt cannot explain a gap in an earlier trace. Allocate the attempt directory in the controller before either process starts, so both use the same absolute path. Then start the sampler, and launch the traced block above only after the controller sees the first timestamped sample.

```powershell
# Controller terminal: allocate and publish the attempt directory.
$diag = Join-Path $results ('pause-trace-' + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $diag -ErrorAction Stop
$diagPointer = Join-Path $runRoot 'current-pause-attempt.txt'
Set-Content -LiteralPath $diagPointer -Value $diag -ErrorAction Stop
"Sampler terminal: `$diag = (Get-Content -LiteralPath '$diagPointer').Trim()"
```

In the sampler terminal, set `$diag` with the printed command and run the sampler block below.

```powershell
@'
SELECT jsonb_build_object(
    'sampleUtc', clock_timestamp(),
    'wal', (SELECT to_jsonb(w) FROM pg_stat_wal w),
    'checkpoint', (SELECT to_jsonb(c) FROM pg_stat_checkpointer c),
    'waits', (SELECT jsonb_agg(to_jsonb(a)) FROM (
        SELECT backend_type, wait_event_type, wait_event, count(*)
        FROM pg_stat_activity
        WHERE pid <> pg_backend_pid() AND (backend_type <> 'client backend' OR state = 'active')
        GROUP BY 1, 2, 3
    ) a))
\watch interval=0.5 count=360
'@ | docker exec -i outbox-comparisons-pg psql -X -At -U postgres -d outbox_compare |
    Set-Content -LiteralPath "$diag/pg-samples.txt"
```

Back in the controller, wait for the first sample before running the traced block above with the same `$diag`.

```powershell
$samples = Join-Path $diag 'pg-samples.txt'
$deadline = [DateTimeOffset]::UtcNow.AddSeconds(30)
while (-not ((Test-Path -LiteralPath $samples) -and (Select-String -LiteralPath $samples -Pattern '"sampleUtc"' -Quiet))) {
    if ([DateTimeOffset]::UtcNow -gt $deadline) { throw 'The sampler wrote no timestamped sample.' }
    Start-Sleep -Milliseconds 200
}
```

Save host UTC before and after a `clock_timestamp()` query to bound the container clock offset. Join the samples to `dispatchTrace.measurementStartedUtc` and the gap analyzer's UTC intervals for the same attempt. An EventPipe attribution also needs the trace session's UTC start plus the GC suspension and restart event times, or a viewer that exports their UTC timestamp. Preserve the trace when that extraction is still pending. PostgreSQL cumulative counters lag, and WAL timing needs `track_wal_io_timing`. The stock RabbitMQ service has no management port. Capture broker logs and alarms. Use `rabbitmqctl list_queues` separately if needed.

Interpret overlaps with the work stages. The per-event report contains admitted rows. Infer an actual offer gap from these rows only when the arm has zero drops. Continuing receipts and a gap in entry suggest a delay after reception. Long sampled claims alongside PostgreSQL wait evidence point to database delay. Long publish calls with queue or broker pressure point to transport backpressure. Samples and cumulative counter deltas narrow possible causes. Exact attribution requires the matching events and clocks. [Dispatch trace](../../benchmarks/Outbox.EndToEnd/DispatchTrace.cs) · [Pause analyzer](../../benchmarks/Outbox.EndToEnd/analyze-pauses.ps1)

## Benchmark-only pooled FIFO lock

The adapted lock is now `PooledFifoAsyncLock`. Each waiter supplies its own FIFO links and reuses a link in the free list. This removes its separate node plus the per-lock queue and stack allocations. FIFO handoff, constant-time cancellation, and recycle-after-consumption remain design requirements. The production RabbitMQ configuration uses its existing lock. The full MIT notice lives in [THIRD-PARTY-NOTICES.md](../../Princz.Outbox.Benchmark/THIRD-PARTY-NOTICES.md) and is copied into benchmark output.

Compare two pinned builds of `Princz.Outbox.Benchmark.csproj` from isolated copies of the same source. For the control, use `PortedProtoPromiseLock.cs` from `f6ce56e` and its type references in the `P06_SendLock` and `N26_RabbitMqSendLock` arms and the `async-lock-check` command. Preserve the current benchmark operations, waiter counts, fixtures, and allocation instrumentation in both builds. Save the exact control patch, source commit, and full binary hash inventory per variant. Set `$controlMicroDll` and `$candidateMicroDll` to the two pinned `Princz.Outbox.Benchmark.dll` files. Run the existing check separately from timing, then alternate build order for three rounds of P06 and N26. P06 contains its own same-implementation A/A control. `--time-only` disables hardware counter collection and retains the process allocation counters used here.

```powershell
$microRoot = (New-Item -ItemType Directory -Path (Join-Path $results ('micro-' + [guid]::NewGuid().ToString('N'))) -ErrorAction Stop).FullName
$microBuilds = @(@{ name = 'control'; dll = $controlMicroDll }, @{ name = 'candidate'; dll = $candidateMicroDll })
foreach ($build in $microBuilds) {
    # Capture the inventory before the binary runs for the first time.
    Get-PinnedArmInventory $build.dll | Export-Csv -NoTypeInformation -LiteralPath (Join-Path $microRoot "$($build.name)-inventory.csv")
    & dotnet $build.dll async-lock-check *> (Join-Path $microRoot "$($build.name)-correctness.log")
    if ($LASTEXITCODE) { throw "Lock check failed for $($build.name)." }
}
foreach ($round in 1..3) {
    $order = if ($round % 2 -eq 1) { 0,1 } else { 1,0 }
    foreach ($index in $order) {
        $build = $microBuilds[$index]
        foreach ($lane in 'P06','N26') {
            $stem = Join-Path $microRoot "r$round-$($build.name)-$lane"
            & dotnet $build.dll counters --filter $lane --time-only --blocks 40 --block-ms 40 > "$stem.csv" 2> "$stem.log"
            $exitCode = $LASTEXITCODE
            $exitCode | Set-Content "$stem.exit.txt"
            if ($exitCode) { throw "Lock benchmark failed: $stem" }
        }
    }
}
foreach ($build in $microBuilds) {
    Assert-SavedInventory $build.dll (Join-Path $microRoot "$($build.name)-inventory.csv")
}
```

Normalize P06 time and allocated bytes by `Waiters + 1`; N26 uses `floor(1024 / Tasks) × Tasks` acquisitions. Record the P06 A/A control and use N26 for `OwnSendLock` alongside `SemaphoreSlim`. These commands use the runner's default between-arm collection. If checking `--no-collect` separately, use the same mode in both builds and report separately because GC debt can carry between arms. The normal arms warm the pool. Cold allocation and per-cancellation allocation require a separate probe. That follow-up should use a fresh lock per trial, preallocated result storage, and a holder that queues 1 or 15 waiters before releasing. Report bytes per attempted and successful acquire under identical cancellation patterns.

## Integration inventory

The scoped integration is already recorded in `f9b2a47` (EF, Shipping, E2E harness, tracing, E12), `75c314a` (FIFO lock benchmark), and `96b6d60` (runbook and evidence). Use `git show --stat` or `git show` on those commits to see the exact file and hunk boundaries. The [compaction handoff](SESSION-SUMMARY-2026-12-04-local-validation.md) records the remaining changes from other work. First-pass measurements belong to their [published source revision](https://github.com/tamasprincz97-dot/Outbox/tree/f6ce56e381da611d97e442d483a24050f7be5db9). Select and verify any future first-pass tooling port against the newer E2E harness before integrating it.
