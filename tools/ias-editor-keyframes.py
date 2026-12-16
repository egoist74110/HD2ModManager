"""Render five editor mesh states: blender -b --python this.py -- INPUT OUTPUT."""
import os
import struct
import sys
import tempfile

import bpy
import numpy as np
from mathutils import Vector

if not bpy.app.background or '--factory-startup' not in sys.argv:
    raise RuntimeError('Run only in background with --factory-startup')

args = sys.argv[sys.argv.index('--') + 1:]
source, output = map(os.path.abspath, args)
with open(source, 'rb') as stream:
    data = stream.read()
offset = 0

def read(fmt):
    global offset
    value = struct.unpack_from('<' + fmt, data, offset)
    offset += struct.calcsize('<' + fmt)
    return value

bpy.ops.object.select_all(action='SELECT')
bpy.ops.object.delete(use_global=False)
objects = []
for mesh_index in range(read('i')[0]):
    count, index_count = read('ii')
    states = [[] for _ in range(5)]
    for _ in range(count):
        values = read('15f')
        for state in range(5):
            states[state].append(values[state * 3:state * 3 + 3])
    indices = read(str(index_count) + 'i')
    mesh = bpy.data.meshes.new('mesh%d' % mesh_index)
    mesh.from_pydata(states[2], [], [indices[i:i + 3] for i in range(0, index_count, 3)])
    mesh.update()
    obj = bpy.data.objects.new(mesh.name, mesh)
    bpy.context.collection.objects.link(obj)
    obj.shape_key_add(name='Basis')
    keys = []
    for state in range(5):
        key = obj.shape_key_add(name='state%d' % state)
        for index, point in enumerate(states[state]):
            key.data[index].co = point
        keys.append(key)
    objects.append(keys)
    for poly in mesh.polygons:
        poly.use_smooth = True

scene = bpy.context.scene
scene.render.engine = 'BLENDER_WORKBENCH'
scene.display.shading.light = 'STUDIO'
scene.display.shading.color_type = 'SINGLE'
scene.display.shading.single_color = (0.7, 0.7, 0.7)
scene.display.shading.show_shadows = True
scene.render.resolution_x = 320
scene.render.resolution_y = 380
scene.render.resolution_percentage = 100
camera_data = bpy.data.cameras.new('Camera')
camera = bpy.data.objects.new('Camera', camera_data)
bpy.context.collection.objects.link(camera)
scene.camera = camera
camera_data.type = 'ORTHO'
camera_data.ortho_scale = 1.05
center = Vector((0, 0, 1.38))

with tempfile.TemporaryDirectory(prefix='ias-keyframes-', dir=os.path.dirname(output)) as temporary:
    combined = np.zeros((760, 1600, 4), dtype=np.float32)
    for row, direction in enumerate((Vector((1, 0, 0)), Vector((1, 2, 0)))):
        camera.location = center + direction.normalized() * 5
        camera.rotation_euler = (center - camera.location).to_track_quat('-Z', 'Y').to_euler()
        for state in range(5):
            for keys in objects:
                for index, key in enumerate(keys):
                    key.value = 1.0 if index == state else 0.0
            scene.render.filepath = os.path.join(temporary, '%d-%d.png' % (row, state))
            bpy.ops.render.render(write_still=True)
            img = bpy.data.images.load(scene.render.filepath, check_existing=False)
            pixels = np.empty(320 * 380 * 4, dtype=np.float32)
            img.pixels.foreach_get(pixels)
            combined[(1-row)*380:(2-row)*380, state*320:(state+1)*320] = pixels.reshape((380, 320, 4))
            bpy.data.images.remove(img)
    image = bpy.data.images.new('five states', width=1600, height=760, alpha=True)
    image.pixels.foreach_set(combined.reshape(-1))
    image.filepath_raw = output
    image.file_format = 'PNG'
    image.save()
