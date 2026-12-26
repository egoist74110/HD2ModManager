from pathlib import Path
import json, math, sys
from motion_sample import initial,step,configure,advance,face,yaw,react,lua,names,sample

base='play=false\norbit=false\nsleep=false\nidlemin=2\nidlemax=1\n'
frames=[]
for name in names:
    opt=configure(base+'\n'.join(k+'=false' for k in names if k!=name))
    s=initial()
    for i in range(360):
        g=step(s,60)
        if g:
            assert g.name==name
            frames.append(sample(s))
        elif frames and frames[-1]['action']==name: break
    assert frames and frames[-1]['action']==name and frames[-1]['u']>.97
if len(sys.argv)>1:
    Path(sys.argv[1]).write_text(json.dumps(frames,allow_nan=False),'utf8')
print('PASS',len(frames),'frames',names)

for fps in (30,60,120):
    cfg=configure(base+'idlerate=2')
    s=initial()
    actions=[]
    last_end=None
    for _ in range(180*fps):
        was=s.gesture
        g=step(s,fps)
        if was and not g: last_end=s.clock
        if g and not was:
            if last_end is not None:
                assert .499<=s.clock-last_end<=1.001+1/fps
            assert not actions or g.name!=actions[-1]
            actions.append(g.name)
        if g and g.name=='spin':
            assert abs(yaw(s)-s.yaw)<=2*math.pi+1e-9 and math.hypot(s.x,s.y-.86)<1e-9,(s.x,s.y,yaw(s),s.yaw)
    assert set(actions)==set(names)
    for mode in ('movement','damage','toggle','sleep','warp','disabled'):
        cfg=configure(base+'\n'+('randomidle=false' if mode=='disabled' else ''))
        s=initial()
        for _ in range(3*fps):
            if step(s,fps): break
        if mode=='disabled':
            assert not s.gesture
            continue
        assert s.gesture
        if mode=='damage': react(s,'worried',1)
        if mode=='toggle': cfg[s.gesture.name]=False
        if mode=='sleep': cfg.sleep=True; s.idle=cfg.sleepwait
        step(s,fps,{'movement':-.6,'warp':-15}.get(mode,0))
        assert not s.gesture,mode
    configure("idlemin=1\nidlemax=1\nsleepwait=25")
    s=initial()
    flat=lua.eval('function() return 0 end')
    for _ in range(28*fps):
        s.clock+=1/fps
        advance(s,1/fps,0,0,0,None,flat)
        if s.anchor.playStart or s.orbit or s.idle>=24: assert not s.gesture
    assert s.anchor.played and s.anchor.tried and face(s)=='blink'
    print('PASS',fps,'fps',len(actions),'random gestures, timing, interruptions and sleep')
