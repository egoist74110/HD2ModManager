"""Pack converted model resources and IAS rig profiles."""
from __future__ import annotations

import copy
import inspect
import json
import math
import zipfile
from dataclasses import dataclass
from pathlib import Path
from time import perf_counter
from types import SimpleNamespace
from uuid import UUID

from ias_patch_payloads import decode, encode
from ias_unit_identity import compile_part_physics
import preview_capacity
import ias_socket_fit
from hd2_system import (  # type: ignore
    armor_cleanup,
    author_credit,
    clothing_pose,
    physics_compiler,
    physics_packaging,
    preview_transport,
    shared_physics,
    independent_packaging as ipkg,
    resource_isolation as riso,
    rig_format,
    runtime_group,
    runtime_manifest as rman,
    sdk_adapter,
    unit_rig_profiles as urig,
)

from ias_physics.format_v1 import build as physbone_build
from pmx_contacts import (body_colliders as pmx_body_colliders, cloth_links, ground_plane,
                          strip_links as pmx_strip_links)
from chain_geometry import active_paths
from pmx_swing import apply_cloth, apply_motion as apply_pmx_motion, authored_swing as pmx_swing_range, settle_pendants, steady_cloth, steady_sleeves, follow_thighs, free_strands, support_forks, apply_firmness
from source_motion import (FLEXIBLE, RIGID, authored_swing as source_swing_range, source_chain,
                           support_contact_stems)
from project_identity import owner_id, point_id, project_filename

UNIT_TYPE = 0xE0A48D0BE9A7453F
MATERIAL_TYPE = 0xEAC0B497876ADEDF
COMPANION_NAME_LIMIT = 80
# 游戏全局常驻的 Archive：共用材质/贴图放这里，任意一件装备单独穿都能找到。
SHARED_RESOURCE_ARCHIVE = "9ba626afa44a3aa3"
COMPANION_FILENAME = "IAS_Companion.hd2irpack.zip"
IAS_DEFAULT_FIXED_DT = 1.0 / 60.0  # AQ SDK physics_packaging 的默认步长
# IAS 2.0.6's armory host appends the weighted joints of each visible choice
# and rejects a total of 512 nodes. The stock host may differ from the original slot.
IAS_PREVIEW_NODE_LIMIT = 512


def check_sdk(with_physics: bool) -> None:
    def require(module, name, positional, keywords=()):
        try:
            function = getattr(module, name)
            inspect.signature(function).bind(*([None] * positional), **dict.fromkeys(keywords))
        except (AttributeError, TypeError, ValueError) as error:
            raise ValueError(f"缺少兼容的 {module.__name__}.{name}（{error}）") from None

    require(ipkg, "load_part_catalog", 0)
    ipkg.load_part_catalog()
    require(ipkg, "build_package_plan", 0, ("project_name", "archive_name", "active_unit_ids", "objects", "project_id"))
    require(sdk_adapter, "build_save_jobs", 1)
    require(armor_cleanup, "build_cleanup_plan", 1, ("active_unit_ids", "saved_unit_ids"))
    require(riso, "clone_entry", 1)
    require(riso, "isolate_model_entries", 3, ("material_aliases",))
    require(riso, "isolate_material_entries", 3)
    require(riso, "binding_for_plan", 1, ("rig_profile_unit_ids",))
    require(urig, "load_avatar_source", 0)
    require(urig, "build_rig_document", 2, ("required_bones_by_unit", "runtime_source_bones", "weighted_bones_by_unit", "rig_gender"))
    require(rig_format, "build", 1)
    require(rman, "build_runtime_difference_manifest", 1, ("rig_profile_unit_ids",))
    require(runtime_group, "write_group", 2, ("identity", "name", "overwrite"))
    for module, names in ((ipkg, ("PROP_PART_SLOT", "PROP_VARIANT_KIND", "PROP_BASE_GROUP", "VARIANT_BASE")),
                          (riso, ("POLICY",))):
        for name in names:
            if not isinstance(getattr(module, name, None), str):
                raise ValueError(f"缺少字符串常量 {module.__name__}.{name}")
    if with_physics:
        require(physics_packaging, "unit_weight_sets", 3)
        require(physics_packaging, "consumer_bones_by_part", 2)
        require(physics_compiler, "compile_rig_pack", 2)
        require(physics_packaging, "required_profile_bones_by_unit", 3, ("solver_scope", "weighted_bones_by_unit"))
        require(shared_physics, "compile_shared_physics_pack", 6, ("runtime_capabilities", "weighted_bones_by_unit"))
        require(preview_transport, "compile_preview", 5)
        require(physics_compiler, "compile_physics_pack", 5)
        require(author_credit, "attach", 5)
        for module, name in ((shared_physics, "CAPABILITY_RUNTIME"), (clothing_pose, "CAPABILITY")):
            if not isinstance(getattr(module, name, None), str):
                raise ValueError(f"缺少字符串常量 {module.__name__}.{name}")


@dataclass
class SimpleEntry:
    """Minimal AQSDK TocEntry duck-type consumed by hd2_system/resource_isolation.py."""
    FileID: int
    TypeID: int
    TocData: bytearray
    GpuData: bytearray
    StreamData: bytearray
    IsLoaded: bool = False
    LoadedData: object = None
    IsModified: bool = False


def load_stock_lookup(stock_dirs: list[Path]) -> dict[tuple[int, int], SimpleEntry]:
    table: dict[tuple[int, int], SimpleEntry] = {}
    for sdir in stock_dirs:
        idx_file = sdir / "index.json"
        if not idx_file.exists():
            continue
        rows = json.loads(idx_file.read_text(encoding="utf-8"))
        for row in rows:
            t_id = int(row["typeHex"], 16)
            f_id = int(row["fileHex"], 16)
            if row.get("payloadOmitted"):
                table[(f_id, t_id)] = SimpleEntry(f_id, t_id, bytearray(), bytearray(), bytearray())
                continue
            prefix = f"{row['typeHex']}_{row['fileHex']}"
            toc = (sdir / f"{prefix}.toc").read_bytes()
            gpu_p = sdir / f"{prefix}.gpu"
            str_p = sdir / f"{prefix}.stream"
            gpu = gpu_p.read_bytes() if gpu_p.exists() else b""
            stm = str_p.read_bytes() if str_p.exists() else b""
            table[(f_id, t_id)] = SimpleEntry(f_id, t_id, bytearray(toc), bytearray(gpu), bytearray(stm))
    return table


def entries_to_patch_files(entries: list[SimpleEntry], out_base: Path) -> None:
    payload_map: dict[tuple[int, int], tuple[bytes, bytes, bytes]] = {}
    for e in entries:
        key = (int(e.FileID), int(e.TypeID))
        payload_map[key] = (bytes(e.TocData), bytes(e.GpuData), bytes(e.StreamData))
    main_b, gpu_b, stm_b = encode(payload_map)
    if decode(main_b, gpu_b, stm_b) != payload_map:
        raise RuntimeError(f"Archive readback mismatch for {out_base}")
    out_base.parent.mkdir(parents=True, exist_ok=True)
    out_base.write_bytes(main_b)
    Path(str(out_base) + ".gpu_resources").write_bytes(gpu_b)
    Path(str(out_base) + ".stream").write_bytes(stm_b)


def motionless_chains(chains, rows, rest):
    """Return chains whose source can swing but whose converted stops cannot.

    Compare achievable angles, not a simulated response. Ornaments the author
    pinned have no source range and are therefore never reported.
    """
    stuck = []
    for chain in chains:
        joints = chain["joints"]
        names = [j["bone"] for j in joints]
        driven = [n for n in names if n in rows]
        if any(rows[n].get("sourceJiggle") for n in driven):
            expected = max(source_swing_range(rows[n].get("sourceJiggle")) for n in driven)
        elif all(n in rows for n in names[:-1]):
            expected = pmx_swing_range(names, rows, rest or {})
        else:
            continue
        angles = [math.pi if j["limit_kind"] == "NONE" else j["limit_angle"] for j in joints[1:]]
        # Locally bent joints add up. Edges following the animation do not.
        reach = math.fsum(angles) if chain.get("local_bend") else max(angles)
        if reach < .5 * min(expected, math.radians(6.)):
            stuck.append(chain["name"])
    return stuck


def build_domain_chains(
    jiggle_rows: list[dict],
    weighted_bones_in_domain: set[str],
    domain_label: str,
    fixed_dt: float = IAS_DEFAULT_FIXED_DT,
    rest_world: dict | None = None,
    native_head_motion: bool = False,
    warnings: list[str] | None = None,
) -> list[dict]:
    """Decompose jiggle bone forest consumed by this domain into disjoint HD2PHY1 chains."""
    by_bone = {row["bone"]: row for row in jiggle_rows}
    chains: list[dict] = []
    approximations = {}
    sheet_roots = {bone for bone, row in by_bone.items() if row.get("laterals")}
    for idx, seq in enumerate(active_paths(by_bone, weighted_bones_in_domain, rest_world)):
        root_bone = seq[0]
        if any(by_bone[b].get("sourceJiggle") is not None for b in seq):
            # A translation-only joint can terminate its parent's edge but
            # cannot drive its own edge. Restart below it without adding bones.
            start = 0
            for end in range(len(seq) + 1):
                if end < len(seq):
                    params = by_bone[seq[end]].get("sourceJiggle")
                    if params is None or params.get("flags", 0) & (FLEXIBLE | RIGID):
                        continue
                    if warnings is not None:
                        warnings.append(f"Source {seq[end]} 未声明可用的摆动，已跳过该骨的底座平移或形变。")
                segment = seq[start:end]
                if segment:
                    tip = seq[end] if end < len(seq) else by_bone[seq[-1]]["tipBone"]
                    if tip is None:
                        raise ValueError(f"IAS {domain_label} 物理链末端缺少对应节点：{segment[-1]}")
                    suffix = f"_{start}" if start else ""
                    chain = source_chain(f"{domain_label}_chain_{idx:02d}{suffix}", segment + [tip],
                                         by_bone, rest_world or {}, fixed_dt, warnings, approximations,
                                         weighted_bones_in_domain)
                    if chain is not None:
                        chains.append(chain)
                start = end + 1
            continue

        tip_name = by_bone[seq[-1]]["tipBone"]
        if tip_name is None:
            raise ValueError(f"IAS {domain_label} 物理链末端缺少对应节点：{seq[-1]}")
        full_bones = seq + [tip_name]

        avg_stiff = sum(float(by_bone[b]["sourceStiffness"]) for b in seq) / len(seq)
        avg_damp = sum(float(by_bone[b]["sourceDamping"]) for b in seq) / len(seq)
        ias_stiff = max(4.0, min(28.0, avg_stiff * 0.10))
        ias_damp = max(0.15, min(0.65, avg_damp * 0.08))
        local_bend = len(seq) >= 8
        if local_bend:
            ias_stiff, ias_damp = 12.0, 0.80

        joints = []
        for j_i, b_name in enumerate(full_bones):
            progress = j_i / max(1, len(full_bones) - 1)
            src_row = by_bone.get(b_name, by_bone[seq[-1]])
            lim_rad = float(src_row.get("angleLimitRad", math.pi / 6.0))
            joints.append({
                "bone": b_name,
                "radius": 0.0 if j_i == 0 else 0.005,
                "stiffness_scale": 0.0 if j_i == 0 else round(1.5 - 0.5 * progress, 4),
                "damping_scale": 0.0 if j_i == 0 else 1.0,
                "limit_kind": "NONE" if j_i == 0 else "CONE",
                "limit_angle": round(lim_rad, 5),
                "limit_angle2": round(lim_rad, 5),
                "limit_axis": [1.0, 0.0, 0.0],
            })

        chain = {
            "name": f"{domain_label}_chain_{idx:02d}",
            "stiffness": round(ias_stiff, 4),
            "damping": round(ias_damp, 4),
            "gravity": [0.0, 0.0, -9.81],
            "wind": [0.0, 0.0, 0.0],
            "group_mask": 1,
            "collision_mask": 1 << 30,
            "root_swing": True,
            "local_bend": local_bend,
            "joints": joints,
        }
        if domain_label == "helmet":
            # Source 角向阻尼是每秒的系数，IAS 阻尼是每个固定步的速度衰减比例。
            # 底座弹簧的平移阻尼不参与旋转。没有角向数据时交给 HD2PHY1 的默认值。
            angular = [float(by_bone[b]["sourceAngularDamping"]) for b in seq
                       if by_bone[b].get("sourceAngularDamping") is not None]
            if angular:
                chain["damping"] = -math.expm1(-fixed_dt * max(0.0, sum(angular) / len(angular)))
            else:
                del chain["damping"]
        if by_bone[root_bone].get("cloth"):
            apply_cloth(chain, full_bones, rest_world, fixed_dt, sheet=root_bone in sheet_roots)
            chain["drops"] = [by_bone[b].get("clothDrop", 0.) for b in seq]
            chain["rooms"] = [by_bone[b].get("clothRoom") for b in seq]
            chains.append(chain)
            continue
        apply_pmx_motion(chain, full_bones, by_bone, rest_world, fixed_dt,
                         native_head_motion and (domain_label == "helmet" or by_bone[root_bone].get("headRoot")
                                                 or by_bone[root_bone].get("chestRoot") and not any(
                                                     by_bone[b].get("isSkirt") for b in seq)),
                         body_skirt_damping=domain_label == "body",
                         automatic=native_head_motion)
        chains.append(chain)

    if native_head_motion and rest_world:
        support_forks(chains, by_bone, weighted_bones_in_domain, rest_world, fixed_dt, domain_label == "helmet")
        settle_pendants(chains, by_bone, rest_world, fixed_dt)
    if warnings is not None:
        if stuck := motionless_chains(chains, by_bone, rest_world):
            warnings.append(f"IAS {domain_label} {len(stuck)} 条物理链原本可以摆动，转换后几乎不能动"
                            f"（{'、'.join(stuck)}），进游戏会显得僵硬。")
        for reason, roots in approximations.items():
            warnings.append(f"Source {domain_label} {len(roots)} 条链（{'、'.join(roots)}）{reason}。")
    return chains


def authored_object_name(row):
    name = f"IAS_{row['partSlot']}"
    if (choice := row.get("visibilityChoice")) is not None:
        return f"{name}_material_{choice['id']}"
    if row.get("accessory") is not None:
        return name + ("_on" if row["accessoryEnabled"] else "_off")
    return name


def _difference_name(value, fallback):
    cleaned = "".join("_" if ord(c) < 32 or c in "#;," else c for c in (value or ""))
    return cleaned[:64].encode("utf-8")[:127].decode("utf-8", errors="ignore").strip() or fallback


def fit_material_preview(domain_meta, domain_kind, warnings, capacity=None):
    rows = domain_meta["authoredUnits"]
    choices = {}
    used = {}
    for row in rows:
        native_id = row["nativeUnitIdDecimal"]
        choice = row.get("visibilityChoice")
        if choice is None:
            used[native_id] = used.get(native_id, 0) + row.get("previewNodes", 0)
        else:
            choices.setdefault(choice["id"], []).append(row)
    if not choices:
        return rows

    stock = domain_meta["previewStockNodes"]
    admitted = set()
    omitted = []
    # Preserve outfit replacements before optional hide/show switches. A
    # cross-slot choice is admitted all at once so it never swaps half an outfit.
    def priority(item):
        choice = item[1][0]["visibilityChoice"]
        return (0 if choice["exclusive"] else choice.get("bodygroupPriority") or 2, item[0])

    for choice_id, members in sorted(choices.items(), key=priority):
        required = {row["nativeUnitIdDecimal"]: row["previewNodes"] for row in members}
        if any(stock + used.get(native, 0) + nodes >= IAS_PREVIEW_NODE_LIMIT
               for native, nodes in required.items() if nodes):
            omitted.append(members[0]["visibilityChoice"]["name"])
            continue
        admitted.add(choice_id)
        for native, nodes in required.items():
            used[native] = used.get(native, 0) + nodes
    if omitted:
        region = "头盔" if domain_kind == "HELMET" else "身体"
        if domain_meta.get("explicitVisibilitySelection"):
            message = f"IAS {region}预览骨架容量不足，无法保留已选差分：{'、'.join(omitted)}。请减少差分后重试。"
            if capacity is not None:
                capacity.update(status="exceeded", adjustable=True, error=message, omitted=omitted,
                                nodeLimit=IAS_PREVIEW_NODE_LIMIT)
            raise ValueError(message)
        warnings.append(f"IAS 军械库预览骨架容量不足，{region}未导出这些差分：{'、'.join(omitted)}。")
    return [row for row in rows if (choice := row.get("visibilityChoice")) is None or choice["id"] in admitted]


def authored_objects(domain_meta, domain_kind):
    units = domain_meta["authoredUnits"]
    # FREE lists are keyed by semantic slot. Only an authored outfit spanning
    # slots needs atomic GROUP routing (the SDK forbids mixing both modes).
    by_slot = {}
    outfits = {}
    for row in units:
        if (choice := row.get("visibilityChoice")) is not None:
            slot = row["partSlot"]
            by_slot.setdefault(slot, {})[choice["id"]] = choice
            if choice["exclusive"]:
                outfits.setdefault(choice["id"], set()).add(slot)
    use_groups = any(len(slots) > 1 for slots in outfits.values())
    accessory_slots = {row["partSlot"] for row in units if row.get("accessory") is not None}
    use_free_parts = not use_groups and bool(by_slot or accessory_slots)
    base_name = _difference_name(domain_meta.get("visibilityBaseName"), "基础组") if use_groups else "基础组"
    used_labels = {base_name.casefold(), "默认"}
    labels = {}
    seen_objects = set()
    objects = []

    patch_labels = {}

    def group_name(key, value, used_labels=used_labels):
        if key not in labels:
            proposed = _difference_name(value, "材质差分")
            suffix = 1
            label = proposed
            while label.casefold() in used_labels:
                suffix += 1
                tail = f" ({suffix})"
                stem = proposed[:64 - len(tail)].encode("utf-8")[:127 - len(tail)]
                label = stem.decode("utf-8", errors="ignore").rstrip() + tail
            used_labels.add(label.casefold())
            labels[key] = label
        return labels[key]

    for row in units:
        slot = row["partSlot"]
        object_name = authored_object_name(row)
        if object_name in seen_objects:
            continue
        seen_objects.add(object_name)
        properties = {ipkg.PROP_PART_SLOT: slot, ipkg.PROP_VARIANT_KIND: ipkg.VARIANT_BASE,
                      ipkg.PROP_BASE_GROUP: base_name}
        accessory = row.get("accessory")
        if use_free_parts:
            properties["HD2BT_DifferenceLogic"] = "FREE"
            if slot in by_slot:
                choices = by_slot[slot]
                choice = row.get("visibilityChoice")
                name = {"LeftArm": "左臂", "RightArm": "右臂", "LeftLeg": "左腿", "RightLeg": "右腿",
                        "Torso": "上身", "Torso_Armor": "胸甲", "Hips": "腰胯", "Head": "头部"}.get(slot, slot)
                if slot not in accessory_slots and all(c.get("bodygroupPriority") for c in choices.values()):
                    name = _difference_name(row.get("bodygroupLabel"), name)
                first = next(iter(choices.values()))
                if choice:
                    order = list(choices).index(choice["id"]) + 1
                    identity = f"material_{choice['id']}"
                    label = choice["name"]
                elif row.get("accessoryEnabled"):
                    order, identity, label = len(choices) + 1, "accessory", f"{accessory}（开）"
                else:
                    order, identity, label = 0, "default", _difference_name(row.get("defaultName"), "默认")
                if row.get("patchGroup"):
                    side = {"LeftArm": "左臂", "RightArm": "右臂", "LeftLeg": "左腿", "RightLeg": "右腿"}.get(slot)
                    title = f'{side} · {row["patchGroup"]}' if side else row["patchGroup"]
                    if not row.get("inferredPart"):
                        name = _difference_name(title, name)
                    label = group_name((slot, identity), row["patchName"], patch_labels.setdefault(slot, set()))
                elif any(c.get("baseStyle") for c in choices.values()):
                    bases = {c["baseStyle"] for c in choices.values() if c.get("baseStyle")}
                    if not order and len(bases) == 1:
                        label = next(iter(bases))
                    label = group_name((slot, identity), label, patch_labels.setdefault(slot, set()))
                elif (len(choices) == 1 and not first["exclusive"] and not first.get("bodygroupPriority")
                        and not first.get("preset")
                        and slot not in accessory_slots):
                    state = first.get("state") or "切换"
                    label = state if choice else {"开": "关", "关": "开", "切换": "默认"}[state]
                elif order:
                    # A part menu name only has to be unique inside its own list.
                    label = group_name((slot, identity), label,
                                       patch_labels.setdefault(slot, set()) if first.get("preset") else used_labels)
                properties.update(HD2BT_VariantKind="FREE_PART", HD2BT_DifferenceGroup=name,
                                  HD2BT_DifferenceName=label, HD2BT_DifferenceId=f"{slot}_{identity}",
                                  HD2BT_DifferenceOrder=order)
            elif accessory is not None:
                enabled = row["accessoryEnabled"]
                properties.update(HD2BT_VariantKind="FREE_PART",
                                  HD2BT_DifferenceGroup=_difference_name(accessory, slot),
                                  HD2BT_DifferenceName="开" if enabled else "关",
                                  HD2BT_DifferenceId=f"{slot}_{'on' if enabled else 'off'}",
                                  HD2BT_DifferenceOrder=int(enabled))
        elif (choice := row.get("visibilityChoice")) is not None or (accessory is not None and row["accessoryEnabled"]):
            label = group_name(("material", choice["id"]), choice["name"]) if choice is not None else group_name(
                ("accessory", slot), f"{accessory}（开）")
            if domain_kind == "HELMET":
                properties.update({ipkg.PROP_VARIANT_KIND: ipkg.VARIANT_HELMET_SINGLE,
                                   ipkg.PROP_DIFFERENCE_NAME: label})
            else:
                properties.update({ipkg.PROP_VARIANT_KIND: ipkg.VARIANT_BODY_GROUP,
                                   ipkg.PROP_DIFFERENCE_GROUP: label})
        objects.append((object_name, properties))
    return objects


def prune_physics_for_missing_bones(project, available_by_unit, dependencies, *, independent=False, warnings=None):
    """Shared chains need all consumers. Independent options keep only chains they drive."""
    retained_chains = []
    simulated_consumers = {}
    retained_consumers = set()
    for chain in project["chains"]:
        bones = {joint["bone"] for joint in chain["joints"]}
        affected = chain["joints"] if chain.get("root_swing") else chain["joints"][1:]
        simulated = {joint["bone"] for joint in affected}
        consumers = {uid for uid, names in dependencies.items() if names & simulated}
        complete = bool(consumers) or not independent
        for uid in consumers:
            missing = bones - available_by_unit[uid]
            if missing:
                complete = False
                if warnings is not None:
                    warnings.append(f"IAS 头部 Unit {uid:016x} 缺少 {', '.join(sorted(missing))}，"
                                    f"已跳过物理链 {chain['name']}。")
        for bone in simulated:
            simulated_consumers[bone] = consumers if complete else set()
        if complete:
            retained_chains.append(chain)
            retained_consumers.update(consumers)

    retained_colliders = []
    for collider in project["colliders"]:
        bone = collider.get("bone")
        if collider.get("dynamic") is True and bone in simulated_consumers:
            consumers = simulated_consumers[bone]
            if not consumers:
                continue
        else:
            consumers = retained_consumers
        anchors = {anchor for anchor in (bone, collider.get("bone_b")) if anchor}
        if all(anchors <= available_by_unit[uid] for uid in consumers):
            retained_colliders.append(collider)
        elif warnings is not None:
            for uid in consumers:
                missing = anchors - available_by_unit[uid]
                if missing:
                    warnings.append(f"IAS 头部 Unit {uid:016x} 缺少 {', '.join(sorted(missing))}，"
                                    f"已跳过碰撞体 {collider['name']}。")

    retained_names = {chain["name"] for chain in retained_chains}
    pose = project.get("clothing_pose")
    if pose:
        # A rule that turned a chain has nothing left to drive once it is gone.
        dropped = {bone for bone, consumers in simulated_consumers.items() if not consumers}
        project = {**project, "clothing_pose": {
            **pose, "rules": [rule for rule in pose["rules"] if rule["target"] not in dropped]}}
    return {
        **project,
        "chains": retained_chains,
        "colliders": retained_colliders,
        "chain_links": [
            link for link in project["chain_links"]
            if {link["chain_a"], link["chain_b"]} <= retained_names
        ],
    }


def helmet_physics_jobs(plan, project, weights, weighted_by_unit, available, warnings):
    """The SDK single-unit compiler broadcasts a slot's chains to all its identities.
    Scope only its physics input. Keep the original save plan for F4 and isolation.
    """
    validated = physics_packaging.unit_weight_sets(plan, weights, weighted_by_unit)
    dependencies = physics_packaging.consumer_bones_by_part(project, validated)
    jobs = {}
    required = {}
    for uid, names in weighted_by_unit.items():
        # Preserve the published ID even for a difference routed from a native Unit.
        local_plan = {**plan, "native_saves": [{"part_slot": "Head", "base_unit_id": uid}],
                      "difference_manifest": {}}
        local_weights = {"Head": names}
        local = prune_physics_for_missing_bones(
            project, available, {uid: dependencies[uid]}, independent=True, warnings=warnings)
        required[uid] = set()
        if local["chains"]:
            needed = physics_packaging.required_profile_bones_by_unit(
                local_plan, local, local_weights)[uid]
            if missing := needed - available[uid]:
                warnings.append(f"IAS 头部 Unit {uid:016x} 缺少 {', '.join(sorted(missing))}，已跳过该差分的物理。")
                continue
            required[uid] = needed
            jobs[uid] = local_plan, local, local_weights
    return jobs, required


def compile_helmet_jobs(plan, jobs, rig_document):
    # Keep a single canonical rig including options with no remaining physics.
    result = physics_compiler.compile_rig_pack(plan, rig_document)
    manifest = result["manifest"]
    manifest["solver_scope"] = "single_consumer_part_v1"
    profiles = {int(p["unit_id"], 16): p for p in rig_document["profiles"]}
    for row in manifest["units"]:
        uid = int(row["unit_id"], 16)
        if uid not in jobs:
            continue
        compiled = compile_part_physics(physics_compiler,
            *jobs[uid], {**rig_document, "profiles": [profiles[uid]]}, physbone_build)
        unit, = compiled["manifest"]["units"]
        name = unit["physics_file"]
        result["files"][name] = compiled["files"][name]
        row.update(physics_file=name, physics_summary=unit["physics_summary"])
        manifest["chain_consumers"].update(compiled["manifest"]["chain_consumers"])
    # The intermediate SDK manifest is never shipped or signed.
    result["files"] = {k: v for k, v in result["files"].items() if not k.endswith(".hd2physpack.json")}
    return result


def build_fitted_domain(*, domain_meta, domain_kind, warnings, capacity, **kwargs):
    rows = fit_material_preview(domain_meta, domain_kind, warnings, capacity)
    while True:
        attempt_warnings = []
        try:
            member = build_domain_package(domain_meta=dict(domain_meta, authoredUnits=rows),
                                          domain_kind=domain_kind, warnings=attempt_warnings,
                                          capacity=capacity, **kwargs)
            warnings.extend(attempt_warnings)
            return member
        except ValueError:
            # Only retry a measured SDK rejection. Rebuild the entire domain so
            # routes, isolation, rig profiles and physics refer to the same Units.
            if (domain_meta.get("explicitVisibilitySelection") or capacity.get("status") != "exceeded"
                    or not capacity.get("adjustable") or not capacity.get("choices")):
                raise
            choices = {c["id"]: c for row in rows if (c := row.get("visibilityChoice"))}
            if not any(c.get("bodygroupPriority") for c in choices.values()):
                raise
            costs = {c["id"]: c for c in capacity["choices"]}
            records, size = capacity["records"], capacity["bytes"]
            omitted = []
            for key, choice in sorted(choices.items(), key=lambda pair: (
                    0 if pair[1]["exclusive"] else pair[1].get("bodygroupPriority") or 2, pair[0]), reverse=True):
                cost = costs.get(f"material-{key}")
                if not cost or not cost["records"]:
                    continue
                omitted.append(key)
                records -= cost["records"]
                size -= cost["bytes"]
                if records <= capacity["recordLimit"] and size <= capacity["byteLimit"]:
                    break
            if not omitted:
                raise
            rows = [r for r in rows if not r.get("visibilityChoice") or r["visibilityChoice"]["id"] not in omitted]
            warnings.append("IAS 预览容量不足，未导出：" + "、".join(choices[i]["name"] for i in omitted))
            domain, archive = capacity["domain"], capacity["archive"]
            capacity.clear()
            capacity.update(domain=domain, archive=archive, status="pending")


def build_domain_package(
    *,
    project_id: str,
    domain_meta: dict,
    authoring_project: dict,
    avatar_source_bones: list[dict],
    stock_lookup: dict[tuple[int, int], SimpleEntry],
    material_alias_map: dict[int, int],
    staging_dir: Path,
    rig_gender: str,
    jiggle_rows: list[dict],
    domain_kind: str,
    warnings: list[str],
    capacity: dict,
    pmx_physics: dict | None = None,
    blink_materials=None,
) -> tuple[str, bool]:
    archive_hex = str(domain_meta["archive"]).lower()
    active_unit_ids = [int(x) for x in domain_meta["stockUnitIdsDecimal"]]
    authored_units = domain_meta["authoredUnits"]
    point_units_by_native = {int(row["nativeUnitIdDecimal"]): row for row in domain_meta["pointUnits"]}

    objects = authored_objects({**domain_meta, "authoredUnits": authored_units}, domain_kind)
    plan = ipkg.build_package_plan(
        project_name=project_id,
        archive_name=archive_hex,
        active_unit_ids=active_unit_ids,
        objects=objects,
        project_id=project_id,
    )
    plan["resource_target_policy"] = riso.POLICY
    plan["rig_gender"] = rig_gender

    jobs = sdk_adapter.build_save_jobs(plan)
    published_by_object = {(j.object_name, int(j.native_unit_id)): int(j.published_unit_id) for j in jobs}
    saved_published_ids = set(published_by_object.values())

    cleanup_rows = armor_cleanup.build_cleanup_plan(
        plan,
        active_unit_ids=active_unit_ids,
        saved_unit_ids=saved_published_ids,
    )
    plan["armor_cleanup"] = cleanup_rows

    candidate_entries: list[SimpleEntry] = []

    blink_rows = {}
    unit_snapshots = []
    weighted_by_unit: dict[int, list[str]] = {}
    required_rigonly_by_unit: dict[int, list[str]] = {}

    weighted_by_part: dict[str, set[str]] = {}
    for row in authored_units:
        native_id = int(row["nativeUnitIdDecimal"])
        pub_id = published_by_object.get((authored_object_name(row), native_id))
        if pub_id is None:
            continue
        toc_bytes = Path(row["tocPath"]).read_bytes()
        gpu_bytes = Path(row["gpuPath"]).read_bytes()
        candidate_entries.append(SimpleEntry(pub_id, UNIT_TYPE, bytearray(toc_bytes), bytearray(gpu_bytes), bytearray()))

        if row.get("blink"):
            blink_rows[pub_id] = row
        nodes = row["snapshotNodes"]
        unit_snapshots.append({
            "unit_id": pub_id,
            "palette_slots": len(nodes),
            "nodes": nodes,
            "source_label": f"{archive_hex}:{row['partSlot']}",
        })
        w_bones = list(row["weightedBones"])
        weighted_by_unit[pub_id] = w_bones
        weighted_by_part.setdefault(row["partSlot"], set()).update(w_bones)
        required_rigonly_by_unit[pub_id] = list(row.get("extraBones", []))

    for c_row in cleanup_rows:
        native_id = int(c_row["native_unit_id"])
        pt_id = int(c_row["point_unit_id"])
        if pt_id != point_id(project_id, archive_hex, native_id):
            raise ValueError(f"IAS 点网格资源 ID 与项目身份不符：{native_id:016x}")
        pt_src = point_units_by_native[native_id]
        candidate_entries.append(
            SimpleEntry(
                pt_id,
                UNIT_TYPE,
                bytearray(Path(pt_src["tocPath"]).read_bytes()),
                bytearray(Path(pt_src["gpuPath"]).read_bytes()),
                bytearray(),
            )
        )

    isolated_entries = riso.isolate_model_entries(
        plan,
        candidate_entries,
        lambda fid, tid: stock_lookup.get((int(fid), int(tid))),
        material_aliases=material_alias_map,
    )

    entries_to_patch_files(isolated_entries, staging_dir / "main_mod" / f"{archive_hex}.patch_0")

    blink_files = {}
    if blink_rows:
        try:
            import ias_blink
            units = {e.FileID:e for e in isolated_entries if e.TypeID == UNIT_TYPE}
            blink_files[project_filename(project_id, archive_hex, "hd2morph")] = ias_blink.build(
                project_id, archive_hex, blink_rows, units, blink_materials)
        except (ImportError, AttributeError, KeyError, ValueError, IndexError, RuntimeError, TypeError, AssertionError, OSError) as error:
            warnings.append(f"{archive_hex} 未启用原生眨眼，保留静态表情：{error}")

    # 1. Rig-Only Companion Member ZIP
    rig_doc = urig.build_rig_document(
        authoring_project,
        unit_snapshots,
        required_bones_by_unit=required_rigonly_by_unit,
        runtime_source_bones=avatar_source_bones,
        weighted_bones_by_unit=weighted_by_unit,
        rig_gender=rig_gender,
    )
    rigbin_bytes, _ = rig_format.build(rig_doc)
    rig_unit_ids = [int(p["unit_id"], 16) for p in rig_doc["profiles"]]
    diff_doc = rman.build_runtime_difference_manifest(plan, rig_profile_unit_ids=rig_unit_ids)
    isolation_doc = riso.binding_for_plan(plan, rig_profile_unit_ids=rig_unit_ids)
    if isolation_doc["file_name"] != f"{owner_id(project_id, archive_hex)}.isolation.ini":
        raise ValueError(f"IAS 隔离清单与项目身份不符：{archive_hex}")

    member_rigonly_zip = staging_dir / f"_member_rigonly_{archive_hex}.zip"
    rigbin_name = f"HD2IndependentRig/{project_filename(project_id, archive_hex, 'rigbin')}"
    iso_name = f"HD2IndependentRig/{isolation_doc['file_name']}"
    sockets = ias_socket_fit.generate(project_id, archive_hex, rig_doc, authored_units, warnings) if domain_kind == "BODY" else {}
    with zipfile.ZipFile(member_rigonly_zip, "w", compression=zipfile.ZIP_DEFLATED) as zf:
        zf.writestr(rigbin_name, rigbin_bytes)
        for name, data in {**sockets, **blink_files}.items():
            zf.writestr(f"HD2IndependentRig/{name}", data)
        if diff_doc is not None:
            zf.writestr(f"HD2IndependentRig/{diff_doc['file_name']}", diff_doc["text"].encode("utf-8"))
        zf.writestr(iso_name, isolation_doc["text"].encode("utf-8"))

    auto_chains = domain_meta.get("autoChains", [])
    if jiggle_rows or auto_chains:
        all_domain_weighted = set().union(*weighted_by_part.values()) if weighted_by_part else set()
        fixed_dt = float(authoring_project.get("fixed_dt", IAS_DEFAULT_FIXED_DT))
        rest_world = {node["name"]: node["world"] for unit in unit_snapshots for node in unit["nodes"]}
        native_head_motion = bool(pmx_physics and pmx_physics.get("nativeHeadMotion"))
        source_chains = build_domain_chains(jiggle_rows, all_domain_weighted, domain_kind.lower(),
                                            fixed_dt, rest_world, native_head_motion, warnings=warnings)
        taken = {j["bone"] for chain in source_chains for j in chain["joints"]}
        for chain in auto_chains:
            driven = {j["bone"] for j in chain["joints"]}
            if taken & driven:
                raise ValueError("自动补链与已有物理重复，已停止写出")
            taken.update(driven)
        dom_chains = source_chains + auto_chains
        if dom_chains:
            phys_authoring = copy.deepcopy(authoring_project)
            phys_authoring["fixed_dt"] = fixed_dt
            phys_authoring["chains"] = dom_chains
            phys_authoring["colliders"] = domain_meta.get("autoColliders", [])
            phys_authoring["chain_links"] = domain_meta.get("autoChainLinks", [])
            if source_chains and any(row.get("sourceJiggle") for row in jiggle_rows):
                from source_contacts import add_body_contacts
                add_body_contacts(phys_authoring, source_chains, jiggle_rows, rest_world, authored_units, warnings)
                stems = support_contact_stems(phys_authoring, source_chains, jiggle_rows, rest_world, all_domain_weighted)
                if stems:
                    warnings.append(f"Source JiggleBone：{stems} 条稀疏悬挂链在原角限内分配挂点摆动，保留原有蒙皮和接触。")
            if pmx_physics and source_chains:
                phys_authoring["colliders"] = phys_authoring["colliders"] + pmx_body_colliders(
                    pmx_physics, source_chains, rest_world, bool(pmx_physics.get("light")))
                phys_authoring["chain_links"] = phys_authoring["chain_links"] + pmx_strip_links(pmx_physics, source_chains)
                phys_authoring["chain_links"] = phys_authoring["chain_links"] + cloth_links(pmx_physics, source_chains)
                phys_authoring["colliders"] = phys_authoring["colliders"] + ground_plane(source_chains, rest_world)
            free_strands(source_chains, phys_authoring["shared_bones"], rest_world, fixed_dt)
            steady_rules = []
            if domain_kind == "BODY" and any(chain.get("cloth") for chain in source_chains):
                if hasattr(clothing_pose, "CAPABILITY_V2"):
                    steady_rules, skipped = steady_cloth(
                        source_chains, phys_authoring["shared_bones"], rest_world,
                        {bone["name"] for bone in avatar_source_bones},
                        [{node["name"] for node in row["nodes"]} for row in unit_snapshots])
                    if skipped:
                        warnings.append(f"IAS 有 {len(skipped)} 条布料缺少躯干或根骨参照，走动时仍会跟着胯部摆动。")
                    if pmx_physics and pmx_physics.get("light"):
                        linked = {row[key] for row in phys_authoring["chain_links"] for key in ("chain_a", "chain_b")}
                        columns = sum(bool(chain.get("cloth")) and chain["name"] in linked for chain in source_chains)
                        authored_rules = len(domain_meta.get("autoPoseRules") or ())
                        if columns and authored_rules + len(steady_rules) + columns > 64:
                            warnings.append("IAS 姿态规则超过 64 条，轻量物理的裙子不会跟随大腿，抬腿时可能穿模。")
                        elif columns:
                            steady_rules, loose = follow_thighs(
                                source_chains, linked, phys_authoring["shared_bones"], rest_world, steady_rules,
                                [{node["name"] for node in row["nodes"]} for row in unit_snapshots])
                            if loose:
                                warnings.append(f"轻量物理有 {len(loose)} 条裙骨无法跟随大腿，抬腿时可能穿模。")
                else:
                    warnings.append("AQ SDK 不支持驱动模拟骨的姿态规则，布料走动时仍会跟着胯部摆动。")
            if domain_kind == "BODY" and any(chain.get("draped") for chain in source_chains):
                sleeve_rules, loose = [], []
                if hasattr(clothing_pose, "CAPABILITY_V2"):
                    sleeve_rules, loose = steady_sleeves(
                        source_chains, phys_authoring["shared_bones"], rest_world,
                        {bone["name"] for bone in avatar_source_bones},
                        [{node["name"] for node in row["nodes"]} for row in unit_snapshots])
                    if len(domain_meta.get("autoPoseRules") or ()) + len(steady_rules) + len(sleeve_rules) > 64:
                        sleeve_rules, loose = [], [rule["target"] for rule in sleeve_rules]
                    steady_rules = steady_rules + sleeve_rules
                if loose or not hasattr(clothing_pose, "CAPABILITY_V2"):
                    warnings.append("长袖无法使用姿态规则，摆臂时会甩得较高。")
            facts = {row["bone"]: row for row in jiggle_rows}
            for chain in source_chains:
                apply_firmness(chain, facts)
                chain.pop("sheet_column", None)
                chain.pop("cloth", None)
                chain.pop("hanging", None)
                chain.pop("draped", None)
                chain.pop("heavy", None)
                chain.pop("drops", None)
                chain.pop("rooms", None)

            if domain_meta.get("autoPoseRules"):
                pose = phys_authoring.setdefault("clothing_pose", {"schema": clothing_pose.CAPABILITY, "rules": []})
                pose["rules"].extend(domain_meta["autoPoseRules"][:max(0, 64 - len(pose["rules"]))])
            if steady_rules:
                pose = phys_authoring.setdefault("clothing_pose", {"rules": []})
                if len(pose["rules"]) + len(steady_rules) > 64:
                    # A partly steadied skirt would tear between its columns.
                    warnings.append("IAS 姿态规则超过 64 条，布料走动时仍会跟着胯部摆动。")
                else:
                    pose["schema"] = clothing_pose.CAPABILITY_V2
                    pose["rules"].extend(steady_rules)

            solver_scope = "shared_body_v2" if domain_kind == "BODY" else "single_unit"
            weights = {k: sorted(v) for k, v in weighted_by_part.items()}

            def physics_requirements(project):
                return physics_packaging.required_profile_bones_by_unit(
                    plan, project, weights, solver_scope=solver_scope,
                    weighted_bones_by_unit=weighted_by_unit,
                )

            available = {row["unit_id"]: {node["name"] for node in row["nodes"]} for row in unit_snapshots}
            helmet_jobs = None
            if domain_kind == "HELMET" and len(weighted_by_unit) > 1:
                helmet_jobs, req_phys_by_unit = helmet_physics_jobs(
                    plan, phys_authoring, weights, weighted_by_unit, available, warnings)
                if not helmet_jobs:
                    return str(member_rigonly_zip), False
            else:
                req_phys_by_unit = physics_requirements(phys_authoring)
            missing_details = {
                (row["source_label"], tuple(sorted(req_phys_by_unit[row["unit_id"]] - available[row["unit_id"]])))
                for row in unit_snapshots
                if req_phys_by_unit[row["unit_id"]] - available[row["unit_id"]]
            }
            if missing_details:
                details = "；".join(f"{label} 缺少 {', '.join(bones)}" for label, bones in sorted(missing_details))
                original_physics = phys_authoring
                dependencies = physics_packaging.consumer_bones_by_part(original_physics, weighted_by_unit)
                phys_authoring = prune_physics_for_missing_bones(original_physics, available, dependencies)
                req_phys_by_unit = physics_requirements(phys_authoring) if phys_authoring["chains"] else {}
                if not req_phys_by_unit or any(bones - available[uid] for uid, bones in req_phys_by_unit.items()):
                    warnings.append(f"IAS 已跳过 {archive_hex} 的物理，保留基础骨架和模型。{details}。")
                    return str(member_rigonly_zip), False
                removed_chains = len(original_physics["chains"]) - len(phys_authoring["chains"])
                removed_colliders = len(original_physics["colliders"]) - len(phys_authoring["colliders"])
                removed_links = len(original_physics["chain_links"]) - len(phys_authoring["chain_links"])
                warnings.append(
                    f"IAS 因部件缺骨跳过 {removed_chains} 条物理链、{removed_colliders} 个碰撞体、"
                    f"{removed_links} 条链间连接，其余物理继续打包。{details}。"
                )
            merged_req = {
                uid: sorted(set(required_rigonly_by_unit.get(uid, ())) | set(req_phys_by_unit.get(uid, ())))
                for uid in weighted_by_unit
            }
            known = {bone["name"] for bone in avatar_source_bones}
            facing = {rule["reference"] for rule in steady_rules} - known
            phys_rig_doc = urig.build_rig_document(
                phys_authoring,
                unit_snapshots,
                required_bones_by_unit=merged_req,
                runtime_source_bones=avatar_source_bones + [
                    {"name": name, "parent": -1, "flags": [], "rest_local": rest_world[name]}
                    for name in sorted(facing)],
                weighted_bones_by_unit=weighted_by_unit,
                rig_gender=rig_gender,
            )
            # The entity root carries the heading of the character. IAS places it
            # itself every frame, so it is only named here and never animated.
            for profile in phys_rig_doc["profiles"]:
                for bone in profile["target_bones"]:
                    if bone["name"] in facing:
                        bone["flags"] = ["scene_graph_index"]
            if helmet_jobs is not None:
                compiled_phys = compile_helmet_jobs(plan, helmet_jobs, phys_rig_doc)
            elif domain_kind == "BODY":
                try:
                    compiled_phys = shared_physics.compile_shared_physics_pack(
                        plan, phys_authoring, weights, weights, phys_rig_doc, physbone_build,
                        runtime_capabilities=(shared_physics.CAPABILITY_RUNTIME, clothing_pose.CAPABILITY)
                        + ((clothing_pose.CAPABILITY_V2,) if steady_rules else ()),
                        weighted_bones_by_unit=weighted_by_unit,
                    )
                except shared_physics.SharedPhysicsError as error:
                    if not any(row.get("pmxJoint") for row in jiggle_rows) or "共享规范骨架超过" not in str(error):
                        raise
                    # The single-part compiler independently rejects chains with more
                    # than one consumer; nothing is dropped to fit the shared rig.
                    try:
                        compiled_phys = compile_part_physics(physics_compiler,
                            plan, phys_authoring, weights, phys_rig_doc, physbone_build,
                        )
                    except ValueError as independent_error:
                        raise ValueError(f"{error}。PMX 分部位物理也不可用：{independent_error}") from independent_error
                    if steady_rules:
                        warnings.append("IAS 分部位物理不带姿态规则，布料走动时仍会跟着胯部摆动。")
            else:
                compiled_phys = compile_part_physics(physics_compiler,
                    plan,
                    phys_authoring,
                    weights,
                    phys_rig_doc,
                    physbone_build,
                )

            if compiled_phys["manifest"]["solver_scope"] == "shared_body_v2":
                # 作者声明不会进入客户端的运行时 rig 目录。共享物理沿用
                # SDK 的预览配套，把项目身份和最终模型、消费者骨架一起绑定。
                units = {entry.FileID: entry for entry in isolated_entries if entry.TypeID == UNIT_TYPE}
                preview_models = {}
                preview_rows = {}
                for row in authored_units:
                    uid = published_by_object.get((authored_object_name(row), int(row["nativeUnitIdDecimal"])))
                    if uid is not None:
                        entry = units[uid]
                        with Path(row["previewModelPath"]).open(encoding="utf-8") as metadata:
                            entry.LoadedData = json.load(metadata, object_hook=lambda fields: SimpleNamespace(**fields))
                        preview_models[uid] = entry
                        preview_rows[uid] = row
                rig_name = compiled_phys["manifest"]["rig"]["file"]
                preview = preview_capacity.compile_checked(
                    plan, phys_rig_doc, preview_models, rig_name, compiled_phys["files"][rig_name],
                    preview_rows, capacity)
                if preview is None or preview[0] != project_filename(project_id, archive_hex, "hd2preview"):
                    raise ValueError(f"IAS 共享物理无法生成项目预览配套：{archive_hex}")
                compiled_phys["files"][preview[0]] = preview[1]
            if sockets and not any(name.endswith(".hd2sockets") for name in compiled_phys["files"]):
                compiled_phys["files"].update(sockets)
            compiled_phys["files"].update(blink_files)
            runtime_payloads = {
                fname: fbytes
                for fname, fbytes in compiled_phys["files"].items()
                if not fname.endswith(".hd2physpack.json")
            }
            if diff_doc is not None:
                runtime_payloads[diff_doc["file_name"]] = diff_doc["text"].encode("utf-8")
            runtime_payloads[isolation_doc["file_name"]] = isolation_doc["text"].encode("utf-8")
            author_credit.attach(compiled_phys, plan, runtime_payloads, "HD2ModManager", "")

            member_phys_zip = staging_dir / f"_member_iasphys_{archive_hex}.zip"
            with zipfile.ZipFile(member_phys_zip, "w", compression=zipfile.ZIP_DEFLATED) as zf:
                for fname, fbytes in sorted(compiled_phys["files"].items()):
                    if fname.endswith(".hd2physpack.json"):
                        continue
                    zf.writestr(f"HD2IndependentRig/{fname}", fbytes)
                if diff_doc is not None:
                    zf.writestr(f"HD2IndependentRig/{diff_doc['file_name']}", diff_doc["text"].encode("utf-8"))
                zf.writestr(iso_name, isolation_doc["text"].encode("utf-8"))

            return str(member_phys_zip), True

    return str(member_rigonly_zip), False


def pack(raw_dir: Path, out_dir: Path, staging: Path, model_id: UUID, display_name: str, rig_gender: str, with_physics: bool,
         capacity: dict | None = None, full_physics: bool = False) -> list[str]:
    started = perf_counter()
    project_id = model_id.hex
    authored_manifest = json.loads((raw_dir / "authored_manifest.json").read_text(encoding="utf-8"))
    authoring_project = json.loads((raw_dir / "authoring_project.json").read_text(encoding="utf-8"))
    jiggle_path = raw_dir / "jiggle_facts.json"
    jiggle_rows = json.loads(jiggle_path.read_text(encoding="utf-8")) if with_physics and jiggle_path.is_file() else []
    pmx_path = raw_dir / "pmx_physics.json"
    pmx_physics = json.loads(pmx_path.read_text(encoding="utf-8")) if jiggle_rows and pmx_path.is_file() else None
    if pmx_physics:
        # The contact trials exist to test every authored collision.
        pmx_physics["light"] = not full_physics and bool(pmx_physics.get("nativeHeadMotion")) \
            and hasattr(clothing_pose, "CAPABILITY_V2")
        rows = {row["bone"]: row for row in jiggle_rows}
        for a, b in pmx_physics.get("laterals", ()):
            for name, other in ((a, b), (b, a)):
                if name in rows:
                    rows[name].setdefault("laterals", []).append(other)
    avatar_source_bones = urig.load_avatar_source()

    stock_body = load_stock_lookup([raw_dir / "stock_body"]) if (raw_dir / "stock_body").exists() else {}
    stock_helmet = load_stock_lookup([raw_dir / "stock_helmet"]) if (raw_dir / "stock_helmet").exists() else {}
    all_stock = {**stock_body, **stock_helmet}

    mat_alias_map: dict[int, int] = {}
    isolated_mats: list[SimpleEntry] = []

    mat_toc_str = authored_manifest.get("materialPackTocPath")
    raw_mat_dir_str = authored_manifest.get("rawMaterialsDir")
    raw_mat_entries: list[SimpleEntry] = []
    if mat_toc_str:
        mat_toc_path = Path(mat_toc_str)
        mat_gpu_path = Path(str(mat_toc_path) + ".gpu_resources")
        mat_stm_path = Path(str(mat_toc_path) + ".stream")
        raw_mat_decoded = decode(
            mat_toc_path.read_bytes(),
            mat_gpu_path.read_bytes() if mat_gpu_path.exists() else b"",
            mat_stm_path.read_bytes() if mat_stm_path.exists() else b"",
        )
        raw_mat_entries = [
            SimpleEntry(fid, tid, bytearray(m), bytearray(g), bytearray(s))
            for (fid, tid), (m, g, s) in sorted(raw_mat_decoded.items())
        ]
    elif raw_mat_dir_str:
        raw_mat_entries = [
            v for _, v in sorted(load_stock_lookup([Path(raw_mat_dir_str)]).items())
        ]

    if raw_mat_entries:
        isolated_mats, mat_records = riso.isolate_material_entries(
            project_id,
            raw_mat_entries,
            lambda fid, tid: all_stock.get((int(fid), int(tid))),
        )
        mat_alias_map = {
            int(r["source"], 16): int(r["published"], 16)
            for r in mat_records
            if int(r["type"], 16) == MATERIAL_TYPE
        }

    companion_members = []
    physics_emitted = False
    warnings = []
    if capacity is None:
        capacity = {}
    capacity["domains"] = [
        dict(domain=key.upper(), archive=authored_manifest[key]["archive"], status="pending")
        for key in ("body", "helmet") if (authored_manifest.get(key) or {}).get("authoredUnits")
    ]
    for key, stock in (("body", stock_body), ("helmet", stock_helmet)):
        domain = authored_manifest.get(key)
        if domain and domain["authoredUnits"]:
            current = next(item for item in capacity["domains"] if item["domain"] == key.upper())
            member, has_physics = build_fitted_domain(
                project_id=project_id,
                domain_meta=domain,
                authoring_project=authoring_project,
                avatar_source_bones=avatar_source_bones,
                stock_lookup=stock,
                material_alias_map=mat_alias_map,
                blink_materials=isolated_mats,
                staging_dir=staging,
                rig_gender=rig_gender,
                jiggle_rows=jiggle_rows,
                domain_kind=key.upper(),
                warnings=warnings,
                capacity=current,
                pmx_physics=pmx_physics,
            )
            if current["status"] == "pending":
                current.update(status="no-preview", records=0, bytes=0)
            companion_members.append(member)
            physics_emitted |= has_physics

    if not companion_members:
        raise ValueError("No model geometry matched IAS equipment slots.")
    if isolated_mats:
        # 共用材质/贴图放进全局常驻的 9ba626afa44a3aa3（官方 IAS 包同样做法）。
        # 放进某件装备自己的 Archive 时，只穿另一件（如只戴头盔）该 Archive 不加载，材质就缺失。
        entries_to_patch_files(isolated_mats, staging / "main_mod" / f"{SHARED_RESOURCE_ARCHIVE}.patch_2")
    print(f"IAS_TIMING\tAQ SDK 资源隔离、骨架与配套编译\t{round((perf_counter() - started) * 1000)}")

    # IAS limits the Companion's visible name independently of the main mod title.
    companion_name = "".join(" " if ord(c) < 32 or ord(c) == 127 else c for c in display_name).strip()
    if len(companion_name) > COMPANION_NAME_LIMIT:
        companion_name = companion_name[:COMPANION_NAME_LIMIT - 1].rstrip() + "…"

    started = perf_counter()
    out_dir.mkdir()
    runtime_group.write_group(
        companion_members,
        out_dir / COMPANION_FILENAME,
        identity=project_id,
        name=companion_name or f"IAS {project_id}",
        overwrite=False,
    )
    manifest = {
        "Version": 1,
        "Guid": str(model_id),
        "Name": f"{display_name} (IAS)",
        "Description": "Model resources for the accompanying IAS Companion.",
        "Options": [{"Name": display_name, "Include": ["Files"]}],
    }
    # BC7 GPU 载荷已经压缩，快速 DEFLATE 保留相同的文件内容和 ZIP 兼容性。
    with zipfile.ZipFile(out_dir / "IAS_MainMod.zip", "w", compression=zipfile.ZIP_DEFLATED, compresslevel=1) as archive:
        archive.writestr("manifest.json", json.dumps(manifest, ensure_ascii=False, indent=2) + "\n")
        for file in sorted((staging / "main_mod").iterdir()):
            archive.write(file, f"Files/{file.name}")
    print(f"IAS_TIMING\t压缩输出\t{round((perf_counter() - started) * 1000)}")

    if with_physics and not physics_emitted and not warnings:
        warnings.append("输入中没有可编译的 IAS 物理链，配套包仅包含骨架和绑定。")
    return warnings
