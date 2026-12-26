"""Combat controller regression and deterministic Blender samples."""
import json, math, sys
from pathlib import Path
from motion_sample import (lua,initial,step,sample,configure,combat,mourn,return_point,
                           face,yaw,react)

flat=lua.eval("function() return 0 end")
free=lua.eval("function() return true end")
blocked=lua.eval("function() return false end")
left=lua.eval("function(x,y,z,dx) return dx<0 end")
for fps in (30,60,120):
    cfg=configure("idlemin=1\nidlemax=1")
    frames=[]
    def record(label):
        if fps==60: frames.append(dict(sample(s),action=label))
    s=initial()
    for name,duration,expression in (("cover",.95,"startle"),("skywatch",1.65,"startle"),
                                     ("concern",1.15,"worried")):
        assert combat(s,name,expression,duration)
        for i in range(round((duration+.25)*fps)):
            step(s,fps)
            if i<duration*fps-2: assert face(s)==expression and not s.gesture
            if i==round(.4*fps):
                row=sample(s)
                if name=="cover":
                    assert row["angles"]["leftArm"]<-2 and row["angles"]["rightEar2"]>.17
                    assert row["axes"]["leftArm"]==-row["axes"]["rightArm"]
                    assert row["angles"]["leftArm"]==row["angles"]["rightArm"]
                    assert not combat(s,"cover","startle",.95)
                    assert not combat(s,"skywatch","startle",1.65)
                if name=="skywatch": assert abs(row["axes"]["head"][2])>.5
                if name=="concern": assert row["axes"]["head"][1]>.2
            record(name)
        assert s.clock>=s.untilTime
        if name=="concern":
            assert s.mood in ("worried","afraid") and face(s)=="worried"
        else: assert face(s)!=expression
    x,y,start=s.x,s.y,yaw(s)
    for i in range(round(1.5*fps)):
        mourn(s,1/fps)
        assert (s.x,s.y)==(x,y) and face(s)=="dead" and not s.gesture
        record("panic")
    assert abs(yaw(s)-start-2*math.pi)<1e-6
    assert not return_point(0,0,0,0,1,flat,blocked)
    assert return_point(0,0,0,0,1,flat,left)[0]<0
    s=initial()
    s.x,s.y,s.z=return_point(0,0,0,0,1,flat,free)
    s.yaw=math.atan2(-s.x,s.y)
    react(s,"smile",1.6)
    jumped=False
    for i in range(round(1.6*fps)):
        if not jumped and math.hypot(s.x,s.y)<cfg.distance+.13:
            s.jump=.38
            jumped=True
        step(s,fps)
        record("rejoin")
    assert jumped and math.hypot(s.x,s.y)<1
    s=initial()
    assert combat(s,"skywatch","startle",1.65) and combat(s,"cover","startle",.95)
    assert not combat(s,"concern","worried",1.15)
    cfg.panic=cfg.rejoin=cfg.cover=False
    s=initial()
    assert not combat(s,"cover","startle",.95)
    assert not return_point(0,0,0,0,1,flat,free)
    mourn(s,.5)
    assert yaw(s)==0
    if frames and len(sys.argv)>1:
        Path(sys.argv[1]).write_text(json.dumps(frames,allow_nan=False),"utf8")
    print("PASS",fps,"fps cover, skywatch, concern, panic, rejoin, precedence, fallback")
