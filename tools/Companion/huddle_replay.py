"""Reconstruct the two recorded 1.16 host sessions, not a live game test."""
import re,os,collections
from huddle_test import root,instance,obj,unit,key
from pathlib import Path
def replay(script=None):
    log=(Path(os.environ['APPDATA'])/'Arrowhead/Helldivers2/EousScout.log').read_text('utf8')
    for idx,start in enumerate(("20:37:52","20:49:18")):
        data=next(p for p in log.split("v1.16.0 t=0.0 mission epoch=") if "local="+start in p[:90])
        v,a=instance(script)
        hist=collections.Counter()
        changes=[]
        keys={}
        last=0
        coords={}
        for block in re.split(r"\nv\d+\.\d+\.\d+ ",data):
            for k,g,pos,state,hidden,alias in re.findall(r"  (?:objective|entity) (\w+)#(\d+) pos=([-\d.,]+) state=(\w+) hidden=(\w+).*?alias=(\w+)",block):
                x,y,z=map(float,pos.split(','))
                obj(v,a,int(g),alias,x,int(state) if state.isdigit() else None,hidden=="true",y,z)
                if k.startswith('il_spawner_'):a.rows[int(g)].objective_state=None
            for action,rid,pos,bits in re.findall(r'  (found|returned|missing|appearance) \w+ (\w+)@([-\d.,]+) d=\S+(?: mesh=(\S+))?',block):
                x,y,z=map(float,pos.split(','))
                i=keys.setdefault((rid,pos),len(keys)+1)
                if action=="missing":a.units[i]=None
                elif a.units[i]:a.units[i].bits=bits
                else:unit(v,a,i,rid,x,bits,y,z)
            m=re.search(r't=([\d.]+) player=([-\d.,]+)',block)
            if not m:continue
            clock=float(m[1])
            s=a.step(clock-last,*map(float,m[2].split(',')))
            last=clock
            target=key(s) or "-"
            hist[target]+=1
            if s.candidate:coords[target]=(s.candidate.x,s.candidate.y)
            if not changes or changes[-1][1]!=target:changes.append((clock,target))
            assert not target.startswith('il_spawner_portal'),(clock,target)
            if idx==0 and clock>203:assert target!="gen_seismic_probe#468"
        print(start,sum(hist.values()),changes[:24])
        assert sum(hist.values())==[165,126][idx] and len(hist)>1
        if idx==1:
            for o in s.hud.UO.st.values():
                if o.label in ('research_station','carry_data','drop_off'):print(o.label,o.x,o.done)
            assert coords["gen_collect_data#627"]==(6.8,-50.1),coords
            assert coords["gen_destroy_research_station#535"]==(-261.6,140.1),coords
            assert not any("research_station@3.6," in x for x in hist)
    # 1.18 logs don't include raw hidden/state or terminal fields. Replay
    # only the power subsystem, using both plausible visibility readings.
    frames=[l for l in log.splitlines() if l.startswith("v1.18.0 ") and "candidate=gen_restore_power#560@" in l
            and "power=network@88.9,-239.4,10.1" in l and "21:56:27"<=l[-8:]<="21:57:41"]
    if frames:
        for hidden in (False,None):
            v,a=instance(script)
            obj(v,a,560,"bdl0j8z",88.9,0,hidden,-239.4,10.1)
            for line in frames:
                for i,(rid,pos) in enumerate(re.findall(r"power_station#u(\w+)@([-\d.,]+)",line),1):
                    x,y,z=map(float,pos.split(","))
                    if not a.units[i]:unit(v,a,i,rid,x,"111111111",y,z)
                player=next(t[7:] for t in line.split() if t.startswith("player="))
                s=a.step(16 if line==frames[0] else 2,*map(float,player.split(",")))
                assert key(s)=="gen_restore_power#560" and (s.candidate.x,s.candidate.y)==(189.8,-176.3)
        print("PASS 1.18 power-only replay",len(frames),"samples, hidden=false/unknown")
if __name__=='__main__':replay()
