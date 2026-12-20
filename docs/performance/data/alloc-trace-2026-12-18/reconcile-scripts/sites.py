"""Step 1b: attribute every sampled stack of every arm. Raw tick weights and tick counts, no scaling.

usage: python sites.py <data dir> [work dir]   writes sites.json to the work dir, by default this folder

Window counts and window status come from review/windows.csv. The stage is decided from the full stack, before anything is
divided. analyze.py's owner and path rules apply, with two corrections:
  - If the nearest Princz frame is the EF Core inbox, the stage is inbox. analyze.path reads the SaveChanges of the inbox
    commit as the write path.
  - If the first non-BCL frame is DotNext's PoolingArrayBufferWriter and AddOutboxMessage is on the stack, the bytes are
    payload growth of the library's unit of work: stage write, caused by the library. With JSON, the harness's generated
    serialize handler is the nearer caller. It stays in `caller`, and `site` names the allocating package.
"""
import collections, csv, json, os, sys

STATUSES = ('usable', 'diagnostic', 'invalid')


def load_windows(path):
    """windows.csv as {arm: window}; raises ValueError on a malformed window."""
    windows = {}
    with open(path, encoding='utf-8', newline='') as f:
        for r in csv.DictReader(f):
            try:
                w = dict(status=r['window_status'], counter=int(r['counter']), weight=int(r['weights']), ticks=int(r['ticks']),
                         counts=dict(write=int(r['produced']), dispatch=int(r['dispatched']), inbox=int(r['consumed'])))
            except (KeyError, TypeError, ValueError) as e:
                raise ValueError(f"{r.get('arm')}: malformed window ({e!r})") from e
            if w['status'] not in STATUSES or min(w['counter'], w['weight'], w['ticks'], *w['counts'].values()) <= 0:
                raise ValueError(f"{r['arm']}: malformed window {w}")
            windows[r['arm']] = w
    return windows


def attribute(A, frames):
    """(stage, owner, site, caller, nearest library frame) of one stack, leaf first. A is the analyze module."""
    owner, site = A.classify(frames)
    stage = A.path(frames)
    first = next((f for f in frames if not A.BCL.match(f)), '')
    library = next((f for f in frames if A.LIB.match(f)), '')
    caller = next((f for f in frames if A.LIB.match(f) or A.HARNESS.match(f)), '')
    # No arm uses the EF outbox writer, so EF work that lost its callers at an await is inbox work too.
    if 'EFCoreInbox' in library or not caller and any('EntityFrameworkCore' in f for f in frames):
        stage = 'inbox'
    elif 'PoolingArrayBufferWriter' in first and any('AddOutboxMessage' in f for f in frames):
        stage, owner = 'write', '3rd-party<-library'
    return stage, owner, site, A.short(caller), A.short(library)


def main(data, work=os.path.dirname(os.path.abspath(__file__))):
    sys.path.insert(0, os.path.join(data, 'e2e', 'scripts'))
    import analyze as A
    out = {}
    for arm, window in load_windows(os.path.join(data, 'review', 'windows.csv')).items():
        path = os.path.join(data, 'e2e', 'stacks', arm + '.stacks.tsv')
        if not os.path.exists(path):  # the follow-up runs of the review are not part of this ledger
            continue
        meta, weights, ticks = {}, collections.Counter(), collections.Counter()
        with open(path, encoding='utf-8') as f:
            for line in f:
                x = line.rstrip('\n').split('\t')
                if line.startswith('#'):
                    x[0] = x[0][1:]
                    meta = dict(zip(x[::2], x[1::2]))
                    continue
                key = (*attribute(A, x[3:]), x[2])
                weights[key] += int(x[0])
                ticks[key] += int(x[1])
        found = (int(meta['counter_alloc_bytes']), weights.total(), ticks.total())
        if found != (window['counter'], window['weight'], window['ticks']):
            raise ValueError(f'{arm}: stacks {found} do not match windows.csv {window}')
        out[arm] = dict(window=window, rows=[
            dict(zip(('stage', 'owner', 'site', 'caller', 'library', 'type'), k), weight=w, ticks=ticks[k])
            for k, w in sorted(weights.items(), key=lambda kv: (-kv[1], kv[0]))])
    json.dump(out, open(os.path.join(work, 'sites.json'), 'w'), indent=0)


if __name__ == '__main__':
    main(*sys.argv[1:])
