# Installed skills

Project skills for Claude Code. Each folder holds a `SKILL.md`; Claude loads one when its description matches the task. Project rules (`CLAUDE.md`, `.claude/rules/`) win over a skill when they disagree, for example: no `ConfigureAwait(false)` in library code, xUnit 2 (not MSTest), and the owner runs long benchmarks.

Copied on 2026-11-12 without changes, except that `evals/` folders were left out. To update, re-copy from the source at a newer commit.

| Skill | Source (commit) | License |
|---|---|---|
| analyzing-dotnet-performance, microbenchmarking, dotnet-trace-collect | dotnet/skills `plugins/dotnet-diag` (96c3d68) | MIT |
| vectorization | dotnet/skills `plugins/dotnet-advanced` (96c3d68) | MIT |
| csharp-expert | dotnet/skills `plugins/dotnet` (96c3d68) | MIT |
| test-anti-patterns, assertion-quality, test-smell-detection, test-gap-analysis | dotnet/skills `plugins/dotnet-test` (96c3d68) | MIT |
| type-design-performance, csharp-concurrency-patterns, api-design, serialization, database-performance, efcore-patterns, testcontainers-integration-tests, dotnet-slopwatch, opentelemetry-net-instrumentation | Aaronontheweb/dotnet-skills (5ca5db8) | MIT |
| supabase-postgres-best-practices | supabase/agent-skills (c9be0e9) | MIT |
| design-postgres-tables | timescale/pg-aiguide (c39008a) | Apache-2.0 |
| confluent-tuning-advisor | confluentinc/agent-skills (e127e02) | Apache-2.0 |
| nats | kaustavdm/nats-skill (cbdda37) | MIT |
| software-design-philosophy, ddia-systems, release-it | wondelai/skills (d8d5d75) | MIT |
| rabbitmq-publishing | written for this repository | — |
| ponytail, ponytail-review, ponytail-audit, ponytail-debt, ponytail-gain, ponytail-help | dietrichgebert/ponytail `skills/` (96608e0); hooks and status line not installed | MIT |
| graphify | PyPI `graphifyy` 0.9.106, the `skill.md` packaged with it (matches the CLI); needs the `graphify` CLI: `uv tool install graphifyy==0.9.106` | Apache-2.0 or MIT |
| unlazy | Leonxlnx/unlazy (1667149), with `scripts/`, `references/`, `templates/`; scripts need Node 18+; the optional Stop hook (`scripts/install-hooks.mjs`) not installed | MIT |
| archify | tt-a1i/archify `archify/` (7e45f36), tests left out; scripts need Node 18+ | Apache-2.0 or MIT |
| Matt Pocock: ask-matt, codebase-design, matt-code-review, diagnosing-bugs, domain-modeling, grill-with-docs, implement, implement-spec, improve-codebase-architecture, pr, prototype, research, retro, setup-matt-pocock-skills, tdd, to-spec, to-tickets, triage, wayfinder, wizard, grill-me, grilling, handoff, teach, to-questionnaire, wait-what, writing-for-agents | mattpocock/skills `skills/engineering`, `skills/productivity` (4ae2317). `code-review` renamed to `matt-code-review` so it does not shadow the built-in `/code-review` | MIT |
| Superpowers: brainstorming, writing-plans, executing-plans, subagent-driven-development, dispatching-parallel-agents, systematic-debugging, verification-before-completion, requesting-code-review, receiving-code-review, using-git-worktrees, finishing-a-development-branch, writing-skills, using-superpowers, diagnosing-superpowers | obra/superpowers `skills/` (22f0b46); the SessionStart hook not installed | MIT |
