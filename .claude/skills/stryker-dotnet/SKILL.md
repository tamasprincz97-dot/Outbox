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

Pass Stryker's own arguments after `--`; without it `dotnet tool run` swallows
`--help` and similar flags and prints its own help.

**No output without a terminal.** Stryker's console (Spectre) prints nothing when
stdout is not a TTY: an agent shell or CI step sees an empty result and exit 0.
Run it under a pseudo-terminal and read the log, and rely on file reporters:

```bash
TERM=dumb script -qec "stty cols 200 rows 50; dotnet tool run dotnet-stryker -- -f cfg.json" run.log >/dev/null
tr -d '\033' < run.log | tail -40
```

Leave `progress` out of `reporters` there. Under a pseudo-terminal with no width
the progress bar throws `ArgumentOutOfRangeException ... ShellProgressBar.ProgressBar.UpdateProgress`
after every mutant is tested, and the HTML/JSON reports are never written.
Setting `stty cols` is not a tested fix on its own; drop the reporter.

Reports land in `<output>/reports/mutation-report.{html,json,md}`; logs in
`<output>/logs/` with `-L` or `--diag`.

## Config skeleton (stryker-config.json)

Paths are relative to the **working directory**, not to the config file.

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
    "additional-timeout": 5000,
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
| `since` / `--since:main` | Mutate only files changed versus a commit |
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
   `additional-timeout`, or CPU starvation shows up as false timeouts.

## Ignoring equivalent mutants in code

```csharp
// Stryker disable once Equality : loop steps by 1, < and != are equivalent
for (var i = 0; i < n; i++) { ... }

// Stryker disable all : diagnostics text only
...
// Stryker restore all
```

Mutator names: Arithmetic, Equality, Boolean, Logical, Assignment, Unary,
Update, Checked, Linq, String, Statement, Block, Bitwise, Initializer,
Conditional, Regex, NullCoalescing, Math, Collection.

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
| Crash in `ShellProgressBar` at the end, no report | Remove the `progress` reporter in non-interactive runs |
| `dotnet stryker --help` prints nothing | Use a pty (`script`), and `dotnet tool run dotnet-stryker -- ...` |
| Paths in config resolved wrong | They are relative to the cwd, run from the test project dir |
| "No project found" | Add a direct ProjectReference to the mutated project |
| Run takes hours | Filter tests, narrow `mutate`, use `--since` |
| Initial test run fails | Fix or filter the failing tests first; mutants are meaningless on a red suite |
