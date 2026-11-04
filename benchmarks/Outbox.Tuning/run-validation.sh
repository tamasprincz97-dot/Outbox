#!/usr/bin/env bash
# Requires disposable services from README; truncates the configured outbox table.
set -euo pipefail
cd "$(dirname "$0")/../.."
output="${1:-artifacts/tuning-validation}"
mkdir -p "$output"
build_args=()
if [[ -n "${CommandPoolFeed:-}" ]]; then build_args+=("-p:CommandPoolFeed=$CommandPoolFeed"); fi
if [[ -n "${CommandPoolVersion:-}" ]]; then build_args+=("-p:CommandPoolVersion=$CommandPoolVersion"); fi
dotnet build benchmarks/Outbox.Tuning -c Release --artifacts-path "$output/build" "${build_args[@]}" > "$output/build.log" 2>&1
binary="$output/build/bin/Outbox.Tuning/release/Outbox.Tuning.dll"
sha256sum "$output"/build/bin/Outbox.Tuning/release/*.dll > "$output/binaries.sha256"
git rev-parse HEAD > "$output/source-head.txt"
git diff --binary HEAD > "$output/tracked-source.patch"
# Include new source files in a reproducible content manifest as well.
git ls-files --cached --others --exclude-standard -z | sort -z | xargs -0 sha256sum > "$output/source.sha256"
dotnet "$binary" --stage finalists --samples 5 --iterations 40 --output "$output/finalists" > "$output/finalists.log" 2>&1
dotnet "$binary" --stage dispatch --only batch-16,batch-64,batch-256,parallel-4,parallel-16,parallel-32,parallel-64,channels-1,channels-8,sync-read,async-commit,single --samples 3 --iterations 20 --output "$output/settings" > "$output/settings.log" 2>&1
dotnet "$binary" --stage finalists --only group-p32,group-memory-overlap,group-lz4,group-memory-lz4 --random --payloads 8192 --samples 5 --iterations 40 --output "$output/high-entropy" > "$output/high-entropy.log" 2>&1
python3 benchmarks/Outbox.Tuning/summarize.py "$output/finalists" "$output/settings" "$output/high-entropy" > "$output/summary.md"
