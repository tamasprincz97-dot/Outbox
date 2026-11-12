param(
    [string]$ArtifactsPath = (Join-Path $env:TEMP 'outbox-publisher-final-artifacts'),
    [string]$CommandPoolFeed
)
$ErrorActionPreference = 'Stop'
$repository = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$project = Join-Path $PSScriptRoot 'Outbox.Comparisons.csproj'
$output = Join-Path $PSScriptRoot 'results/publishers-final'
$arguments = @('build',$project,'-c','Release','--artifacts-path',$ArtifactsPath,'-p:RunAnalyzers=false','-v','minimal')
if ($CommandPoolFeed) { $arguments += "-p:CommandPoolFeed=$CommandPoolFeed" }
& dotnet @arguments
if ($LASTEXITCODE -ne 0) { throw 'Publisher comparison build failed' }
New-Item -ItemType Directory -Force -Path $output | Out-Null
$source = @(
    (Join-Path $repository 'Princz.Outbox.Transport.RabbitMq/Outbox/BackgroundService/RabbitMqOutboxPublisher.cs'),
    (Join-Path $repository 'Princz.Outbox.Transport.MassTransit/Outbox/BackgroundService/MassTransitOutboxPublisher.cs'),
    (Join-Path $PSScriptRoot 'PublisherComparison.cs'),
    (Join-Path $PSScriptRoot 'Outbox.Comparisons.csproj')
)
Get-FileHash -LiteralPath $source -Algorithm SHA256 | Select-Object Path,Hash | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $output 'source-hashes.json')
Get-FileHash -LiteralPath (Join-Path $ArtifactsPath 'bin/Outbox.Comparisons/release/Outbox.Comparisons.dll'),(Join-Path $ArtifactsPath 'bin/Princz.Outbox/release/Princz.Outbox.dll'),(Join-Path $ArtifactsPath 'bin/Princz.Outbox.Transport.RabbitMq/release/Princz.Outbox.Transport.RabbitMq.dll'),(Join-Path $ArtifactsPath 'bin/Princz.Outbox.Transport.MassTransit/release/Princz.Outbox.Transport.MassTransit.dll') -Algorithm SHA256 | Select-Object Path,Hash | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $output 'assembly-hashes.json')
& (Join-Path $ArtifactsPath 'bin/Outbox.Comparisons/release/Outbox.Comparisons.exe') --publishers --samples 5 --iterations 20 --output $output 2>&1 | Tee-Object -FilePath (Join-Path $output 'run.log')
if ($LASTEXITCODE -ne 0) { throw 'Publisher comparison failed' }
& (Join-Path $PSScriptRoot 'summarize-results.ps1') -RepositoryRoot $repository
