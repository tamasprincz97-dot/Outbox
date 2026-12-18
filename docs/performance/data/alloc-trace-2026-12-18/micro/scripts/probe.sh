set -e
export PATH=$HOME/.dotnet:$PATH
export DOTNET_ROOT=$HOME/.dotnet
export DOTNET_CLI_TELEMETRY_OPTOUT=1
D=/mnt/c/Users/tamas/AppData/Local/Temp/claude/s/626583497902/scratchpad/alloc-trace/micro
cd $D/probe
dotnet build -c Release -o $D/probe-bin > $D/out/probe-build.log 2>&1 || { grep -E "error|Error" $D/out/probe-build.log | head -30; exit 1; }
cd $D/probe-bin
dotnet Probe.dll "$@" > $D/out/probe.txt 2>&1
cat $D/out/probe.txt
