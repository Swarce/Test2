"""IL2CPP global-metadata.dat (v31) readers: string literals, identifiers, and a type/field/method listing."""
import json
import struct

from . import paths

SANITY = 0xFAB11BAF


def _load():
    d = open(paths.need(paths.METADATA, 'extract'), 'rb').read()
    sanity, version = struct.unpack_from('<Ii', d, 0)
    if sanity != SANITY:
        raise SystemExit('not an IL2CPP metadata file')
    return d, version


def literals(_args):
    d, version = _load()
    slo, sls, sldo, _slds, so, ss = struct.unpack_from('<6i', d, 8)
    lits = []
    for i in range(sls // 8):
        ln, idx = struct.unpack_from('<Ii', d, slo + i * 8)
        lits.append(d[sldo + idx:sldo + idx + ln].decode('utf-8', 'replace'))
    with open(paths.LITERALS, 'w') as f:
        json.dump(lits, f)
    ids = d[so:so + ss].split(b'\0')
    with open(paths.IDENTS, 'w') as f:
        f.write('\n'.join(x.decode('utf-8', 'replace') for x in ids))
    print(f'metadata v{version}: {len(lits)} literals -> {paths.LITERALS}, {len(ids)} identifiers -> {paths.IDENTS}')


def types(_args):
    """Dumps [image] namespace.Type with field and method names, using the v31 table layouts."""
    d, version = _load()
    if version != 31:
        raise SystemExit(f'types: only metadata v31 table layouts are known (this is v{version})')
    h = struct.unpack_from('<70i', d, 8)

    def tab(k):
        return h[2 * k], h[2 * k + 1]

    so, _ = tab(2)

    def s(i):
        e = d.index(b'\0', so + i)
        return d[so + i:e].decode('utf-8', 'replace')

    mo, _ = tab(5)
    fo, _ = tab(11)
    to, ts = tab(19)
    io_, isz = tab(20)
    img = {}
    for i in range(isz // 40):
        n, _a, tstart, tcount = struct.unpack_from('<iiii', d, io_ + i * 40)
        for t in range(tstart, tstart + tcount):
            img[t] = s(n)
    with open(paths.TYPES, 'w') as out:
        for t in range(ts // 88):
            v = struct.unpack_from('<16i8HII', d, to + t * 88)
            name_i, ns_i, _, decl_t = v[:4]
            field_start, method_start = v[8], v[9]
            mc, fc = v[16], v[18]
            out.write(f"\n[{img.get(t, '?')}] {s(ns_i)}.{s(name_i)}  (decl={decl_t})\n")
            if field_start >= 0:
                for fi in range(field_start, field_start + fc):
                    out.write('   f ' + s(struct.unpack_from('<i', d, fo + fi * 12)[0]) + '\n')
            if method_start >= 0:
                for m in range(method_start, method_start + mc):
                    mv = struct.unpack_from('<7i4H', d, mo + m * 36)
                    out.write('   m ' + s(mv[0]) + f'({mv[10]})\n')
    print(f'{ts // 88} types -> {paths.TYPES}')
