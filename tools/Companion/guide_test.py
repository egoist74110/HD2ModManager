"""Regression for starting guidance in motion and losing ground queries."""
from motion_sample import lua, initial, advance
import math

flat = lua.eval("function() return 0 end")
missing = lua.eval("function() return nil end")
cliff = lua.eval("function() return nil,true end")
free = lua.eval("function() return true end")
wall = lua.eval("function() return false end")

# Start on the opposite side of the player from the ship. Repeat for the
# stationary interval following the automatic setting change.
for x,y,z,gx,gy in [(-50.5,-85.6,10.6,-296.4,-46.0),(95.3,-62,0,151.3,141.8)]:
    for ground in (lambda x,y,h,*args:z,missing,lua.eval("function() return nil,true,'no-hit' end")):
        s=initial()
        s.x,s.y,s.z=x+1.1,y,z
        s.goal=lua.table_from(dict(x=gx,y=gy))
        s.engagedUntil=20
        for i in range(240):
            s.clock+=1/60
            advance(s,1/60,x,y,z,ground,None,None,free)
        ahead=((s.x-x)*(gx-x)+(s.y-y)*(gy-y))/math.hypot(gx-x,gy-y)
        print("ship",gx,gy,"ahead",round(ahead,2),s.guideState)
        assert s.nextCall
        assert ahead>4.8 and s.waiting

for fps in (30, 60, 120):
    for case in ("sprint", "unavailable", "cliff", "wall", "intermittent"):
        s = initial()
        s.y = -2.6 if case == "sprint" else .9
        s.goal = lua.table_from(dict(x=0, y=180))
        s.engagedUntil = 10
        for i in range(4*fps):
            y = 7.5*i/fps if case == "sprint" else 0
            floor = flat
            if case == "unavailable" or (case == "intermittent" and i%8 == 0):
                floor = missing
            if case == "cliff":
                floor = cliff
            clear = wall if case == "wall" else missing if case == "unavailable" else free
            s.clock += 1/fps
            advance(s,1/fps,0,y,0,floor,None,None,clear)
        print(fps, case, round(s.y-y,2),s.guideState)
        assert s.leading
        assert s.y-y > 2

    s=initial()
    s.y=0
    s.goal=lua.table_from(dict(x=30,y=40))
    def tick(x,y):
        s.clock+=1/fps
        advance(s,1/fps,x,y,0,flat,None,None,wall)
    for _ in range(2*fps): tick(0,0)
    assert s.waiting and s.nextCall and math.hypot(s.x-3,s.y-4)<.002
    tick(.9,1.2)
    assert s.waiting
    tick(1.26,1.68)
    assert not s.waiting
    tick(-5,0)
    assert not s.waiting
    tick(-7,0)
    assert s.guideState=='leading'
    for _ in range(fps): tick(-7,0)
    assert s.waiting and abs((s.x+7)*40-s.y*37)<.001

    absent=lua.eval("function() return nil,nil,'no-ray-api' end")
    for grade in (0,.15,.34,-.34):
        s=initial()
        s.y=0
        s.goal=lua.table_from(dict(x=120,y=0,z=-300))
        for i in range(6*fps):
            x=min(i/fps,4)*6
            prev=s.x,s.y,s.z
            s.clock+=1/fps
            advance(s,1/fps,x,0,x*grade,absent,None,None,free)
            assert math.dist(prev,(s.x,s.y,s.z))<=14/fps+.0001
            if i>fps:
                assert s.x>x+1 and s.x<=x+5.01,(fps,grade,i,s.x-x)
                assert abs(s.z-s.x*grade)<.12,(fps,grade,s.z,s.x)
        assert s.floorReason=='no-ray-api' and s.waiting
        assert abs(s.x-24-(5 if not grade else 2.5 if abs(grade)>.3 else 4.27))<.05
        print("no-ray",fps,grade,round(s.x-x,2))
        for i in range(fps):
            s.clock+=1/fps
            advance(s,1/fps,x,0,x*grade,lambda a,b,*args:a*grade,None,None,free)
        assert s.floorReason=="hit" and abs(s.z-s.x*grade)<.001

    s=initial()
    s.goal=lua.table_from(dict(x=0,y=90))
    for i in range(fps):
        s.clock+=1/fps
        advance(s,1/fps,0,i/fps*3,0,absent,None,None,free)
    s.clock+=1/fps
    advance(s,1/fps,0,3,.35,absent,None,None,free)
    assert s.jump>0 and s.y>3
