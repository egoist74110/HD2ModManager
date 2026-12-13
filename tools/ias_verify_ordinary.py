"""Compare one native IAS model with a known-good ordinary export, without executing Lua."""
import argparse
import hashlib
import json
import struct
from zipfile import ZipFile


UNIT = 0xe0a48d0be9a7453f
BONES = 0x18dead01056b72e9
LUA = 0xa14e8dfa2cd117e2
PACKAGE = 0xad9c6d9ed1e5e77a


def require(condition, detail):
    if not condition:
        raise ValueError(detail)


def literal(text):
    decoder = json.JSONDecoder()

    def read(i):
        if text[i] != '{':
            return decoder.raw_decode(text, i)
        i += 1
        table = text[i] == '['
        values = {} if table else []
        while text[i] != '}':
            if table:
                require(text[i] == '[', 'invalid table key')
                key, i = read(i + 1)
                require(text[i:i + 2] == ']=' and key not in values, 'invalid or duplicate key')
                i += 2
            value, i = read(i)
            if table:
                values[key] = value
            else:
                values.append(value)
            if text[i] == ',':
                i += 1
        return values, i + 1

    value, end = read(0)
    require(end == len(text), 'unexpected descriptor suffix')
    return value


def package(path):
    assets = {}
    owners = []
    with ZipFile(path) as archive:
        for name in archive.namelist():
            if not name.rpartition('.patch_')[2].isdigit():
                continue
            toc = archive.read(name)
            stream, gpu = [archive.read(name + ext) if name + ext in archive.namelist() else b''
                           for ext in ('.stream', '.gpu_resources')]
            types, count = struct.unpack_from('<II', toc, 4)
            for i in range(count):
                pos = 72 + 32 * types + 80 * i
                uid, kind, main, st, gp = struct.unpack_from('<5Q', toc, pos)
                size, ss, gs = struct.unpack_from('<3I', toc, pos + 56)
                require(main + size <= len(toc) and (not ss or st + ss <= len(stream))
                        and (not gs or gp + gs <= len(gpu)), f'truncated {name} entry {i}')
                body = toc[main:main + size]
                if kind == LUA:
                    for line in body[8:].splitlines():
                        if line.startswith(b'local model={'):
                            owners.append(literal(line.split(b'=', 1)[1].decode()))
                elif kind != PACKAGE:
                    item = (body, hashlib.sha256(memoryview(stream)[st:st + ss]).digest(),
                            hashlib.sha256(memoryview(gpu)[gp:gp + gs]).digest())
                    require(assets.setdefault((kind, uid), item) == item, f'conflicting asset {uid:x}')
    require(len(owners) == 1, 'expected one ordinary model')
    return owners[0], assets


def payload(assets, alias):
    body, stream, gpu = assets[UNIT, int(alias, 16)]
    bones, = struct.unpack_from('<Q', body, 8)
    return body[:8] + body[16:], stream, gpu, assets[BONES, bones]


def verify(reference, candidate, spec=None):
    old, before = package(reference)
    new, after = package(candidate)
    require(old['rig'] == new['rig'] == 'legacy', 'rig changed')
    require(old['model']['ordinaryReplacement'] and new['model']['ordinaryReplacement'], 'not ordinary')
    for field in ('shapes', 'equipment', 'replacementCells'):
        require(old['model'][field] == new['model'][field], field)
    require(old['nativeMenu'] == new['nativeMenu'], 'preview hosts changed')
    require(old['operations'] == new['operations'][:len(old['operations'])], 'default operations changed')
    require(old['routes'].keys() == new['routes'].keys(), 'different default keys')
    for key, (alias, domain) in old['routes'].items():
        target, current = new['routes'][key]
        require(current == domain and payload(before, alias) == payload(after, target), key)
        require(old['profiles'][alias] == new['profiles'][target], 'profile ' + key)
    for key, item in before.items():
        if key[0] not in (UNIT, BONES):
            require(after.get(key) == item, f'changed material or texture {key}')
    controlled = set()
    targets = {row[0] for row in new['routes'].values()}
    groups = []
    actual = {}
    for domain, parts in new['model']['domains'].items():
        for part in parts:
            options = part['options']
            keys = set(options[0]['routes'])
            require(keys and not controlled.intersection(keys), part['label'])
            controlled.update(keys)
            require(part['default'] == options[0]['id'] and len(options) > 1, part['label'])
            require(len({o['id'] for o in options}) == len(options), 'duplicate option')
            for key in keys:
                require(new['routes'][key] == [options[0]['routes'][key], domain], key)
            for option in options:
                require(option['routes'].keys() == keys, option['label'])
                for alias in option['routes'].values():
                    payload(after, alias)
                    targets.add(alias)
            groups.append((part['label'], len(options)))
            actual[tuple(sorted(keys))] = (part['label'], [o['label'] for o in options])
    require(groups and targets == new['profiles'].keys(), 'missing or orphaned profiles')
    if spec:
        with open(spec, encoding='utf-8-sig') as source:
            planned = json.load(source)
        require(len(planned) == len(groups), 'missing groups')
        for group in planned:
            expected = (group['label'], [group['first']] + [o['label'] for o in group['options']])
            require(actual.get(tuple(sorted(group['keys']))) == expected, 'different options ' + group['label'])
    return dict(defaults=len(old['routes']), profiles=len(targets), groups=groups)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('reference')
    parser.add_argument('candidate')
    parser.add_argument('--groups')
    args = parser.parse_args()
    print(json.dumps(verify(args.reference, args.candidate, args.groups), ensure_ascii=False))
