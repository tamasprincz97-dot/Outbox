"""Checks of merge.py, sites.py, match.py and reconcile.py. Plain asserts, no framework: python test_ledger.py

The synthetic cases run both scripts on a small data folder in a temporary directory. The replay
case runs them on the archived stacks and compares raw weights with review/diagnostics.csv, which audit.py computes itself.
The rebuild cases run the whole pipeline in a temporary directory and compare it with the committed files.
"""
import csv, json, os, re, shutil, subprocess, sys, tempfile

HERE = os.path.dirname(os.path.abspath(__file__))
DATA = os.path.dirname(HERE)
PRODUCED, DISPATCHED, CONSUMED, COUNTER = 1000, 500, 250, 8_000_000

EF_COMMIT = 'Princz.Outbox.Persistence.EFCore.EFCoreInboxRepository`1+ProcessingSession+<CommitAsync>d__12[System.__Canon].MoveNext()'
RESIZE = 'DotNext.Buffers.PoolingArrayBufferWriter`1[System.Byte].Resize(int32)'
ADD = 'Princz.Outbox.Persistence.Npgsql.NpgsqlArrayOutboxUnitOfWork.AddOutboxMessage(!!0)'
PRODUCER = 'Outbox.EndToEnd.Program+<CommitGroupAsync>d__45.MoveNext()'
HARNESS = (900_000, 9, 'System.String', PRODUCER)
# arm -> stacks as (weight, ticks, type, frame, frame, ...), leaf first
STACKS = {
    'ef': [HARNESS,
           (700_001, 7, 'System.Object[]', 'Microsoft.EntityFrameworkCore.DbContext+<SaveChangesAsync>d__63.MoveNext()', EF_COMMIT),
           (100_000, 1, 'System.Object', 'Microsoft.EntityFrameworkCore.Storage.RelationalTransaction+<CommitAsync>d__17.MoveNext()', EF_COMMIT)],
    'ef-detached': [HARNESS,
                    (400_001, 4, 'System.Object[]', 'Microsoft.EntityFrameworkCore.ChangeTracking.Internal.StateManager+<SaveChangesAsync>d__107.MoveNext()',
                     'System.Threading.ThreadPoolWorkQueue.Dispatch()')],
    'json': [HARNESS,
             (500_003, 3, 'System.Byte[]', RESIZE,
              'Outbox.EndToEnd.BenchmarkJsonContext.BenchmarkEventSerializeHandler(class System.Text.Json.Utf8JsonWriter)',
              'Princz.Outbox.SystemTextJsonOutboxSerializer.Serialize(!!0)', ADD, PRODUCER)],
    'msgpack': [HARNESS,
                (300_007, 2, 'System.Byte[]', 'System.GC.AllocateUninitializedArray(int32,bool)', RESIZE, 'MessagePack.BufferWriter.EnsureMore(int32)',
                 'Princz.Outbox.Serialization.MessagePack.MessagePackOutboxSerializer.Serialize(!!0)', ADD, PRODUCER)],
    'async': [HARNESS,
              (200_011, 2, 'SomeClient.Frame', 'SomeClient.Connection+<SendAsync>d__1.MoveNext()', 'System.Threading.ThreadPoolWorkQueue.Dispatch()'),
              (100_003, 1, 'SomeClient.Frame', 'SomeClient.Connection.Publish()', 'Princz.Outbox.OutboxDispatcher+<DispatchAsync>d__17.MoveNext()')],
    'broken-window': [HARNESS, (700_001, 7, 'System.Object[]', 'Microsoft.EntityFrameworkCore.DbContext+<SaveChangesAsync>d__63.MoveNext()', EF_COMMIT)],
}
FIELDS = 'arm,window_status,ticks,weights,counter,produced,dispatched,consumed'.split(',')


def python(*args):
    p = subprocess.run([sys.executable, '-B', *args], capture_output=True, text=True)
    if p.returncode:
        raise RuntimeError(p.stderr)


def run(data, work):
    for script in ('sites.py', 'match.py'):
        python(os.path.join(HERE, script), data, work)
    with open(os.path.join(work, 'match.json'), encoding='utf-8') as f:
        return json.load(f)


def ledger(**change):
    """match.json of the synthetic arms; `change` overrides fields of the json arm's window."""
    with tempfile.TemporaryDirectory() as d:
        for folder in ('e2e/scripts', 'e2e/stacks', 'review'):
            os.makedirs(os.path.join(d, folder))
        shutil.copy(os.path.join(DATA, 'e2e', 'scripts', 'analyze.py'), os.path.join(d, 'e2e', 'scripts'))
        with open(os.path.join(d, 'review', 'windows.csv'), 'w', encoding='utf-8', newline='') as f:
            w = csv.DictWriter(f, FIELDS)
            w.writeheader()
            for arm, rows in STACKS.items():
                r = dict(zip(FIELDS, (arm, 'invalid' if arm == 'broken-window' else 'usable', sum(x[1] for x in rows),
                                      sum(x[0] for x in rows), COUNTER, PRODUCED, DISPATCHED, CONSUMED)))
                w.writerow(r | change if arm == 'json' else r)
        for arm, rows in STACKS.items():
            with open(os.path.join(d, 'e2e', 'stacks', arm + '.stacks.tsv'), 'w', encoding='utf-8') as f:
                f.write(f'#window_ms\t60000\tcounter_alloc_bytes\t{COUNTER}\n')
                f.writelines('\t'.join(map(str, x)) + '\n' for x in rows)
        return run(d, d)


def pick(arm, **where):
    """Rows of an arm as [weight, ticks, B/message] summed, B/message None when no row has one."""
    rows = [r for r in arm['rows'] if all(r[k] == v for k, v in where.items())]
    values = [r['bytesPerMessage'] for r in rows if r['bytesPerMessage'] is not None]
    return sum(r['weight'] for r in rows), sum(r['ticks'] for r in rows), sum(values) if values else None


def close(a, b):
    assert a is not None and abs(a - b) < 1e-6, (a, b)


def expected(arm, weight, count):
    return COUNTER * weight / sum(x[0] for x in STACKS[arm]) / count


def test_ef_commit_is_inbox_work():
    arm = ledger()['ef']
    weight, ticks, value = pick(arm, id='IN-33', stage='inbox')
    assert (weight, ticks) == (800_001, 8)
    close(value, expected('ef', 800_001, CONSUMED))  # one denominator for both halves of the commit
    assert pick(arm, linked=True, stage='write')[0] == 0


def test_ef_work_without_a_caller_is_inbox_work():
    arm = ledger()['ef-detached']
    weight, ticks, value = pick(arm, stage='inbox', linked=False)
    assert (weight, ticks) == (400_001, 4)
    close(value, expected('ef-detached', 400_001, CONSUMED))


def growth(arm, weight, ticks, caller):
    got = pick(arm, id='WN-16', stage='write', linked=True)
    assert got[:2] == (weight, ticks), got
    row = next(r for r in arm['rows'] if r['id'] == 'WN-16')
    assert 'PoolingArrayBufferWriter' in row['site'] and caller in row['caller'], row
    return got[2]


def test_json_growth_is_library_write_work():
    close(growth(ledger()['json'], 500_003, 3, 'BenchmarkEventSerializeHandler'), expected('json', 500_003, PRODUCED))


def test_messagepack_growth_is_library_write_work():
    close(growth(ledger()['msgpack'], 300_007, 2, 'MessagePackOutboxSerializer'), expected('msgpack', 300_007, PRODUCED))


def test_unmatched_continuation_stays_visible():
    arm = ledger()['async']
    assert pick(arm, bucket='unmatched', linked=False)[:2] == (200_011, 2)
    assert pick(arm, bucket='unmatched', linked=True)[:2] == (100_003, 1)
    assert pick(arm, bucket='matched')[0] == 0


def test_invalid_window_has_no_value_per_message():
    arm = ledger()['broken-window']
    assert arm['window']['status'] == 'invalid'
    assert pick(arm, id='IN-33') == (700_001, 7, None)
    assert all(r['bytesPerMessage'] is None for r in arm['rows'])


def test_malformed_window_is_refused():
    for change in (dict(produced=0), dict(consumed=''), dict(window_status='fine'), dict(weights=1), dict(ticks=1)):
        try:
            ledger(**change)
        except RuntimeError as e:
            assert 'ValueError' in str(e), e
        else:
            raise AssertionError(f'accepted {change}')


def test_weight_is_conserved():
    for name, arm in ledger().items():
        assert sum(arm['buckets'].values()) == sum(r['weight'] for r in arm['rows']) == sum(x[0] for x in STACKS[name]), name


def test_replay_agrees_with_the_audit():
    with open(os.path.join(DATA, 'review', 'diagnostics.csv'), encoding='utf-8', newline='') as f:
        audit = {(r['arm'], r['group']): (int(r['weight']), int(r['ticks'])) for r in csv.DictReader(f)}
    get = lambda arm, group: audit.get((arm, group), (0, 0))
    with tempfile.TemporaryDirectory() as d:
        result = run(DATA, d)
    assert len(result) == 10
    for name, arm in result.items():
        assert pick(arm, linked=True, stage='dispatch')[:2] == get(name, 'legacy-linked-dispatch'), name
        assert pick(arm, id='WN-16')[:2] == get(name, 'resize-in-add'), name
        assert pick(arm, id='IN-33')[:2] == get(name, 'EF-commit'), name
        for k in (0, 1):  # legacy write work, minus the EF commit, plus the growth filed under the harness
            assert pick(arm, linked=True, stage='write')[k] == (get(name, 'legacy-linked-write')[k] - get(name, 'EF-commit-originally-write')[k]
                                                                + get(name, 'resize-3rd-party<-harness')[k]), name
    close(round(pick(result['rabbit-ef'], id='IN-33')[2], 2), 10524.42)


def text(*path):
    with open(os.path.join(*path), encoding='utf-8') as f:  # universal newlines: a Windows checkout has CRLF
        return f.read()


def rebuild(data, work):
    """reconcile.py on a data folder that only holds what it reads; returns the tables by name."""
    os.makedirs(os.path.join(data, 'review'), exist_ok=True)
    shutil.copy(os.path.join(DATA, 'review', 'process.csv'), os.path.join(data, 'review'))
    shutil.copy(os.path.join(DATA, 'reconcile.md'), data)
    python(os.path.join(HERE, 'reconcile.py'), data, work)
    return dict(s.split('\n', 1) for s in re.split(r'^### ', text(work, 'tables.md'), flags=re.M)[1:])


def test_merge_ignores_the_file_order():
    shuffled = ("import glob, random, runpy, sys; listed = glob.glob; seed = random.Random(int(sys.argv.pop(1)))\n"
                "glob.glob = lambda *a, **k: (lambda x: seed.sample(x, len(x)))(sorted(listed(*a, **k)))\n"
                "sys.argv = sys.argv[1:]; runpy.run_path(sys.argv[0], run_name='__main__')")
    results = set()
    for seed in range(5):
        with tempfile.TemporaryDirectory() as d:
            python('-c', shuffled, str(seed), os.path.join(HERE, 'merge.py'), DATA, d)
            results.add(text(d, 'inventory_raw.json'))
    assert len(results) == 1, f'{len(results)} different inventories'
    merged = {e['id']: e for e in json.loads(results.pop())['entries']}
    assert merged['DL-09']['frequency'] == 'per-period'
    assert [(x['id'], x['frequency']) for x in merged['DL-09']['duplicates']] == [('G1-02', 'per-poll')]  # the conflict stays visible


def test_rebuild_gives_the_committed_files_and_diagnostics_do_not_rank():
    with tempfile.TemporaryDirectory() as data, tempfile.TemporaryDirectory() as work:
        python(os.path.join(HERE, 'merge.py'), DATA, work)
        windows = run(DATA, work)
        before = rebuild(data, work)
        for name in ('inventory.json', 'reconcile.md'):
            assert text(data, name) == text(DATA, name), f'{name} is not what the scripts build'
        assert re.search(r'^\| rabbit-ef \| usable \| inbox \| not modelled \|', before['RECON'], re.M)

        diagnostic = [a for a in windows if windows[a]['window']['status'] == 'diagnostic']
        assert diagnostic == ['amqp10', 'rabbit'], diagnostic
        for arm in diagnostic:
            for row in windows[arm]['rows']:
                if row['bytesPerMessage'] is not None:
                    row['bytesPerMessage'] *= 10
        with open(os.path.join(work, 'match.json'), 'w', encoding='utf-8') as f:
            json.dump(windows, f)
        after = rebuild(data, work)
        changed = {name for name in before if before[name] != after[name]}
        assert changed == {'RECON-diagnostic', 'PERID'}, changed
        column = lambda t, n: [r.split(' | ')[n] for r in t.splitlines() if r.startswith('| ')]
        assert column(before['PERID'], 4) == column(after['PERID'], 4)  # only the diagnostic column moved


if __name__ == '__main__':
    failed = 0
    for name, test in [(k, v) for k, v in globals().items() if k.startswith('test_')]:
        try:
            test()
            print('ok  ', name)
        except Exception as e:
            failed += 1
            print('FAIL', name, f'{type(e).__name__}: {str(e).strip().splitlines()[-1] if str(e).strip() else ""}')
    sys.exit(1 if failed else 0)
