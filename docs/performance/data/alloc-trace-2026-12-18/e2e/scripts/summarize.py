"""Reads <arm>.analysis.md files and prints one markdown table of library-attributable bytes per message.

usage: python summarize.py <analysis.md>...
Library-attributable = owner 'library' plus owner '3rd-party<-library', per path (write, dispatch, inbox), each divided by
that path's message count, as analyze.py computed them. Also prints the whole-process figure and the harness share.
"""
import re, sys

rows = []
for p in sys.argv[1:]:
    arm = re.sub(r'\.analysis\.md$', '', p.replace('\\', '/').split('/')[-1])
    text = open(p, encoding='utf-8').read()
    whole = float(re.search(r'Whole process: ([\d,]+) B per produced', text).group(1).replace(',', ''))
    po = re.search(r'#### Path x owner.*?\n\n(.*?)\n\n', text, re.S).group(1)
    cell = {}
    for line in po.splitlines()[2:]:
        c = [x.strip() for x in line.strip('|').split('|')]
        cell[(c[0], c[1])] = float(c[3].replace(',', ''))
    og = re.search(r'#### Owner groups\n\n(.*?)\n\n', text, re.S).group(1)
    share = {}
    for line in og.splitlines()[2:]:
        c = [x.strip() for x in line.strip('|').split('|')]
        share[c[1]] = float(c[2].rstrip('%'))
    lib = {pth: cell.get((pth, 'library'), 0) + cell.get((pth, '3rd-party<-library'), 0) for pth in ('write', 'dispatch', 'inbox')}
    own = {pth: cell.get((pth, 'library'), 0) for pth in ('write', 'dispatch', 'inbox')}
    harness = share.get('harness: payload decode (Validate)', 0) + share.get('harness', 0) + share.get('3rd-party<-harness', 0)
    rows.append((arm, whole, own, lib, sum(lib.values()), share.get('harness: payload decode (Validate)', 0), harness,
                 share.get('3rd-party (no caller)', 0)))

print('| Arm | Whole process B/msg (trace window) | Library code: write / dispatch / inbox | Library + 3rd-party called by library: write / dispatch / inbox | Library-attributable total B/msg | Payload decode share | All harness share | 3rd-party no caller share |')
print('|---|---|---|---|---|---|---|---|')
for arm, whole, own, lib, tot, dec, har, nc in rows:
    print(f'| {arm} | {whole:,.0f} | {own["write"]:,.0f} / {own["dispatch"]:,.0f} / {own["inbox"]:,.0f} | '
          f'{lib["write"]:,.0f} / {lib["dispatch"]:,.0f} / {lib["inbox"]:,.0f} | {tot:,.0f} | {dec:.1f}% | {har:.1f}% | {nc:.1f}% |')
