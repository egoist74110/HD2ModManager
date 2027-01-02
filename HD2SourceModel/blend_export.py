import json
import re
import sys
from pathlib import Path

PIXEL_BUDGET = 112 * 1024 * 1024  # 448 MiB RGBA, leaving 64 MiB for native materials


def prepare_blink(objects):
    """Keep only the KKBP blink in the transient export scene."""
    import numpy as np
    names = {k.name for o in objects if o.data.shape_keys for k in o.data.shape_keys.key_blocks}
    eyes = ("Eye Closed",) if "Eye Closed" in names else ("Eye Winking L", "Eye Winking R")
    if not set(eyes).issubset(names):
        return False
    effective = set()
    changed = set()
    for obj in objects:
        keys = obj.data.shape_keys
        if not keys or obj.data in changed:
            continue
        changed.add(obj.data)
        def coords(key):
            result = np.empty(len(key.data)*3, dtype=np.float32)
            key.data.foreach_get("co", result)
            return result
        base = coords(keys.reference_key)
        closed = base.copy()
        for name in (*eyes, "Eyebrow Default, Closed"):
            key = keys.key_blocks.get(name)
            if key and keys.use_relative:
                delta = coords(key) - coords(key.relative_key)
                if not np.isfinite(delta).all():
                    return False
                if np.any(abs(delta)>1e-7):
                    effective.add(name)
                if name == "Eye Winking R":
                    # A wink may also deform the other eye. Only combine independent keys.
                    if np.any(np.any(abs(delta.reshape(-1,3))>1e-7,axis=1) &
                              np.any(abs((closed-base).reshape(-1,3))>1e-7,axis=1)):
                        return False
                closed += delta
        obj.shape_key_clear()
        obj.data.vertices.foreach_set("co", base)
        if np.isfinite(closed).all() and np.any(abs(closed-base)>1e-7):
            obj.shape_key_add(name="Basis", from_mix=False)
            key = obj.shape_key_add(name="HD2MM_KK_Blink", from_mix=False)
            key.data.foreach_set("co", closed)
            key.value = 0
    return set(eyes).issubset(effective)


def category(name, main_face, area):
    # Split material identifiers into tokens, not arbitrary substrings (e.g. "top" in "stop").
    tokens = set(re.findall(r"[a-z]+", name.lower()))
    def matches(words, localized):
        return bool(tokens.intersection(words.split())) or any(s in name for s in localized.split())
    if matches("hitomi eye eyes iris pupil", "瞳 眼球"):
        return 5, 4096, "eyes"
    if matches("face", "顔 脸"):
        return (5, 4096, "face") if main_face else (3, 2048, "face-detail")
    if matches("body skin", "身体 肌"):
        return 5, 4096, "skin"
    if matches("bodytights bodysuit catsuit leotard", "连体衣 紧身衣 ボディスーツ"):
        return (5, 2048, "body-wrap") if area >= .075 else (4, 1024, "body-wrap")
    if matches("panst tights stocking stockings lace", "丝袜 蕾丝 レース"):
        return 4, 2048, "lace"
    if matches("shoes shoe boots glove gloves bra shorts pantsu underwear", "靴 鞋 手套 内衣 下着"):
        return 2, 1024, "minor-clothing"
    if matches("button buckle belt jewel accessory pendant earring", "纽扣 腰带 耳环"):
        return 1, 1024 if area >= .005 else 512, "accessory"
    if matches("cape cloak hat skirt", "帽 披风 裙"):
        return 3, 2048, "outer"
    if matches("hair top dress jacket coat shirt", "发 髪 上衣"):
        return 4, 4096 if area >= .04 else 2048, "hair-clothing"
    return 3, 2048, "other"


def plan_textures(records, budget=PIXEL_BUDGET):
    # Each entry represents one shared image. Never enlarge the source.
    sizes = {}
    for key, r in records.items():
        w, h = r["original"]
        while max(w, h) > r["cap"]:
            w, h = max(1, w//2), max(1, h//2)
        sizes[key] = (w, h)
    total = sum(w*h for w,h in sizes.values())
    while total > budget:
        def cost(key):
            w,h = sizes[key]
            r = records[key]
            # Prefer dropping an oversized lower tier before reducing any map below 512.
            # Fine masks lose coverage before large flat colour maps do.
            detail = r.get("kind") in ("lace", "outer", "body-wrap")
            floor = 2048 if r.get("kind") == "lace" else 1024
            return (max(w,h) <= 512, 5 if detail and max(w,h) <= floor else r["rank"],
                    -max(w,h), r["area"], -w*h, r["name"])
        candidates = [k for k,s in sizes.items() if max(s) > 1]
        if not candidates:
            raise ValueError("Texture budget too small")
        key = min(candidates, key=cost)
        w,h = sizes[key]
        sizes[key] = nw,nh = max(1,w//2),max(1,h//2)
        total -= w*h - nw*nh
    return sizes


def solid(image):
    # Sample only to reject candidates. Confirm all channels before collapsing a flat map.
    import numpy as np
    pixels = image.pixels
    count = len(pixels)
    if image.channels != 4 or not count or count > 4096**2*4:
        return False
    first = tuple(pixels[:4])
    if any(tuple(pixels[i:i+4]) != first for i in range(0,count,4*max(1,count//(4*61)))):
        return False
    data = np.empty(count, dtype=np.float32)
    pixels.foreach_get(data)
    return bool(np.all(data.reshape(-1,4) == data[:4]))


def texture_records(visible, bindings):
    from collections import defaultdict
    areas = defaultdict(float)
    for obj in visible:
        slots = [s.material for s in obj.material_slots]
        for face in obj.data.polygons:
            if face.material_index < len(slots):
                areas[slots[face.material_index]] += face.area
    total = sum(areas.values()) or 1
    faces = [m for m in bindings if category(m.name,True,0)[2] == "face"]
    primary = max(faces, key=lambda m:(areas[m],m.name), default=None)
    records = {}
    for mat,image in sorted(bindings.items(), key=lambda pair:pair[0].name):
        area = areas[mat]/total
        policy = category(mat.name, mat == primary, area)
        if image not in records:
            records[image] = dict(name=image.name, original=tuple(image.size), materials=[],
                                  area=0, rank=-1, cap=0, kind="")
        r = records[image]
        r["materials"].append(mat.name)
        r["area"] += area
        if policy[:2] > (r["rank"],r["cap"]):
            r["rank"],r["cap"],r["kind"] = policy
    for image,r in records.items():
        if max(image.size)>64 and solid(image):
            r.update(rank=0, cap=64, kind="solid")
    return records


def main():
    import bpy

    source, work = map(Path, sys.argv[sys.argv.index("--") + 1:])
    if bpy.app.version[:2] != (5, 3):
        raise RuntimeError("Blender 5.3 required")
    bpy.ops.wm.open_mainfile(filepath=str(source), load_ui=False, use_scripts=False)
    scene = bpy.context.scene
    # Only reuse static exports whose external inputs can be fingerprinted.
    dependencies = None
    try:
        if not (bpy.data.libraries or bpy.data.cache_files or bpy.data.movieclips or bpy.data.volumes
                or any(i.source in {"TILED", "SEQUENCE", "MOVIE"} for i in bpy.data.images)):
            paths = {Path(p) for p in bpy.utils.blend_paths(absolute=True, packed=False) if p}
            if all(p.is_absolute() and p.is_file() for p in paths):
                dependencies = sorted(map(str, paths))
    except (OSError, ValueError, TypeError, AttributeError):
        pass
    meshes = [o for o in scene.objects if o.type == "MESH"]
    visible = [o for o in meshes if o.visible_get() and not o.hide_render and len(o.data.polygons)]
    rigs = {o.find_armature() for o in visible} - {None}
    index = {
        "source": str(source),
        "dependencies": dependencies,
        "size": source.stat().st_size,
        "modified_ns": source.stat().st_mtime_ns,
        "version": bpy.app.version_string,
        "collections": [{"name": c.name, "objects": [o.name for o in c.objects]} for c in scene.collection.children_recursive],
        "meshes": [{"name": o.name, "visible": o in visible, "vertices": len(o.data.vertices),
                    "rig": a.name if (a := o.find_armature()) else None,
                    "materials": [s.name for s in o.material_slots]} for o in meshes],
        "armatures": [{"name": o.name, "bones": [b.name for b in o.data.bones]} for o in scene.objects if o.type == "ARMATURE"],
        "images": [{"name": i.name, "packed": bool(i.packed_file), "size": list(i.size)} for i in bpy.data.images],
        "materials": [m.name for m in bpy.data.materials],
        "skinned": bool(rigs)
    }
    (work / "index.json").write_text(json.dumps(index, ensure_ascii=False), encoding="utf8")
    if not visible:
        raise RuntimeError("工程中没有同时在视口和渲染中可见的网格")
    if len(rigs) > 1:
        raise RuntimeError("存在多个可见角色骨架，请只显示目标角色后另存工程")

    import runpy
    layers = runpy.run_path(str(Path(__file__).with_name("kkbp_layers.py")))
    index["layer_conflicts"] = layers["inspect_layers"](visible)
    (work / "index.json").write_text(json.dumps(index, ensure_ascii=False), encoding="utf8")

    # Only change the in-memory copy. KKBP uses nested shader groups which glTF cannot read.
    bindings = {}
    export_nodes = {}
    for mat in {s.material for o in visible for s in o.material_slots if s.material}:
        tree = mat.node_tree
        if not tree:
            continue
        node = tree.nodes.get("tex.main.light")
        if not node or node.type != "TEX_IMAGE":
            continue
        image = node.image
        if not image:
            continue
        output = next((n for n in tree.nodes if n.type == "OUTPUT_MATERIAL" and n.is_active_output), None)
        if not output:
            continue
        bindings[mat] = image
        tex = tree.nodes.new("ShaderNodeTexImage")
        tex.image = image
        export_nodes[mat] = tex
        shader = tree.nodes.new("ShaderNodeBsdfPrincipled")
        tree.links.new(tex.outputs["Color"], shader.inputs["Base Color"])
        tree.links.new(tex.outputs["Alpha"], shader.inputs["Alpha"])
        tree.links.new(shader.outputs[0], output.inputs["Surface"])

    originals = layers["original_masks"](bindings, source, dependencies)
    records = texture_records(visible, bindings)
    sizes = plan_textures(records)
    index["texture_plan"] = list(records.values())
    index["resized"] = {}
    for image, size in sizes.items():
        records[image]["target"] = size
        if tuple(image.size) != size:
            image.scale(*size)
            index["resized"][image.name] = size
    (work / "index.json").write_text(json.dumps(index, ensure_ascii=False), encoding="utf8")

    if bindings:
        index["outfit_masks"] = layers["apply_outfit_masks"](visible, export_nodes)

    for obj in bpy.context.view_layer.objects:
        obj.select_set(False)
    for obj in [*visible, *rigs]:
        obj.hide_viewport = False
        obj.hide_select = False
        obj.hide_set(False)
        obj.select_set(True)
    index["kkbp"] = any(o.get("kkbp_role") or o.get("kkbp_key") or
                        any(s.material and s.material.get("kkbp_template") for s in o.material_slots)
                        for o in visible)
    blink = bool(rigs) and index["kkbp"] and prepare_blink(visible)
    (work / "index.json").write_text(json.dumps(index, ensure_ascii=False), encoding="utf8")
    bpy.context.view_layer.update()
    if "FINISHED" not in bpy.ops.export_scene.gltf(
            filepath=str(work / "model.glb"), export_format="GLB", use_selection=True,
            export_animations=False, export_morph=blink, export_morph_normal=False, export_skins=True,
            export_cameras=False, export_lights=False):
        raise RuntimeError("Blender 无法导出所选角色")


    if bindings:
        roles = {m.name:(m.get("kkbp_key"),m.get("kkbp_role"),m.surface_render_method)
                 for m in bindings if m.get("kkbp_key") and m.get("kkbp_template")}
        # A material shared with the body or another object class is ambiguous.
        outfits = {s.material for o in visible if o.get("kkbp_role")=="outfit" for s in o.material_slots}
        others = {s.material for o in visible if o.get("kkbp_role")!="outfit" for s in o.material_slots}
        garments = {m.name for m in outfits-others if m in bindings and m.name in roles}
        panels = set()
        index["layer_changes"] = layers["fix_export"](work / "model.glb", {m.name:i for m,i in bindings.items()}, roles,
                                                    index["layer_conflicts"],originals,garments,panels)
        index["double_sided_panels"] = sorted(panels)
        (work / "index.json").write_text(json.dumps(index, ensure_ascii=False), encoding="utf8")


if __name__ == "__main__":
    main()
