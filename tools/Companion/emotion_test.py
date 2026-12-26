"""Exercise v1.6 moods and export six contiguous per-state samples for Blender."""
import json, sys
from pathlib import Path
from motion_sample import source, initial, step, sample, configure, combat, mourn, react, face, lua, advance

base="randomidle=false\nplay=false\norbit=false\nboredwait=5\nsleepwait=15\n"
for fps in (30,60,120):
    cfg=configure(base)
    frames=[]
    def wait(seconds):
        for _ in range(round(seconds*fps)): step(s,fps)
    def capture(label):
        for _ in range(fps):
            step(s,fps)
            assert s.mood==label,(s.clock,s.mood,label)
            if fps==60: frames.append(dict(sample(s),action=label,u=s.strength))
    s=initial()
    wait(2)
    capture("curious")
    wait(2)
    capture("bored")
    wait(4)
    capture("sleepy")
    wait(4.1)
    assert not s.mood and face(s)=="blink"
    s=initial()
    react(s,"smile",1.6)
    wait(1.6)
    capture("happy")
    assert face(s)=="smile" and .73<s.strength<.77
    wait(3.1)
    assert s.mood!="happy"
    s=initial()
    combat(s,"cover","startle",.95)
    wait(1)
    capture("afraid")
    assert face(s)=="worried"
    s=initial()
    combat(s,"concern","worried",1.15)
    wait(1.2)
    capture("worried")
    assert face(s)=="worried"
    if frames and len(sys.argv)>1:
        Path(sys.argv[1]).write_text(json.dumps(frames,allow_nan=False),"utf8")
    cfg.sleepwait=60
    for duration in (1,4,15):
        cfg.recovery=duration
        s=initial()
        react(s,"smile",1.6)
        combat(s,"cover","startle",.95)
        wait(.3)
        assert not combat(s,"concern","worried",1.15)
        wait(duration+.4)
        assert s.mood=="afraid"
        wait(.5)
        assert s.mood=="worried"
        wait(1.5)
        assert s.mood not in ("afraid","happy","worried")
        mourn(s,1/fps)
        assert not s.mood and not s.feelings
    s=initial()
    cfg=configure(base+"sleep=false")
    wait(16)
    assert s.mood=="bored"
    step(s,fps,-2)
    assert not s.mood
    for i in range(3*fps): step(s,fps,-2-i*8/fps)
    assert s.mood=="worried"
    cfg.emotions=False
    step(s,fps)
    assert not s.mood and not s.feelings
    cfg=configure("playwait=2\norbitwait=6\nrandomidle=false")
    s=initial()
    wait(2.2)
    assert s.mood=="happy" and s.anchor.playStart
    flat=lua.eval("function() return 0 end")
    for _ in range(5*fps):
        s.clock+=1/fps
        advance(s,1/fps,0,0,0,None,flat)
    assert s.orbit and s.mood=="happy"
    print("PASS",fps,"fps six moods, reaction priority, recovery bounds, chase, lap, sleep, reset")


# Use the same selector and private seed stream as the shipped Lua.
pick,options=lua.execute(source+"\nreturn pickGesture,settings")
for name,preferred in (("curious","tilt"),("happy","bounce"),("sleepy","rub"),("bored","stretch")):
    s=initial()
    s.mood=name
    hits=sum(pick(s)[1]==preferred for _ in range(2000))
    assert 350<hits<680,(name,hits)
    options[preferred]=False
    assert all(pick(s)[1]!=preferred for _ in range(300))
    options[preferred]=True
    s.lastGesture=preferred
    assert all(pick(s)[1]!=preferred for _ in range(300))
print("PASS weighted selection, disabled actions and repeat suppression")
