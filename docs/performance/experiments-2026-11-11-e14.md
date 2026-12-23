# E14: STORAGE EXTERNAL and lz4 on the payload column (2026-11-11)

Status (2026-12-02): the `STORAGE EXTERNAL` saving below comes from rewriting a processed row. It applies only to rows the save updates: `MarkProcessed`, the rows above 2,000 stored payload bytes that `DeleteInline` marks, and retries. With `DeleteMessage`, the default since `8477393`, a processed row is deleted, not rewritten ([storage-layouts.md](../storage-layouts.md#completion-modes)).

The payload column (`content`, `bytea`) uses PostgreSQL's default storage, `EXTENDED`: when a row passes about 2 kB, the
server first tries to compress the value (pglz) and then moves it out of line into the TOAST table if the row is still too
large. The research notes proposed `STORAGE EXTERNAL` (out of line, never compressed by the server) for payloads the
application already compressed, and `COMPRESSION lz4` otherwise. E14 measures both against the default.

Harness: `benchmarks/Experiments/e14-payload-storage`. Measured on 2026-11-11 before the package split; the harness was
ported to the current packages on 2026-11-15 and builds, and was not rerun.

## Verdict

**Leave the column as it is.** Neither setting is a better default:

- Below about 2 kB per row, which is where the typical event is, all three settings store the same bytes and write the
  same WAL. `EXTERNAL` does nothing there.
- For compressible payloads above 2 kB, `EXTERNAL` doubles the table and the insert WAL.
- For payloads the application already compressed, `EXTERNAL` stores the same bytes as the default. What it saves is the
  server's failed compression attempt, and this host could not resolve that in throughput.
- `lz4` compressed JSON slightly worse than pglz here (1.90x against 2.06x at 16 kB) and no throughput difference could
  be resolved.

One real effect is worth knowing, though it is not a reason to change the default: a JSON payload of about 3 kB compresses
to under 2 kB, so `EXTENDED` keeps it **inside the row**, and marking the message processed then rewrites the payload
with the row (3,555 bytes of WAL per message). With `EXTERNAL` the payload is out of line and the same update writes
418 bytes. Over the message's whole life that is 27% less WAL (4,123 against 5,618 bytes), paid for with a table twice
the size. An application whose payloads sit in that 2 to 4 kB band and whose WAL volume matters can set it per column:

```sql
ALTER TABLE outbox.outbox_messages ALTER COLUMN content SET STORAGE EXTERNAL;
```

It applies to rows written afterwards. Under the Split layout the payload is never rewritten, so the question does not
arise there.

## Result

32 producers, 3 messages per commit, an 8 s write window, then the library's dispatcher (MarkProcessed, a publisher that
does nothing) for at most 10 s. Three rounds, arm order rotated. WAL and sizes are medians and do not vary between rounds;
rates are medians with the range of the three rounds.

"json" is an order with line items serialized by System.Text.Json. "random" is base64 of random bytes: a stand-in for a
payload the application already compressed. "Stored" is the average `pg_column_size` of the payload, "raw" its
`octet_length`, "table" is `pg_table_size` (heap and TOAST) per row after the write window.

| Kind | Payload | Arm | Write WAL, B/msg | Dispatch WAL, B/msg | Stored / raw, B | Table, B/row | Write, msg/s (range) | Dispatch, msg/s (range) |
|---|---:|---|---:|---:|---:|---:|---:|---:|
| json | 512 | extended | 874 | 1,248 | 604 / 600 | 684 | 17,969 (6,779 to 26,981) | 20,385 (9,765 to 36,729) |
| json | 512 | lz4 | 874 | 1,249 | 604 / 600 | 684 | 26,749 (8,132 to 27,139) | 36,270 (11,085 to 36,340) |
| json | 512 | external | 874 | 1,251 | 604 / 600 | 684 | 18,080 (8,616 to 25,814) | 24,437 (13,180 to 35,099) |
| json | 3,072 | extended | 2,063 | 3,555 | 1,790 / 3,139 | 2,050 | 22,292 (7,838 to 22,662) | 19,728 (5,407 to 22,941) |
| json | 3,072 | lz4 | 2,168 | 3,717 | 1,894 / 3,139 | 2,052 | 9,504 (7,372 to 15,004) | 24,587 (12,583 to 25,255) |
| json | 3,072 | external | 3,705 | 418 | 3,139 / 3,139 | 4,185 | 12,517 (8,265 to 20,737) | 9,927 (8,152 to 14,994) |
| json | 16,384 | extended | 8,891 | 421 | 7,975 / 16,458 | 8,923 | 10,876 (6,101 to 11,176) | 6,390 (4,382 to 6,522) |
| json | 16,384 | lz4 | 9,684 | 420 | 8,658 / 16,458 | 9,854 | 11,271 (9,335 to 11,756) | 9,318 (7,815 to 9,482) |
| json | 16,384 | external | 18,036 | 417 | 16,458 / 16,458 | 18,547 | 8,477 (5,032 to 8,747) | 7,237 (7,134 to 8,538) |
| random | 512 | extended | 818 | 1,149 | 549 / 545 | 631 | 18,497 (17,722 to 26,582) | 37,495 (15,257 to 37,722) |
| random | 512 | lz4 | 818 | 1,139 | 549 / 545 | 631 | 26,562 (25,029 to 26,637) | 36,824 (24,865 to 37,323) |
| random | 512 | external | 818 | 1,147 | 549 / 545 | 631 | 17,710 (10,694 to 26,934) | 37,395 (25,112 to 38,312) |
| random | 3,072 | extended | 3,871 | 419 | 3,299 / 3,299 | 4,184 | 19,396 (9,602 to 20,821) | 14,125 (11,157 to 16,153) |
| random | 3,072 | lz4 | 3,770 | 419 | 3,202 / 3,299 | 4,184 | 18,411 (15,142 to 20,817) | 15,408 (14,015 to 16,088) |
| random | 3,072 | external | 3,867 | 417 | 3,299 / 3,299 | 4,182 | 11,447 (11,252 to 20,931) | 16,045 (14,262 to 16,229) |
| random | 16,384 | extended | 19,231 | 417 | 17,651 / 17,651 | 18,795 | 8,168 (4,252 to 8,350) | 9,653 (9,180 to 9,672) |
| random | 16,384 | lz4 | 18,579 | 420 | 16,991 / 17,651 | 18,698 | 4,685 (4,338 to 8,673) | 6,322 (5,057 to 6,681) |
| random | 16,384 | external | 19,243 | 417 | 17,651 / 17,651 | 18,811 | 8,404 (1,847 to 8,680) | 8,930 (7,443 to 9,211) |

Reading:

- **The byte counts are the result.** They are the same in every round.
- **The rates cannot rank the arms.** The 512-byte cells are the control: the three arms store identical rows there, yet
  their medians differ by up to 1.8x and single runs by 4x. That is the host (see the limits), so no rate difference in
  this table is evidence for or against a setting.
- A dispatch update of an inline payload costs WAL in proportion to the payload: 1,248 bytes at 512 B, 3,555 bytes at
  3 kB compressed inline. Once the payload is out of line the update costs about 420 bytes whatever its size.

## Method

- One PostgreSQL 17.11 container (Testcontainers) for the whole run, with `fsync=on`, `synchronous_commit=on` and
  `full_page_writes=on`.
- Each run sets the column (`SET STORAGE EXTENDED` with `SET COMPRESSION pglz` or `lz4`, or `SET STORAGE EXTERNAL`),
  truncates the table and runs `CHECKPOINT`.
- Write: closed loop, the default Array writer, 256 different pre-built events per cell, 2 s warm-up, 8 s window. WAL is
  the `pg_current_wal_lsn` difference over the window divided by the messages committed in it.
- Sizes are read after the write window, before dispatch.
- Dispatch: after another `CHECKPOINT`, `OutboxPipeline.DispatchAsync` with the default options in a loop until the table
  is empty or 10 s have passed.

Environment: Windows 11 (10.0.26200), AMD64 Family 26 Model 68, 24 logical cores, .NET 10.0.10, workstation GC, Docker
Desktop on WSL2, `shared_buffers=128MB`, `default_toast_compression=pglz`.

## What limits the result

- **One noisy host.** Slow periods of tens of seconds hit single runs, as in E13. Three rounds are not enough to average
  them out, which is why the rates are reported with their range and not interpreted.
- **Compression CPU was not isolated.** The saving `EXTERNAL` should bring for already compressed payloads is server CPU,
  and nothing here measures it apart from throughput. Measured on 2026-12-22 in
  [E20](options.md#payload-column-compression): for JSON of 3 KB and more, pglz takes most of the insert statement's time.
- **Synthetic payloads.** Real JSON compresses differently; the 2 kB threshold does not move, the ratio does.
- **SingleTable only.**

## Reproduce

```bash
dotnet run -c Release --project benchmarks/Experiments/e14-payload-storage -- --rounds 3
```

Options: `--producers`, `--per-tx`, `--seconds`, `--warmup`, `--drain`, `--sizes 512,3072,16384`, `--kinds json,random`,
`--rounds`, `--image`. Each run writes `results/<stamp>/summary.md` and `raw.csv` (not tracked).
