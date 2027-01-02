"""Build a portable Armature replay from the effective-patch regression export."""

import json
import struct
import sys
from pathlib import Path

import bpy
from bpy_extras.anim_utils import action_get_channelbag_for_slot
from mathutils import Matrix, Vector


def read_surfaces(path):
    with path.open("rb") as stream:
        def read(layout):
            row = struct.Struct("<" + layout)
            return row.unpack(stream.read(row.size))

        for _ in range(read("i")[0]):
            rig, material, point_count, face_count = read("iQii")
            points, uvs, skin = [], [], []
            for _ in range(point_count):
                x, y, z, u, v, weight_count = read("5fi")
                points.append((x, y, z))
                uvs.append((u, 1.0 - v))
                skin.append([read("if") for _ in range(weight_count)])
            faces = [read("3i") for _ in range(face_count)]
            yield rig, f"{material:016x}", points, uvs, skin, faces


def make_material(folder, data, images):
    mat = bpy.data.materials.new(data["id"])
    mat.use_nodes = True
    nodes, links = mat.node_tree.nodes, mat.node_tree.links
    shader = nodes.get("Principled BSDF")
    shader.inputs["Roughness"].default_value = 0.7

    def image_node(name, color):
        key = name, color
        if key not in images:
            image = bpy.data.images.load(str(folder / name), check_existing=False)
            image.alpha_mode = "CHANNEL_PACKED"
            image.colorspace_settings.name = color
            image.pack()
            images[key] = image
        node = nodes.new("ShaderNodeTexImage")
        node.image = images[key]
        return node

    def math_node(operation, socket, value):
        node = nodes.new("ShaderNodeMath")
        node.operation = operation
        links.new(socket, node.inputs[1 if operation == "SUBTRACT" else 0])
        node.inputs[0 if operation == "SUBTRACT" else 1].default_value = value
        return node.outputs[0]

    if data["baseImage"]:
        color = image_node(data["baseImage"], "sRGB")
        links.new(color.outputs["Color"], shader.inputs["Base Color"])
    if data["opacity"]:
        mask = image_node(data["opacity"], "Non-Color")
        alpha = mask.outputs["Alpha"]
        if data["channel"] == "red":
            separate = nodes.new("ShaderNodeSeparateColor")
            links.new(mask.outputs["Color"], separate.inputs[0])
            alpha = separate.outputs[0]
        if data["inverted"]:
            alpha = math_node("SUBTRACT", alpha, 1.0)
        if data["blended"]:
            alpha = math_node("MULTIPLY", alpha, data["scale"])
        else:
            alpha = math_node("GREATER_THAN", alpha, data["threshold"])
        links.new(alpha, shader.inputs["Alpha"])
    return mat


def make_rig(index, data, frames):
    armature = bpy.data.armatures.new(f"Unit {index + 1}")
    obj = bpy.data.objects.new(armature.name, armature)
    bpy.context.collection.objects.link(obj)
    bpy.context.view_layer.objects.active = obj
    bpy.ops.object.mode_set(mode="EDIT")
    names = []
    for row in data["bones"]:
        bone = armature.edit_bones.new(row["name"])
        bone.head = row["head"]
        bone.tail = Vector(row["head"]) + Vector((0, 0, 0.04))
        if row["parent"] >= 0:
            bone.parent = armature.edit_bones[names[row["parent"]]]
        names.append(bone.name)
    bpy.ops.object.mode_set(mode="OBJECT")
    bones = [obj.pose.bones[name] for name in names]
    rest = [bone.bone.matrix_local.copy() for bone in bones]
    parents = [row["parent"] for row in data["bones"]]
    inverse_local = [
        (rest[parent].inverted() @ matrix if parent >= 0 else matrix).inverted()
        for parent, matrix in zip(parents, rest)
    ]
    for frame, deltas in [(1, None), *zip(frames, data["poses"])]:
        world = [Matrix(delta) @ matrix for delta, matrix in zip(deltas, rest)] if deltas else rest
        for slot, bone in enumerate(bones):
            parent = parents[slot]
            local = world[parent].inverted() @ world[slot] if parent >= 0 else world[slot]
            bone.rotation_mode = "QUATERNION"
            bone.matrix_basis = inverse_local[slot] @ local
            for channel in ("location", "rotation_quaternion", "scale"):
                bone.keyframe_insert(data_path=channel, frame=frame, group=bone.name)
    action = obj.animation_data.action
    action.name = armature.name + " · Avatar Stand / Rifle / Walk"
    channels = action_get_channelbag_for_slot(action, obj.animation_data.action_slot)
    if channels is None:
        raise RuntimeError(f"No animation channels for {obj.name}")
    for curve in channels.fcurves:
        for keyframe in curve.keyframe_points:
            keyframe.interpolation = "LINEAR" if keyframe.co.x >= 31 else "CONSTANT"
    return obj, names


def make_mesh(rig, names, points, uvs, weights, faces, material):
    used = sorted({vertex for face in faces for vertex in face})
    remap = {vertex: i for i, vertex in enumerate(used)}
    mesh = bpy.data.meshes.new(material.name if material else "Surface")
    mesh.from_pydata([points[i] for i in used], [], [tuple(remap[i] for i in face) for face in faces])
    mesh.update()
    obj = bpy.data.objects.new(mesh.name, mesh)
    bpy.context.collection.objects.link(obj)
    obj.parent = rig
    if material:
        mesh.materials.append(material)
    layer = mesh.uv_layers.new(name="uv0")
    layer.data.foreach_set("uv", [
        coord for loop in mesh.loops for coord in uvs[used[loop.vertex_index]]
    ])
    mesh.polygons.foreach_set("use_smooth", [True] * len(mesh.polygons))
    groups = {}
    for i, vertex in enumerate(used):
        for slot, weight in weights[vertex]:
            if slot not in groups:
                groups[slot] = obj.vertex_groups.new(name=names[slot])
            groups[slot].add([i], weight, "ADD")
    mod = obj.modifiers.new("Effective patch skin", "ARMATURE")
    mod.object = rig
    return obj


# Avatar bones that make up the character's body. Tails, manes, ears and other custom
# appendages are skinned to non-avatar bones and therefore never drive the framing.
BODY_BONES = {"hips", "spine1", "spine2", "chest", "neck", "head"} | {
    side + part
    for side in ("l_", "r_")
    for part in ("clavicle", "shoulder", "elbow", "hand", "thigh", "knee", "foot", "ball", "toe")
}


def body_frame(scene, rig, body_points, bind_heads, frame, ratio):
    """Frame on the posed body bones, padded by the bind-pose gap between body skin and bones on each side."""
    scene.frame_set(frame)
    heads = [rig.matrix_world @ rig.pose.bones[n].head for n in BODY_BONES if n in rig.pose.bones]
    low = Vector([min(h[i] for h in heads) for i in range(3)])
    high = Vector([max(h[i] for h in heads) for i in range(3)])
    skin_low = Vector([min(p[i] for p in body_points) for i in range(3)])
    skin_high = Vector([max(p[i] for p in body_points) for i in range(3)])
    below = Vector([max(0.0, bind_heads[0][i] - skin_low[i]) for i in range(3)])
    above = Vector([max(0.0, skin_high[i] - bind_heads[1][i]) for i in range(3)])
    low, high = low - below, high + above
    extent = high - low
    return (low + high) * 0.5, 1.12 * max(extent.z, ratio * max(extent.x, extent.y))


def aim(camera, center, offset, scale):
    camera.location = center + offset
    camera.rotation_euler = (-offset).to_track_quat("-Z", "Y").to_euler()
    camera.data.ortho_scale = scale


def main(folder):
    data = json.loads((folder / "pose-input.json").read_text(encoding="utf-8"))
    bpy.ops.wm.read_factory_settings(use_empty=True)
    scene = bpy.context.scene
    pose_count = len(data["rigs"][0]["poses"])
    frames = [10, 20, *range(31, 31 + pose_count - 2)]
    for frame, label in [(1, "Bind"), (10, "Stand #0"), (20, "Rifle #0"), (31, "Walk start"), (frames[-1], "Walk end")]:
        scene.timeline_markers.new(label, frame=frame)
    scene.frame_end = frames[-1]
    scene.render.fps = data["walkFps"]
    rigs = [make_rig(i, row, frames) for i, row in enumerate(data["rigs"])]
    images = {}
    materials = {row["id"]: make_material(folder, row, images) for row in data["materials"]}
    seen = set()
    bounds = []
    frame_body = bool(data.get("frameBody"))
    body_points = []
    for index, material, points, uvs, weights, faces in read_surfaces(folder / "geometry.bin"):
        if frame_body:
            for point, weight_row in zip(points, weights):
                if weight_row and rigs[index][1][max(weight_row, key=lambda item: item[1])[0]] in BODY_BONES:
                    body_points.append(point)
        visible = []
        for face in faces:
            # Body and first-person arms can carry the same surface. Collapse
            # coincident copies only when UVs, skin and winding agree. Cyclic
            # rotations preserve winding, sorting all three loses cloth backs.
            a, b, c = (
                (points[i], uvs[i], tuple((rigs[index][1][slot], weight) for slot, weight in weights[i]))
                for i in face
            )
            key = (material, min((a, b, c), (b, c, a), (c, a, b)))
            if key not in seen:
                seen.add(key)
                visible.append(face)
        if visible:
            make_mesh(*rigs[index], points, uvs, weights, visible, materials.get(material))
            bounds.extend(points)
    if not bounds:
        raise ValueError("No effective patch triangles")

    rig = next(obj for obj, _ in rigs if all(name in obj.pose.bones for name in ("l_foot", "l_ball", "l_hand", "r_hand")))
    scene.frame_set(1)
    front = rig.pose.bones["l_ball"].head - rig.pose.bones["l_foot"].head
    front.z = 0
    front.normalize()
    side = front.cross(Vector((0, 0, 1)))
    lower = Vector([min(row[i] for row in bounds) for i in range(3)])
    upper = Vector([max(row[i] for row in bounds) for i in range(3)])
    center = (lower + upper) * 0.5
    scale = 1.12 * max(upper.z - lower.z, upper.x - lower.x, upper.y - lower.y)
    del bounds, seen

    world = bpy.data.worlds.new("Studio")
    scene.world = world
    world.use_nodes = True
    world.node_tree.nodes["Background"].inputs[0].default_value = (0.23, 0.26, 0.32, 1)
    world.node_tree.nodes["Background"].inputs[1].default_value = 0.65
    for direction, power, size in [(front - side, 250, 3), (front + side, 150, 2), (-front, 180, 2)]:
        light = bpy.data.lights.new("Studio area", "AREA")
        light.energy, light.shape, light.size = power, "DISK", size
        obj = bpy.data.objects.new(light.name, light)
        scene.collection.objects.link(obj)
        obj.location = center + direction * 2 + Vector((0, 0, 1.5))
        obj.rotation_euler = (center - obj.location).to_track_quat("-Z", "Y").to_euler()

    camera = bpy.data.objects.new("Review camera", bpy.data.cameras.new("Review camera"))
    camera.data.type = "ORTHO"
    scene.collection.objects.link(camera)
    scene.camera = camera
    scene.render.engine = "CYCLES"
    scene.cycles.samples = 12
    scene.cycles.use_denoising = True
    scene.render.resolution_x, scene.render.resolution_y = 640, 720
    scene.render.resolution_percentage = 100
    scene.render.image_settings.file_format = "PNG"
    scene.view_settings.view_transform = "Standard"
    scene.view_settings.exposure = -0.75
    scene.render.film_transparent = True

    def render(name, frame, target, direction, span):
        scene.frame_set(frame)
        aim(camera, target, direction, span)
        scene.render.filepath = str(folder / name)
        bpy.ops.render.render(write_still=True)

    full_body = {10: (center, scale), 20: (center, scale)}
    if frame_body and body_points:
        # Long tails or wide appendages stretch the whole-mesh bounds off the body. Frame the
        # body (pelvis, spine, arms, legs, head) at each pose instead; the aspect ratio of the
        # render is 640:720 and ortho_scale spans the taller side.
        scene.frame_set(1)
        bind_heads = [rig.matrix_world @ rig.pose.bones[n].head for n in BODY_BONES if n in rig.pose.bones]
        bind_heads = (Vector([min(h[i] for h in bind_heads) for i in range(3)]),
                      Vector([max(h[i] for h in bind_heads) for i in range(3)]))
        ratio = scene.render.resolution_y / scene.render.resolution_x
        full_body = {frame: body_frame(scene, rig, body_points, bind_heads, frame, ratio) for frame in full_body}
    render("stand-front.png", 10, full_body[10][0], front * 4, full_body[10][1])
    render("rifle-side.png", 20, full_body[20][0], side * 4, full_body[20][1])
    for label, prefix, sign in [("left", "l_", 1), ("right", "r_", -1)]:
        wrist = rig.pose.bones[prefix + "hand"].head
        middle = rig.pose.bones[prefix + "middle_finger3"].head
        render(f"rifle-{label}-hand.png", 20, (wrist + middle) * 0.5,
               front * 0.45 + side * (0.10 * sign) + Vector((0, 0, 0.10)),
               max((wrist - middle).length * 2.7, 0.18))

    scene.frame_set(10)
    aim(camera, center, front * 4, scale)
    scene.render.filepath = "//stand-front.png"
    for area in bpy.context.screen.areas:
        if area.type == "VIEW_3D":
            area.spaces.active.region_3d.view_perspective = "CAMERA"
            area.spaces.active.overlay.show_overlays = False
            area.spaces.active.shading.type = "MATERIAL"
    bpy.ops.wm.save_as_mainfile(filepath=str(folder / "poses.blend"), compress=True)


if __name__ == "__main__":
    main(Path(sys.argv[sys.argv.index("--") + 1]))
