"""Maps the client's Riovox service methods to the API method names they call and the response types they expect.

svcmap: for each Riovox.Network.Service.*Service method, the string literals it loads and the call helper used.
endpoints: turns that into build/research/endpoints.json ({Service, Method, Request, Response}) for the server.
An entry is only written when the response type comes from the method's own callback signature and exists in the
rebuilt schema, so a wrong guess cannot make the server answer with the wrong type.
"""
import json
import re

from google.protobuf import descriptor_pb2

from . import paths
from .disasm import Binary

SERVICE_METHOD = re.compile(r'^Riovox\.Network\.Service\.[A-Za-z0-9]+Service(\+<[A-Za-z0-9_]+>d__\d+`?\d*)?::(?!\.ctor|\.cctor|get_|set_)')
# ServiceName values of the client's [RiovoxService] attributes (docs/research/03-api-and-services.md).
KNOWN_SERVICES = {'account', 'battle-pass', 'battle-statistic', 'benefit', 'bytes-storage', 'destroy', 'dun-163', 'message',
                  'pay', 'push', 'rank', 'recall', 'resource', 'social', 'task', 'third-party', 'ugc'}


def svcmap(_args):
    b = Binary(full_literals=True)
    n = 0
    with open(paths.SVCMAP, 'w') as out:
        for a in b.addrs:
            name = b.rva[a]
            if not SERVICE_METHOD.match(name):
                continue
            found, calls = [], set()
            for line in b.lines(a, 20000):
                m = re.search(r'Str "(.*)"$', line)
                if m and m.group(1) not in found:
                    found.append(m.group(1))
                c = re.search(r'::(CallRemoteService\w*|Call)\b', line)
                if c and ('CallRemoteService' in line or 'NetworkV2.Service.Client::Call' in line):
                    calls.add(('V2.' if 'NetworkV2' in line else '') + c.group(1))
            short = [x for x in found if re.fullmatch(r'[A-Za-z][A-Za-z0-9_/]{1,48}', x)]
            if calls or short:
                out.write(f'{name}\t{sorted(calls)}\t{short[:8]}\n')
                n += 1
    print(f'{n} service methods -> {paths.SVCMAP}')


def service_name(cls):
    base = cls[:-len('Service')] if cls.endswith('Service') else cls
    return re.sub(r'(?<=[a-z])(?=[A-Z0-9])|(?<=[0-9])(?=[A-Z])', '-', base).lower()


def pascal(segment):
    return ''.join(p[:1].upper() + p[1:] for p in segment.split('_'))


def csharp_index(fds):
    """protoc C# type name -> proto full name, for every message (nested types use +Types+)."""
    index = {}

    def add(cs_prefix, proto_prefix, m):
        index[cs_prefix + m.name] = proto_prefix + m.name
        for nested in m.nested_type:
            add(cs_prefix + m.name + '+Types+', proto_prefix + m.name + '.', nested)

    for f in fds.file:
        ns = f.options.csharp_namespace if f.options.HasField('csharp_namespace') else '.'.join(pascal(s) for s in f.package.split('.'))
        for m in f.message_type:
            add(ns + '.' if ns else '', f.package + '.' if f.package else '', m)
    return index


def endpoints(_args):
    fds = descriptor_pb2.FileDescriptorSet.FromString(open(paths.need(paths.PROTOS, 'protos'), 'rb').read())
    index = csharp_index(fds)
    table, conflicts = {}, set()
    for line in open(paths.need(paths.SVCMAP, 'svcmap')):
        name, calls, short = line.rstrip('\n').split('\t')
        if 'CallRemoteService' not in calls:
            continue
        cls = name.split('::')[0].split('+')[0].rsplit('.', 1)[1]
        svc = service_name(cls)
        literals = eval(short, {'__builtins__': {}})  # a Python list literal written by svcmap
        method = next((x for x in literals if re.fullmatch(r'[A-Z][A-Za-z0-9]+', x)), None)
        cb = re.search(r'Action`2<[^,>]*ErrorCode, ([A-Za-z0-9_.+]+)>', name)
        if not method or not cb or cb.group(1) not in index:
            continue
        key = (svc, method)
        resp = index[cb.group(1)]
        if key in table and table[key] != resp:
            conflicts.add(key)
        table[key] = resp
    for k in conflicts:
        del table[k]
    unknown = sorted({s for s, _ in table} - KNOWN_SERVICES)
    entries = [{'Service': s, 'Method': m, 'Request': '', 'Response': r} for (s, m), r in sorted(table.items())]
    with open(paths.ENDPOINTS, 'w') as f:
        json.dump(entries, f, indent=1)
    print(f'{len(entries)} endpoints ({len(conflicts)} conflicting dropped) -> {paths.ENDPOINTS}')
    if unknown:
        print('warning: service names not in the known list:', ', '.join(unknown))
