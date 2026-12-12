"""Map Source SDK jigglebones.cpp tip dynamics to fixed-step IAS edges."""

import math

from pmx_swing import cross, dot, unit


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


def source_chain(name, bones, rows, rest, dt, warnings, approximations):
    notes = set()
    joints = [dict(bone=bones[0], radius=0., stiffness_scale=0., damping_scale=0., limit_kind="NONE")]
    gravity = []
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
            limit, yaw, pitch = _limit(row, a, b, notes)
            k, d, retain = _rates(p, yaw, pitch, dt, notes)
            # tipMass is an acceleration in Source units/s², not a mass in kg.
            scale = row.get("sourceUnitMeters")
            if not scale or not math.isfinite(scale) or scale <= 0:
                notes.add("缺少有效单位，忽略重力")
                scale = 0.
            acceleration = -p["tipMass"] * scale / retain
            if not math.isfinite(acceleration) or abs(acceleration) > 10000:
                raise ValueError("重力超出 HD2PHY1 范围")
            gravity.append(acceleration)
            joints.append(dict(bone=child, radius=.005, stiffness_scale=k, damping_scale=d, **limit))
    except (KeyError, ValueError, ZeroDivisionError) as exc:
        if warnings is not None:
            warnings.append(f"Source {name}（{parent}）已跳过摆动链，{exc}。")
        return None

    stiffness = max(j["stiffness_scale"] for j in joints)
    damping = max(j["damping_scale"] for j in joints)
    for j in joints:
        j["stiffness_scale"] /= stiffness or 1.
        j["damping_scale"] /= damping or 1.
    if not math.isclose(min(gravity), max(gravity)):
        notes.add("各段重力取链平均")
    if notes:
        approximations.setdefault("、".join(sorted(notes)), []).append(bones[0])
    # Each Source tip is pulled toward its animated goal. Feeding the solved
    # parent bend back into each goal amplified motion even after a full stop.
    return dict(name=name, stiffness=stiffness, damping=damping, joints=joints,
                gravity=[0., 0., sum(gravity) / len(gravity)], wind=[0., 0., 0.],
                group_mask=1, collision_mask=1 << 30, root_swing=True, local_bend=False)
