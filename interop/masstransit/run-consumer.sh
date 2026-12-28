#!/usr/bin/env bash
# Runs the kept consumer file after checking its SHA-256 hashes. It is never rebuilt.
# Arguments go to the consumer: <host> <port> <virtual-host> <user> <password> <output.jsonl>
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
(cd "$here/consumer-kept" && sha256sum --quiet --strict -c SHA256SUMS)
# Puts the third-party packages named in the lock file into the package cache. This builds nothing.
dotnet restore "$here/Consumer/Interop.Consumer.csproj" --locked-mode -v q --nologo >/dev/null
exec dotnet exec --additionalprobingpath "${NUGET_PACKAGES:-$HOME/.nuget/packages}" "$here/consumer-kept/Interop.Consumer.dll" "$@"
