---
name: stryker-dotnet
description: >
  Use when running, configuring or debugging Stryker.NET (dotnet-stryker) mutation
  testing on a C#/.NET project: writing stryker-config.json, choosing --project /
  --test-case-filter / --mutate, reading a Stryker HTML/JSON/markdown report, or
  errors such as "Could not find an assembly reference to a mutable assembly",
  "No project found", "Failed to analyze project builds", "Project reference
  issue", no console output, or a run that takes hours. Pair with the
  mutation-testing skill for triaging survivors.
---

# Stryker.NET

## Install and invoke

```bash
dotnet tool install dotnet-stryker          # local tool, pinned in dotnet-tools.json
dotnet tool restore                         # on a fresh clone
cd <test project dir>
dotnet tool run dotnet-stryker -- -f <config.json> --skip-version-check
```

Pass Stryker's own arguments after `--`; without it `dotnet tool run` answers
`--help` with its own help.

**Without a terminal.** Version 5.1.0 writes its whole log to a redirected stdout, writes
the report files and returns exit code 2 when the score is below `break`, so an agent shell
or CI step needs no pseudo-terminal:

```bash
code=0; dotnet tool run dotnet-stryker -- -f cfg.json > run.log 2>&1 || code=$?; tail -40 run.log; echo "exit $code"; (exit $code)
```

The last part passes the exit code on to the CI step. A pipe such as `| tee run.log` hides it unless `pipefail` is set.

The `progress` reporter works with redirected output too. It crashes in a pseudo-terminal that
is at most 10 columns wide, size 0x0 included (`ArgumentOutOfRangeException ...
ShellProgressBar.ProgressBar.UpdateProgress`, exit 134, no report files); `stty cols 200 rows 50` inside
that terminal prevents it.

Reports land in `<output>/reports/mutation-report.{html,json,md}`; logs in
`<output>/logs/` with `-L` or `--diag`.

## Config skeleton (stryker-config.json)

Paths are relative to the **working directory**, not to the config file. `mutate` patterns are the
exception: they are compared with the full path and with the path relative to the folder of the
mutated project, so start them with `**/`.

```json
{
  "stryker-config": {
    "project": "MyLib.csproj",
    "configuration": "Release",
    "test-case-filter": "FullyQualifiedName~.FastTests.",
    "mutate": [ "**/*.cs", "!**/Generated/**" ],
    "mutation-level": "Standard",
    "coverage-analysis": "perTest",
    "concurrency": 2,
    "reporters": [ "cleartext", "html", "json", "markdown" ],
    "thresholds": { "high": 80, "low": 60, "break": 0 }
  }
}
```

| Key / flag | Use |
|---|---|
| `project` / `-p` | File name of the project to mutate. Needed when the test project references more than one |
| `test-case-filter` | `dotnet test --filter` syntax. Keeps slow integration tests out of the run |
| `mutate` / `-m` | Globs; `!` excludes; `{start..end}` limits to text spans |
| `mutation-level` | Basic < Standard < Advanced < Complete |
| `coverage-analysis` | `perTest` (default, fastest), `all`, `off` |
| `since` / `--since:main` | Test only the mutants in source files that differ from the tip of the target, uncommitted and untracked files included, and the mutants covered by tests in a changed C# test file. The target is the first branch whose name or upstream name contains the text, else the first such tag, else a full 40-character commit id; `HEAD~1` and short ids are rejected. A changed file that is not C# below the test project selects all mutants |
| `break-at` / `-b` | Non-zero exit below this score (CI gate) |
| `--break-on-initial-test-failure` | Stop when the unmutated tests fail instead of going on |
| `-O` | Output folder |
| `--diag` | Verbose log, including the Buildalyzer project analysis |

## The project to mutate must be a direct reference

Stryker finds the source project only among the test project's **direct**
`ProjectReference`s (and assembly references). A project reached transitively
gives:

```
Could not find an assembly reference to a mutable assembly ... Will look into project references.
No project found, check settings and ensure project file is not corrupted.
Failed to analyze project builds. Stryker cannot continue.
```

Fix: add an explicit `<ProjectReference>` to the project you want to mutate in
the test csproj (harmless when it is already in the build closure), with a
comment saying why. `--diag` shows which projects were analysed.

## Making a run finish

1. Time the selected tests first: `dotnet test -c Release --filter "<same filter>"`.
   Total time is about mutants x covering-test time / concurrency.
2. Integration tests (Testcontainers, brokers, databases) under per-test
   coverage rerun for every mutant they cover; leave them out of a first pass
   and say the score is a lower bound for the fast tests only.
3. One source project per run. For several, run once per project with its own
   config and output folder.
4. On shared or noisy machines keep `concurrency` at 2-3 and raise
   `additional-timeout` (default 10,000 ms) or `timeout-ratio` (default 2), or CPU
   starvation shows up as false timeouts.

## Ignoring equivalent mutants in code

```csharp
// Stryker disable once Equality : loop steps by 1, < and != are equivalent
for (var i = 0; i < n; i++) { ... }

// Stryker disable all : diagnostics text only
...
// Stryker restore all
```

Mutator names: Arithmetic, Equality, Boolean, Logical, Assignment, Unary,
Update, Checked, Linq, String, StringMethod, Statement, Block, Bitwise, Initializer,
Conditional, Regex, NullCoalescing, Math, CollectionExpression. An unknown name only logs an
error and is treated as Statement, so the mutant you meant is still tested.

## Reading the report

`mutation-report.md` gives a per-file table; `mutation-report.json` (mutation
testing elements schema) has every mutant with `status`, `mutatorName`,
`location` and `replacement`. List survivors with:

```bash
jq -r '.files | to_entries[] | .key as $f | .value.mutants[]
  | select(.status=="Survived")
  | "\($f):\(.location.start.line)  \(.mutatorName)  \(.replacement)"' mutation-report.json
```

## Common mistakes

| Mistake | Fix |
|---|---|
| Crash in `ShellProgressBar` at the end, no report | The pseudo-terminal is at most 10 columns wide, size 0x0 included: redirect the output instead, or set `stty cols 200 rows 50` |
| `dotnet tool run dotnet-stryker --help` shows the help of `dotnet` | Put `--` before Stryker's arguments |
| Paths in config resolved wrong | They are relative to the cwd, run from the test project dir; `mutate` patterns are not, start them with `**/` |
| "No project found" | Add a direct ProjectReference to the mutated project |
| Run takes hours | Filter tests, narrow `mutate`, use `--since` |
| Initial test run fails | Fix or filter the failing tests first; mutants are meaningless on a red suite |
