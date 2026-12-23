---
name: mutation-testing
description: >
  Use when judging whether a test suite actually checks behaviour rather than just
  executing code: "are my tests any good", "mutation score", "surviving mutants",
  "tests pass but bugs slip through", "line coverage is high but", reviewing a
  mutation report, deciding which survivors to kill, or scoping a mutation run
  that is too slow. Language-agnostic; for .NET tooling details see the
  stryker-dotnet skill.
---

# Mutation testing

## Core idea

A mutation tool makes one small change to production code (a *mutant*: `<` to
`<=`, `&&` to `||`, a removed call, `true` to `false`, an emptied block) and
reruns the tests that cover that line. If some test fails, the mutant is
**killed**. If every test still passes, it **survived**: the suite does not
notice that behaviour change. Coverage tells you a line ran; mutation testing
tells you a test would fail if the line were wrong.

**Mutation score = detected / (detected + survived + no coverage)**, where detected = killed + timeout.
Mutants that did not compile or were ignored are in neither part (tools differ on whether timeouts and
no-coverage count; read the tool's legend).

## Statuses and what each one asks of you

| Status | Meaning | Action |
|---|---|---|
| Killed | A test failed | Nothing |
| Timeout | Mutant made a test hang (usually an infinite loop) | Counts as detected; nothing |
| Survived | Covered, no test failed | Triage (below) |
| No coverage | No selected test runs this line | Coverage gap, or the covering tests were filtered out of the run |
| Compile error | Mutant did not compile | Ignore; tool noise |
| Ignored | Excluded by config | Nothing |

## Triage of a survivor: three outcomes, pick one

1. **Missing assertion** - the behaviour matters and no test pins it. Write the
   test that fails on the mutant (run it against the mutated line by hand if in
   doubt), then confirm it passes on the original.
2. **Equivalent mutant** - the change cannot alter observable behaviour
   (e.g. `i < n` vs `i != n` in a loop that only steps by 1; a mutated log
   message; a capacity hint). Record it with the tool's ignore mechanism and a
   reason. Do not write a test that asserts on an implementation detail to kill it.
3. **Dead or redundant code** - the mutated statement does nothing useful.
   Report it; removing it is a production change for the owner to approve.

Rank survivors before working them: correctness-critical code (ordering, retry,
idempotency, locking, error paths, boundaries) first; logging, metrics names,
`ToString`, guard messages last.

## Scoping a run so it finishes

Mutation cost is roughly *mutants x time of the tests covering each mutant*.

- Mutate one project or a glob of files at a time, not the whole solution.
- Use per-test coverage so each mutant runs only the tests that reach it.
- Exclude slow integration tests (containers, network) from the test selection
  for a first pass. Mutants that only those tests reach then show as
  *no coverage* or *survived*: report the score as a **lower bound for the
  unit-level suite**, not as the suite's real strength.
- Build that test selection by reading each test class (constructor, base class,
  fixtures), then time it alone. Word-grep heuristics misclassify: `new ServiceCollection(`
  looks like an xUnit `[Collection]`, and a missed unit class shows up as fake survivors.
- On a diff or PR, mutate only changed files (`--since` style options).
- Lower concurrency on shared or noisy machines; a timeout caused by CPU
  starvation is not a finding.

## Reading results honestly

- A score is meaningful only with its scope: which code was mutated, which
  tests were selected, which mutation level.
- Never present a filtered-test score as the score of the full suite.
- Do not chase 100%. Equivalent mutants make it unreachable; the useful output
  is the ranked list of survivors in important code.
- Thresholds as a CI gate belong on a stable, scoped run, set below the current
  score so that only regressions break the build.

## Common mistakes

| Mistake | Fix |
|---|---|
| Treating "no coverage" as weak tests | Check whether the covering tests were filtered out first |
| Killing a survivor with an assertion on internals | Assert observable behaviour, or mark equivalent |
| Running the whole solution with integration tests on the first try | Start with one project and fast tests, widen after |
| Comparing scores across different scopes or levels | Compare only identical configs |
| Fixing production code to kill a mutant without approval | Report it; the code owner decides |
