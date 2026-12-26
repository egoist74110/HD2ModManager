"""v1.7 movement, transition and probe regression."""
import json,math,sys
from pathlib import Path
from motion_sample import lua,initial,advance,sample,configure,combat,step,names
floor=lua.eval("function(x,y) return .16*math.min(6,math.max(0,math.floor(x/.42))) end")
clear=lua.eval("function() return true end")
flat=lua.eval("function() return 0 end")
for fps in (30,60,120):
    configure("play=false\norbit=false\nrandomidle=false")
    s=initial()
    s.x,s.y=-.86,0
    def follow(x,z,ground=floor):
        s.clock+=1/fps
        advance(s,1/fps,x,0,z,ground,ground,None,clear)
    for i in range(5*fps):
        x=min(4,2*i/fps)
        prev=s.z
        follow(x,floor(x,0))
        # A 16 cm riser must be cleared in the frame the foot crosses it.
        assert abs(s.z-floor(s.x,0))<1e-6 and prev-1e-6<=s.z<=prev+.160001,(fps,i,prev,s.z,s.x,x)
    assert abs(s.z-.96)<.005 and s.x>3
    start=s.x
    for i in range(3*fps): follow(4+.003*(-1)**i,.96)
    assert abs(s.x-start)<.005
    for i in range(5*fps):
        x=max(0,4-2*i/fps)
        follow(x,floor(x,0))
        assert abs(s.z-floor(s.x,0))<1e-6
    assert s.x<1 and s.z<.4
    frames=[]
    for action in ("stretch","spin","bounce"):
        configure("play=false\norbit=false\nidlemin=1\nidlemax=1\n"+"\n".join(k+"=false" for k in names if k!=action))
        s=initial()
        for _ in range(4*fps):
            step(s,fps)
            if s.gesture and s.gesture.u>=.47: break
        assert s.gesture
        before=sample(s)
        if fps==60: frames.append(dict(before,action=action))
        if action=="stretch": combat(s,"cover","startle",.95)
        for i in range(fps):
            step(s,fps,0 if action=="stretch" else -.9)
            row=sample(s)
            if i==0:
                assert s.outgoing and not s.gesture
                if action=="stretch": assert abs(row["angles"]["leftArm"]-before["angles"]["leftArm"])<.4
                if action=="spin": assert abs(row["yaw"]-before["yaw"])<.9
                if action=="bounce": assert abs(row["z"]-before["z"])<.025
            if fps==60: frames.append(dict(row,action=action))
        assert not s.outgoing
    if frames and len(sys.argv)>1:
        Path(sys.argv[1]).write_text(json.dumps(frames,allow_nan=False),"utf8")
    print("PASS",fps,"fps stairs up/down, 3 mm jitter, stretch/turn/jump interruptions")


