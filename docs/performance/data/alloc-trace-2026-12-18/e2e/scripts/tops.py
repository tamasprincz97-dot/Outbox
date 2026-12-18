"""Prints, per <arm>.analysis.md, the top 5 types and the top library call sites (owner library or 3rd-party<-library).

usage: python tops.py <n_sites> <analysis.md>...
"""
import re, sys

n = int(sys.argv[1])
for p in sys.argv[2:]:
    arm = re.sub(r'\.analysis\.md$', '', p.replace('\\', '/').split('/')[-1])
    text = open(p, encoding='utf-8').read()
    types = re.search(r'#### Top \d+ allocated types\n\n(.*?)\n\n', text, re.S).group(1).splitlines()[2:7]
    sites = re.search(r'#### Top \d+ allocating call sites.*?\n\n(.*?)\n\n', text, re.S).group(1).splitlines()[2:]
    print(f'### {arm}\n\nTop types (share, B/msg):\n')
    for line in types:
        c = [x.strip() for x in line.strip('|').split('|')]
        print(f'- {c[1]}: {c[2]}, {c[3]}')
    print('\nTop library-attributable call sites (owner, site, share, B/msg):\n')
    k = 0
    for line in sites:
        c = [x.strip() for x in line.strip('|').split('|')]
        if c[1] in ('library', '3rd-party<-library') and k < n:
            k += 1
            print(f'- {c[1]}: `{c[2]}`: {c[3]}, {c[4]}')
    print()
