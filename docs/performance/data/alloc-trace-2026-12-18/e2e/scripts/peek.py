import json, sys
r = json.load(open(sys.argv[1]))['report']
keys = sys.argv[2:] or None
for k, v in r.items():
    s = json.dumps(v)
    if keys and not any(x.lower() in k.lower() for x in keys):
        continue
    print(k, '=', s[:700])
