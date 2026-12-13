#!/usr/bin/env bash
# The key benchmarks only: run-quiet-host.sh --short (preflight, micro-p09-srv, matrix-main, matrix-null,
# matrix-f1-rollforward, matrix-f1-tier-on, matrix-servergc, analysis, package; about 4.5 hours, an estimate).
# Why these and at which sizes: docs/performance/key-benchmarks-2026-12-10.md. Every option of run-quiet-host.sh
# applies (--dry-run, --resume, --only, --skip, ...), except --smoke.
exec bash "$(dirname "${BASH_SOURCE[0]}")/run-quiet-host.sh" --short "$@"
