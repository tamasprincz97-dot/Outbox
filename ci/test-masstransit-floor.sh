#!/usr/bin/env bash
# Builds and runs the whole test suite on MassTransitFloor, the lowest MassTransit the transport package declares.
# The whole suite, because MassTransit is used by tests whose names do not say so (the test harness, the envelope).
set -euo pipefail

floor=$(sed -n 's:.*<MassTransitFloor>\(.*\)</MassTransitFloor>.*:\1:p' Directory.Packages.props)
[[ -n "$floor" ]] || { echo "MassTransitFloor is missing." >&2; exit 1; }
project=Princz.Outbox.Test/Princz.Outbox.Test.csproj
dotnet build "$project" -c Release -p:MassTransitTestVersion="$floor"
for package in MassTransit MassTransit.Abstractions MassTransit.RabbitMQ MassTransit.Kafka; do
  grep -Fq "\"$package/$floor\"" Princz.Outbox.Test/obj/project.assets.json ||
    { echo "$package $floor was not restored." >&2; exit 1; }
done
dotnet test "$project" -c Release --no-build -p:MassTransitTestVersion="$floor" \
  --blame-hang-timeout 5m --blame-hang-dump-type none
