"""Project an authored PMX angular box onto the two swing directions of an IAS edge."""

import math
from statistics import median
from chain_geometry import bound_curvature, drag_per_step, edge_lengths, local_response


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


def strip_curvature(limits, lengths):
    """Keep total curvature while easing a pinched root into a freer neighbour."""
    if len(limits) < 2 or any(j["limit_kind"] != "SPHERICAL" for j in limits):
        return
    second_max = limits[1]["limit_angle"]
    bound_curvature(limits, lengths)
    first, second = limits[:2]
    if (any(not .0001 < j["limit_angle2"] <= j["limit_angle"] for j in (first, second)) or
            not .5 <= lengths[0]/lengths[1] <= 2.):
        return
    # The first axis of a strongly elliptical joint cannot supply the same
    # clearance in every direction. Move part of its arc budget to a more
    # isotropic second joint, never beyond either authored half-angle.
    narrow = first["limit_angle2"]/first["limit_angle"]
    wide = second["limit_angle2"]/second["limit_angle"]
    if narrow >= .5 or wide <= .75:
        return
    amount = min(.5*(wide-narrow)*first["limit_angle"], second_max-second["limit_angle"])
    if amount <= 0:
        return
    for limit, change in ((first, -amount), (second, amount)):
        factor = 1 + change/limit["limit_angle"]
        limit["limit_angle"] *= factor
        limit["limit_angle2"] *= factor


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


def swept_appendage(names, rest, lengths, limits):
    """An extended, near-horizontal attachment has a long rotation arm.

    Count real spans only. A bent-back loop, vertical lock or long unskinned
    lever alone is insufficient evidence for changing the reference frame.
    """
    reach = math.fsum(lengths[:-1])
    if (len(limits) < 4 or reach < .35 or
            math.fsum(j["limit_angle"] for j in limits) < math.pi / 2):
        return False
    a, b = (rest[n][3:8:4] for n in (names[0], names[-2]))
    return math.dist(a, b) >= .65 * reach


def ellipse_rates(lengths):
    """Spread return over the moving span, without counting the control rod."""
    spans = lengths[:-1]
    reach = math.fsum(spans)
    # A uniformly loaded cantilever's deflection scales with the fourth
    # power of its free length. Use that shape for the return floor, not
    # an index ramp: a split or tiny span should not dominate the fit.
    # The anchor responds on the length-weighted mean link scale, while
    # the end can swing on both axes over the whole length of the strip.
    mean_span = math.fsum(s*s for s in spans) / reach
    root = min(28., 2. / mean_span)
    tip = min(6., .5 / reach)
    remaining = reach
    rates = []
    for span in spans:
        rates.append(tip + (root-tip)*(remaining/reach)**4)
        remaining -= span
    return [*rates, tip]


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
    swept = False
    long_strip = native_head_motion and segments >= 7 and all(
        limit["limit_kind"] == "SPHERICAL" for limit in limits)
    # A succession of one-axis hinges rotates the next hinge's frame when
    # local bending is enabled. On a long strip even small authored angles
    # can add up to a complete fold. Use animated parent frames for this
    # case, preserving each hinge axis, interval, offset and locked axis.
    # A locked attachment is encoded as a minimum-size sphere by swing().
    # It contributes no swing plane and must not classify a strip of hinges
    # as a freely articulated chain. Keep the lock itself in the output.
    movable = [j for j in limits if max(j["limit_angle"], j["limit_angle2"]) > .0001]
    hinged_strip = (native_head_motion and len(movable) >= 7
                    and all(limit["limit_kind"] == "HINGE" for limit in movable)
                    and math.fsum(limit["limit_angle"] for limit in movable) > math.radians(36.))
    # Consecutive local projections can alternate across the narrow axis
    # of an ellipse even when the tip settles after a stop. Use the same
    # anisotropy criterion as strip_curvature. Round joints have no preferred
    # plane, so keep the original local curvature budget for those strips.
    free_strip = (long_strip and len(movable) >= 7
                  and all(j["limit_angle2"] > .0001 for j in movable)
                  and any(j["limit_angle2"] < .5 * j["limit_angle"] for j in movable)
                  and math.fsum(j["limit_angle"] for j in movable) > math.radians(36.))
    # isSkirt is established from the original lateral constraints, rig and
    # actual skin. A column without an authored return spring can fold away
    # from a neighbour as the legs move. Keep a common animated reference.
    # Explicit lateral links can break IAS sharing across garment units.
    panel = (automatic and body_skirt_damping and segments >= 4 and max(stiffness) == 0
             and all(rows[n].get("isSkirt") for n in names[:-1])
             and all(j["limit_kind"] == "SPHERICAL" and j["limit_angle2"] > .0001 for j in limits)
             and math.fsum(j["limit_angle"] for j in limits) > math.pi/2)
    if panel:
        panel_swing(names, rows, rest_world, lengths, limits)
        stiffness = [min(6., 1. / math.fsum(lengths))] * segments
        drag_at_60hz = .30
    elif hinged_strip or free_strip:
        # The animated reference already restores each pivot. Do not
        # also damp accumulated local bend or count the control lever.
        floors = (ellipse_rates(lengths) if free_strip else
                  [min(6., 2. / math.fsum(lengths[:-1]))] * segments)
        stiffness = [max(rate, floor) for rate, floor in zip(stiffness, floors, strict=True)]
        drag_at_60hz = .30
        # PMX has no per-particle acceleration here. Applying gravity to
        # every new animated hinge displaces neighbouring strips even at
        # rest. The authored explicit directions set the hanging shape.
        chain["gravity"][2] = 0.
    elif long_strip:
        # Mostly locked or tightly constrained strips retain local limits.
        strip_curvature(limits, lengths)
        spring, drag = local_response(lengths)
        stiffness = [max(rate, 9., spring) for rate in stiffness]
        drag_at_60hz = max(.40, drag)
        chain["gravity"][2] = 0.
    elif native_head_motion and segments >= 7:
        # IAS applies gravity to every point and has no PMX body mass or
        # translation constraint. Long chains need more return and less gravity
        # to keep the individual swings from accumulating into a fold.
        return_rate = min(60., 2.6 * (segments - 4))
        drag_at_60hz = min(.75, .35 + .03 * (segments - 4))
        stiffness = [max(rate, return_rate) for rate in stiffness]
        chain["gravity"][2] = -3. * min(1., 12. / segments)
    elif body_skirt_damping and any(rows[name].get("isSkirt", False) for name in names[:-1]):
        # Use the lower end of authored IAS clothes damping for short hems.
        # Longer chains carry motion farther, so add damping based on bind length.
        length = math.fsum(lengths)
        drag_at_60hz = .20 + min(.09, .18 * max(0., length - .5))
    elif automatic and max(damping) < drag_per_step(.15, fixed_dt):
        drag_at_60hz = accessory_drag(lengths, limits, stiffness, chain["gravity"][2])
        if (drag_at_60hz > 0 and not native_head_motion
                and not any(rows[n].get("isSkirt") for n in names[:-1])
                and swept_appendage(names, rest_world, lengths, limits)):
            # Local bending can rotate every joint's plane during an arm
            # swing. Follow the animation, retaining gravity, axis ratios
            # and any tighter stops. The control edge rotates the last bone.
            swept = True
            bound_curvature(limits, [1.] * segments, math.radians(60.))
            drag_at_60hz = max(drag_at_60hz, .35)
    if drag_at_60hz:
        drag = drag_per_step(drag_at_60hz, fixed_dt)
        damping = [max(rate, drag) for rate in damping]
    chain.update(local_bend=not (hinged_strip or free_strip or panel or swept), stiffness=max(stiffness), damping=max(damping))
    for record, limit, spring, drag in zip(chain["joints"][1:], limits, stiffness, damping):
        record.update(limit, stiffness_scale=spring / chain["stiffness"] if chain["stiffness"] else 0.,
                      damping_scale=drag / chain["damping"] if chain["damping"] else 0.)
