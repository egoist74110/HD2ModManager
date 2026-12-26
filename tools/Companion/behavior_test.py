"""Run the v0.7 behavior cases directly against the shipped motion functions."""
import json, math, sys
from pathlib import Path
from lupa.luajit21 import LuaRuntime

lua=LuaRuntime()
source=Path(__file__).with_name("motion.lua").read_text("utf8")
advance,pose,expression,react,effects=lua.execute(source+'\nsettings.randomidle=false;return advance,pose,expression,react,effects')
def initial():
    s=lua.table_from(dict.fromkeys("x y z yaw speed phase clock idle brake jump".split(),0))
    s.y=.86
    return s

flat=lua.eval('function(x,y,z,tx,ty) assert(math.abs(tx*tx+ty*ty-1)<1e-6);return 0 end')
wall=lua.eval('function() return nil end')
ledge=lua.eval('function() return .3 end')

def frame(s,fps,y=0,probe=flat):
    s.clock+=1/fps
    advance(s,1/fps,0,y,0,None,probe)
    assert len(s.route)<=128
    angles={}
    axes={}
    def rotation(name,axis,angle):
        angles[name]=angle
        if name=="head" and not isinstance(axis,str):
            axes[name]=[axis[j] for j in (1,2,3)]
        elif isinstance(axis,(int,float)):
            axes[name]=axis
    dz=pose(s,rotation)
    fx={}
    effects(s,expression(s),lambda name,value:fx.update({name:max(.0001,value)}))
    return dict(x=s.x,y=s.y,z=s.z+dz,yaw=s.yaw,angles=angles,axes=axes,face=expression(s),fx=fx,
                player_y=y,clock=s.clock,orbit=bool(s.orbit),wave=s.wave)

for fps in (30,60,120):
    s=initial()
    frames=[]
    for i in range(61*fps):
        row=frame(s,fps)
        if i<19*fps: frames.append(row)
        if i==3*fps: assert s.look>.22 and row['angles']['head']*row['axes'].get('head',[1])[0]<-.2
    lap=[r for r in frames if r['orbit']]
    assert abs(len(lap)-4*fps)<=1
    assert all(abs(math.hypot(r['x'],r['y'])-.86)<1e-5 for r in lap)
    length=sum(math.dist((a['x'],a['y']),(b['x'],b['y'])) for a,b in zip(lap,lap[1:]))
    assert abs(length-2*math.pi*.86)<.01
    assert all(abs(r['x'])<1e-6 and abs(r['y']-.86)<1e-6 for r in frames[18*fps:])
    hops=[a for a,b in zip(frames,frames[1:]) if a['z']<.04<=b['z']]
    assert len(hops)==2 and s.idle>=60 and expression(s)=='blink'
    frame(s,fps,-1)
    assert s.wake>0
    for mode in ('no_ground','wall','ledge','player','damage','warp'):
        s=initial()
        for i in range(15*fps):
            frame(s,fps,probe=None if mode=='no_ground' else flat)
        if mode=='no_ground':
            assert not s.orbit and s.y==.86
            continue
        assert s.orbit
        old=(s.x,s.y)
        if mode=='damage': react(s,'worried',1.15)
        y={'player':-.4,'warp':-20}.get(mode,0)
        probe={'wall':wall,'ledge':ledge}.get(mode,flat)
        frame(s,fps,y,probe)
        assert not s.orbit and s.lapSpeed==0
        if mode=='warp':
            assert not len(s.route) and not s.wave and s.y==-20
        else:
            assert math.dist(old,(s.x,s.y))<.03
            for i in range(3*fps): frame(s,fps,y)
            assert not s.orbit
    s=initial()
    run=[frame(s,fps,-7*i/fps) for i in range(3*fps)]
    wave=[r for r in run if r['wave']>.65]
    assert len(wave)>fps and any(r['face']=='worried' for r in wave)
    arms=[r['angles']['leftArm'] for r in wave]
    assert all(.44<r['axes']['leftArm']<=.68 and r['axes']['rightArm']==0 for r in wave)
    assert max(arms)-min(arms)>.7 and run[-1]['wave']<.01
    if fps==60 and len(sys.argv)>1:
        # Keep real-time motion and trim only the waits between behaviors.
        selected=frames[72:192]+frames[444:588]+frames[816:1140]+run
        Path(sys.argv[1]).write_text(json.dumps(selected),'utf8')
    print('PASS',fps,'fps look, two hops, lap, cancellation, sleep, wake, wave')

# The slider is the target path length. The current gait carries forward
# slightly while braking, just as it did with the original .92 m target.
for fps in (30,60,120):
    for distance in (.8,.92,1.1,1.3):
        move=lua.execute(source+'\nsettings.distance=...;return advance',distance)
        s=initial()
        s.y=distance
        for i in range(6*fps):
            s.clock=(i+1)/fps
            move(s,1/fps,0,-7*min(3,s.clock),0,None,None)
        assert max(.719,distance-.13)<=s.y+21<=distance and s.speed<.01
    print('PASS',fps,'fps custom distance after sprint')

for fps in (30,60,120):
    for jump,orbit,sleep,expected in (
        (3,3,12,("play","orbit")), (30,26,42,("orbit","play")),
        (8,6,10,()), (30,45,10,())):
        cfg=f"lookwait=2.5\nplaywait={jump}\norbitwait={orbit}\nsleepwait={sleep}"
        move,face,fx=lua.execute(source+"\nsettings=settingsFrom(...);return advance,expression,effects",cfg)
        s=initial()
        seen=[]
        for i in range((sleep+1)*fps):
            s.clock=(i+1)/fps
            move(s,1/fps,0,0,0,None,flat)
            if s.clock<2.5: assert s.look==0
            if i==3*fps: assert s.look>.15
            assert not (s.anchor.playStart and s.orbit)
            for key,active,wait in (("play",s.anchor.playStart,jump),("orbit",s.orbit,orbit)):
                if active and key not in seen:
                    assert s.clock>=wait-.001
                    seen.append(key)
        assert tuple(seen)==expected and face(s)=="blink"
        emitted={}
        fx(s,face(s),lambda k,v:emitted.update({k:v}))
        assert emitted["fx_sleep2"]>0
        move(s,1/fps,0,-1,0,None,flat)
        assert s.wake>0
    print('PASS',fps,'fps custom waits, overlap, sleep FX and wake')

