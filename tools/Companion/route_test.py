"""Offline route regression. Distances in metres."""
from pathlib import Path
from lupa.luajit21 import LuaRuntime

lua = LuaRuntime()
advance = lua.execute(Path(__file__).with_name("motion.lua").read_text("utf8")+"\nreturn advance")
for fps in (30,60,120):
    s = lua.table_from(dict.fromkeys("x y z yaw speed phase clock idle brake jump".split(), 0))
    def move(x,y,z=0,ground=None):
        s.clock += 1/fps
        advance(s, 1/fps, x,y,z,ground)
        assert len(s.route)<=128
    for i in range(2*fps+1):
        move(min(4,4*i/fps),max(0,4*i/fps-4))
        assert s.y < .11 or s.x > 3.89, (s.x,s.y)
    for i in range(2*fps):
        move(4,4)
    # Allow braking travel inside the configured .72–.92 m follow band.
    assert .719<=4-s.y<=.95 and s.speed<.01
    move(4,4,.28)
    assert s.z<.01, "must not climb a step before reaching it"
    for i in range(2*fps):
        move(4,4+min(2,3*i/fps),.28)
    assert abs(s.z-.28)<.01
    for i in range(fps):
        move(4,6,.28,lambda x,y,z: .2)
    assert abs(s.z-.2)<.01
    for i in range(fps):
        move(4,6,.28,lambda x,y,z: None)
    assert abs(s.z-.28)<.01
    for i in range(61*fps):
        move(4,6,.28)
    assert s.idle>=60
    move(4,7,.28)
    assert s.wake>0
    for i in range(fps): move(4,7,.28)
    assert s.y>5.9
    move(-25,50,5)
    assert len(s.route)==0 and s.z==5 and s.speed==0
    print("PASS",fps,"fps corner, stop, altitude, surface fallback, wake and warp")
