"""Map Source SDK jigglebones.cpp tip dynamics to fixed-step IAS edges."""

import math

from pmx_swing import cross, dot, unit
from chain_geometry import (bound_curvature, drag_per_step, edge_lengths, local_response,
                            supported_rates, supported_response, supported_slope, supported_taper)


FLEXIBLE, RIGID, YAW, PITCH, ANGLE, LENGTH, BASE = 1, 2, 4, 8, 16, 32, 64


def _radius(p, flag, axis, cap, notes):
    if not p["flags"] & flag:
        return cap
    lo, hi = p["min" + axis], p["max" + axis]
    if lo > hi:
        raise ValueError("角度范围颠倒")
    if lo != -hi:
        notes.add("不对称角限取静止位内接范围")
    return max(0., min(-lo, hi, cap))


def _offset_axis(p, flag, axis, cap):
    """Return the centre and half-width of one authored angular interval."""
    if not p["flags"] & flag:
        return 0., cap
    lo = min(0., max(-cap, p["min" + axis]))
    hi = max(0., min(cap, p["max" + axis]))
    outer, inner = max(-lo, hi), min(-lo, hi)
    if inner == outer:
        return 0., outer
    # With bind exactly on the edge of an ellipse even a tangential swing
    # is blocked. Leave a quarter of the open side as clearance around it.
    inner = max(inner, .25 * outer)
    return math.copysign(.5 * (outer - inner), hi + lo), .5 * (outer + inner)


def authored_swing(p):
    """Largest half-width the source lets this bone swing about either axis."""
    if not p or not p["flags"] & FLEXIBLE:
        return 0.
    cap = min(math.pi, max(0., p["angleLimit"])) if p["flags"] & ANGLE else math.pi
    return max(_offset_axis(p, YAW, "Yaw", cap)[1], _offset_axis(p, PITCH, "Pitch", cap)[1])


def _offset_limit(row, parent, child, notes):
    """Keep a one-sided stop open by moving its centre, not its return goal.

    IAS measures limits from reference_direction, while its spring still
    returns to the animated edge. Taking the interval inscribed around bind
    instead would lock every [0, x] stop.
    """
    p = row["sourceJiggle"]
    cap = min(math.pi, max(0., p["angleLimit"])) if p["flags"] & ANGLE else math.pi
    (y, yaw), (z, pitch) = _offset_axis(p, YAW, "Yaw", cap), _offset_axis(p, PITCH, "Pitch", cap)
    if y == z == 0:
        return None
    left, up, forward = (row.get("source" + n) for n in ("Left", "Up", "Forward"))
    edge = [child[i] - parent[i] for i in (3, 7, 11)] if parent and child else []
    if not left or not up or not forward or math.hypot(*edge) < 1e-6 or dot(unit(edge), forward) < .999:
        # Without a frame only the narrower width is known to be reachable.
        angle = min(yaw, pitch)
        notes.add("绑定轴缺失或偏离源轴，单侧限位按有效角宽近似")
        return dict(limit_kind="CONE", limit_angle=angle, limit_angle2=angle), angle, angle
    # The ellipse may not leave the authored cone around bind.
    reach = max(math.hypot(y + yaw * math.cos(t), z + pitch * math.sin(t))
                for t in (math.tau * i / 64 for i in range(64)))
    fit = min(1., cap / reach)
    y, z, yaw, pitch = (v * fit for v in (y, z, yaw, pitch))
    turn = math.hypot(y, z)
    reference = unit([math.cos(turn) * f + math.sin(turn) * (y * a + z * b) / turn
                      for f, a, b in zip(forward, left, up)])

    def local(v):
        return unit(tuple(dot(v, parent[i:12:4]) for i in range(3)))

    notes.add("单侧限位按偏移中心保留")
    result = dict(reference_mode="EXPLICIT_LOCAL", reference_direction=local(reference),
                  limit_angle=max(yaw, pitch), limit_angle2=min(yaw, pitch) or max(yaw, pitch))
    if yaw == pitch:
        result.update(limit_kind="CONE")
    elif min(yaw, pitch) == 0:
        result.update(limit_kind="HINGE", limit_axis=local(cross(forward, left if yaw else up)))
    else:
        result.update(limit_kind="SPHERICAL", limit_axis=local(left if yaw > pitch else up))
    return result, yaw, pitch


def _limit(row, parent, child, notes):
    p = row["sourceJiggle"]
    cap = min(math.pi, max(0., p["angleLimit"])) if p["flags"] & ANGLE else math.pi
    yaw = _radius(p, YAW, "Yaw", cap, notes)
    pitch = _radius(p, PITCH, "Pitch", cap, notes)
    narrow, wide = sorted((yaw, pitch))
    cone = dict(limit_kind="NONE" if narrow == math.pi else "CONE",
                limit_angle=narrow, limit_angle2=narrow)
    if narrow == wide:
        return cone, yaw, pitch

    # Valve's yaw displaces the tip along goalLeft, pitch along goalUp.
    # IAS measures both directions in the previous joint's bind frame.
    axis = row.get("sourceLeft" if yaw > pitch else "sourceUp")
    forward = row.get("sourceForward")
    edge = [child[i] - parent[i] for i in (3, 7, 11)] if parent and child else []
    if (not axis or not forward or math.hypot(*edge) < 1e-6
            or dot(unit(edge), forward) < .999 or math.hypot(*cross(edge, axis)) < 1e-7):
        notes.add("绑定轴缺失或偏离源轴，按较小角限改用圆锥")
        return cone, yaw, pitch
    normal = unit(cross(edge, axis))
    direction = normal if narrow == 0 else unit(cross(normal, edge))
    local = unit(tuple(dot(direction, parent[i:12:4]) for i in range(3)))
    return dict(limit_kind="HINGE" if narrow == 0 else "SPHERICAL",
                limit_angle=wide, limit_angle2=narrow or wide, limit_axis=local), yaw, pitch


def _rates(p, yaw, pitch, dt, notes):
    if not p["flags"] & FLEXIBLE:
        return 0., 0., 1.
    # A hinge uses only its moving axis. A free swing has one scalar per
    # coefficient in IAS, so use the mean over the active tangent axes.
    axes = [a for a, extent in (("yaw", yaw), ("pitch", pitch)) if extent > 0]
    if not axes:
        return 0., 0., 1.

    def coefficient(field):
        values = [p[a + field] for a in axes]
        if min(values) < 0:
            raise ValueError("弹性或阻尼为负")
        if min(values) != max(values):
            notes.add("双轴弹性或阻尼取平均")
        return sum(values) / len(values)

    # Valve's semi-implicit Euler step adds K*dt² of position error and
    # retains 1-C*dt of velocity. IAS multiplies both velocity and gravity
    # by exp(-stiffness*dt) after applying drag (converter/model_profile.py).
    spring = coefficient("Stiffness") * dt * dt
    if spring > .5:
        # Bound gravity compensation to 2x even at very coarse fixed steps.
        spring = .5
        notes.add("固定步过大，限制单步回弹")
    retain = 1. - spring
    drag = (coefficient("Damping") * dt - spring) / retain
    if not 0 <= drag <= .999:
        notes.add("阻尼超出 IAS 可表达范围，已截断")
    return -math.log1p(-spring) / dt, min(.999, max(0., drag)), retain


def _hanging_strip(bones, rows, rest, spans, weighted):
    """Only serial, skinned strips may consume a fixed head support."""
    moving = bones[:-1]
    if (not rows[bones[0]].get("slenderRoot") or not weighted
            or not set(moving).issubset(weighted) or bones[-1] in weighted
            or any(rows[b].get("refinedStrand") for b in moving)
            or max(spans) > 2.5*min(spans)):
        return False
    # A continuation of a fork is still a shared pivot even if the other
    # branch was culled from this particular render domain.
    if sum(r.get("parentInExtra") in moving for r in rows.values()) != len(spans):
        return False
    # A fringe shorter than two stem lengths pivots mainly around the
    # support itself if re-rooted. Retain the local swing in that case.
    if math.fsum(spans) < 2 * math.dist(rest["head"][3:12:4], rest[moving[0]][3:12:4]):
        return False
    z = [rest[b][11] for b in moving]
    return z[0]-z[-1] > .5*math.fsum(spans) and all(a >= b for a,b in zip(z,z[1:]))


def support_contact_stems(project, chains, jiggle_rows, rest, weighted):
    """Transfer the first swing to the stem of a supported two-span strip.

    Keep the real pivots, skin and terminal lever. Only the free edges
    already checked against the driver's capsule retain contact filters.
    Never project a new attachment against the capsule it starts inside.
    """
    rows = {row["bone"]:row for row in jiggle_rows}
    if "head" not in rest or len(rows) != len(jiggle_rows):
        return 0
    capsules = [c for c in project["colliders"] if c.get("kind") == "CAPSULE" and
                "head" in (c.get("bone"),c.get("bone_b"))]
    if not capsules:
        return 0
    changed = 0
    for chain in chains:
        joints = chain["joints"]
        if (len(joints) != 4 or not chain.get("root_swing") or not chain.get("local_bend")
                or chain.get("gravity") != [0.,0.,0.] or joints[0].get("override_collision_filter")
                or any(j.get("limit_kind") != "CONE" or j["limit_angle"] <= 0 or
                       j["stiffness_scale"] <= 0 for j in joints[1:])):
            continue
        bones = [j["bone"] for j in joints]
        first = rows.get(bones[0], {})
        if (not first.get("headRoot") or any(not rows.get(b,{}).get("sourceJiggle") for b in bones[:-1])
                or any(rows[b].get("parentInExtra") != a for a,b in zip(bones,bones[1:-1]))):
            continue
        # An existing compatible mask on the first moving span proves
        # that the consumer and the collider agree on the head transform.
        link = joints[1]
        if not link.get("override_collision_filter") or sum(
                bool(link.get("collision_mask",0) & c.get("group_mask",0) and
                     link.get("group_mask",0) & c.get("collision_mask",0)) for c in capsules) != 1:
            continue
        lengths = edge_lengths(["head",*bones],rest)
        if not lengths or lengths[0] <= .01:
            continue
        stem, *spans = lengths[:-1]
        if not _hanging_strip(bones,rows,rest,spans,weighted):
            continue
        a,b,c = (rest[n][3:12:4] for n in bones[:-1])
        cosine = dot(unit([v-u for u,v in zip(a,b)]), unit([v-u for u,v in zip(b,c)]))
        if cosine < .75:
            continue
        # Match the lateral displacement over one mean span when moving
        # the pivot upstream. Keep the unprojected fraction of the remaining
        # angular range at the bend. Total travel never exceeds the source.
        angle = link["limit_angle"]
        lifted = angle*math.fsum(spans)/(math.fsum(spans)+2*stem)
        residual = (angle-lifted)*max(0.,1.-cosine)
        support = dict(joints[0],bone="head")
        joints[0].update(stiffness_scale=link["stiffness_scale"],damping_scale=link["damping_scale"],
                         limit_kind="CONE",limit_angle=lifted,limit_angle2=lifted)
        link.update(limit_angle=residual,limit_angle2=residual)
        joints.insert(0,support)
        chain["root_swing"] = False
        changed += 1
    return changed


def source_chain(name, bones, rows, rest, dt, warnings, approximations, weighted=None):
    notes = set()
    joints = [dict(bone=bones[0], radius=0., stiffness_scale=0., damping_scale=0., limit_kind="NONE")]
    gravity = []
    projected = set()
    # Use only the span between real joints. The last edge can be a long
    # Source control lever with no corresponding vertices.
    lengths = edge_lengths(bones, rest)
    spans = lengths[:-1]
    head = rows[bones[0]].get("headRoot")
    flags_by_bone = [(rows[b].get("sourceJiggle") or {}).get("flags", 0) for b in bones[:-1]]
    flexible = all(f & FLEXIBLE and not f & (RIGID | BASE) for f in flags_by_bone)
    # Long free appendages can be driven by a spine, neck or pelvis as well.
    # Require several comparable real spans to avoid treating levers as strips.
    strip = len(spans) >= 4 and max(spans) <= 4 * min(spans)
    strand = flexible and len(spans) >= 2 and math.fsum(spans) >= .25 and (head or strip)
    # Reconstructed midpoints split the existing motion. Counting them as
    # independent authored springs would damp the same movement twice.
    refined = all(rows[b].get("refinedStrand") for b in bones[:-1])
    supported = (strand and head and "head" in rest
                 and math.dist(rest["head"][3:12:4], rest[bones[0]][3:12:4]) > .01
                 and (refined or _hanging_strip(bones, rows, rest, spans, weighted)))
    # A short strip cannot take another independent pivot. Leave it
    # unchanged until the contact pass can verify an existing support.
    # The free lever is excluded from both the span count and the return floor.
    fixed = supported and len(spans) >= 3
    sparse = supported and not fixed
    spring, drag = local_response(lengths) if strand and head and not refined else (6., .30)
    support_rate = supported_response(spans)[0] if sparse else 0.
    try:
        for parent, child in zip(bones, bones[1:]):
            row = rows[parent]
            p = row.get("sourceJiggle")
            if not p:
                raise ValueError("缺少源摆动参数")
            if any(isinstance(v, float) and not math.isfinite(v) for v in p.values()):
                raise ValueError("源摆动参数非有限")
            flags = p["flags"]
            if not flags & (FLEXIBLE | RIGID):
                raise ValueError("缺少摆动声明")
            if flags & BASE:
                notes.add("底座平移弹簧无法表达")
            if flags & FLEXIBLE and not flags & LENGTH:
                notes.add("轴向伸缩改用绑定定长")
            if any(p.get(field) for field in ("pitchFriction", "yawFriction", "pitchBounce", "yawBounce")):
                notes.add("限位摩擦和反弹无法表达")
            a, b = rest.get(parent), rest.get(child)
            if a and b and math.dist(a[3:12:4], b[3:12:4]) < 1e-6:
                raise ValueError("绑定段为零长度")
            stop_notes = set()
            limit, yaw, pitch = _limit(row, a, b, stop_notes)
            if strand and flags & ANGLE and 0 < p["angleLimit"] <= math.pi:
                # A one-sided interval touching zero collapses to a locked
                # cone when the Source axis and the exported edge disagree.
                cap = p["angleLimit"]
                def span(flag, axis):
                    if not flags & flag:
                        return cap
                    return max(0., min(cap, p["max"+axis]) - max(-cap, p["min"+axis])) / 2
                y, z = span(YAW, "Yaw"), span(PITCH, "Pitch")
                if min(y, z) > 0 and min(yaw, pitch) == 0:
                    angle = min(y, z)
                    limit = dict(limit_kind="CONE", limit_angle=angle, limit_angle2=angle)
                    yaw = pitch = angle
                    projected.add(parent)
                    notes.add("长链单侧限位按有效角宽近似")
            # Long strands above fit their own symmetric cones. Every other
            # edge keeps the authored side of an asymmetric stop.
            elif not strand and flags & FLEXIBLE:
                offset_notes = set()
                offset = _offset_limit(row, a, b, offset_notes)
                if offset and (offset[0].get("reference_direction") or min(yaw, pitch) == 0):
                    limit, yaw, pitch = offset
                    stop_notes = offset_notes
            notes |= stop_notes
            k, d, retain = _rates(p, yaw, pitch, dt, notes)
            if strand and k > 0:
                # Fewer, longer links need less per-joint resistance.
                spacing = math.dist(a[3:12:4], b[3:12:4])
                density = min(1., .25 / max(spacing, 1e-6))
                # Without an extra support the first pivot carries the
                # whole lock. Keep its full return, let longer tips yield.
                k = max(k, spring * density ** 2, spring if sparse and parent == bones[0] else support_rate)
                d = max(d, drag_per_step(drag if sparse else drag*density, dt))
                notes.add("长链按局部弯曲和回弹拟合" if head else "长链按动画方向与弧长限制累积弯曲")
            # tipMass is an acceleration in Source units/s², not a mass in kg.
            scale = row.get("sourceUnitMeters")
            if not scale or not math.isfinite(scale) or scale <= 0:
                notes.add("缺少有效单位，忽略重力")
                scale = 0.
            acceleration = -p["tipMass"] * scale / retain
            if not math.isfinite(acceleration) or abs(acceleration) > 10000:
                raise ValueError("重力超出 HD2PHY1 范围")
            gravity.append(0. if strand and k > 0 else acceleration)
            joints.append(dict(bone=child, radius=.005, stiffness_scale=k, damping_scale=d, **limit))
    except (KeyError, ValueError, ZeroDivisionError) as exc:
        if warnings is not None:
            warnings.append(f"Source {name}（{parent}）已跳过摆动链，{exc}。")
        return None

    anchored = (fixed and all(f & ANGLE for f in flags_by_bone)
                and all(j["limit_kind"] == "CONE" and j["limit_angle"] > 0 and j["stiffness_scale"] > 0
                        for j in joints[1:]))
    if anchored:
        # Keep the native head fixed. Each skin segment gets a progressively
        # wider cone, capped by the source rod's maximum swing.
        # The additional support changes inertia. Recompute the response from
        # the source floor, excluding the unweighted lever from the arc.
        spring, drag = supported_response(spans)
        expected = []
        for parent, j in zip(bones, joints[1:]):
            p = rows[parent]["sourceJiggle"]
            k, d, _ = _rates(p, j["limit_angle"], j["limit_angle2"], dt, notes)
            j.update(stiffness_scale=k, damping_scale=max(d, drag_per_step(drag, dt)))
        joints[0] = dict(joints[1], bone=bones[0])
        for i, j in enumerate(joints, 1):
            source = bones[max(0, i-2)]
            # On reconstructed edges a one-sided Source frame no longer
            # exists. Use the original rod's hard cap for the new cone.
            cap = (rows[source]["sourceJiggle"]["angleLimit"] if refined and source in projected
                   else j["limit_angle"])
            slope = math.radians(50.) / (len(bones)-1)
            if refined:
                slope = min(slope, supported_slope(spans, cap))
            expected.append(slope * i)
            angle = min(cap, expected[-1])
            j.update(limit_angle=angle, limit_angle2=angle)
        # When the distal cones saturate, distribute some of the restoring
        # rate toward the tip. The stem can yield without enlarging a cone
        # or reducing an authored spring. Use actual bind-space spacing,
        # including where interpolated joints still span a long section.
        taper = supported_taper(spans, expected, (j["limit_angle"] for j in joints))
        stem = math.dist(rest["head"][3:12:4], rest[bones[0]][3:12:4])
        for j, floor in zip(joints, supported_rates(stem, spans, spring, taper), strict=True):
            j["stiffness_scale"] = max(j["stiffness_scale"], floor)
        if taper > 0:
            notes.add("按末端角限分配回弹")
        joints.insert(0, dict(joints[0], bone="head", limit_kind="NONE"))
        notes.add("头挂长链固定头部并逐段放宽角限")
        if refined:
            notes.add("稀疏长链已重建蒙皮")
    elif strand and strip and not head:
        # A long strip cannot accumulate a full cone at every pivot. Bound
        # total curvature while retaining tight constraints and hinge axes.
        bound_curvature(joints[1:], lengths)
    stiffness = max(j["stiffness_scale"] for j in joints)
    damping = max(j["damping_scale"] for j in joints)
    for j in joints:
        j["stiffness_scale"] /= stiffness or 1.
        j["damping_scale"] /= damping or 1.
    if not math.isclose(min(gravity), max(gravity)):
        notes.add("各段重力取链平均")
    if notes:
        approximations.setdefault("、".join(sorted(notes)), []).append(bones[0])
    # Only the damped long strands use local bending. Other Source tips
    # follow animated goals so solved rotations do not accumulate.
    return dict(name=name, stiffness=stiffness, damping=damping, joints=joints,
                gravity=[0., 0., sum(gravity) / len(gravity)], wind=[0., 0., 0.],
                group_mask=1, collision_mask=1 << 30, root_swing=not anchored, local_bend=bool(strand and head))
