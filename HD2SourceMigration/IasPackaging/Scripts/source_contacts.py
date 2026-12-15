"""Fit Source jiggle contacts only where the published bind and skin agree."""

import math
from collections import defaultdict

from pmx_contacts import _segment_distance


def _point(matrix):
    if not matrix or len(matrix) != 12 or not all(map(math.isfinite, matrix)):
        return None
    return tuple(matrix[i] for i in (3, 7, 11))


def _matches(snapshot, bone, position):
    return position is not None and snapshot.get(bone) is not None and math.dist(snapshot[bone], position) <= 1e-4


def _capsules(project, units, rest_world, snapshots):
    # A fixed driver can still be a body capsule endpoint.
    animated = {j["bone"] for chain in project["chains"]
                for j in chain["joints"][0 if chain.get("root_swing", True) else 1:]}
    consumers = [row for row in units if animated.intersection(row["weightedBones"])]
    if not consumers:
        return {}
    by_slot = defaultdict(list)
    for row in units:
        by_slot[row["partSlot"]].append(row)
    candidates = {}
    for variants in by_slot.values():
        # A collider is shared across options. Never borrow a surface exclusive to one option.
        fits = [{(c["Start"], c["End"]): c["Radius"] for c in row.get("sourceBody") or ()}
                for row in variants]
        for pair in set.intersection(*(set(fit) for fit in fits)):
            if animated.intersection(pair):
                continue
            ends = [_point(rest_world.get(b)) for b in pair]
            if None in ends or math.dist(*ends) <= 1e-4:
                continue
            if any(not _matches(snapshots[id(row)], b, pos)
                   for row in variants + consumers for b, pos in zip(pair, ends)):
                continue
            radii = [f[pair] for f in fits]
            if all(0 < r <= min(10., math.dist(*ends) + 1e-4) for r in radii):
                candidates[pair] = min(*radii, candidates.get(pair, math.inf))
    return candidates


def _free_bits(project):
    # No existing collision group or target mask may address the new filters.
    used = 0
    for item in project["chains"] + project["colliders"]:
        used |= item.get("group_mask", 1) | item.get("collision_mask", 0xffffffff)
        for joint in item.get("joints", ()):
            if joint.get("override_collision_filter"):
                used |= joint.get("group_mask", 1) | joint.get("collision_mask", 0xffffffff)
    return [1 << n for n in range(32) if not used & (1 << n)]


def add_body_contacts(project, source_chains, jiggle_rows, rest_world, authored_units, warnings):
    """Add fixed dual-anchor shapes and per-moving-node filters, preserving unrelated chains."""
    declared = {row["bone"] for row in jiggle_rows if isinstance(row.get("sourceJiggle"), dict)}
    chains = []
    for c in source_chains:
        # Do not treat skin on a shared driver as a consumer of this strand.
        joints = c["joints"][0 if c.get("root_swing", True) else 1:]
        if len(joints) >= 2 and all(j["bone"] in declared for j in joints[:-1]):
            chains.append((c, joints))
    if not chains:
        return
    snapshots = {id(row): {n["name"]: _point(n["world"]) for n in row["snapshotNodes"]} for row in authored_units}
    shapes = _capsules(project, authored_units, rest_world, snapshots)
    if not shapes:
        warnings.append("Source JiggleBone：当前分件没有可共同验证的带权身体截面与固定锚点，未添加碰撞体。")
        return

    particles = []
    for chain, joints in chains:
        bones = [j["bone"] for j in joints]
        points = [_point(rest_world.get(bone)) for bone in bones]
        # The merged rest_world alone cannot prove that every consuming option
        # starts at the same pose. Reject a mismatch without disabling other chains.
        consumers = [snapshots[id(row)] for row in authored_units if set(bones).intersection(row["weightedBones"])]
        if not consumers or any(not _matches(snapshot, bone, point)
                                for snapshot in consumers for bone, point in zip(bones, points)):
            warnings.append(f"Source JiggleBone：{chain['name']} 消费端缺骨或绑定不一致，已保留原链并跳过碰撞。")
            continue
        reach = 0.
        for joint, a, b in zip(joints[1:], points, points[1:]):
            reach += math.dist(a, b)
            if not joint.get("override_collision_filter") and 0 <= joint["radius"] <= 10:
                particles.append((chain, joint, a, b, reach))

    # One group bit per distinct set of compatible moving particles. The segment
    # test catches crossings even when the particle endpoint alone has clearance.
    groups = defaultdict(list)
    excluded = 0
    names = {c["name"] for c in project["colliders"]}
    for pair, radius in sorted(shapes.items()):
        name = "source_body_" + "_".join(pair)
        if name in names:
            continue
        ends = [_point(rest_world[bone]) for bone in pair]
        members = []
        for index, (chain, joint, a, b, reach) in enumerate(particles):
            # A fixed root already constrains the strand. Re-projecting it
            # against its driver's own capsule can inject a large impulse.
            if not chain.get("root_swing", True) and chain["joints"][0]["bone"] in pair:
                continue
            gap = _segment_distance(a, b, *ends) - radius - joint["radius"]
            if gap < .001:
                excluded += 1
            elif gap <= 2 * reach:
                members.append(index)
        if members:
            groups[tuple(members)].append(dict(name=name, kind="CAPSULE", bone=pair[0], bone_b=pair[1],
                                               a=[0., 0., 0.], b=[0., 0., 0.], radius=radius))

    free = _free_bits(project)
    particle_group = free.pop(0) if free else 0
    added = dropped = 0
    for members, colliders in sorted(groups.items(), key=lambda item: -len(item[0])):
        if not free or len(project["colliders"]) + len(colliders) > 1024:
            dropped += len(colliders)
            continue
        bit = free.pop(0)
        for index in members:
            chain, joint = particles[index][:2]
            if not joint.get("override_collision_filter"):
                joint.update(override_collision_filter=True, group_mask=chain["group_mask"] | particle_group,
                             collision_mask=chain["collision_mask"])
            joint["collision_mask"] |= bit
        project["colliders"].extend(dict(shape, group_mask=bit, collision_mask=particle_group)
                                    for shape in colliders)
        added += len(colliders)
    warnings.append(f"Source JiggleBone：按带权身体截面添加 {added} 个近似胶囊，排除静止重叠 {excluded} 对，"
                    f"掩码或容量不足跳过 {dropped} 个。")
