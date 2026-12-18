set -e
export PATH=$HOME/.dotnet:$PATH
export DOTNET_ROOT=$HOME/.dotnet
export DOTNET_CLI_TELEMETRY_OPTOUT=1
D=/mnt/c/Users/tamas/AppData/Local/Temp/claude/s/626583497902/scratchpad/alloc-trace/micro
cd $D/probe
dotnet build -c Release -o $D/probe-bin > $D/out/probe2-build.log 2>&1 || { grep -E "error" $D/out/probe2-build.log | head -30; exit 1; }
ls $D/probe-bin | grep -i zstdsharp
cd $D/probe-bin
# "+" matches only the compressed codec items (Zstd and Lz4), which never ran in the first probe run.
dotnet Probe.dll "+" > $D/out/probe2.txt 2>&1
cat $D/out/probe2.txt
