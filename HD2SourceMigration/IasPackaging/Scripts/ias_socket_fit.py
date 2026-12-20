"""Fit rigid stowage slots in the converted BODY's bind space (metres, Z up)."""
import json
from pathlib import Path

from project_identity import project_filename

# Sling/support need a separate motion driver. Pistol has no thigh rest in the Worker table.
RIGID = {"backpack": "chest", "attach_samplepouch": "spine1", "attach_intelpad": "spine1",
         "attach_utility_slot": "spine1", "target_designator": "spine1"}


def fit(rest, parents, profiles, samples):
    import numpy as np

    def matrix(values):
        pose = np.asarray(values, dtype=float).reshape(3, 4)
        rotation = pose[:, :3]
        if (not np.isfinite(pose).all() or np.linalg.det(rotation) <= 0
                or not np.allclose(rotation.T @ rotation, np.eye(3), atol=3e-5, rtol=0)):
            raise ValueError("骨骼变换含缩放或非有限值")
        return np.vstack((pose, [0, 0, 0, 1]))

    # Only rely on parents present in every published variant. A profile may be hidden.
    targets = []
    for profile in profiles:
        bones, mapped = [], {}
        for bone in profile["target_bones"]:
            parent = bone["parent"]
            world = matrix(bone["rest_local"])
            if not -1 <= parent < len(bones):
                raise ValueError("骨架层级无效")
            if parent >= 0:
                world = bones[parent] @ world
            bones.append(world)
            if "source_parent_space" in bone["flags"]:
                if bone["name"] in mapped:
                    raise ValueError("存在重复的公共骨")
                mapped[bone["name"]] = world
        targets.append(mapped)

    points = np.unique(np.asarray(samples, dtype=float), axis=0)
    if not targets or len(points) < 12 or points.shape[1:] != (3,) or not np.isfinite(points).all():
        return {}

    def common(name):
        first = targets[0].get(name)
        if first is None or any(name not in t or not np.allclose(t[name], first, atol=.001, rtol=0)
                                for t in targets[1:]):
            return None
        return first

    # A changed row in the optional Worker reference table only disables its own slots.
    references = {}
    for name in set(RIGID) | set(RIGID.values()):
        row = rest.get(name)
        if not isinstance(row, list) or len(row) != 3:
            continue
        try:
            references[name] = matrix(row[2])
        except (TypeError, ValueError, OverflowError):
            continue

    frames = {}
    for slot, parent in RIGID.items():
        if slot not in references or parents.get(slot) != parent or rest[slot][:2] != [parent, True]:
            continue
        mount = common(parent)
        if mount is None or parent not in references:
            continue
        pose = references[slot].copy()
        delta = pose[:3, 3] - references[parent][:3, 3]
        # Short or synthetic spine segments are common. Use the whole torso to estimate belt height.
        if parent == "spine1":
            hips, chest = common("hips"), common("chest")
            if hips is None or chest is None or "chest" not in references:
                continue
            span = references["chest"][2, 3] - references[parent][2, 3]
            height = chest[2, 3] - hips[2, 3]
            if span <= .01 or not .12 <= height <= .6 or not 0 < delta[2] < span:
                continue
            delta[2] = hips[2, 3] + height * delta[2] / span - mount[2, 3]
        radius = np.linalg.norm(delta[:2])
        if not .06 <= radius <= .30:
            continue
        axis = delta[:2] / radius
        offsets = points - mount[:3, 3]
        radial = offsets[:, :2] @ axis
        lateral = offsets[:, :2] @ [-axis[1], axis[0]]
        band = (abs(offsets[:, 2] - delta[2]) < .04) & (abs(lateral) < .035)
        distances = radial[band & (radial > .04) & (radial < .32)]
        if len(distances) < 12:
            continue
        # Discard isolated spikes. Leave a small gap and reject large or negligible corrections.
        surface = float(np.percentile(distances, 90)) + .012
        if not .005 <= abs(surface - radius) <= .08:
            continue
        pose[:2, 3] = mount[:2, 3] + axis * surface
        pose[2, 3] = mount[2, 3] + delta[2]
        local = np.linalg.solve(mount, pose)
        frames[slot] = [parent, local[:3].reshape(-1).tolist()]
    return frames


def generate(project, archive, rig, rows, warnings):
    samples = [p for row in rows for p in row.get("socketSurface") or ()]
    if not samples:
        return {}
    try:
        import equipment_sockets as worker
        from hd2_system import runtime_group
        from hd2_system.ias_pure import equipment_sockets as sdk

        name = project_filename(project, archive, "hd2sockets")
        if (not runtime_group.LEAF.fullmatch(name) or worker.SUFFIX != ".hd2sockets"
                or not callable(worker.read_equipment_sockets) or not callable(worker.bind_equipment_sockets)):
            raise ValueError("配套读写接口不可用")
        rest = json.loads((Path(worker.__file__).parent / "examples/player_attachment_rest.json").read_bytes())
        profiles = rig["profiles"]
        frames = fit(rest, worker.PARENTS, profiles, samples)
        if not frames:
            raise ValueError("无满足骨骼、体型和表面采样条件的部位")
        data = json.dumps(dict(schema="HD2EquipmentSockets1", project_id=project, archive_id=archive,
                               unit_ids=sorted(p["unit_id"] for p in profiles), sockets=frames),
                          allow_nan=False, sort_keys=True, separators=(",", ":")).encode()
        worker.decode(data, name)
        sdk.decode(data, name)
        return {name: data}
    except (ImportError, AttributeError, KeyError, IndexError, TypeError, ValueError, OSError, OverflowError) as exc:
        warnings.append(f"已跳过自动装备挂点，沿用游戏位置：{exc}")
        return {}
