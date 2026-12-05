"""Drives a running server with requests built from the game's rebuilt schemas and parses the replies the same way.

usage: cnr-research conformance [--base http://127.0.0.1:15030]
"""
import sys
import urllib.request

from google.protobuf import descriptor_pb2, descriptor_pool, message_factory

from . import paths


def _pool():
    fds = descriptor_pb2.FileDescriptorSet.FromString(open(paths.need(paths.PROTOS, 'protos'), 'rb').read())
    pool = descriptor_pool.DescriptorPool()
    pending, added = list(fds.file), set()
    while pending:
        progress = False
        for f in list(pending):
            if all(d in added for d in f.dependency):
                pool.Add(f)
                added.add(f.name)
                pending.remove(f)
                progress = True
        if not progress:
            raise SystemExit('unresolvable descriptor dependencies: ' + ', '.join(f.name for f in pending))
    return pool


def run(args):
    pool = _pool()

    def M(name):
        return message_factory.GetMessageClass(pool.FindMessageTypeByName(name))

    def post(path, data):
        req = urllib.request.Request(args.base + path, data=data, method='POST', headers={'Content-Type': 'application/octet-stream'})
        return urllib.request.urlopen(req, timeout=5).read()

    fails = 0

    def check(cond, msg):
        nonlocal fails
        print(('PASS ' if cond else 'FAIL ') + msg)
        fails += not cond

    req = M('riovox.protocol.serverrouter.client.GetServerAddrRequest')(platform='GooglePlay', gameVersion='v18.6.0', lastAgreementVersion='v1.2.3')
    r = M('riovox.protocol.serverrouter.client.GetServerAddrResponse').FromString(post('/router/ServerCheck', req.SerializeToString()))
    check(r.code == 1, f'router code=Success ({r.code})')
    g = r.serverGroup[0]
    check({'FRONTEND', 'GATEWAY', 'KBE', 'RESOURCE'} <= set(g.servers.keys()), f'router service keys {sorted(g.servers.keys())}')
    check(g.servers['GATEWAY'].protocol == 1 and g.servers['GATEWAY'].address == '127.0.0.1', 'GATEWAY is http://127.0.0.1')
    check(g.servers['KBE'].protocol == 3, 'KBE is tcp')
    check(r.agreement.version == 'v1.2.3', 'agreement version echoed')
    check(g.name.startswith('p'), 'group name maps to ServerType.Product')

    api_req, api_res = M('riovox.frontend.protocol.client.APIRequest'), M('riovox.frontend.protocol.client.APIResponse')
    login_res_t = M('riovox.protocol.account.client.LoginRes')
    env = api_req()
    env.content.Pack(M('riovox.protocol.account.client.LoginReq')(accountName='visitor-synthetic', deviceId='synthetic-device', countryCode=1, platform=2))
    resp = api_res.FromString(post('/api/account/ReqLogin', env.SerializeToString()))
    lr = login_res_t()
    check(resp.errorCode == 1 and resp.content.Unpack(lr), f'login unpacks as LoginRes ({resp.content.type_url})')
    check(lr.code == 1 and lr.token != '' and lr.account.id > 0 and lr.account.relatedAvatarId > 0, f'login token/account/avatar set (id={lr.account.id})')

    e = api_req(token=lr.token)
    e.content.Pack(M('riovox.protocol.battle_pass.client.GetCurrentSeasonRequest')())
    rr = api_res.FromString(post('/api/battle-pass/GetCurrentSeason', e.SerializeToString()))
    check(rr.errorCode == 1 and rr.content.Unpack(M('riovox.protocol.battle_pass.client.GetCurrentSeasonResponse')()), f'fallback returns {rr.content.type_url}')
    check(post('/some/v2/path', b'\x08\x01') == b'', 'gateway fallback returns an empty body')
    print('fails', fails)
    sys.exit(1 if fails else 0)
