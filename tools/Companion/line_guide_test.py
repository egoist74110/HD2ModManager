"""Guide anchors track the player-target segment even when the pet was waiting."""
from motion_sample import initial,advance,lua
from math import hypot
for fps in (30,60,120):
    s=initial()
    s.x,s.y,s.z=57.8,-266.4,14
    s.goal=lua.table_from(dict(x=88.9,y=-239.4,z=10.1))
    s.leading=s.goal
    s.waiting=0
    s.engagedUntil=100
    def frame(x,y,warp=False):
        old=s.x,s.y
        s.clock+=1/fps
        advance(s,1/fps,x,y,13.9,None,None,None,None)
        if not warp:
            assert hypot(s.x-old[0],s.y-old[1])<=11/fps+.00001,(fps,s.guideState,old,s.x,s.y)
            assert s.guideState!="recall"
        dx,dy=s.goal.x-x,s.goal.y-y
        d=hypot(dx,dy)
        along=((s.x-x)*dx+(s.y-y)*dy)/d
        side=abs((s.x-x)*dy-(s.y-y)*dx)/d
        if s.waiting:
            assert 0<along<=d+.001 and side<.21,(fps,along,side)
        return along,side
    for _ in range(2*fps):a,b=frame(61,-260.9)
    assert a>4.9 and b<.02
    for i in range(8*fps):
        x=61+7*min(i/fps,8-i/fps)
        a,b=frame(x,-260.9)
        assert b<.55 and a>1,(fps,i,a,b)
    for i in range(3*fps):
        s.goal.x,s.goal.y=30,-300
        a,b=frame(61,-260.9)
    assert a>4.9 and b<.02
    s.goal.x,s.goal.y=61,-258.9
    for _ in range(2*fps):a,b=frame(61,-260.9)
    assert abs(a-2)<.01 and b<.01
    frame(100,-250,True)
    assert s.guideState=="recall"
    for _ in range(2*fps):frame(100,-250)
    print("PASS",fps,"recorded wrong side, strafe, reversal, short segment, one recovery")
