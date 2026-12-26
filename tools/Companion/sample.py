"""Export the actual Lua motion for comparison in Blender."""
import json
from pathlib import Path
import sys
from lupa.luajit21 import LuaRuntime

lua = LuaRuntime()
advance, pose, expression, react, effects = lua.execute(Path(__file__).with_name("motion.lua").read_text("utf8")+"\nreturn advance,pose,expression,react,effects")
s = lua.table_from(dict.fromkeys("x y z yaw speed phase clock idle brake jump".split(), 0))
frames = []
for f in range(420):
    s.clock = f / 60
    distance = min(1, max(0, (f-25)/60)) + min(5, max(0, (f-85)/15))+min(3,max(0,(f-330)/15))
    if f==202: s.idle=10
    if f==244: s.idle=28
    if f==270: s.idle=59
    if f==317: s.idle=60.62
    if f==145: react(s,"startle",.65); s.jump=.38
    if f==377: react(s,"smile",1.6); s.jump=.38
    advance(s, 1/60, 0, -distance, 0)
    angles = {}
    dz = pose(s, lambda name, axis, angle: angles.update({name:angle}))
    fx = {}
    effects(s,expression(s),lambda name,value: fx.update({name:max(.0001,value)}))
    frames.append(dict(y=s.y,z=s.z+dz,angles=angles,face=expression(s),fx=fx))
Path(sys.argv[1]).write_text(json.dumps(frames), "utf8")
