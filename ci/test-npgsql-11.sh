#!/usr/bin/env bash
# Runs the test suite with Npgsql 11 against library assemblies built on the lowest Npgsql the packages declare: the case of
# an application that takes a newer Npgsql than the packages were compiled with. An optional argument narrows the test filter.
# WolverineInboxClaimTests and WolverineInboxTests stay out: they use WolverineFx.Postgresql 6.59.1, which itself reads the Multiplexing property that
# Npgsql 11 removed, so its host does not start.
set -euo pipefail

version=11.0.0
filter='FullyQualifiedName!~.WolverineInbox'
[[ -z "${1:-}" ]] || filter="($1)&$filter"
floor=$(sed -n 's:.*<PackageVersion Include="Npgsql" Version="\(.*\)" />.*:\1:p' Directory.Packages.props)
[[ -n "$floor" ]] || { echo "The Npgsql version is missing." >&2; exit 1; }
project=Princz.Outbox.Test/Princz.Outbox.Test.csproj
dotnet build "$project" -c Release
# The test project alone again, with Npgsql 11; the library assemblies stay those built against the floor.
dotnet build "$project" -c Release --no-dependencies -p:NpgsqlTestVersion="$version"
grep -Fq "\"Npgsql/$floor\"" Princz.Outbox.Persistence.Npgsql/obj/project.assets.json ||
  { echo "The library was not built against Npgsql $floor." >&2; exit 1; }
grep -Fq "\"Npgsql/$version\"" Princz.Outbox.Test/obj/project.assets.json ||
  { echo "Npgsql $version was not restored for the tests." >&2; exit 1; }
dotnet test "$project" -c Release --no-build --blame-hang-timeout 5m --blame-hang-dump-type none --filter "$filter"
