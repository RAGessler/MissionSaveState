"""Compare state dumps: before.json before2.json after.json after2.json.
Reports fields that were steady before the save and hold a different steady value after the load."""
import collections, json, sys
a, b, c, d = (json.load(open(p, encoding="utf-8")) for p in sys.argv[1:5])

def flat(value, prefix=""):
    out = {}
    for key, item in value.items():
        if isinstance(item, dict): out.update(flat(item, prefix + key + "."))
        else: out[prefix + key] = item
    return out

def kind(key):
    parts = key.split("/")
    return parts[0] if parts[0] != "Unit" else parts[-1].split(":")[0]

rows, gone, new = collections.defaultdict(list), collections.Counter(), collections.Counter()
for key in a.keys() | c.keys():
    if key not in c or key not in d:
        if key in b: gone[key if key.count("/") < 2 else "/".join(key.split("/")[:2])] += 1
        continue
    if key not in a or key not in b:
        if key in c: new["/".join(key.split("/")[:2])] += 1
        continue
    fa, fb, fc, fd = (flat(x[key]) for x in (a, b, c, d))
    for field in fb:
        vb, vc = fb[field], fc.get(field)
        if fa.get(field) != vb or vc != fd.get(field) or vb == vc: continue
        if isinstance(vb, (int, float)) and isinstance(vc, (int, float)) and abs(vb - vc) <= 0.01 * max(1, abs(vb)): continue
        rows[f"{kind(key)}.{field}"].append((key, vb, vc))
for name, items in sorted(rows.items()):
    print(f"{name}  x{len(items)}")
    for key, vb, vc in items[:3]: print(f"    {key[:80]}: {str(vb)[:110]} -> {str(vc)[:110]}")
print("only before:", dict(gone.most_common(25)))
print("only after:", dict(new.most_common(25)))
