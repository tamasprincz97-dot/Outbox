# Mutation testing (Stryker.NET)

Stryker.NET is pinned as a local tool in `dotnet-tools.json` (`dotnet tool restore`).
The skills `.claude/skills/mutation-testing` and `.claude/skills/stryker-dotnet`
describe the method and the tool.

## Run the core project

```bash
cd Princz.Outbox.Test
TERM=dumb script -qec "stty cols 200 rows 50; dotnet tool run dotnet-stryker -- -f ../mutation/stryker-core.json -O ../mutation/StrykerOutput --skip-version-check" ../mutation/core-run.log >/dev/null
```

`script` gives Stryker a terminal; without one it prints nothing. The report is in
`mutation/StrykerOutput/reports/mutation-report.{html,json,md}`.

## Scope of `stryker-core.json`

- Mutates `Princz.Outbox` only (dispatcher, hosted services, options, serializer, type registry).
- Runs only the test classes that need no container (the `test-case-filter`, 26 classes,
  238 tests, about 15 s). A class belongs there when its constructor takes no fixture and
  it starts no container; check by reading the class, not by grepping for words.
  Code that only the PostgreSQL, RabbitMQ, Kafka or NATS tests reach shows as *no coverage* or *survived*, so the score is a lower bound for the fast tests, not the
  strength of the whole suite.
- The test project lists `Princz.Outbox` as a direct `ProjectReference` because Stryker.NET
  looks for the project to mutate among direct references only.

To mutate another project, copy the config, change `project`, and make sure the test
project references that project directly.
