"""Map PMX collision pairs and lateral joints onto IAS particles and strip links."""

import math
from collections import defaultdict


MAX_COLLIDERS_PER_PARTICLE = 12
MAX_LIGHT_COLLIDERS = 4
# The last bits are floors for cloth whose lower edge hangs below its bones.
GROUND_BIT = 28
GROUND_LEVELS = 4
CLOTH_REACH = 3
# A limb may sink this far between two joints before whole links have to collide.
LINK_SAG = .01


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


def share_bits(groups, allowed):
    """Fit the contact groups into the mask by undoing the distance filter where it costs least.

    Groups often differ only because a far pair was filtered. Sharing a bit brings such a pair
    back, while dropping a group would let a whole limb pass through the cloth. Pairs that the
    author disabled or that overlap at rest are never joined.
    """
    rows = [(set(members), list(choices)) for members, choices in groups.items()]

    def cost(a, b):
        members = a[0] | b[0]
        if not all(members <= allowed[body] for _, body in a[1] + b[1]):
            return None
        return len(members - a[0]) * len(a[1]) + len(members - b[0]) * len(b[1])

    while len(rows) > GROUND_BIT:
        best = min(((c, i, j) for i in range(len(rows)) for j in range(i)
                    if (c := cost(rows[i], rows[j])) is not None), default=None)
        if best is None:
            break
        _, i, j = best
        a, b = rows.pop(i), rows.pop(j)
        rows.append((a[0] | b[0], a[1] + b[1]))
    return {tuple(sorted(members)): choices for members, choices in rows}


def body_colliders(facts, chains, rest_world, light=False):
    """Map the author's bodies onto the moving particles.

    Light physics keeps only the nearest shapes, and none for merged cloth. That costs the
    most, because every link is checked against every shape, so it follows the thighs instead.
    """
    filters = {row["bone"]: row for row in facts["filters"]}
    particles = []
    owners = []
    for chain in chains:
        joints = chain["joints"]
        if chain.get("sheet_column") or light and chain.get("cloth"):
            chain.pop("patch_segments", None)
            for joint in joints[1:]:
                joint.update(override_collision_filter=True, group_mask=1, collision_mask=0)
            continue
        for parent, joint in zip(joints, joints[1:]):
            source = filters.get(parent["bone"])
            world = rest_world.get(joint["bone"])
            if source and source["Group"] < 16 and world is not None:
                group = 1 << source["Group"]
                joint.update(override_collision_filter=True, group_mask=group, collision_mask=0)
                start = rest_world.get(parent["bone"], world)
                start, end = [start[i] for i in (3, 7, 11)], [world[i] for i in (3, 7, 11)]
                particles.append((joint, group, source["Mask"], start, end))
                owners.append(chain)

    # IAS applies one filter to each moving node. Use the same shape bit for
    # colliders that affect the same particles, including rest-overlap exemptions.
    bodies = facts["colliders"]
    candidates = [[] for _ in particles]
    allowed = defaultdict(set)
    clearance = defaultdict(list)
    wanted = {} if light else close_gaps(facts, chains, rest_world)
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
            clearance[body_index].append(gap)
            allowed[body_index].add(index)

    # Original PMX groups often enable a whole character on each hair bone.
    # Keep near contacts first for IAS and always retain shapes already within
    # the moving particle's own radius of contact in the fitted pose.
    coverage = defaultdict(list)
    filtered = 0
    nearest = MAX_LIGHT_COLLIDERS if light else MAX_COLLIDERS_PER_PARTICLE
    for index, pairs in enumerate(candidates):
        radius = particles[index][0]["radius"]
        for rank, (gap, body_index) in enumerate(sorted(pairs)):
            if rank < nearest or gap <= radius:
                coverage[body_index].append((index, gap))
            else:
                filtered += 1

    # Colliding whole links costs several times more than colliding their joints.
    # It only pays where a limb is thin enough to pass between two joints.
    sagging = set()
    for body_index, entries in coverage.items():
        for index, _ in entries:
            joint, _, _, start, end = particles[index]
            span, half = bodies[body_index]["radius"] + joint["radius"], math.dist(start, end) / 2
            if half >= span or span - math.sqrt(span * span - half * half) > LINK_SAG:
                sagging.add(id(owners[index]))
    for chain in chains:
        if chain.get("patch_segments") and id(chain) not in sagging:
            del chain["patch_segments"]

    groups = defaultdict(list)
    for body_index, entries in coverage.items():
        members = tuple(index for index, _ in entries)
        groups[members].append((min(gap for _, gap in entries), body_index))

    groups = share_bits(groups, allowed)
    result = []
    by_coverage = sorted(groups.items(), key=lambda item: (min(item[1]), -len(item[0])))
    for index, (members, choices) in enumerate(by_coverage[:GROUND_BIT]):
        bit = 1 << index
        for member in members:
            particles[member][0]["collision_mask"] |= bit
        for _, body_index in choices:
            body = bodies[body_index]
            collider = {key: body[key] for key in ("name", "bone", "kind", "a", "b", "radius")}
            # Growing stops at the resting cloth, so a standing figure keeps its shape.
            collider["radius"] = max(body["radius"], min(
                wanted.get(body_index, 0.), body["radius"] + min(clearance[body_index])))
            result.append(dict(collider, group_mask=bit, collision_mask=body["Mask"]))
    if groups or excluded:
        dropped = sum(len(choices) for _, choices in by_coverage[GROUND_BIT:])
        print(f"PMX IAS: {len(result)} body colliders, {excluded} rest-overlap pairs exempted, "
              f"{filtered} distant pairs filtered, {dropped} colliders beyond the IAS mask")
    return result


def ground_plane(chains, rest_world):
    """Add the IAS floor under cloth long enough to touch it."""
    touching = []
    for chain in chains:
        points = [rest_world[j["bone"]][3:12:4] for j in chain["joints"] if j["bone"] in rest_world]
        if not chain.get("cloth") or len(points) != len(chain["joints"]):
            continue
        if points[0][2] > 0 and points[0][2] < math.fsum(math.dist(a, b) for a, b in zip(points, points[1:])) + .05:
            touching.append(chain)
    particles = []
    for chain in touching:
        drops = [*chain.get("drops", ()), 0.]
        for index, joint in enumerate(chain["joints"][1:]):
            # A particle joins two links and has to clear the lower edge of both.
            particles.append((joint, max(drops[index:index + 2], default=0.)))
    step = max((drop for _, drop in particles), default=0.) / (GROUND_LEVELS - 1)
    levels = set()
    for joint, drop in particles:
        level = min(GROUND_LEVELS - 1, math.ceil(drop / step - 1e-6)) if step > .005 else 0
        levels.add(level)
        if not joint.get("override_collision_filter"):
            joint.update(override_collision_filter=True, group_mask=1, collision_mask=0)
        joint["collision_mask"] |= 1 << GROUND_BIT + level
    # The model stands on z = 0 of the Unit root.
    return [dict(name=f"cloth_ground_{level}", bone="", kind="PLANE", a=[0., 0., level*step if level else 0.], b=[0., 0., 1.],
                 radius=0., group_mask=1 << GROUND_BIT + level, collision_mask=0xFFFFFFFF) for level in sorted(levels)]


def _cloth_neighbours(facts, chains):
    """Cloth columns joined side by side, split into those with equal and unequal joint counts."""
    owner = {j["bone"]: i for i, chain in enumerate(chains) if chain.get("cloth") for j in chain["joints"]}
    level = {j["bone"]: i for chain in chains if chain.get("cloth") for i, j in enumerate(chain["joints"])}
    rows = defaultdict(set)
    for first, second in facts.get("laterals", ()):
        a, b = owner.get(first), owner.get(second)
        if a is not None and b is not None and a != b:
            rows[min(a, b), max(a, b)].add(min(level[first], level[second]))
    near = defaultdict(set)
    uneven = defaultdict(set)
    for (a, b), levels in rows.items():
        # A shared waistband alone does not close a slit.
        if len(levels) > 1:
            joined = near if len(chains[a]["joints"]) == len(chains[b]["joints"]) else uneven
            joined[a].add(b)
            joined[b].add(a)
    return near, uneven


def _at_height(points, z):
    """Where a hanging column crosses a height, or None above and below it."""
    for a, b in zip(points, points[1:]):
        if min(a[2], b[2]) <= z <= max(a[2], b[2]) and a[2] != b[2]:
            t = (a[2] - z) / (a[2] - b[2])
            return [x + t * (y - x) for x, y in zip(a, b)]
    return None


def close_gaps(facts, chains, rest_world):
    """Radius that keeps a body part from slipping between two cloth columns, by body index.

    IAS collides with the bones of a column, never with the skin between two of them. A limb
    aimed at the middle of the gap only meets both columns once its radius spans the gap.
    """
    near, _ = _cloth_neighbours(facts, chains)
    columns = {}
    for i in near:
        points = [rest_world.get(j["bone"]) for j in chains[i]["joints"]]
        if all(world is not None for world in points):
            columns[i] = [[world[k] for k in (3, 7, 11)] for world in points]
    result = {}
    for index, body in enumerate(facts["colliders"]):
        # A skirt widens towards the hem, so the lowest point of the limb meets the widest gap.
        z = min(body["restA"][2], body["restB"][2])
        crossing = {i: point for i, points in columns.items() if (point := _at_height(points, z))}
        gap = max((math.dist(crossing[a], crossing[b]) for a in crossing for b in near[a]
                   if a < b and b in crossing), default=0.)
        if gap:
            result[index] = math.hypot(body["radius"], gap / 2)
    return result


def cloth_links(facts, chains):
    """Hold neighbouring cloth columns together, following side joints and connected skin.

    One IAS link only resists its own pair, so a pulled column would still open
    the seam next to it. Linking a few columns further spreads the pull.
    """
    near, uneven = _cloth_neighbours(facts, chains)
    # A strip needs equal columns. Join the two sides of a shorter one directly.
    for middle in uneven:
        for a in uneven[middle]:
            near[a] |= {b for b in uneven[middle] - {a}
                        if len(chains[a]["joints"]) == len(chains[b]["joints"])}
    pairs = set()
    for start in near:
        seen, edge = {start}, {start}
        for _ in range(CLOTH_REACH):
            edge = {n for i in edge for n in near[i]} - seen
            seen |= edge
            pairs.update((min(start, i), max(start, i)) for i in edge)
    result = []
    for a, b in sorted(pairs):
        result.append({"name": f"cloth_{a}_{b}", "chain_a": chains[a]["name"], "chain_b": chains[b]["name"],
                       "flags": 1, "coupling": 1., "max_correction": 1.})
    # The shorter column itself can only follow the mean motion of its neighbours.
    result.extend({"name": f"cloth_{a}_{b}", "chain_a": chains[a]["name"], "chain_b": chains[b]["name"],
                   "flags": 0, "coupling": 1., "max_correction": 1.}
                  for a in sorted(uneven) for b in sorted(uneven[a]) if a < b)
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
        if chain_a != chain_b and level_a == level_b and not chains[chain_a].get("cloth"):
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
