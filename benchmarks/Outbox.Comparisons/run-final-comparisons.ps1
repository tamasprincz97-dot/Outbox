param(
    [string]$ArtifactsPath = (Join-Path $env:TEMP 'outbox-comparison-agent-artifacts'),
    [string]$CommandPoolFeed,
    [int]$MemoryRepetitions = 3,
    [switch]$SkipBroker
)
$ErrorActionPreference = 'Stop'
$repository = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$previousSelection = $env:OUTBOX_COMPARISON_LIBRARIES
$project = Join-Path $PSScriptRoot 'Outbox.Comparisons.csproj'
$outputRoot = Join-Path $PSScriptRoot 'results'
$buildArgs = @('build',$project,'-c','Release','--artifacts-path',$ArtifactsPath,'-p:RunAnalyzers=false','-v','minimal')
if ($CommandPoolFeed) { $buildArgs += "-p:CommandPoolFeed=$CommandPoolFeed" }
& dotnet @buildArgs
if ($LASTEXITCODE -ne 0) { throw 'Comparison build failed' }
$executable = Join-Path $ArtifactsPath 'bin/Outbox.Comparisons/release/Outbox.Comparisons.exe'
if (!(Test-Path -LiteralPath $executable)) { throw "Missing comparison executable: $executable" }
function Invoke-Comparison([string]$Directory,[string[]]$Arguments) {
    New-Item -ItemType Directory -Force -Path $Directory | Out-Null
    & $executable @Arguments --output $Directory 2>&1 | Tee-Object -FilePath (Join-Path $Directory 'run.log')
    if ($LASTEXITCODE -ne 0) { throw "Comparison failed: $Directory" }
}
try {
    Push-Location $repository
    $producerNames = @('Princz','PrinczV2','PrinczArray','PrinczCopy','EricksonLopez','SlimMessageBus','Wolverine','MassTransit')
    if ($CommandPoolFeed) { $producerNames += 'CommandPool' }
    $env:OUTBOX_COMPARISON_LIBRARIES = $producerNames -join ','
    $producerOutput = Join-Path $outputRoot 'producer-final'
    New-Item -ItemType Directory -Force -Path $producerOutput | Out-Null
    $sourceFiles = @(Get-ChildItem -LiteralPath (Join-Path $repository 'Princz.Outbox/Outbox/UnitOfWork/Npgsql') -File -Filter '*.cs' -Recurse)
    $sourceFiles += @(Get-ChildItem -LiteralPath (Join-Path $repository 'Princz.Outbox/Outbox/Storage') -File -Filter '*.cs' -Recurse)
    $sourceFiles += @(Get-ChildItem -LiteralPath $PSScriptRoot -File -Filter '*.cs')
    $sourceFiles += @(Get-ChildItem -LiteralPath (Join-Path $repository 'Princz.Outbox/Outbox/BackgroundService') -File -Filter '*.cs')
    if ($CommandPoolFeed) {
        $sourceFiles += @(Get-ChildItem -LiteralPath (Join-Path $repository 'integrations/Princz.Outbox.CommandPool') -File -Filter '*.cs')
    }
    Get-FileHash -Algorithm SHA256 -LiteralPath $sourceFiles.FullName | Select-Object Path,Hash | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $producerOutput 'source-hashes.json') -Encoding utf8
    Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $ArtifactsPath 'bin/Outbox.Comparisons/release/Outbox.Comparisons.dll'),(Join-Path $ArtifactsPath 'bin/Princz.Outbox/release/Princz.Outbox.dll') | Select-Object Path,Hash | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $producerOutput 'assembly-hashes.json') -Encoding utf8
    if ($CommandPoolFeed) {
        Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $ArtifactsPath 'bin/Princz.Outbox.CommandPool/release/Princz.Outbox.CommandPool.dll'),(Join-Path $ArtifactsPath 'bin/Outbox.Comparisons/release/NpgsqlCommandPool.dll') | Select-Object Path,Hash | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $producerOutput 'optional-assembly-hashes.json') -Encoding utf8
    }
    & docker inspect --format '{{.Name}} {{.Config.Image}} {{.Image}}' outbox-comparisons-20261031 outbox-comparisons-rabbit-20261031 | Set-Content -LiteralPath (Join-Path $producerOutput 'container-images.txt')
    Invoke-Comparison $producerOutput @('--samples','5','--iterations','40')
    foreach ($library in $producerNames) {
        $env:OUTBOX_COMPARISON_LIBRARIES = $library
        foreach ($repetition in 1..$MemoryRepetitions) {
            Invoke-Comparison (Join-Path $outputRoot "retained/$library-$repetition") @('--retained','--iterations','40')
        }
    }
    if (!$SkipBroker) {
        $brokerNames = @('PrinczDispatcher-p4','PrinczDispatcher-p64','Princz','EricksonLopez','SlimMessageBus','Wolverine','MassTransit')
        if ($CommandPoolFeed) { $brokerNames += 'PrinczCommandPool' }
        $env:OUTBOX_COMPARISON_LIBRARIES = $brokerNames -join ','
        Invoke-Comparison (Join-Path $outputRoot 'broker-final') @('--broker','--samples','5','--iterations','20')
        Invoke-Comparison (Join-Path $outputRoot 'publishers-final') @('--publishers','--samples','5','--iterations','20')
    }
    & (Join-Path $PSScriptRoot 'summarize-results.ps1') -RepositoryRoot $repository
}
finally {
    Pop-Location
    $env:OUTBOX_COMPARISON_LIBRARIES = $previousSelection
}
