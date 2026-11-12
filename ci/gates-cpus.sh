#!/usr/bin/env bash
# Splits this machine's physical cores between PostgreSQL and RabbitMQ (with the delay proxies) and the harness, and
# prints the two CPU lists as shell assignments for `eval`:
#   GATES_SERVICES_CPUS=0-1,4-5
#   GATES_HARNESS_CPUS=2-3,6-7
# Both SMT siblings of a core go to the same side, so the harness never shares a core with the database. The services
# get the lower half of the cores (at least one), the harness the rest. Prints nothing with fewer than two cores:
# there is nothing to split. Used on the large and xlarge Latchkey runners (GATES_PIN=true); see
# benchmarks/Outbox.Gates/README.md.
set -euo pipefail

# One line per logical CPU: "cpu,core" (lscpu numbers cores machine-wide, sockets included).
mapfile -t pairs < <(lscpu -p=CPU,CORE | grep -v '^#')
cores=$(printf '%s\n' "${pairs[@]}" | cut -d, -f2 | sort -n | uniq)
count=$(wc -l <<< "$cores")
[ "$count" -ge 2 ] || exit 0
services_cores=$(head -n $(( count / 2 )) <<< "$cores")

services=(); harness=()
for pair in "${pairs[@]}"; do
  cpu=${pair%%,*}; core=${pair##*,}
  if grep -qx "$core" <<< "$services_cores"; then services+=("$cpu"); else harness+=("$cpu"); fi
done
join() { local IFS=,; echo "$*"; }
echo "GATES_SERVICES_CPUS=$(join "${services[@]}")"
echo "GATES_HARNESS_CPUS=$(join "${harness[@]}")"
