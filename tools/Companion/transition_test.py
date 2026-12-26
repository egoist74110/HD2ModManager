"""Exercise the actual Lua pose transitions and export 60 Hz test frames."""
import json,sys
from pathlib import Path
from motion_sample import lua,initial,step,sample,configure,combat,source

preview,gestures=lua.execute(source+"\nreturn previewGesture,previews")
frames=[]
for fps in (30,60,120):
    for mode in ("sleep","hop","loop"):
        configure("sleepwait=10\nplaywait=2\nrandomidle=false\norbit=false")
        s=initial()
        def run(y=0):
            step(s,fps,y)
            row=sample(s)
            if fps==60 and recording: frames.append(dict(row,action=mode))
            return row
        recording=False
        duration={"sleep":11,"hop":2.4,"loop":1}[mode]
        for i in range(round(duration*fps)):
            recording=i>=round(duration*fps)-fps//2
            before=run()
        if mode=="loop":
            preview(s,gestures[6],0,0,0)
            for i in range(3*fps): run()
            assert s.preview and s.gesture.name=="bounce"
            run(.09)
            assert not s.preview and not s.gesture
        else:
            if mode=="sleep": assert before["angles"]["leftHip"]<-1
            else: assert before["z"]>.06
            combat(s,"cover","startle",.95)
            after=run()
            assert after["face"]=="startle"
            assert abs(after["angles"]["leftHip"]-before["angles"]["leftHip"])<.15
            assert abs(after["z"]-before["z"])<.012
        for i in range(fps): run()
        assert not s.hopAt and s.seated==0
    print("PASS transitions",fps)
if len(sys.argv)>1:
    Path(sys.argv[1]).write_text(json.dumps(frames,allow_nan=False),"utf8")
