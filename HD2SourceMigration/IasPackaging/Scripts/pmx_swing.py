"""Project an authored PMX angular box onto the two swing directions of an IAS edge."""

import math
import re
import unicodedata


SKIRT_BONE = re.compile(r"(?<![a-z])skirt|裙|スカート", re.IGNORECASE)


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


def apply_motion(chain, names, rows, rest_world, fixed_dt, native_head_motion=False, body_skirt_damping=False):
    if not rest_world or any(name not in rest_world for name in names):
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
    if native_head_motion and segments >= 8:
        # IAS applies gravity to every point and has no PMX body mass or
        # translation constraint. Long chains need more return and less gravity
        # to keep the individual swings from accumulating into a fold.
        return_rate = min(60., 2.6 * (segments - 4))
        drag_at_60hz = min(.75, .35 + .03 * (segments - 4))
        stiffness = [max(rate, return_rate) for rate in stiffness]
        chain["gravity"][2] = -3. * min(1., 12. / segments)
    elif body_skirt_damping and any(SKIRT_BONE.search(unicodedata.normalize("NFKC", name)) for name in names[:-1]):
        # Use the lower end of authored IAS clothes damping for short hems.
        # Longer chains carry motion farther, so add damping based on bind length.
        points = [tuple(rest_world[name][i] for i in (3, 7, 11)) for name in names]
        length = math.fsum(math.dist(a, b) for a, b in zip(points, points[1:]))
        drag_at_60hz = .20 + min(.09, .18 * max(0., length - .5))
    if drag_at_60hz:
        drag = -math.expm1(60. * fixed_dt * math.log1p(-drag_at_60hz))
        damping = [max(rate, drag) for rate in damping]
    chain.update(local_bend=True, stiffness=max(stiffness), damping=max(damping))
    for record, limit, spring, drag in zip(chain["joints"][1:], limits, stiffness, damping):
        record.update(limit, stiffness_scale=spring / chain["stiffness"] if chain["stiffness"] else 0.,
                      damping_scale=drag / chain["damping"] if chain["damping"] else 0.)
