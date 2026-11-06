param(
    [string]$CommandPoolCheckout = (Join-Path $PSScriptRoot '../../CommandPool'),
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '../artifacts/local-packages'),
    [string]$Commit = '56d4cfdbc9554ef19c27e9a13d076186c349fd16',
    [string]$Version = '0.1.0-outbox.56d4cfd'
)
$ErrorActionPreference = 'Stop'
$checkout = (Resolve-Path -LiteralPath $CommandPoolCheckout).Path
$snapshotRoot = Join-Path $env:TEMP ('outbox-commandpool-package-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $snapshotRoot | Out-Null
New-Item -ItemType Directory -Path $OutputDirectory -Force | Out-Null
$feed = (Resolve-Path -LiteralPath $OutputDirectory).Path
$archive = Join-Path $snapshotRoot 'source.zip'
$source = Join-Path $snapshotRoot 'source'
git -C $checkout fetch origin $commit
if ($LASTEXITCODE -ne 0) { throw 'Fetching the pinned CommandPool commit failed.' }
git -C $checkout archive --format=zip "--output=$archive" $commit
if ($LASTEXITCODE -ne 0) { throw 'Archiving CommandPool failed.' }
Expand-Archive -LiteralPath $archive -DestinationPath $source
dotnet pack "$source/src/NpgsqlCommandPool/NpgsqlCommandPool.csproj" -c Release `
    "-p:Version=$version" "-p:RepositoryCommit=$commit" "-p:SourceRevisionId=$commit" --output $feed
if ($LASTEXITCODE -ne 0) { throw 'Packing CommandPool failed.' }
$package = Join-Path $feed "NpgsqlCommandPool.$version.nupkg"
Get-FileHash -LiteralPath $package -Algorithm SHA256 | ConvertTo-Json | Set-Content (Join-Path $feed 'commandpool-package-hash.json')
Write-Output "Created $package"
Write-Output "Build the integration with -p:CommandPoolFeed=$feed"

