"""Map PMX collision pairs and lateral joints onto IAS particles and strip links."""

import math
from collections import defaultdict


MAX_COLLIDERS_PER_PARTICLE = 12


def _dot(a, b):
    return sum(x * y for x, y in zip(a, b))


def _distance_to_axis(point, a, b):
    axis = [y - x for x, y in zip(a, b)]
    offset = [x - y for x, y in zip(point, a)]
    length2 = _dot(axis, axis)
    t = min(1., max(0., _dot(offset, axis) / length2)) if length2 else 0.
    return math.hypot(*(x - t * y for x, y in zip(offset, axis)))


def _segment_distance(a, b, c, d):
    u = [q - p for p, q in zip(a, b)]
    v = [q - p for p, q in zip(c, d)]
    w = [p - q for p, q in zip(a, c)]
    uu, uv, vv = _dot(u, u), _dot(u, v), _dot(v, v)
    determinant = uu * vv - uv * uv
    if determinant > 1e-12 * uu * vv:
        uw, vw = _dot(u, w), _dot(v, w)
        s = (uv * vw - vv * uw) / determinant
        t = (uu * vw - uv * uw) / determinant
        if 0. <= s <= 1. and 0. <= t <= 1.:
            return math.hypot(*(x + s * y - t * z for x, y, z in zip(w, u, v)))
    return min(_distance_to_axis(a, c, d), _distance_to_axis(b, c, d),
               _distance_to_axis(c, a, b), _distance_to_axis(d, a, b))


def body_colliders(facts, chains, rest_world):
    filters = {row["bone"]: row for row in facts["filters"]}
    particles = []
    for chain in chains:
        joints = chain["joints"]
        for parent, joint in zip(joints, joints[1:]):
            source = filters.get(parent["bone"])
            world = rest_world.get(joint["bone"])
            if source and source["Group"] < 16 and world is not None:
                group = 1 << source["Group"]
                joint.update(override_collision_filter=True, group_mask=group, collision_mask=0)
                start = rest_world.get(parent["bone"], world)
                particles.append((joint, group, source["Mask"],
                                  [start[i] for i in (3, 7, 11)], [world[i] for i in (3, 7, 11)]))

    # IAS applies one filter to each moving node. Use the same shape bit for
    # colliders that affect the same particles, including rest-overlap exemptions.
    bodies = facts["colliders"]
    candidates = [[] for _ in particles]
    excluded = 0
    for body_index, body in enumerate(bodies):
        source_group = 1 << body["Group"]
        for index, (joint, group, mask, start, end) in enumerate(particles):
            if not (group & body["Mask"] and source_group & mask):
                continue
            distance = _segment_distance(start, end, body["restA"], body["restB"])
            tip_gap = _distance_to_axis(end, body["restA"], body["restB"]) - body["radius"] - joint["radius"]
            if tip_gap < -.001 or distance < body["radius"] - .001:
                excluded += 1
                continue
            gap = distance - body["radius"] - joint["radius"]
            candidates[index].append((gap, body_index))

    # Original PMX groups often enable a whole character on each hair bone.
    # Keep near contacts first for IAS and always retain shapes already within
    # the moving particle's own radius of contact in the fitted pose.
    coverage = defaultdict(list)
    filtered = 0
    for index, pairs in enumerate(candidates):
        pairs.sort()
        radius = particles[index][0]["radius"]
        for rank, (gap, body_index) in enumerate(pairs):
            if rank < MAX_COLLIDERS_PER_PARTICLE or gap <= radius:
                coverage[body_index].append((index, gap))
            else:
                filtered += 1

    groups = defaultdict(list)
    for body_index, entries in coverage.items():
        members = tuple(index for index, _ in entries)
        groups[members].append((min(gap for _, gap in entries), body_index))

    result = []
    by_coverage = sorted(groups.items(), key=lambda item: (min(item[1]), -len(item[0])))
    for index, (members, choices) in enumerate(by_coverage[:32]):
        bit = 1 << index
        for member in members:
            particles[member][0]["collision_mask"] |= bit
        for _, body_index in choices:
            body = bodies[body_index]
            collider = {key: body[key] for key in ("name", "bone", "kind", "a", "b", "radius")}
            result.append(dict(collider, group_mask=bit, collision_mask=body["Mask"]))
    if groups or excluded:
        dropped = sum(len(choices) for _, choices in by_coverage[32:])
        print(f"PMX IAS: {len(result)} body colliders, {excluded} rest-overlap pairs exempted, "
              f"{filtered} distant pairs filtered, {dropped} colliders beyond the IAS mask")
    return result


def strip_links(facts, chains):
    by_bone = {j["bone"]: (index, level) for index, chain in enumerate(chains)
               for level, j in enumerate(chain["joints"])}
    pairs = defaultdict(set)
    for a, b in facts["joints"]:
        if a not in by_bone or b not in by_bone:
            continue
        chain_a, level_a = by_bone[a]
        chain_b, level_b = by_bone[b]
        if chain_a != chain_b and level_a == level_b:
            pairs[tuple(sorted((chain_a, chain_b)))].add(level_a)

    result = []
    for (a, b), levels in sorted(pairs.items()):
        count = len(chains[a]["joints"])
        if len(levels) < 2 or count != len(chains[b]["joints"]):
            continue
        # Ignore a shared anchor with only one physical connection lower down.
        if max(levels) < 1:
            continue
        result.append({"name": f"pmx_strip_{a}_{b}", "chain_a": chains[a]["name"],
                       "chain_b": chains[b]["name"], "flags": 1,
                       "coupling": 1.0, "max_correction": .25})
    return result
