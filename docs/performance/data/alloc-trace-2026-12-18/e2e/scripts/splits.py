"""Prints two markdown tables from <arm>.analysis.md files: owner shares and path B/msg (all owners).

usage: python splits.py <analysis.md>...
"""
import re, sys

OWN = ['library', '3rd-party<-library', '3rd-party (no caller)', 'harness: payload decode (Validate)', 'harness',
       '3rd-party<-harness', 'BCL/runtime only']
own_rows, path_rows = [], []
for p in sys.argv[1:]:
    arm = re.sub(r'\.analysis\.md$', '', p.replace('\\', '/').split('/')[-1])
    text = open(p, encoding='utf-8').read()
    head = text.splitlines()[:2]
    win = re.search(r'window ([\d.]+) s', head[0]).group(1)
    counts = re.search(r'produced ([\d,]+), dispatched ([\d,]+), consumed ([\d,]+)', head[1]).groups()
    whole = re.search(r'Whole process: ([\d,]+) B per produced message, ([\d,]+) B per consumed', head[1]).groups()
    og = re.search(r'#### Owner groups\n\n(.*?)\n\n', text, re.S).group(1)
    share = {}
    for line in og.splitlines()[2:]:
        c = [x.strip() for x in line.strip('|').split('|')]
        share[c[1]] = c[2]
    own_rows.append(f'| {arm} | {win} s | {counts[0]} / {counts[1]} / {counts[2]} | {whole[0]} / {whole[1]} | '
                    + ' | '.join(share.get(o, '0.0%') for o in OWN) + ' |')
    ps = re.search(r'#### Path split.*?\n\n(.*?)\n\n', text, re.S).group(1)
    cells = {}
    for line in ps.splitlines()[2:]:
        c = [x.strip() for x in line.strip('|').split('|')]
        cells[c[0]] = f'{c[4]} ({c[1]})'
    path_rows.append(f'| {arm} | ' + ' | '.join(cells.get(k, '') for k in ('write', 'dispatch', 'inbox', 'unattributed')) + ' |')

print('| Arm | Trace window | Window messages produced / dispatched / consumed | Whole process B per produced / per consumed message | '
      + ' | '.join(OWN) + ' |')
print('|' + '---|' * (4 + len(OWN)))
print('\n'.join(own_rows))
print()
print('| Arm | Write B/msg (share) | Dispatch B/msg (share) | Inbox B/msg (share) | Unattributed B/msg (share) |')
print('|---|---|---|---|---|')
print('\n'.join(path_rows))
