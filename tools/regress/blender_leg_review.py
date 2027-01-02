"""Run in a fresh Blender process on an ias review/source regress poses.blend.

blender -b --factory-startup --disable-autoexec --python-exit-code 1 -P blender_leg_review.py -- poses.blend OUTPUT
The saved animation is never edited on disk. Synthetic poses test skinning only.
Intersection counts are geometric candidates, before texture alpha or culling.
"""

import itertools
import json
import math
from pathlib import Path
import sys

import bpy
from mathutils import Quaternion, Vector
from mathutils.bvhtree import BVHTree


def knee_surfaces(scene):
    """Fix the sample at bind so a folding triangle cannot escape a posed selection."""
    samples = []
    for obj in scene.objects:
        if obj.type != 'MESH' or not obj.parent or obj.parent.type != 'ARMATURE':
            continue
        for side in ('l_', 'r_'):
            names = [side + part for part in ('thigh', 'knee', 'foot')]
            bones = obj.parent.pose.bones
            if not all(n in bones for n in names) or not all(n in obj.vertex_groups for n in names[:2]):
                continue
            hip, knee, foot = [obj.parent.matrix_world @ bones[n].head for n in names]
            length = min((hip - knee).length, (knee - foot).length)
            slots = {obj.vertex_groups[n].index for n in names[:2]}
            ids = {v.index for v in obj.data.vertices
                   if (obj.matrix_world @ v.co - knee).length < .26 * length
                   and sum(g.weight for g in v.groups if g.group in slots) > .9}
            if len(ids) < 8:
                continue
            faces = [tuple(p.vertices) for p in obj.data.polygons if all(i in ids for i in p.vertices)]
            if not faces:
                continue
            indices = sorted(ids)
            compact = {idx: i for i, idx in enumerate(indices)}
            triangles = [tuple(compact[j] for j in f) for f in faces]
            rest = [obj.matrix_world @ obj.data.vertices[i].co for i in indices]
            edges = {tuple(sorted(pair)) for f in triangles for pair in itertools.combinations(f, 2)}
            spans = [(i, j, (rest[i] - rest[j]).length) for i, j in edges]
            samples.append((side, obj, indices, triangles, [s for s in spans if s[2] > length * .002]))
    return samples


def measure(samples):
    graph = bpy.context.evaluated_depsgraph_get()
    trees, ranges, pairs = {}, {}, {}
    for side, obj, indices, triangles, spans in samples:
        posed = obj.evaluated_get(graph)
        points = [posed.matrix_world @ posed.data.vertices[i].co for i in indices]
        key = side + obj.name
        trees[key] = BVHTree.FromPolygons(points, triangles, all_triangles=True)
        ratios = [(points[i] - points[j]).length / length for i, j, length in spans]
        if ratios:
            ranges[key] = [min(ratios), max(ratios)]
    for a, b in itertools.combinations(trees, 2):
        if a[:2] == b[:2]:
            hits = trees[a].overlap(trees[b])
            if hits:
                pairs[a + '/' + b] = len(hits)
    return {'edge_ratio_min_max': ranges, 'overlapping_triangle_pairs': pairs}


def main(source, output):
    bpy.ops.wm.open_mainfile(filepath=str(source), load_ui=False)
    output.mkdir(parents=True, exist_ok=True)
    scene = bpy.context.scene
    scene.frame_set(1)
    rigs = [o for o in scene.objects if o.type == 'ARMATURE']
    rig = next(r for r in rigs if all(n in r.pose.bones for n in ('l_thigh', 'l_knee', 'l_foot', 'l_ball')))
    samples = knee_surfaces(scene)
    if not samples:
        raise ValueError('No weighted knee surfaces in this review')
    front = rig.pose.bones['l_ball'].head - rig.pose.bones['l_foot'].head
    front.z = 0
    side = front.normalized().cross(Vector((0, 0, 1)))
    if side.length < .5:
        raise ValueError('Cannot infer a side view from the foot')
    camera = scene.camera
    scene.render.resolution_x, scene.render.resolution_y = 640, 720
    scene.render.image_settings.file_format = 'PNG'
    scene.cycles.samples = 6

    def render(label, direction):
        joints = [rig.matrix_world @ b.head for b in rig.pose.bones
                  if b.name in {s + n for s in ('l_', 'r_') for n in ('thigh', 'knee', 'foot', 'ball', 'toe')}]
        low = Vector([min(p[i] for p in joints) for i in range(3)])
        high = Vector([max(p[i] for p in joints) for i in range(3)])
        center = (low + high) * .5
        camera.location = center + direction.normalized() * 4
        camera.rotation_euler = (center - camera.location).to_track_quat('-Z', 'Y').to_euler()
        camera.data.ortho_scale = max(.6, (high - low).length * 1.55)
        scene.render.filepath = str(output / (label + '.png'))
        bpy.ops.render.render(write_still=True)

    report = {'bind': measure(samples)}
    for frame in [10, 20, *range(31, scene.frame_end + 1)]:
        scene.frame_set(frame)
        report[str(frame)] = measure(samples)
        if frame in (10, 45):
            render('stand' if frame == 10 else 'walk15', side)
    scene.frame_set(10)
    base = {r: {b.name: b.matrix_basis.copy() for b in r.pose.bones} for r in rigs}
    for r in rigs:
        r.animation_data_clear()

    def pose(label, changes):
        for r in rigs:
            for b in r.pose.bones:
                b.matrix_basis = base[r][b.name]
                if b.name in changes:
                    b.rotation_quaternion = b.rotation_quaternion @ Quaternion((1, 0, 0), math.radians(changes[b.name]))
        bpy.context.view_layer.update()
        report[label] = measure(samples)

    for index, angle in enumerate([0, 30, 60, 90, 120, 90, 60, 30, 0]):
        pose(f'flex_{index}_{angle}', {s + 'knee': angle for s in ('l_', 'r_')})
    for label, changes in {
        'run': {'l_thigh': -35, 'r_thigh': 35, 'l_knee': 65, 'r_knee': 15},
        'squat': {'l_thigh': -45, 'r_thigh': -45, 'l_knee': 85, 'r_knee': 85},
        'kneel': {'l_thigh': -40, 'r_thigh': 20, 'l_knee': 90, 'r_knee': 110},
        'ankle': {'l_foot': 30, 'r_foot': -30},
        'ball': {'l_ball': 30, 'r_ball': 30},
    }.items():
        pose(label, changes)
        render(label, side)
        if label == 'kneel':
            render('kneel-rear', -front.normalized())
            render('kneel-low', -side + Vector((0, 0, -.35)))
    (output / 'leg-surfaces.json').write_text(json.dumps(report, indent=2), encoding='utf-8')


if __name__ == '__main__':
    main(*(Path(arg).resolve() for arg in sys.argv[sys.argv.index('--') + 1:]))
