#!/bin/bash
set -e
export PATH=$HOME/.dotnet:$HOME/.dotnet/tools:$PATH
export DOTNET_ROOT=$HOME/.dotnet
C=~/wt/alloc-trace-e2e-22891ae
if [ ! -d $C ]; then
  git clone -q /mnt/c/Users/tamas/source/repos/Outbox $C
fi
cd $C && git checkout -q --detach 22891ae && git log --oneline -1
mkdir -p ~/wt/alloc-trace-data-2026-12-18/e2e
docker images --format '{{.Repository}}:{{.Tag}}' | sort
docker ps -a --format '{{.Names}} {{.Status}}'
ls ~/.dotnet/tools
dotnet-trace --version || true
nproc; free -g | head -2
