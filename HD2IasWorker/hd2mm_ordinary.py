"""Add alternate native units after the stock converter has built the default routes."""
import hashlib
import json
from pathlib import Path
import re
import struct


def load(path):
    spec = Path(path)
    data = spec.read_bytes()
    groups = json.loads(data)
    digest = hashlib.sha256(data)
    for group in groups:
        for option in group['options']:
            for key, stem in option['payloads'].items():
                if not re.fullmatch(r'[0-9]+-[0-9]+-[0-9a-f]{16}', stem) or key not in group['keys']:
                    raise ValueError('invalid alternate unit')
                chunks = tuple((spec.parent / (stem + ext)).read_bytes() for ext in ('.toc', '.stream', '.gpu'))
                for chunk in chunks:
                    digest.update(struct.pack('<Q', len(chunk)))
                    digest.update(chunk)
                option['payloads'][key] = chunks
    return groups, digest.hexdigest()


def append(groups, model, routes, parts, operations, op_ids, profiles, namespace,
           records, dependencies, known, helpers, attachment_rest, supplied, index,
           reference, earlier_references, extensions, correct_draw):
    import ordinary as api
    from convert import put, hx, make_bones
    owners = {}
    for (arc, equip, domain), outfit in parts:
        for shape in outfit['shapes'].values():
            for key in shape:
                owners[key] = arc, equip, domain, outfit
    for group in groups:
        keys = group['keys']
        if not any(key in routes for key in keys):
            continue
        if not all(key in owners for key in keys) or len({owners[key][2] for key in keys}) != 1:
            raise ValueError('差分跨越不同装备或缺少原生部件：' + group['label'])
        domain = owners[keys[0]][2]
        part_id = 'fp_' + hashlib.sha256('/'.join(keys).encode()).hexdigest()[:16]
        base = {key: routes[key][0] for key in keys}
        options = [dict(id='base', label=group['first'], routes=base)]
        for option in group['options']:
            mapped = base.copy()
            for key, (body, stream, data) in option['payloads'].items():
                arc, equip, _, outfit = owners[key]
                gpu = bytearray(data)
                hashes, worlds, parents = api.skeleton(body)
                driven, anchors = api.skin_nodes(key, body, gpu, hashes, parents, helpers, correct_draw)
                token = hashlib.sha256(body + stream + gpu).hexdigest()
                path = namespace + '/variant/' + key + '/' + token
                alias = api.hash64((path + '/unit').encode())
                target = hx(alias)
                mapped[key] = target
                if target in profiles:
                    continue
                local = bytearray(body)
                bid, = struct.unpack_from('<Q', local, 8)
                if (api.BONES, bid) not in supplied:
                    bid = api.hash64((path + '/bones').encode())
                    struct.pack_into('<Q', local, 8, bid)
                    put(records, (api.BONES, bid), (make_bones(body, known, [], int(key, 16)), b'', b''))
                put(records, (api.UNIT, alias), (local, stream, gpu))
                dependencies[arc].update(((api.UNIT, alias), (api.BONES, bid)))
                alts = sorted(outfit['alternatives'][key] & index[arc]['units'].keys())
                peers = sorted(extensions.get((arc, equip, domain, key), ()))
                extension = None
                if peers:
                    old = earlier_references(arc, peers)
                    extension = (driven, (reference(arc, peer) for peer in peers),
                                 [old[0], *old[1]] if old else ())
                rows = api.profile(body, reference(arc, key), known, operations, op_ids,
                                   (reference(arc, alt) for alt in alts),
                                   earlier_references(arc, [key, *alts]), extension)
                if anchors:
                    rows.extend(api.attachment_anchors(hashes, parents, worlds, anchors,
                                                       {row[0]-1 for row in rows}, attachment_rest))
                profiles[target] = rows
            if not any(o['routes'] == mapped for o in options):
                ident = hashlib.sha256(json.dumps(mapped, sort_keys=True).encode()).hexdigest()[:16]
                options.append(dict(id='fo_' + ident, label=option['label'], routes=mapped))
        if len(options) > 1:
            model['domains'][domain].append(dict(id=part_id, label=group['label'], default='base', options=options))
            group['used'] = True
