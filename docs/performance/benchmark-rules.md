# Benchmark rules

This page holds the rule that the earlier benchmark rules file stated until it was deleted in `c685dd8`. Documents written
before 2026-12-02 cite that file; this is where its rule lives now. The hosts are described in more detail in
[measurement-plan-2026-12-02.md](measurement-plan-2026-12-02.md#the-hosts-and-the-rule).

## What a host can decide

- **Allocation** numbers are results on any host: allocation does not depend on the host's speed. So are counts the
  host's speed does not move (duplicates, retries charged, outages, transactions held open, dead tuples).
- **Time and throughput** numbers are leads on a shared host, a desktop or a hosted CI runner. A time difference below
  5% is not trusted there. Identical configurations have differed by a factor of two on a developer workstation.
- **Only a quiet Linux host decides a time gate**: dedicated vCPUs, steal below 1% for the whole run, A and B
  interleaved, at least five samples, and ranges that do not overlap (or the per-round rule of `gates.py`). A host whose
  steal rises above 1% during a run counts as shared for that run. Since 2026-12-06 the owner accepts the tuned WSL2
  Ubuntu distro on the workstation as that Linux host, provided the session's `preflight.txt` is kept with the results.
- Why Linux: the owner answered D6 on 2026-12-02 that the library runs mostly on Linux in production (`1315831`). A
  Windows result on time is a lead for Linux, not a substitute.
- The hosted CI runners (GitHub Actions, standard `ubuntu-24.04`) decide allocation only, never time.

## Making a change measurable

Give every performance change a control in the same build. Prefer a wrapper in the harness that hides the new path to a
switch in the library. Where the new path is an option (`OutboxOptions.BatchPublish`, `ClaimWithSave`), the row with
the option off is the control.

A run or pair is void only for a reason written down before the series. For the pairs with and without the outbox these are
foreign database activity, CPU steal of 1% or more, a harness error and, with two hosts, an unknown clock difference; the
[harness README](../../benchmarks/Outbox.EndToEnd/README.md#the-pairs-with-and-without-the-outbox---step4) has the list. A
checkpoint is counted and never voids a run. Every attempted pair is published, a void one with its reason.

## Safety

- The harnesses truncate the outbox schema. Point them only at a disposable database.
- Leave the library source alone while a BenchmarkDotNet run is going. It rebuilds from source, and an edit breaks the run.
- Before a BenchmarkDotNet run, remove every git worktree inside the repository folder, or run from a worktree outside
  it and pass the project explicitly. BenchmarkDotNet's project search otherwise finds two projects with one name.
  `benchmarks/LeasedBaseline.props` itself asks for a nested worktree (`artifacts/leased-baseline`).

## Write-ups

State the host (CPU, OS, virtualisation), the sample count and the date, and what was not measured. Call a single run a
lead and keep it apart from findings. Record a rejected idea with its reason, so it is not tried again. On a historical
page, add a dated note rather than rewriting the measurement.
