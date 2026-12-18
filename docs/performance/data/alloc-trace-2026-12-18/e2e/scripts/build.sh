#!/bin/bash
set -e
export PATH=$HOME/.dotnet:$HOME/.dotnet/tools:$PATH
export DOTNET_ROOT=$HOME/.dotnet
cd ~/wt/alloc-trace-e2e-22891ae
dotnet --version
dotnet build -c Release benchmarks/Outbox.EndToEnd --nologo -v q 2>&1 | tail -5
ls -la benchmarks/Outbox.EndToEnd/bin/Release/net10.0/Outbox.EndToEnd.dll
dotnet benchmarks/Outbox.EndToEnd/bin/Release/net10.0/Outbox.EndToEnd.dll --help | head -3 || true
