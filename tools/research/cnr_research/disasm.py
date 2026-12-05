"""ARM64 disassembly of IL2CPP methods by RVA, with IL2CPP metadata-usage slots decoded.

A metadata-usage slot is a pointer-sized value: either filled by a dynamic relocation (follow its addend)
or holding (usageType << 29) | (index << 1) | 1, where type 5 is a string literal index.
"""
import bisect
import json
import struct

from capstone import CS_ARCH_ARM64, CS_MODE_ARM, Cs
from elftools.elf.elffile import ELFFile

from . import paths

KINDS = {1: 'Type', 2: 'Il2CppType', 3: 'MethodDef', 4: 'Field', 5: 'Str', 6: 'MethodRef'}


class Binary:
    def __init__(self, full_literals=False):
        lib = paths.need(paths.LIBIL2CPP, 'extract')
        self.so = open(lib, 'rb').read()
        self.elf = ELFFile(open(lib, 'rb'))
        self.segs = [(p['p_vaddr'], p['p_offset'], p['p_filesz']) for p in self.elf.iter_segments() if p['p_type'] == 'PT_LOAD']
        self.full = full_literals
        self.lits = json.load(open(paths.need(paths.LITERALS, 'literals')))
        self.rva = {}
        for line in open(paths.need(paths.RVA, 'rva')):
            a, _asm, n = line.rstrip('\n').split('\t')
            if a.startswith('0x'):
                self.rva[int(a, 16)] = n
        self.addrs = sorted(self.rva)
        self.rel = {}
        for sec in self.elf.iter_sections():
            if sec.name.startswith('.rela'):
                for r in sec.iter_relocations():
                    self.rel[r['r_offset']] = r['r_addend']
        self.md = Cs(CS_ARCH_ARM64, CS_MODE_ARM)

    def v2o(self, v):
        for va, off, sz in self.segs:
            if va <= v < va + sz:
                return off + (v - va)
        return None

    def slot(self, v):
        if v in self.rel:
            tgt = self.rel[v]
            o2 = self.v2o(tgt)
            if tgt in self.rva:
                return tgt
            if o2 is not None:
                inner = struct.unpack_from('<Q', self.so, o2)[0]
                if inner & 1 and inner < (1 << 32):
                    return inner
            return tgt
        o = self.v2o(v)
        if o is None:
            return None
        return struct.unpack_from('<Q', self.so, o)[0]

    def decode(self, val):
        if val is None:
            return ''
        if val & 1 and val < (1 << 32):
            kind = KINDS.get(val >> 29, '?%d' % (val >> 29))
            idx = (val & 0x1FFFFFFF) >> 1
            if kind == 'Str' and idx < len(self.lits):
                s = self.lits[idx]
                return 'Str "%s"' % (s if self.full else s[:120])
            return '%s#%d' % (kind, idx)
        if val in self.rva:
            return 'ptr ' + self.rva[val]
        return ''

    def name_at(self, a):
        i = bisect.bisect_right(self.addrs, a) - 1
        if i < 0:
            return '?'
        base = self.addrs[i]
        return self.rva[base] + ('' if base == a else '+0x%x' % (a - base))

    def lines(self, start, maxlen=4000):
        """Yields one annotated text line per instruction from start to the next known method."""
        i = bisect.bisect_right(self.addrs, start)
        end = min(self.addrs[i] if i < len(self.addrs) else start + maxlen, start + maxlen)
        off = self.v2o(start)
        adrp = {}
        for ins in self.md.disasm(self.so[off:off + (end - start)], start):
            ann = ''
            ops = ins.op_str
            if ins.mnemonic == 'adrp':
                r, imm = ops.split(', #')
                adrp[r] = int(imm, 16)
            elif (ins.mnemonic == 'ldr' and '[' in ops) or ins.mnemonic == 'add':
                parts = ops.replace('[', '').replace(']', '').replace('!', '').split(', ')
                if len(parts) == 2 and ins.mnemonic == 'ldr' and parts[1] in adrp:
                    parts.append('#0')
                if len(parts) >= 3 and parts[1] in adrp and parts[2].startswith('#'):
                    imm = parts[2][1:]
                    tgt = adrp[parts[1]] + int(imm, 16 if imm.startswith('0x') else 10)
                    ann = (self.decode(self.slot(tgt)) or hex(tgt)) if ins.mnemonic == 'ldr' else hex(tgt)
            elif ins.mnemonic in ('bl', 'b') and ops.startswith('#'):
                ann = self.name_at(int(ops[1:], 16))
            if ins.mnemonic != 'adrp' and ops and not ins.mnemonic.startswith(('st', 'b', 'cb', 'tb', 'cmp', 'tst', 'ret')):
                dst = ops.split(',')[0].strip()
                if dst.startswith('w'):
                    dst = 'x' + dst[1:]
                adrp.pop(dst, None)  # the register no longer holds the page address
            yield '%x: %-7s %-36s %s' % (ins.address, ins.mnemonic, ops, ann)

    def find(self, query):
        return [int(query, 16)] if query.startswith('0x') else [a for a in self.addrs if query in self.rva[a]]


def run(args):
    b = Binary(full_literals=True)
    for q in args.query:
        for a in b.find(q)[:args.limit]:
            print('=====', hex(a), b.rva.get(a))
            for line in b.lines(a, args.max_bytes):
                print(line)


def xref(args):
    """BL callers of every method whose name contains one of the queries."""
    import array
    b = Binary()
    va, off, sz = b.segs[1]
    words = array.array('I')
    words.frombytes(b.so[off:off + sz - (sz % 4)])
    targets = {a: b.rva[a] for a in b.addrs for q in args.query if q in b.rva[a]}
    for i, w in enumerate(words):
        if (w & 0xFC000000) == 0x94000000:
            imm = w & 0x3FFFFFF
            if imm & 0x2000000:
                imm -= 0x4000000
            pc = va + i * 4
            t = pc + imm * 4
            if t in targets:
                print(targets[t], '<-', b.name_at(pc))
