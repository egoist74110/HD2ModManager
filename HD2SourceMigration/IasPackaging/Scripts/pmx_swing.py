"""Project an authored PMX angular box onto the two swing directions of an IAS edge."""

import math
from statistics import median
from chain_geometry import (bend_shares, drag_per_step, edge_lengths,
                            supported_response)


def dot(a, b):
    return sum(x * y for x, y in zip(a, b))


def cross(a, b):
    x, y, z = a
    u, v, w = b
    return y * w - z * v, z * u - x * w, x * v - y * u


def unit(v):
    length = math.hypot(*v)
    return tuple(x / length for x in v)


def rotate(v, axis, angle):
    cosine, sine = math.cos(angle), math.sin(angle)
    projection = dot(axis, v) * (1 - cosine)
    return tuple(x * cosine + y * sine + z * projection for x, y, z in zip(v, cross(axis, v), axis))


def swing(joint, parent, child):
    """IAS models swing with an ellipse and cannot separately constrain limb twist."""
    segment = tuple(child[i] - parent[i] for i in (3, 7, 11))
    if math.hypot(*segment) < 1e-6:
        return None
    direction = unit(segment)
    bounds = [(max(-math.pi, min(math.pi, lo)), max(-math.pi, min(math.pi, hi)))
              if lo <= hi else (-math.pi, math.pi)
              for lo, hi in zip(joint["minimum"], joint["maximum"])]
    axes = [unit(axis) for axis in joint["axes"]]
    reference = direction
    for axis, (lo, hi) in zip(axes, bounds):
        reference = rotate(reference, axis, (lo + hi) * .5)

    # At bind, an angular change about a joint axis moves the edge along axis × edge.
    # The eigenvectors of the projected angular radii give the swing ellipse axes.
    helper = min(axes, key=lambda axis: abs(dot(axis, direction)))
    tangent = unit(cross(helper, direction))
    across = cross(direction, tangent)
    xx = xy = yy = 0.0
    for axis, (lo, hi) in zip(axes, bounds):
        motion = cross(axis, direction)
        x = .5 * (hi - lo) * dot(motion, tangent)
        y = .5 * (hi - lo) * dot(motion, across)
        xx += x * x
        xy += x * y
        yy += y * y
    angle = .5 * math.atan2(2 * xy, xx - yy)
    primary = tuple(math.cos(angle) * a + math.sin(angle) * b for a, b in zip(tangent, across))
    size = math.hypot(xx - yy, 2 * xy)
    big = min(math.pi, math.sqrt(max(0., .5 * (xx + yy + size))))
    small = min(math.pi, math.sqrt(max(0., .5 * (xx + yy - size))))
    # World directions are serialized in the actual parent bone's local basis.
    def local(v):
        return unit(tuple(dot(v, parent[column:12:4]) for column in range(3)))

    result = {"reference_mode": "EXPLICIT_LOCAL", "reference_direction": local(reference)}
    if small < 1e-5 and big > 1e-5:
        result.update(limit_kind="HINGE", limit_axis=local(cross(direction, primary)),
                      limit_angle=big, limit_angle2=big)
    else:
        result.update(limit_kind="SPHERICAL", limit_axis=local(primary),
                      limit_angle=max(.0001, big), limit_angle2=max(.0001, small))
    return result


LOCKED = math.radians(.1)
# Authors also pin a lock of hair with a degree or two. In MMD the solver slack
# still moves it, here it would be a rod. It counts as locked unless many
# such joints already add up to a visible bend.
NEARLY_LOCKED = math.radians(3.)
# Two links are enough for a short ribbon. Anything smaller stays an ornament.
SHORT_STRIP = .1
STRIP_BEND = math.radians(36.)


def yield_locks(limits, lengths, stiffness):
    """Give a serial strip of locked PMX bodies the bend its links imply.

    Bullet satisfies a chain of zero-width 6DoF stops only approximately, so
    dynamic bodies joined this way still trail as cloth or hair. IAS solves
    each stop exactly and would weld the strip instead. A single locked
    ornament, a lock with an authored spring, or a locked attachment on an
    otherwise free strip keeps its original meaning.
    """
    spans = lengths[:-1]
    tight = 2 * math.fsum(max(j["limit_angle"], j["limit_angle2"]) for j in limits) < STRIP_BEND
    locked = [max(j["limit_angle"], j["limit_angle2"]) <= (NEARLY_LOCKED if tight else LOCKED) for j in limits]
    if (len(limits) < 2 or len(limits) == 2 and math.fsum(lengths) < SHORT_STRIP
            or any(k > 0 for k, lock in zip(stiffness, locked) if lock)
            or 2 * math.fsum(s for s, lock in zip(spans, locked) if lock) <= math.fsum(spans)):
        return False
    # Joints follow the animated frames, so widen the cones along the strip.
    # Every cone holds the sum of the bends above it. The arc share of one
    # total turn makes the result independent of how finely it was divided.
    total = 0.
    for limit, lock, share in zip(limits, locked, bend_shares(lengths), strict=True):
        own = 0. if lock or limit["limit_kind"] == "HINGE" else limit["limit_angle2"]
        total = min(STRIP_BEND, total + max(own, STRIP_BEND * share))
        if limit["limit_kind"] == "HINGE":
            limit.update(limit_axis=_across(limit["reference_direction"]))
        limit.update(limit_kind="SPHERICAL", limit_angle=total, limit_angle2=total)
    return True


def bound_separation(limits, names, rows, rest, lengths):
    """Shrink a yielding column until it cannot tear away from its neighbours.

    Every side of a seam may use half of the authored gap. Compare the tip
    displacement the cones permit with that gap at each laterally joined row.
    """
    fit = 1.
    travel = 0.
    for index, name in enumerate(names[:-1]):
        gaps = [math.dist(rest[n][3:12:4], rest[name][3:12:4])
                for n in rows[name].get("laterals", ()) if n in rest]
        if gaps and travel > 0:
            fit = min(fit, .5 * min(gaps) / travel)
        travel += lengths[index] * math.sin(min(math.pi / 2, limits[index]["limit_angle"]))
    for limit in limits:
        limit["limit_angle"] *= fit
        limit["limit_angle2"] *= fit


def is_mount(names, rows, rest):
    """A locked strip shorter than a branch hanging from it is that branch's mount.

    Freeing the mount would whip the branch around by its own swing on top.
    """
    strip = set(names[:-1])
    children = {}
    for name, row in rows.items():
        children.setdefault(row.get("parentInExtra"), []).append(name)
    own = math.fsum(edge_lengths(names[:-1], rest))
    stack = [(c, n, 0.) for n in strip for c in children.get(n, ()) if c not in strip]
    seen = set(strip)
    while stack:
        name, parent, reach = stack.pop()
        if name in seen or name not in rest:
            continue
        seen.add(name)
        # Count skinned links only. Virtual tips are not rows of their own.
        reach += math.dist(rest[name][3:12:4], rest[parent][3:12:4])
        if reach > own:
            return True
        stack.extend((c, name, reach) for c in children.get(name, ()))
    return False


def authored_swing(names, rows, rest):
    """Swing implied by a PMX chain: its widest stop, or the bend of a locked strip."""
    joints = [rows[n].get("pmxJoint") for n in names[:-1]]
    lengths = edge_lengths(names, rest)
    if not lengths or not all(joints):
        return 0.
    limits = [swing(j, rest[a], rest[b]) for j, a, b in zip(joints, names, names[1:])]
    if None in limits:
        return 0.
    springs = [max(0., *j["angularSpring"]) for j in joints]
    if not is_mount(names, rows, rest) and yield_locks(limits, lengths, springs):
        bound_separation(limits, names, rows, rest, lengths)
        return max(j["limit_angle"] for j in limits)
    widest = max(max(j["limit_angle"], j["limit_angle2"]) for j in limits)
    return widest if widest > LOCKED else 0.


def _across(direction):
    helper = min(((1., 0., 0.), (0., 1., 0.), (0., 0., 1.)), key=lambda a: abs(dot(a, direction)))
    return unit(cross(helper, direction))


def accessory_drag(lengths, limits, stiffness, gravity):
    """Estimate a damping floor for wide, freely swinging serial PMX pivots."""
    if (len(lengths) < 3 or any(j["limit_kind"] != "SPHERICAL" or j["limit_angle2"] <= .0001
                                for j in limits)):
        return 0.
    freedom = math.fsum(j["limit_angle"] for j in limits)
    if freedom <= math.pi / 3:
        return 0.
    # Nominal 60 Hz, as in the other response floors. Estimate one-step
    # restoring fractions from a simple pendulum and the original spring.
    # The final control rod can be much longer than the physical spans.
    pull = max(abs(gravity) / (3600 * median(lengths[:-1])),
               -math.expm1(-median(stiffness) / 60))
    root = math.sqrt(pull)
    # For damped position correction, matched roots occur at 2r/(1+r).
    # Cap this estimate so the free end can still overshoot.
    return min(.35, 2 * root / (1 + root))


def draped_strip(names, rows, lengths, limits, stiffness):
    """A long, freely jointed strip outside a skirt: a sleeve or a sash.

    Count real spans only. A long unskinned lever is no evidence of cloth. One
    locked link in between does not stop the rest of the strip from swinging.
    """
    return (len(limits) >= 4 and max(stiffness) < DRAPE_SPRING and all(j["limit_kind"] == "SPHERICAL" for j in limits)
            and math.fsum(lengths[:-1]) >= .35
            and math.fsum(j["limit_angle"] for j in limits) >= math.pi / 2
            and not any(rows[n].get("isSkirt") for n in names[:-1]))


def support_forks(chains, rows, weighted, rest, fixed_dt, helmet):
    """Restore a common hanging shape for serial, gravity-only PMX forks.

    The simulated path decomposition separates branches which were one
    rigid-body tree. The default IAS gravity is then applied on the moving
    trunk and again at each child pivot. Use the authored rest directions
    with one return time scale for the tree. Never cross an authored spring,
    angular lock, shared non-PMX driver or strongly damped attachment.
    """
    eligible = {}
    owner = {}
    for index,chain in enumerate(chains):
        joints = chain["joints"]
        names = [j["bone"] for j in joints[:-1]]
        if (not names or not chain.get("root_swing") or not chain.get("local_bend")
                or chain.get("stiffness") != 0 or chain.get("damping", 1) >= drag_per_step(.15, fixed_dt)
                or not weighted.intersection(names)
                or any(not rows[n].get("pmxJoint") or rows[n].get("isSkirt") for n in names)
                or any(j.get("limit_kind") != "SPHERICAL" or j["limit_angle2"] <= .0001
                       for j in joints[1:])):
            continue
        eligible[index] = names
        owner.update((n,index) for n in names)
    children = {}
    for index,names in eligible.items():
        parent = owner.get(rows[names[0]].get("parentInExtra"))
        if parent is not None:
            children.setdefault(parent, []).append(index)
    for root in children:
        trunk = eligible[root]
        first = rows[trunk[0]]
        if first.get("parentInExtra") in rows or not (helmet or first.get("headRoot")):
            continue
        # Exclude the unweighted tip and short decorative forks.
        length = math.fsum(edge_lengths(trunk, rest))
        if length < .25 or len(weighted.intersection(trunk)) < 3:
            continue
        spring = 1. / length
        pull = math.sqrt(-math.expm1(-spring/60))
        drag = drag_per_step(.85 * 2*pull/(1+pull), fixed_dt)
        family = [root]
        for index in family:
            family.extend(children.get(index, ()))
            chain = chains[index]
            chain["gravity"][2] = 0.
            chain["stiffness"] = spring
            old = chain["damping"]
            chain["damping"] = max(drag,old)
            for j in chain["joints"][1:]:
                j["stiffness_scale"] = 1.
                j["damping_scale"] = max(drag,old*j["damping_scale"])/chain["damping"]


# Steps shake the body at up to about 2.7 Hz. Short pendants must stay slower.
PENDANT_RATE = 2 * math.pi * 1.4
PENDANT_RETURN = 12.
PENDANT_DRAG = .35


def settle_pendants(chains, rows, rest, fixed_dt):
    """Let short, gravity-only pendants follow with a light sway.

    They are too short to carry a wave. Left free they resonate with the steps,
    and local frames add the swing of every link, or of a strip they hang from.
    """
    for chain in chains:
        names = [j["bone"] for j in chain["joints"]]
        if (len(names) > 4 or chain.get("cloth") or chain.get("stiffness") != 0
                or not chain["gravity"][2] < 0
                or any(not rows[n].get("pmxJoint") or rows[n].get("isSkirt") for n in names[:-1])):
            continue
        reach = math.fsum(edge_lengths(names, rest))
        chain["gravity"][2] = max(chain["gravity"][2], -PENDANT_RATE**2 * reach)
        old, drag = chain["damping"], drag_per_step(PENDANT_DRAG, fixed_dt)
        chain["damping"] = max(old, drag)
        for joint in chain["joints"][1:]:
            joint["damping_scale"] = max(old * joint["damping_scale"], drag) / chain["damping"]
            joint["stiffness_scale"] = 1.
        chain.update(stiffness=PENDANT_RETURN, local_bend=False)


def panel_swing(names, rows, rest, lengths, limits):
    """Bound separation along a closed PMX row while allowing the panel to flare."""
    # Reorienting an already elliptical stop would discard the authored
    # swing plane. Only approximate round stops, and inscribe the new swing
    # in the smaller radius so the old range cannot be exceeded.
    if not limits or len(limits) != len(names) - 1 or len(lengths) != len(limits):
        return
    if any(j["limit_angle2"] < .95 * j["limit_angle"] for j in limits):
        return
    axes = []
    for name, limit in zip(names[:-1], limits, strict=True):
        sides = rows[name].get("panelNeighbours")
        if (not sides or len(sides) != 2 or sides[0] == sides[1] or name in sides
                or any(n not in rest for n in sides)):
            return
        parent = rest[name]
        a, b = [tuple(rest[n][i] for i in (3, 7, 11)) for n in sides]
        across = tuple(x-y for x, y in zip(b, a))
        local = tuple(dot(across, parent[column:12:4]) for column in range(3))
        normal = cross(local, limit["reference_direction"])
        if not math.hypot(*normal) > 1e-6:
            return
        axes.append(unit(normal))
    # The unweighted terminal lever is not part of the hanging fabric.
    # Allocate half of the mean spacing to each moving side of a seam.
    end = tuple(rest[names[-2]][i] for i in (3, 7, 11))
    span = math.fsum(lengths[:-1])
    left, right = math.dist(end, a), math.dist(end, b)
    if not (left > 1e-6 and right > 1e-6 and span > 1e-6):
        return
    cap = max(.0001, math.atan2(.25 * (left + right), span))
    for axis, limit in zip(axes, limits, strict=True):
        if cap < limit["limit_angle2"]:
            limit.update(limit_axis=axis, limit_angle=limit["limit_angle2"], limit_angle2=cap)


# Free enough to hang, trail and fold on the floor. The return must stay well
# below the stride rate: near 1 Hz it resonates with walking and the whole
# strip sweeps from side to side instead of passing a wave from seam to hem.
CLOTH_RETURN = .2
CLOTH_DRAG = .07
CLOTH_BEND = math.radians(75.)
CLOTH_BEND_LENGTH = .7
# A raised thigh lifts the front of a skirt far. The links between the columns keep
# them side by side. An elliptical stop would add little to that and nearly double
# what IAS spends on the skirt.
CLOTH_LIFT = math.radians(90.)
CLOTH_LIFT_LENGTH = .35
CLOTH_RADIUS = .012


def apply_cloth(chain, names, rest, fixed_dt, sheet=False):
    """Let a merged strip hang under real gravity.

    Stops are cones around the animated links, so they widen along the strip:
    the seam keeps its flare while the hem can fold flat on the floor.
    """
    lengths = edge_lengths(names, rest)
    if not lengths:
        raise ValueError(f"IAS 布料骨段长度无效：{names[0]}")
    travel = 0.
    for joint, length in zip(chain["joints"][1:], lengths):
        travel += length
        angle = CLOTH_BEND * min(1., travel / CLOTH_BEND_LENGTH)
        joint.update(radius=CLOTH_RADIUS, limit_kind="CONE", limit_angle=angle, limit_angle2=angle,
                     stiffness_scale=1., damping_scale=1.)
    if sheet and {"l_thigh", "r_thigh"} <= rest.keys():
        root = rest[names[0]]
        travel = 0.
        for joint, length in zip(chain["joints"][1:], lengths):
            travel += length
            if travel > .75 * root[11]:
                break  # What lies on the floor has to spread freely.
            angle = CLOTH_LIFT * min(1., travel / CLOTH_LIFT_LENGTH)
            joint.update(limit_angle=angle, limit_angle2=angle)
    # IAS only collides the joints by default, so a leg would pass between two of them.
    chain.update(cloth=True, patch_segments=list(range(1, len(chain["joints"]))), local_bend=False, stiffness=CLOTH_RETURN,
                 damping=drag_per_step(CLOTH_DRAG, fixed_dt), gravity=[0., 0., -9.81])


# Long hair needs the same travelling wave, held a little closer to its style.
HAIR_RETURN = 2.
HAIR_DRAG = .15
HAIR_GRAVITY = -3.
# Beyond this length the same pull would hold a braid out like a rod. It hangs by its weight instead.
HAIR_LENGTH = .6
HAIR_BEND = math.radians(40.)
# Arms move faster than hips, so a sleeve needs a little more air than a skirt.
DRAPE_BEND = math.radians(60.)
DRAPE_DRAG = .3
# A firmer authored spring holds a shape. That is a stiff ornament, not cloth.
DRAPE_SPRING = 4.
# The cuff keeps to the arm up to this much authored bend. Below it the sleeve hangs.
DRAPE_CUFF = math.radians(30.)
DRAPE_TURN = 90.
# IAS drag pulls towards the animated pose. A long ribbon on the head would
# turn with it like a broom, so it keeps less of it than a skirt.
RIBBON_DRAG = .055
# A braid that splits further down would bounce between its stops at every step and
# whip its strands, whose own root turns with it. The trunk only sways.
TRUNK_DRAG = .6
# On a steady trunk the strands can be looser, so they trail when the head turns.
STRAND_RETURN = .7


def apply_firmness(chain, rows):
    """The user's own soft or stiff choice for a part, on top of whatever the rules picked."""
    firmness = float(rows.get(chain["joints"][0]["bone"], {}).get("firmness") or 1.)
    if firmness == 1.:
        return
    # A cloth return is close to zero, so scaling it alone would not be visible.
    chain["stiffness"] = min(1000., (chain.get("stiffness", 8.) + (1. if firmness > 1. else 0.)) * firmness ** 2)
    if "damping" in chain:
        chain["damping"] = min(1., chain["damping"] * firmness)
    for joint in chain["joints"][1:]:
        for key in ("limit_angle", "limit_angle2"):
            if joint.get(key):
                joint[key] = min(math.radians(120.), joint[key] * firmness ** -.5)


def free_strands(chains, bones, rest, fixed_dt):
    """Give hanging hair its weight unless it swings a ribbon at its tip like a lever.

    Forks hang from a moving link, so whatever carries them adds to their own swing.
    """
    parents = {b["name"]: b.get("parent") for b in bones}
    owner = {j["bone"]: chain["name"] for chain in chains for j in chain["joints"][1:]}
    owner.update({c["joints"][0]["bone"]: c["name"] for c in chains if c.get("root_swing")})
    carriers = set()
    by_name = {chain["name"]: chain for chain in chains}
    bent = {(c["name"], j["bone"]): j.get("limit_angle", 0.) for c in chains for j in c["joints"][1:]}
    for chain in chains:
        bone = parents.get(chain["joints"][0]["bone"])
        while bone and bone not in owner:
            bone = parents.get(bone)
        if bone and owner[bone] != chain["name"]:
            carriers.add(owner[bone])
            if chain.get("cloth"):
                chain["damping"] = drag_per_step(RIBBON_DRAG, fixed_dt)
            carrier = by_name[owner[bone]]
            if chain.get("hanging") and carrier.get("hanging"):
                steady = drag_per_step(TRUNK_DRAG, fixed_dt)
                for joint in carrier["joints"][1:]:
                    joint["damping_scale"] = max(1., carrier["damping"] * joint["damping_scale"] / steady)
                carrier["damping"] = steady
                if chain["stiffness"] <= HAIR_RETURN and chain["name"] not in carriers:
                    chain["stiffness"] = STRAND_RETURN
            if chain.get("draped") and carrier.get("draped"):
                room = max(math.radians(5.), DRAPE_BEND - bent.get((carrier["name"], bone), 0.))
                for joint in chain["joints"][1:]:
                    angle = min(room, joint["limit_angle"])
                    joint.update(limit_angle=angle, limit_angle2=angle)
    for chain in chains:
        if not chain.get("hanging") or chain["name"] in carriers:
            continue
        ends = [rest[chain["joints"][i]["bone"]] for i in (0, -1)]
        fall = unit([ends[1][i] - ends[0][i] for i in (3, 7, 11)])
        # Hair styled against gravity needs its return to keep the shape.
        plumb = max(chain.get("heavy", 0.), min(1., max(0., (-fall[2] - .7) / .2)))
        chain["gravity"][2] = HAIR_GRAVITY + plumb * (-9.81 - HAIR_GRAVITY)


# Only the trunk sways under a hanging cloth. A sleeve has to follow its arm.
CLOTH_TRUNK = {"hips", "spine", "spine1", "spine2", "chest"}
# Steps turn the hips by about 12 degrees. Lying down or rolling goes far beyond
# the hold and has to carry the cloth along, so the correction fades out again.
CLOTH_STEADY = 30.
CLOTH_FOLLOW = 90.


def steady_cloth(chains, bones, rest, trunk_bones, available):
    """Cancel the sway of the trunk in the animated target of hanging cloth.

    IAS pulls and drags every link towards the animated skeleton. Turning hips
    therefore sweep a long hem from side to side like a rigid broom. One pose
    rule per column turns its root back by the angle the trunk makes with the
    character, so the hem only moves because the waist and the air move it.
    Leaning forward does not sweep. It stays, or the seat would push through.
    """
    if not {"l_thigh", "r_thigh"} <= rest.keys():
        return [], [c["joints"][0]["bone"] for c in chains if c.get("cloth")]
    lateral = unit([rest["l_thigh"][i] - rest["r_thigh"][i] for i in (3, 7, 11)])
    parents = {b["name"]: b.get("parent") for b in bones}
    simulated = {j["bone"] for c in chains for j in c["joints"][0 if c.get("root_swing") else 1:]}
    rules, skipped = [], []
    for chain in chains:
        if not chain.get("cloth") or not chain.get("root_swing"):
            continue
        target = chain["joints"][0]["bone"]
        source = parents.get(target)
        while source and source not in trunk_bones and source not in simulated:
            source = parents.get(source)
        if source not in CLOTH_TRUNK or source in simulated:
            continue
        reference = source
        while parents.get(reference):
            reference = parents[reference]
        if reference == source or not {source, reference, target} <= rest.keys() \
                or any(target in names and not {source, reference} <= names for names in available):
            skipped.append(target)
            continue
        carrier, base, own = (rest[n] for n in (source, reference, target))
        axes = []
        for index, axis in enumerate("XYZ"):
            # The trunk's axis, seen from the bone that turns against it.
            sway = [carrier[row + index] for row in (0, 4, 8)]
            lean = dot(sway, lateral)
            sway = [v - lean * a for v, a in zip(sway, lateral)]
            turned = [-CLOTH_STEADY * sum(v * own[row + column] for v, row in zip(sway, (0, 4, 8)))
                      for column in range(3)]
            axes.append({"axis": axis, "secondary_axis": axis, "invert": False, "invert_secondary": False,
                         "interpolation": "LINEAR",
                         "points": [[-CLOTH_FOLLOW, [0., 0., 0.]], [-CLOTH_STEADY, [-v for v in turned]],
                                    [CLOTH_STEADY, turned], [CLOTH_FOLLOW, [0., 0., 0.]]]})
        relative = [[sum(base[row + a] * carrier[row + b] for row in (0, 4, 8)) for b in range(3)] for a in range(3)]
        rules.append({"enabled": True, "version": 2, "target": target, "source": source, "reference": reference,
                      "neutral": quaternion(relative), "combination": "SINGLE", "influence": 1., "axes": axes})
    return rules, skipped


def steady_sleeves(chains, bones, rest, trunk_bones, available):
    """Keep the animated target of a sleeve from being swung around by the arm.

    IAS drags every link along with the animated skeleton. A sleeve that continues
    the forearm is a lever as long as the arm itself, and running whips its end above
    the shoulder. The cuff follows the arm. The first bone below it turns back by the
    angle the arm makes with the chest, so gravity and air move the rest.
    """
    parents = {b["name"]: b.get("parent") for b in bones}
    owner = {}
    for chain in chains:
        if chain.get("draped"):
            total = 0.
            for joint, bend in zip(chain["joints"], chain["draped"]):
                total += bend
                owner[joint["bone"]] = chain, total
    rules, skipped = [], []
    for chain in chains:
        if not chain.get("draped"):
            continue
        names = [j["bone"] for j in chain["joints"]]
        # A fork continues the bend of the strip it leaves. One rule turns all that hangs below it.
        base, source = 0., parents.get(names[0])
        while source and source not in trunk_bones:
            if source in owner:
                base += owner[source][1]
                source = owner[source][0]["joints"][0]["bone"]
            source = parents.get(source)
        if base > DRAPE_CUFF or source is None or source in CLOTH_TRUNK:
            continue
        reference = source
        while reference and reference not in CLOTH_TRUNK:
            reference = parents.get(reference)
        target = next((n for n in names[:-1] if base + owner[n][1] > DRAPE_CUFF), None)
        if target is None:
            continue
        needed = {source, reference, target}
        if reference is None or not needed <= rest.keys() \
                or any(target in group and not needed <= group for group in available):
            skipped.append(chain["name"])
            continue
        carrier, trunk, own = (rest[n] for n in (source, reference, target))
        axes = []
        for index, axis in enumerate("XYZ"):
            turned = [-DRAPE_TURN * sum(carrier[row + index] * own[row + column] for row in (0, 4, 8))
                      for column in range(3)]
            axes.append({"axis": axis, "secondary_axis": axis, "invert": False, "invert_secondary": False,
                         "interpolation": "LINEAR",
                         "points": [[-180., [0., 0., 0.]], [-DRAPE_TURN, [-v for v in turned]],
                                    [DRAPE_TURN, turned], [180., [0., 0., 0.]]]})
        relative = [[sum(trunk[row + a] * carrier[row + b] for row in (0, 4, 8)) for b in range(3)] for a in range(3)]
        rules.append({"enabled": True, "version": 2, "target": target, "source": source, "reference": reference,
                      "neutral": quaternion(relative), "combination": "SINGLE", "influence": 1., "axes": axes})
    return rules, skipped


# The part of a skirt above the knee stays this close to its driven pose. Below, it hangs freely.
THIGH_HOLD = math.radians(20.)
# A quick turn would press the first link into the hip, where the skin fits tightly.
WAIST_HOLD = math.radians(4.)
THIGH_REACH = 100.
# Nothing carries light cloth, so it sinks until a stop holds it. It may sink as far as the
# body leaves room, and a tight skirt keeps this much play.
BODY_SLACK = math.radians(.5)


def _lean_off_body(chain, rest, outward, knee):
    """Turn the stops of a column outwards so that it cannot sink further than to the skin."""
    points = [[rest[j["bone"]][i] for i in (3, 7, 11)] for j in chain["joints"]]
    count = next((i for i, p in enumerate(points) if p[2] <= knee), len(points))
    # The first entry belongs to the root, which does not sink.
    rooms = [None, *chain.get("rooms", ())][:count + 1]
    # Every joint turns all links below it, so what one uses up is gone for the others.
    used = [0.] * len(rooms)
    for index, joint in enumerate(chain["joints"][1:count + 1]):
        room = math.inf
        travel = 0.
        for end in range(index + 1, len(rooms)):
            travel += math.dist(points[end - 1], points[end])
            if rooms[end] is not None and travel > 1e-6:
                room = min(room, math.atan2(max(0., rooms[end] - used[end]), travel))
        inward = min(joint["limit_angle"], max(BODY_SLACK, room))
        travel = 0.
        for end in range(index + 1, len(rooms)):
            travel += math.dist(points[end - 1], points[end])
            used[end] += travel * math.sin(inward)
        lean = joint["limit_angle"] - max(BODY_SLACK, room)
        segment = [b - a for a, b in zip(points[index], points[index + 1])]
        axis = cross(segment, outward)
        if lean <= 0. or not math.hypot(*axis) > 1e-6:
            continue
        turned = rotate(unit(segment), unit(axis), lean)
        parent = rest[chain["joints"][index]["bone"]]
        joint.update(reference_mode="EXPLICIT_LOCAL",
                     reference_direction=unit([dot(turned, parent[column:12:4]) for column in range(3)]))


def follow_thighs(chains, linked, bones, rest, steady, available):
    """Open a skirt with the thighs instead of colliding with them.

    Every column turns at the waist with the nearer thigh: the front one with a lifted leg,
    the back one with a trailing leg, the outer one with a leg moved aside. IAS takes one rule per bone, so the correction for the
    hips moves to the joint below. The stops lean outwards where the body leaves no room. Returns the rules and the columns without one.
    """
    parents = {b["name"]: b.get("parent") for b in bones}
    result, skipped = [], []
    if not {"l_thigh", "r_thigh", "l_knee", "r_knee"} <= rest.keys():
        return steady, [c["name"] for c in chains if c["name"] in linked]
    at = {n: [rest[n][i] for i in (3, 7, 11)] for n in ("l_thigh", "r_thigh", "l_knee", "r_knee")}
    left = unit([a - b for a, b in zip(at["l_thigh"], at["r_thigh"])])
    forward = unit(cross(left, [0., 0., 1.]))
    middle = [(a + b) / 2 for a, b in zip(at["l_thigh"], at["r_thigh"])]
    knee = max(at["l_knee"][2], at["r_knee"][2])
    steadied = {rule["target"]: rule for rule in steady}
    for chain in chains:
        if not chain.get("cloth") or chain["name"] not in linked:
            continue
        root, below = (chain["joints"][i]["bone"] for i in (0, 1))
        start = rest[below]
        offset = [start[i] - m for i, m in zip((3, 7, 11), middle)]
        source = "l_thigh" if dot(offset, left) >= 0. else "r_thigh"
        reference = parents.get(source)
        needed = {source, reference, root}
        if not chain.get("root_swing") or len(chain["joints"]) < 3 or not needed <= rest.keys() \
                or any(names & {root, below} and not needed | {below} <= names for names in available):
            skipped.append(chain["name"])
            continue
        across = math.hypot(offset[0], offset[1])
        facing, aside = ((offset[0] * way[0] + offset[1] * way[1]) / across if across > 1e-6 else 0.
                         for way in (forward, left))
        lifted, trailing = (min(1., max(0., .5 + sign * facing)) for sign in (1., -1.))
        thigh, base, own = rest[source], rest[reference], rest[root]
        pitch, roll = ([sum(v * own[row + column] for v, row in zip(way, (0, 4, 8))) for column in range(3)]
                       for way in (left, forward))
        axes = []
        for index, axis in enumerate("XYZ"):
            along = [thigh[row + index] for row in (0, 4, 8)]
            points = []
            for angle in (-180., -THIGH_REACH, 0., THIGH_REACH, 180.):
                # Lifting a leg turns it backwards around the axis that points to the left.
                held = min(THIGH_REACH, max(-THIGH_REACH, angle))
                bent, spread = held * dot(along, left), held * dot(along, forward)
                bent *= trailing if bent > 0. else lifted
                spread *= max(0., aside if spread > 0. else -aside)
                points.append([angle, [bent * p + spread * r for p, r in zip(pitch, roll)]])
            axes.append({"axis": axis, "secondary_axis": axis, "invert": False, "invert_secondary": False,
                         "interpolation": "LINEAR", "points": points})
        relative = [[sum(base[row + a] * thigh[row + b] for row in (0, 4, 8)) for b in range(3)] for a in range(3)]
        result.append({"enabled": True, "version": 2, "target": root, "source": source, "reference": reference,
                       "neutral": quaternion(relative), "combination": "SINGLE", "influence": 1., "axes": axes})
        rule = steadied.pop(root, None)
        if rule:
            shift = [[sum(rest[below][row + a] * own[row + b] for row in (0, 4, 8)) for b in range(3)] for a in range(3)]
            result.append({**rule, "target": below, "axes": [
                {**axis, "points": [[angle, [dot(line, v) for line in shift]] for angle, v in axis["points"]]}
                for axis in rule["axes"]]})
        for parent, joint in zip(chain["joints"], chain["joints"][1:]):
            if rest[parent["bone"]][11] <= knee:
                break
            angle = min(WAIST_HOLD if parent is chain["joints"][0] else THIGH_HOLD, joint["limit_angle"])
            joint.update(limit_angle=angle, limit_angle2=angle)
        if across > 1e-6:
            _lean_off_body(chain, rest, [offset[0] / across, offset[1] / across, 0.], knee)
    return result + list(steadied.values()), skipped


def quaternion(m):
    """Rotation matrix rows to w, x, y, z."""
    squares = [1 + m[0][0] + m[1][1] + m[2][2], 1 + m[0][0] - m[1][1] - m[2][2],
               1 - m[0][0] + m[1][1] - m[2][2], 1 - m[0][0] - m[1][1] + m[2][2]]
    lead = max(range(4), key=squares.__getitem__)
    a, b, c = m[2][1] - m[1][2], m[0][2] - m[2][0], m[1][0] - m[0][1]
    x, y, z = m[1][0] + m[0][1], m[0][2] + m[2][0], m[2][1] + m[1][2]
    q = [(squares[0], a, b, c), (a, squares[1], x, y), (b, x, squares[2], z), (c, y, z, squares[3])][lead]
    size = math.hypot(*q)
    return [v / size for v in q]


def reach_below(name, rows, rest):
    """Longest skinned length that hangs below a bone, across forks."""
    children = {}
    for child, row in rows.items():
        children.setdefault(row.get("parentInExtra"), []).append(child)
    longest = 0.
    stack, seen = [(name, 0.)], {name}
    while stack:
        parent, reach = stack.pop()
        longest = max(longest, reach)
        for child in children.get(parent, ()):
            if child not in seen and child in rest and parent in rest:
                seen.add(child)
                stack.append((child, reach + math.dist(rest[child][3:12:4], rest[parent][3:12:4])))
    return longest


def hang_strip(limits, lengths, whole, bend=None):
    """Bound each link against the animated strip by the bends above it.

    MMD only approximates locks, so a strip that is mostly locked still sways as a
    whole. Its links get their arc share of the bend. Forks count towards the length,
    so a short trunk keeps its shape and leaves the swing to them. A locked attachment
    keeps the direction of what carries it.
    """
    bend = HAIR_BEND if bend is None else bend
    fixed = math.fsum(s for s, j in zip(lengths[:-1], limits) if j["limit_angle"] <= LOCKED)
    if 2 * fixed <= math.fsum(lengths[:-1]):
        whole = math.inf
    total = travel = 0.
    for limit, length in zip(limits, lengths, strict=True):
        travel += length
        total = max(total + limit["limit_angle"], bend * min(1., travel / whole))
        limit.update(limit_kind="SPHERICAL", limit_angle=min(bend, total), limit_angle2=min(bend, total))


def apply_motion(chain, names, rows, rest_world, fixed_dt, native_head_motion=False,
                 body_skirt_damping=False, automatic=False):
    lengths = edge_lengths(names, rest_world)
    if not lengths:
        return
    source = [rows[name].get("pmxJoint") for name in names[:-1]]
    if not all(source):
        return
    limits = [swing(joint, rest_world[parent], rest_world[child])
              for parent, child, joint in zip(names, names[1:], source)]
    if any(limit is None for limit in limits):
        return
    stiffness = [min(28., max(0., max(joint["angularSpring"])) * .1) for joint in source]
    damping = [-math.expm1(fixed_dt * math.log(max(1e-6, 1 - max(0., min(1., joint["angularDamping"])))))
               for joint in source]
    segments = len(source)
    drag_at_60hz = 0.
    hanging = False
    yielding = (automatic and not is_mount(names, rows, rest_world)
                and yield_locks(limits, lengths, stiffness))
    movable = [j for j in limits if max(j["limit_angle"], j["limit_angle2"]) > .0001]
    # One-axis hinges keep their authored plane. Turning each other's frames, even
    # small angles would add up to a complete fold, so they follow animated frames.
    hinged_strip = (native_head_motion and len(movable) >= 7
                    and all(limit["limit_kind"] == "HINGE" for limit in movable)
                    and math.fsum(limit["limit_angle"] for limit in movable) > math.radians(36.))
    long_strip = native_head_motion and segments >= 7 and bool(movable) and all(
        limit["limit_kind"] == "SPHERICAL" for limit in limits)
    draped = (automatic and not native_head_motion and max(damping) < drag_per_step(.15, fixed_dt)
              and draped_strip(names, rows, lengths, limits, stiffness))
    # isSkirt is established from the original lateral constraints, rig and
    # actual skin. A column without an authored return spring can fold away
    # from a neighbour as the legs move. Keep a common animated reference.
    # Explicit lateral links can break IAS sharing across garment units.
    panel = (automatic and body_skirt_damping and segments >= 4 and max(stiffness) == 0
             and all(rows[n].get("isSkirt") for n in names[:-1])
             and all(j["limit_kind"] == "SPHERICAL" and j["limit_angle2"] > .0001 for j in limits)
             and math.fsum(j["limit_angle"] for j in limits) > math.pi/2)
    if yielding:
        bound_separation(limits, names, rows, rest_world, lengths)
        # The authored sheet is held together sideways, which IAS cannot do
        # for columns of unequal length. A leg would push single columns out
        # of the sheet and tear it, so these columns follow the hips instead.
        if any(rows[n].get("laterals") for n in names[:-1]):
            chain["sheet_column"] = True
        spring, drag_at_60hz = supported_response(lengths[:-1])
        stiffness = [max(rate, spring) for rate in stiffness]
        # The lock held the authored drape. Uncompensated gravity would only
        # press the strip against its new stops.
        chain["gravity"][2] = 0.
    elif panel:
        panel_swing(names, rows, rest_world, lengths, limits)
        stiffness = [min(6., 1. / math.fsum(lengths))] * segments
        drag_at_60hz = .30
    elif draped:
        # A sleeve is modelled along the arm. When the arm lifts, it has to fall
        # away from that direction by itself, so it needs its weight and room.
        hanging = True
        chain["draped"] = [j["limit_angle"] for j in limits]
        hang_strip(limits, lengths, reach_below(names[0], rows, rest_world), DRAPE_BEND)
        chain["patch_segments"] = list(range(1, len(chain["joints"])))
        stiffness = [max(rate, CLOTH_RETURN) for rate in stiffness]
        drag_at_60hz = DRAPE_DRAG
    elif hinged_strip:
        # MMD turns every hinge from the one above, so small stops add up along the strip.
        # Here they are measured from the animated pose and have to hold that sum themselves.
        total = 0.
        for limit in movable:
            total += limit["limit_angle"]
            angle = max(limit["limit_angle"], min(HAIR_BEND, total))
            limit.update(limit_angle=angle, limit_angle2=angle)
        stiffness = [max(rate, min(6., 2. / math.fsum(lengths[:-1]))) for rate in stiffness]
        drag_at_60hz = .30
        # Gravity on every animated hinge displaces neighbouring strips even at rest.
        chain["gravity"][2] = 0.
    elif long_strip:
        # Local limits with a firm return shake several times harder than the
        # head. Follow the animated strip with a slow return instead.
        hanging = True
        whole = reach_below(names[0], rows, rest_world)
        hang_strip(limits, lengths, whole if whole >= .35 else math.inf)
        chain.update(hanging=True, patch_segments=list(range(1, len(chain["joints"]))))
        reach = math.fsum(lengths[:-1])
        drop = rest_world[names[0]][11] - rest_world[names[-2]][11]
        # Hair styled upwards or sideways needs its return to keep the shape.
        ratio = HAIR_LENGTH / reach if reach > HAIR_LENGTH and drop > .5 * reach else 1.
        chain["heavy"] = min(1., 2. * (1. - ratio))
        stiffness = [max(rate, .1, HAIR_RETURN * ratio**4) for rate in stiffness]
        # MMD damps against the air, IAS towards the animated pose. A nearly full
        # value would carry the end of the braid along instead of slowing it.
        damping = [rate * (1. - chain["heavy"]) for rate in damping]
        drag_at_60hz = HAIR_DRAG
        chain["gravity"][2] = HAIR_GRAVITY
    elif native_head_motion and segments >= 7:
        # A few hinges between other joints. IAS applies gravity to every point and
        # has no PMX body mass, so they need more return and less gravity.
        stiffness = [max(rate, min(60., 2.6 * (segments - 4))) for rate in stiffness]
        drag_at_60hz = min(.75, .35 + .03 * (segments - 4))
        chain["gravity"][2] = -3. * min(1., 12. / segments)
    elif body_skirt_damping and any(rows[name].get("isSkirt", False) for name in names[:-1]):
        # Use the lower end of authored IAS clothes damping for short hems.
        # Longer chains carry motion farther, so add damping based on bind length.
        length = math.fsum(lengths)
        drag_at_60hz = .20 + min(.09, .18 * max(0., length - .5))
    elif automatic and max(damping) < drag_per_step(.15, fixed_dt):
        drag_at_60hz = accessory_drag(lengths, limits, stiffness, chain["gravity"][2])
    if drag_at_60hz:
        drag = drag_per_step(drag_at_60hz, fixed_dt)
        damping = [max(rate, drag) for rate in damping]
    # Authored dynamic bones keep their rest shape with less weight than a PMX rigid body.
    chain["gravity"][2] *= float(rows[names[0]].get("gravity", 1.))
    chain.update(local_bend=not (hinged_strip or panel or yielding or hanging), stiffness=max(stiffness), damping=max(damping))
    for record, limit, spring, drag in zip(chain["joints"][1:], limits, stiffness, damping):
        record.update(limit, stiffness_scale=spring / chain["stiffness"] if chain["stiffness"] else 0.,
                      damping_scale=drag / chain["damping"] if chain["damping"] else 0.)
