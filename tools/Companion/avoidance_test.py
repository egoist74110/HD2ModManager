"""Exercise the actual Lua controller with deterministic camera and floor probes."""
import json, math, sys
from pathlib import Path
from motion_sample import lua,configure,initial,advance,sample

def camera(x=0,y=-1,z=.45,aim=True):
    return lua.table_from(dict(aiming=aim,camera=dict(x=x,y=y,z=z),
                               forward=dict(x=0,y=1,z=0)),recursive=True)

flat=lua.eval("function() return 0 end")
open_path=lua.eval("function() return true end")
right_wall=lua.eval("function(x,y,z,dx,dy,length) return x+dx*length<.28 end")
closed=lua.eval("function() return false end")
missing=lua.eval("function() return nil end")

for fps in (30,60,120):
    cfg=configure("idlemin=1\nidlemax=1")
    def tick(view=None,clear=open_path,floor=flat,x=0,y=0):
        s.clock+=1/fps
        advance(s,1/fps,x,y,0,floor,floor,view,clear)
    for clear,sign in [(open_path,1),(right_wall,-1)]:
        s=initial()
        view=camera()
        frames=[]
        for i in range(3*fps):
            aiming=.65<=i/fps<2
            tick(view if aiming else None,clear)
            if aiming:
                assert not s.orbit and not s.gesture and not s.hidden
                if i/fps>1: assert s.x*sign>.49,(fps,i,s.x)
            if fps==60 and sign==-1:
                frames.append(dict(sample(s),aiming=aiming))
        assert not s.aiming
        if frames and len(sys.argv)>1:
            Path(sys.argv[1]).write_text(json.dumps(frames,allow_nan=False),"utf8")
    s=initial()
    for _ in range(fps*2): tick()
    assert s.gesture
    tick(camera(),closed)
    assert not s.hidden and not s.gesture and s.x==0
    tick()
    assert not s.hidden
    s=initial()
    for _ in range(fps):
        tick(camera(z=1.5))
        assert not s.hidden and s.x==0, "horizontal shot passes above head"
    for clear in (closed,missing):
        for i in range(fps):
            tick(camera(0,s.y,.34),clear)
            assert not s.hidden and s.x==0
    s=initial()
    for _ in range(fps):
        tick(camera(.15,.86,.34,False))
        assert not s.hidden
    assert s.x<-.3
    s=initial()
    view=camera(z=1.5)
    view.forward.z=-.60
    for _ in range(fps): tick(view)
    assert abs(s.x)>.49 and not s.hidden
    s=initial()
    for _ in range(fps): tick(y=.65)
    assert .72<=s.y-.65<.86,s.y
    for floor,clear in [(flat,closed),(lua.eval("function() return nil,true end"),open_path),
                        (lua.eval("function() return -.8 end"),open_path)]:
        s=initial()
        for _ in range(fps): tick(None,clear,floor,y=-2)
        assert s.y==.86 and s.z==0,(s.y,s.z)
        for _ in range(fps): tick(y=-2)
        assert s.y<-.8
    s=initial()
    tick(clear=right_wall)
    assert s.x<=-.09
    s=initial()
    # Obstacle at y=0 separates the old position from the player's new floor.
    barrier=lua.eval("function(x,y,z,dx,dy,len) return y*(y+dy*len)>0 end")
    for _ in range(2*fps): tick(None,barrier,y=-3)
    assert s.y==-3 and .70<=abs(s.x)<=.92
    s=initial()
    for _ in range(fps): tick(None,missing,missing,y=-2)
    assert s.y<-.8
    s=initial()
    cfg.aimavoid=cfg.personalspace=cfg.cameraavoid=False
    for _ in range(fps): tick(camera(0,s.y,.34),y=.7)
    assert not s.hidden and s.x==0 and s.y==.86
    print("PASS",fps,"fps aim, wall, clip, release, gesture, proximity, drop and fallback")

