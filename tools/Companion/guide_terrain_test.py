"""Sample the guide controller on height fields. No game collision data assumed."""
from math import sin, cos, floor, radians, tan, hypot, ceil
from pathlib import Path
import re, sys
from motion_sample import lua, initial, advance


def run(name, terrain, path, duration, fps):
    def surface(x,y,z,*args):
        h=terrain(x,y)
        if args and args[-1]: return h if h is not None and abs(h-z)<=6 else False
        if h is None or h>z+.6 or h<z-1:
            return False
        if abs(h-z)>=.95:
            return False
        return h

    def clear(x,y,z,dx,dy,length):
        for i in range(1,ceil(length/.02)+1):
            d=min(i*.02,length)
            h=terrain(x+dx*d,y+dy*d)
            if h is not None and h>=z+.39:
                return False
        return True

    ground=lua.eval("function(f) return function(...) local h=f(...); if h==false then return nil,true,'no-hit' end; return h end end")(surface)
    s=initial()
    s.z=terrain(s.x,s.y)
    s.goal=lua.table_from(dict(x=0,y=10000))
    s.engagedUntil=duration+5
    ahead=blocked=total=0
    maximum=0
    for i in range(int(duration*fps)):
        t=i/fps
        s.clock+=1/fps
        y=path(t)
        advance(s,1/fps,0,y,terrain(0,y),ground,None,None,clear)
        if t<1: continue
        total+=1
        ahead+=s.y-y>1
        blocked+=s.guideState in ("wall","ledge")
        maximum=max(maximum,s.y)
        assert s.leading and abs(s.z-terrain(s.x,s.y))<.001
    print(f"{name:16} {fps:3} fps ahead={ahead/total:6.1%} wall/ledge={blocked/total:6.1%} maxY={maximum:.2f}")
    assert ahead/total>.8 and not blocked


for fps in (30,60,120):
    for name,terrain in [
        ("flat",lambda x,y:0),
        ("up25",lambda x,y:y*tan(radians(25))),
        ("down25",lambda x,y:-y*tan(radians(25))),
        ("rocks",lambda x,y:.11*sin(5*y)+.08*cos(7*x+3*y)+.15*sin(1.3*y)),
        ("steps20",lambda x,y:.2*floor(y/.65)),
        ("steps40",lambda x,y:.4*floor(y/2)),
        ("ridge",lambda x,y:.55 if 10<=y<11 and abs(x)<.7 else 0),
        ("cliff",lambda x,y:0 if y<3 else -5),
    ]:
        run(name,terrain,(lambda t:0) if name=="cliff" else (lambda t:6*t),10,fps)

# Optional field log. Project measured player heights onto a straight path,
# preserving timing and cumulative planar travel but not turns or obstacles.
if len(sys.argv)>1:
    from bisect import bisect_right
    rows=[]
    for line in Path(sys.argv[1]).read_text("utf8").splitlines():
        if line.startswith("v1.10.0 t=0.0 mission"): rows=[]
        m=re.match(r"v1\.10\.0 t=([\d.]+) player=([\d.,-]+) ",line)
        if m: rows.append((float(m[1]),*map(float,m[2].split(","))))
    assert len(rows)>1
    times=[r[0]-rows[0][0] for r in rows]
    distances=[0.]
    for a,b in zip(rows,rows[1:]):
        distances.append(distances[-1]+hypot(b[1]-a[1],b[2]-a[2]))
    def interp(xs,ys,x):
        i=bisect_right(xs,x)
        if i==0: return ys[0]
        if i>=len(xs): return ys[-1]
        return ys[i-1]+(ys[i]-ys[i-1])*(x-xs[i-1])/(xs[i]-xs[i-1])
    heights=[r[3] for r in rows]
    print("samples",len(rows),"horizontal travel",round(distances[-1],1),"height range",min(heights),max(heights))
    run("log-profile",lambda x,y:interp(distances,heights,y),lambda t:interp(times,distances,t),times[-1],60)
