"""Rebuilds the game's protobuf FileDescriptorProtos from the generated *Reflection static constructors.

protoc's C# output embeds each file descriptor as base64 string chunks stored into a string[] by index and then
concatenated. We collect the literal stored at each array index (str x1,[xN,#0x20+8*i]) and decode the result.
"""
import base64
import os
import re
import sys

from google.protobuf import descriptor_pb2

from . import paths
from .disasm import Binary

B64 = re.compile(r'^[A-Za-z0-9+/=]+$')
LDR_STR = re.compile(r'ldr\s+(x\d+), \[x\d+(, #(?:0x)?[0-9a-f]+)?\]\s+Str "(.*)"$')
LDR_REG = re.compile(r'ldr\s+x1, \[(x\d+)\]\s*$')
STORE = re.compile(r'str\s+x1, \[x\d+, #0x([0-9a-f]+)\]!?')


def chunks(lines):
    k = next((i for i, l in enumerate(lines) if ' strb ' in l), 0)
    arr, cur, regs = {}, None, {}
    for j, line in enumerate(lines):
        m = LDR_STR.search(line)
        if m:
            regs[m.group(1)] = m.group(3)
            if j >= k:
                cur = m.group(3)
            continue
        if j < k:
            continue
        m3 = LDR_REG.search(line)
        if m3 and m3.group(1) in regs and m3.group(1) != 'x8':
            cur = regs[m3.group(1)]
        m2 = STORE.search(line)
        if m2 and cur is not None:
            idx = (int(m2.group(1), 16) - 0x20) // 8
            if idx in arr:
                break
            arr[idx] = cur
            cur = None
    return arr


def run(_args):
    b = Binary(full_literals=True)
    fds = descriptor_pb2.FileDescriptorSet()
    targets = [a for a in b.addrs if re.search(r'Reflection::\.cctor\(\)$', b.rva[a])]
    ok = bad = 0
    for a in targets:
        arr = chunks(list(b.lines(a, 200000)))
        data = ''.join(arr[i] for i in sorted(arr) if B64.match(arr[i]))
        try:
            fd = descriptor_pb2.FileDescriptorProto.FromString(base64.b64decode(data))
            if not fd.name:
                raise ValueError('no name')
            fds.file.append(fd)
            ok += 1
        except Exception:  # noqa: BLE001 - report and continue with the others
            bad += 1
            print('FAIL', b.rva[a], len(arr), file=sys.stderr)
    os.makedirs(os.path.dirname(paths.PROTOS), exist_ok=True)
    with open(paths.PROTOS, 'wb') as f:
        f.write(fds.SerializeToString())
    print(f'{ok} of {len(targets)} descriptor files rebuilt ({bad} failed) -> {paths.PROTOS}')


def dump(args):
    """Prints messages and enums of selected files in .proto-like text."""
    fds = descriptor_pb2.FileDescriptorSet.FromString(open(paths.need(paths.PROTOS, 'protos'), 'rb').read())
    type_names = {v: k[5:].lower() for k, v in descriptor_pb2.FieldDescriptorProto.Type.items()}
    labels = {1: '', 2: 'required ', 3: 'repeated '}

    def enum(e, ind=''):
        print(f'{ind}enum {e.name} {{ ' + ', '.join(f'{v.name}={v.number}' for v in e.value) + ' }')

    def msg(m, ind=''):
        print(f'{ind}message {m.name} {{')
        for e in m.enum_type:
            enum(e, ind + '  ')
        for n in m.nested_type:
            msg(n, ind + '  ')
        for f in m.field:
            t = f.type_name.lstrip('.') if f.type_name else type_names[f.type]
            print(f'{ind}  {labels[f.label]}{t} {f.name} = {f.number};')
        print(f'{ind}}}')

    for f in fds.file:
        if not args.files or f.name in args.files or f.package in args.files:
            print(f'// {f.name}  package {f.package}  deps {list(f.dependency)}')
            for e in f.enum_type:
                enum(e)
            for m in f.message_type:
                msg(m)
