# Handover 2026-11-19: performance skills research, installs and the Rogov book skill

This session did no work on the library. It researched agent skills, books and Microsoft Learn pages on .NET, SQL,
PostgreSQL, RabbitMQ and Redis performance, installed five skills, removed duplicate skills, and built one skill from a
book. Everything it changed is on this machine under the owner's home folder, outside the repository. This document is
the only repository change, and it sits on `feat/masstransit-wolverine-interop` only because the session ran in that
worktree. To resume the interop work, read `docs/handover-2026-11-19-interop-step3.md` instead.

## 1. What changed on the machine

### 1.1 Skills installed (global, for Claude Code)

Installed with `npx skills add <repo> -s <skill> -g -y -a claude-code` (skills CLI 1.9.0). All five landed as copies in
`C:\Users\TamásPrincz\.claude\skills`.

| Skill | Source | What it adds |
|---|---|---|
| `postgres` | `damusix/skills` | 104 reference files for PostgreSQL 14 to 18: row-lock matrix, `SKIP LOCKED` queues, HOT, autovacuum, WAL, checkpoints, partitioning, binary COPY, LISTEN/NOTIFY, pgmq/outbox. Its trigger is broad: it loads for any Postgres work. |
| `dotnet-threads-analysis` | `chrisnas/debuggingextensions` | Reading thread-pool and contention counters, lock ownership, deadlock procedure. |
| `dotnet-memory-analysis` | `chrisnas/debuggingextensions` | Heap investigation: gcdump diff, native against managed, gcroot. |
| `pvanalyze` | `managedcode/dotnet-skills` | Command-line analysis of a `.nettrace` file. The tool is v0.1.0. |
| `valkey` | `valkey-io/valkey-skills` | Seven server-side performance references for Valkey and Redis. Some details are Valkey-only. |

They were skimmed for scripts and download commands only (Markdown and manifest files; the only install commands are
`dotnet tool install` lines). Their content was not read in full. The `damusix/skills` repository's latest commit before
install was titled "fix: correct unsafe postgres skill guidance".

### 1.2 Duplicate skills removed from Claude Code

Rule applied: remove a standalone skill only when its `SKILL.md` is byte-identical to the copy in an enabled plugin and
that plugin skill is visible in the session.

- **20 unlinked** with `npx skills remove <names> -g -a claude-code -y`. Their copies in
  `C:\Users\TamásPrincz\.agents\skills` are untouched: `author-component`, `collect-user-input`,
  `coordinate-components`, `create-blazor-project`, `fetch-and-send-data`, `plan-ui-change`, `support-prerendering`,
  `use-js-interop`, `convert-blazor-server-to-webapp`, `dotnet-webapi`, `find-untested-sources`,
  `create-datadriven-aspnetcore`, `csharp-scripts`, `diagram-design`, `dotnet-blazor-components`,
  `dotnet-blazor-patterns`, `dotnet-cryptography`, `dotnet-performance-patterns`, `dotnet-trace-collect`, `dump-collect`.
- **8 real folders moved** to `C:\Users\TamásPrincz\.claude\skills-removed-2026-11-19`: `microbenchmarking`,
  `csharp-expert`, `csharp-refactoring`, `crap-score`, `run-tests`, `test-smell-detection`, `test-tagging`,
  `testability-obstacle`. To undo, move a folder back into `C:\Users\TamásPrincz\.claude\skills`.

Left alone:

- About 30 standalone skills whose content differs from the plugin copy, mostly older versions. Examples:
  `analyzing-dotnet-performance` (196 lines against the plugin's 214), `optimizing-ef-core-queries` (159 against 281),
  `vectorization`, `eval-performance`, `binlog-generation`, the `dotnet-test` set (`assertion-quality`,
  `coverage-analysis`, `grade-tests`, `test-anti-patterns`, `test-gap-analysis`, `platform-detection`,
  `detect-static-dependencies`), `messaging`, `tdd`, `code-review`, `find-skills`. Removing them means choosing the
  plugin version; that is the owner's decision.
- `microbenchmark`: it is specific to the dotnet/runtime repository, not a copy of `microbenchmarking`.
- `filter-syntax`, `docker-patterns`, `search-first`, `typesafe-ai`: the matching plugin copy is not visible or its
  plugin is not enabled.

### 1.3 Book downloaded and converted

Folder: `C:\Users\TamásPrincz\.claude\book-sources\postgresql-14-internals`

| File | Content |
|---|---|
| `postgresql_internals-14_en.pdf` | Egor Rogov, "PostgreSQL 14 Internals", 548 pages, 6.6 MB, from `https://edu.postgrespro.com/postgresql_internals-14_en.pdf`. |
| `postgresql_internals-14_en.markitdown.md` | The markitdown 0.1.5 output. Unusable: prose words are glued together and 8,387 characters are unreadable. Kept because the owner asked for a markitdown conversion. |
| `postgresql_internals-14_en.pymupdf.md` | The usable text: 153,649 words, 368 headings from the PDF outline, `<!-- page N -->` markers, no unreadable characters. |

The extraction script is `C:\Users\TamásPrincz\.claude\book-sources\tools\rogov_to_md.py` (PyMuPDF). The PDF stores
old-style digits and small capitals at private code points with a different offset per font; the script maps them back
per font. The italic digit mapping was checked against the PDF's internal page links, the others against known text
("Moscow, 2023", "in version 10 this directory got renamed"). Diagrams are not in the Markdown, and a few spaces after
commas are missing.

### 1.4 Skill built from the book

`rogov-postgresql-internals`, in `C:\Users\TamásPrincz\.agents\skills\rogov-postgresql-internals`, with a directory
junction from `C:\Users\TamásPrincz\.claude\skills\rogov-postgresql-internals` (Git Bash `ln -s` failed; the junction was
made with PowerShell `New-Item -ItemType Junction`).

| File | Content |
|---|---|
| `SKILL.md` | Core mental models, chapter index with page ranges, topic index. About 3,700 tokens. |
| `chapters/ch01-…` to `ch29-…` | One file per book chapter, about 48,700 words in total. Sections: Mechanisms, Key Concepts, Parameters and Defaults, Diagnostics, Worked Example, Anti-patterns, Applies to Queue Tables, Key Takeaways, Connects To. |
| `cheatsheet.md` | Symptom-to-action table, choice tables, PostgreSQL 14 defaults. |
| `patterns.md` | 20 techniques with when, how and trade-offs. |
| `glossary.md` | 64 terms with chapter numbers. |

How it was built: seven subagents each read one line range of the converted book and wrote its chapter files from a
shared brief, then returned a fixed hand-back (index, core, decision rules, thresholds, patterns, glossary, topics,
problems). The top-level files were assembled from the hand-backs.

Checked:

- All 106 parameter defaults in the chapter tables against the book text: 99 matched by script, 6 by hand, and
  `deduplicate_items = on` is marked as implied because the book only says it can be turned off.
- Both lock conflict matrices (chapter 12, relation locks; chapter 13, row locks). The text extraction lost the column
  positions and the agent reconstructed them; the mark positions read from the PDF (38 and 10 marks) match the tables.
- All 32 links in `SKILL.md` resolve, every chapter is indexed, and a hand scan found no external links other than the
  source URL, no commands and no odd characters.

Known limits:

- It describes PostgreSQL 14 only. `SKILL.md` points to the `postgres` skill for versions 15 to 18.
- The "Applies to Queue Tables" sections (26 chapters) are inference for outbox workloads, labelled as not the author's
  claim. Treat each as a hypothesis to measure.
- The chapter prose was not reviewed independently; only the numbers and tables above were verified.
- The book does not cover fast-path locking, the mechanics of bottom-up deletion inside the B-tree chapter, or the
  `synchronous_commit` levels beyond on and off, so the skill does not either.
- The agents reported about ten typos or inconsistencies in the book and worked around them without guessing.
- `cheatsheet.md` is about 200 tokens over the converter's 1,200-token target.
- The converter's `tools/scan_generated_skill.py` is missing from the installed `book-to-skill`, so its scan did not run.

## 2. Research results

Six subagents (Opus 5.5, medium effort) did the searching; the decisions were made in the main session. Install counts,
dates and contents come from the agents' reads and were not re-opened.

### 2.1 Skills considered and not installed

| Topic | Skill | Why not |
|---|---|---|
| PostgreSQL | `planetscale/database-skills@postgres` | Fetches its references from GitHub at run time; the name clashes with the damusix skill. Good compact operations content otherwise. |
| PostgreSQL | `supabase/agent-skills@supabase-postgres-best-practices` | Most popular (491K installs) but shallow; probably overlaps `anthropic-skills:postgres-patterns`. |
| PostgreSQL | `oakoss/agent-skills@postgres-tuning`, `jeffallan/claude-skills@postgres-pro` and `@database-optimizer`, `wshobson/agents@sql-optimization-patterns` | Overlap the damusix skill, or generic, or dated (PG 12 to 16, `pg_stat_bgwriter` checkpoint columns). |
| PostgreSQL | `timescale/pg-aiguide`, `neondatabase/agent-skills`, `clickhouse/agent-skills`, `grafana/skills`, the `github/awesome-copilot` PostgreSQL prompts | Product-bound or schema-design only. |
| .NET | `dotnet/skills@dotnet-aot-compat` | Optional: worth installing if the packages should be trim- and AOT-clean. |
| .NET | `richlander/dotnet-inspect@dotnet-inspect-performance` | Static triage of a built DLL; the tool is experimental. |
| .NET | `managedcode/dotnet-skills@diagnostics-mcp` and `@asynkron-profiler`, `novotnyllc/dotnet-artisan@dotnet-debugging` | Overlap `pvanalyze` or the chrisnas skills, or weak provenance. |
| RabbitMQ | `rabbitmq-master` (modra40), `rabbitmq-expert` (martinholovsky), `rabbitmq-docs` (cookiemonsterdev) | Python-based, pre-4.x advice such as lazy queues, config errors in the performance file. `rabbitmq-docs` is only a "cite the docs" discipline. |
| Redis | `upstash/skills@redis-best-practices` | Good measured batching numbers; skipped because Redis is not in the project and `valkey` covers server-side performance. |
| Redis | `redis/agent-skills@redis-docs-mcp` | Useful only with the redis.io docs MCP server. The upstream repository's other six new skills are AI-agent products. |
| Kafka | `confluentinc/agent-skills` | Java and Python clients only. |

No skills repository exists for rabbitmq, cloudamqp, MassTransit, nats-io or synadia-io (all returned 404). The registry
has nothing for "npgsql", "pganalyze" or "crunchydata".

### 2.2 Gaps no skill covers

1. Npgsql performance: batching, multiplexing, auto-prepare, binary COPY, pool sizing against PgBouncer, LISTEN
   connections.
2. RabbitMQ.Client 7 and RabbitMQ 4.x publish throughput: confirm tracking, channel reuse, quorum queues against streams,
   the AMQP 1.0 client's link credit and settlement, flow control and alarms.
3. Outbox and `SKIP LOCKED` queue tables as one playbook: batch claims, dead-tuple churn, HOT and fillfactor, partition
   rotation, keeping the xmin horizon free.
4. A/B decisions on a noisy machine: statistical gates, confidence intervals, repeated runs.
5. Low-overhead library telemetry (`Meter` cost on hot paths) and GC configuration for a hosted library.

### 2.3 Books ranked for conversion

First pass, in order:

1. "PostgreSQL 14 Internals" (Rogov, free). **Done**, see 1.4.
2. "Pro .NET Benchmarking" (Akinshin, Apress 2019, paid). Statistics, noise, change detection. Nothing installed covers
   this.
3. "SQL Performance Explained" / Use The Index, Luke (Winand, free web edition at use-the-index-luke.com). Fills the
   generic SQL tuning gap.
4. "PostgreSQL Query Optimization", 2nd ed. (Dombrovskaya, Apress 2024, paid). A procedure for reading plans.
5. RabbitMQ official documentation for 4.x (Quorum Queues, Streams, Confirms, Prefetch, Flow Control, Production
   Checklist, Monitoring). No RabbitMQ book covers 4.x.

Additions from the second pass, free ones first:

| Topic | Title | Access |
|---|---|---|
| Methodology | "Performance Analysis and Tuning on Modern CPUs", 2nd ed. (Bakhvalov, 2024) | Free, CC0: `https://github.com/dendibakh/perf-book/releases/tag/2.0_release` |
| PostgreSQL | pganalyze ebooks on autovacuum, log events, EXPLAIN, indexing | Free with email: `https://pganalyze.com/ebooks/tuning-postgres-autovacuum` |
| Databases | "Database Performance at Scale" (Apress Open Access, 2023) | Free, CC BY: `https://link.springer.com/book/10.1007/978-1-4842-9711-7` |
| .NET | Maoni Stephens' memory performance analysis document | Free: `https://github.com/Maoni0/mem-doc` |
| .NET | "How Async/Await Really Works" (Toub, 2023) | Free: `https://devblogs.microsoft.com/dotnet/how-async-await-really-works/` |
| .NET | dotnet/performance microbenchmark design guidelines | Free: `https://github.com/dotnet/performance/blob/main/docs/microbenchmark-design-guidelines.md` |
| Messaging | NATS docs and NATS by Example | Free: `https://docs.nats.io/nats-concepts/jetstream` |
| Messaging | "Making Sense of Stream Processing" (Kleppmann, 2016) | Free: `https://www.oreilly.com/data/free/stream-processing.csp` |
| Distributed | "Understanding Distributed Systems", 2nd ed. (Vitillo, 2022) | Paid |
| SQL | "Relational Database Index Design and the Optimizers" (Lahdenmäki, 2005) | Paid |
| PostgreSQL | "Just Use Postgres!" (Magda, Manning 2025), chapter 11 on Postgres as a message queue | Paid |
| Methodology | "Understanding Software Dynamics" (Sites, 2021) | Paid |

The installed `kokosa-dotnet-memory` skill is already built from the 2nd edition of "Pro .NET Memory Management". Skills
made from paid or copyrighted books stay private.

### 2.4 Microsoft Learn pages worth turning into skills

URLs were confirmed by search results, not by full fetches. Prefix `https://learn.microsoft.com` unless written out.

| Bundle | Pages | Gap it fills |
|---|---|---|
| `dotnet-runtime-config-knobs` | `/dotnet/core/runtime-config/garbage-collector`, `/dotnet/standard/garbage-collection/workstation-server-gc`, `/dotnet/core/runtime-config/compilation`, `/dotnet/core/deploying/ready-to-run` | Decision tables for DATAS, heap count, conserve memory, tiered PGO in a harness. `dotnet-gc-memory` covers behaviour, not the knobs. |
| `efcore-write-path-performance` | `/ef/core/performance/efficient-updating`, `/ef/core/saving/execute-insert-update-delete`, `/ef/core/performance/advanced-performance-topics`, `/ef/core/logging-events-diagnostics/interceptors`, `/ef/core/saving/concurrency` | `optimizing-ef-core-queries` is read-side only; the library ships an EF interceptor. |
| `dotnet-library-hot-path-rules` | `/dotnet/standard/memory-and-spans/memory-t-usage-guidelines`, `/dotnet/core/extensions/logging/library-guidance`, `/dotnet/standard/threading/managed-threading-best-practices`, `https://devblogs.microsoft.com/dotnet/configureawait-faq/`, `https://devblogs.microsoft.com/dotnet/understanding-the-whys-whats-and-whens-of-valuetask/` | Rules specific to library authors. Build it only from what the installed skills miss. |

Ranked lower: an Azure PostgreSQL tuning playbook (`/azure/postgresql/troubleshoot/how-to-autovacuum-tuning`,
`…/how-to-high-cpu-utilization`, `…/how-to-high-io-utilization`, `…/how-to-bulk-load-data`,
`/azure/postgresql/connectivity/concepts-connection-pooling-best-practices`), because the damusix skill covers the same
ground without the Azure-only parts; diagnostics playbooks (`/dotnet/core/diagnostics/debug-threadpool-starvation` and
its siblings), because the chrisnas skills cover them; and the outbox and inbox patterns
(`/azure/architecture/patterns/idempotent-consumer`, `…/competing-consumers`,
`/azure/architecture/databases/guide/transactional-out-box-cosmos`), because the owner wrote the library they describe.

## 3. Next steps

In the order I would take them. None is started.

1. **Try the new skills in a fresh session.** Ask a question that needs `rogov-postgresql-internals` chapter 13 or
   chapter 5 against the outbox claim query, and see whether it and `postgres` route correctly or collide.
2. **Read the five installed skills' `SKILL.md` files**, the `postgres` one first, since it loads on any Postgres work.
3. **Decide on the roughly 30 stale standalone skills** in 1.2: remove them in favour of the plugin copies, or keep them.
4. **Write the two skills nobody offers**: Npgsql performance (from the Npgsql docs and this repository's
   `docs/performance` measurements) and RabbitMQ 4.x publish throughput (from the rabbitmq.com docs listed in 2.3 and the
   RabbitMQ.Client 7 work in `docs/handover-2026-11-15.md`).
5. **Convert the next sources** with `book-to-skill`: Use The Index, Luke (a website, so it needs a crawl first), the
   pganalyze autovacuum ebook, then "Pro .NET Benchmarking" once the owner has the ebook.
6. **Build the three Microsoft Learn bundles** in 2.4 with `microsoft-docs:microsoft-skill-creator`, fetching each page
   in full first.
7. **Optional:** install `dotnet/skills@dotnet-aot-compat`.

Reusable pieces for steps 4 to 6: the per-chapter agent brief used for the Rogov skill lived in the session scratchpad
and may be gone; its structure is the section list in 1.4 plus the hand-back format in 1.4's "How it was built". The
PDF conversion approach (PyMuPDF, per-font code-point mapping, outline headings) is in `rogov_to_md.py`.

## 4. Not run, not checked

- No build and no test ran; no library, test or harness file changed.
- The installed skills' content was not read in full, and the candidate skills in 2.1 were read only by subagents.
- Whether `npx skills update` re-creates the 20 removed links was not checked.
- The Microsoft Learn pages were not fetched in full; lengths and details beyond the search excerpts are unconfirmed.
- Book facts marked "inferred" by the agents (page counts, ebook formats, chapter names of paid books) were not verified.
- These sources were named in the search brief but no agent reported on them: `microsoft/skills`, `anthropics/skills`,
  claudemarketplaces.com, claude-plugins.dev, skillsmp.com.
- The exa search service needed a sign-in and was not used. Firecrawl's daily allowance ran out during the last search.
- The Rogov skill's chapter prose was not reviewed line by line (see 1.4).
