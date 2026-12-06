# Repack a config split, replacing one or more entries in place (same zip attrs), dropping old signatures.
# Usage: mkapk_multi.py <src.apk> <out.apk> <zippath1>=<localfile1> [<zippath2>=<localfile2> ...]
import zipfile, sys
src, out = sys.argv[1], sys.argv[2]
repl = {}
for a in sys.argv[3:]:
    k, v = a.split('=', 1)
    repl[k] = open(v, 'rb').read()
zin = zipfile.ZipFile(src)
have = {zi.filename for zi in zin.infolist()}
for k in repl:
    if k not in have:
        print("ERROR: %s not in %s" % (k, src)); sys.exit(1)
with zipfile.ZipFile(out, 'w') as zout:
    for zi in zin.infolist():
        if zi.filename.startswith('META-INF/'):
            continue
        ni = zipfile.ZipInfo(zi.filename, date_time=zi.date_time)
        ni.compress_type = zi.compress_type
        ni.external_attr = zi.external_attr
        ni.internal_attr = zi.internal_attr
        ni.create_system = zi.create_system
        ni.flag_bits = zi.flag_bits & ~0x08
        data = repl.get(zi.filename)
        if data is None:
            data = zin.read(zi.filename)
        zout.writestr(ni, data)
        if zi.filename in repl:
            print("  replaced %-40s %d -> %d bytes (comp=%d)" % (zi.filename, zi.file_size, len(data), zi.compress_type))
print("wrote", out)
