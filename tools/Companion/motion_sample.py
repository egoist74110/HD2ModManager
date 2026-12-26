"""Exercise Lua idle scheduling and export actual poses for Blender."""
from pathlib import Path
import json, math, sys
from lupa.luajit21 import LuaRuntime

lua=LuaRuntime()
source=Path(__file__).with_name('motion.lua').read_text('utf8')
advance,pose,face,effects,yaw,react,combat,mourn,return_point,configure,names=lua.execute(source+'''
return advance,pose,expression,effects,displayYaw,react,combat,mourn,returnPoint,
    function(text) settings=settingsFrom(text); return settings end,gestures
''')
names=[g[1] for g in names.values()]
def initial(seed=123):
    s=lua.table_from(dict.fromkeys('x y z yaw speed phase clock idle brake jump'.split(),0))
    s.y=.86
    s.seed=seed
    return s

def step(s,fps,y=0):
    s.clock+=1/fps
    advance(s,1/fps,0,y,0,None,None)
    return s.gesture

def sample(s):
    angles,axes,fx={},{},{}
    def rotation(k,axis,angle):
        angles[k]=angle
        if not isinstance(axis,str):
            axes[k]=axis if isinstance(axis,(float,int)) else [axis[i] for i in (1,2,3)]
    dz=pose(s,rotation)
    effects(s,face(s),lambda key,v:fx.update({key:max(.0001,v)}))
    return dict(x=s.x,y=s.y,z=s.z+dz,yaw=yaw(s),angles=angles,axes=axes,face=face(s),fx=fx,
                player_y=0,clock=s.clock,orbit=bool(s.orbit),wave=s.wave,
                action=s.gesture.name if s.gesture else "follow",u=s.gesture.u if s.gesture else 0)

