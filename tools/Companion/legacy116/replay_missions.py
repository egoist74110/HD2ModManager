"""Replay recorded positions and observed changes through scout.tick, without a game session.
Input is the EousScout log. This checks selection, not live replication.
"""
from pathlib import Path
import collections
import re
import sys
from lupa.luajit21 import LuaRuntime

root = Path(__file__).parent
source = "\n".join((root/(name+".lua")).read_text("utf8") for name in
                   ("objective_hints","objectives","appearance","sites","scout"))
roles = {k:v for _,k,v in re.findall(r'\{"(\w+)","(\w+)","(\w+)"\}',source.split('local entities={')[1].split("}\nfor _,entry")[0])}
# Independent positive observations from the traces. Never treat an unknown
# pattern as alive merely because it is absent from the rubble table.
live_mesh = {
    "bdf743b3686eede4": "111000011111",
    "a8ae6952b375ef6c": "00011111000000111111111",
    "2e454bd4d24eb04a": "0001110000011111",
    "a83587cbff25c79e": "0001110000011111",
    "3b3327050e8c2c23": "0001110000000011111",
    "d6a27adb179ad4ff": "0001110000000011111",
    "095686275a113614": "0001110000011111",
    "f5f3207ca1b3a5d6": "0001110000011111",
    "a2a86454f67fbc47": "11100000000000001111",
    "a57ae2a703c02899": "111100000000000011111",
    "2670e0047b2eb409": "11100000000000000011111",
    "5fbf41e3daedc606": "000111000000000000000011",
}
log = Path(sys.argv[1]).read_text("utf8")
def replay(name,version,start,stop,total):
    lua=LuaRuntime()
    lua.execute("""
    io=nil
    os.getenv=nil
    Unit={alive=function() return true end,name_hash=function(u)return u.id end,
          world_position=function(u)return u.pos end,num_meshes=function(u)return #u.bits end,
          mesh=function(u,i)return u.bits:sub(i,i) end}
    World={units_by_resource=function(_,id)return models[id] or {} end}
    IdString64={from_hex=function(i)return i end,to_hex=function(i)return i end}
    Mesh={visibility=function(b)return b=="1" end}
    Vector3={to_elements=unpack}
    """)
    api=lua.execute(source+"""
    local s={clock=0,records={},destroyedSites={},siteMemory={},scoutSeen={}}
    -- Substitute the recorded network fields for the GameSession transport.
    objectives.collect=function() return objectives.withHistory(s,rows) end
    return {
        segment=function() s.scoutSeen={} end,
        step=function(t,x,y,z)
            s.scoutDue=0
            s.clock=t
            scout.tick(s,1,x,y,z)
            local key=s.candidate and s.candidate.key
            return {key=key,model=key and s.scoutSeen[key]}
        end}
    """)
    parts=re.split(r"\nv[0-9.]+ t=0.0 mission epoch=", "\n"+log[log.index("v"+version+" t=0.0 mission epoch="):])[start:stop]
    cnt=collections.Counter()
    dead=set()
    clock=0
    for part in parts:
        # A new recording segment must establish visibility again. Within a
        # segment the log only emits changes between found and missing.
        api.segment()
        models={}
        previous={}
        rows=lua.table()
        lua.globals().rows=rows
        for line in re.split(r'\nv\d+\.\d+\.\d+ ',part):
            for k,p,st,rest in re.findall(r'  (?:objective|entity|snapshot) (\w+#\d+) pos=([\d.,-]+) state=(\S+)(.*)',line):
                kind=k.split('#')[0]
                x,y,z=map(float,p.split(','))
                e=roles.get(kind)
                closed=st in ('2','3') or 'destroyed=true' in rest
                hidden=True if re.search(r'\bhidden=(true|1)\b',rest) else False if re.search(r'\bhidden=(false|0)\b',rest) else None
                search=hidden and st=='0' and kind in ('gen_prospecting_drill','gen_seismic_probe')
                blocked=closed or (not search and ('blocked=true' in rest or hidden)) or 'disabled=true' in rest or e=='observe'
                ix=re.search(r'objective_index=(\d+)',rest)
                rows[k]=lua.table_from(dict(key=k,kind=kind,x=x,y=y,z=z,entity=e,closed=closed,state=int(st) if st.isdigit() else None,
                    blocked=blocked,hidden=hidden,disabled=False if 'disabled=false' in rest else None,
                    fields=lua.table_from(dict(objective_index=int(ix[1]) if ix else None))))
                if closed: dead.add(k)
            ev=re.search(r'bughole_destroyed pos=([\d.,-]+) owned=\w+ match=(\S+)',line)
            if ev:
                x,y,z=map(float,ev[1].split(','))
                hole="shrieker" if any(r.entity=="shrieker_nest" and (r.x,r.y,r.z)==(x,y,z) for r in rows.values()) else "hole"
                # No notifications are delivered to the selector.
                if ev[2]!="none": dead.add(ev[2])
            m=re.search(r't=([\d.]+) player=([\d.,-]+).*candidate=(\S+).*objectives=(\d+) ended=(\d+)',line)
            if not m:continue
            for action,key,bits in re.findall(r'  (found|returned|missing|appearance) \w+ (\w+@[\d.,-]+) d=\S+(?: mesh=(\S+))?',line):
                if action=='missing':
                    models.pop(key,None)
                    continue
                rid,xyz=key.split('@')
                models[key]=lua.table_from(dict(id=rid,pos=lua.table_from(list(map(float,xyz.split(',')))),bits=bits))
            byid=collections.defaultdict(list)
            for u in models.values():byid[u.id].append(u)
            lua.globals().models=lua.table_from({k:lua.table_from(v) for k,v in byid.items()})
            clock+=2
            result=api.step(clock,*map(float,m[2].split(',')))
            target=result.key
            model=target is not None and '@' in target
            old=m[3].rsplit('@',1)[0]
            cnt['samples']+=1
            if name=="Research" and "local=22:06:55" in line:
                assert target=="gen_evacuate_civilians#417",target
                cnt["verified"]+=1
            if model:
                unit=models.get(target)
                seen=result.model
                assert target not in dead and unit and seen,(name,clock,target)
                assert seen.last==clock and seen.miss==0 and seen.id==unit.id,(clock,target)
                assert seen.bits==unit.bits==live_mesh.get(unit.id),(clock,target,unit.bits)
                assert previous.get(target)==unit.bits,(clock,target,"no stable replay evidence")
                assert seen.stable>=2 and not seen.uncertain and not seen.rubble,(clock,target)
                cnt['model']+=1
                cnt['model:'+seen.kind]+=1
            elif target:
                assert any(r.key==target and r.state in (0,1) and not r.blocked and not r.closed for r in rows.values()),target
                cnt['network']+=1
            if name=="Research" and old.startswith("60302481eef86dd1@"):
                cnt["old_research"]+=1
            if old in dead:cnt['old_dead']+=1
            if target in dead:cnt['new_dead']+=1
            if m[4]==m[5] and int(m[4])>0:
                cnt['ended']+=1
                if model:cnt['model_after']+=1
                elif target:cnt['after:'+target]+=1
                if old!='none':cnt['original_after']+=1
            if target:cnt['guiding']+=1
            previous={key:u.bits for key,u in models.items()}
    print(name,dict(cnt))
    assert cnt['samples']>=total and cnt['network'] and not cnt['new_dead']
    assert cnt['guiding']==cnt['network']+cnt['model']
    after=sum(n for k,n in cnt.items() if k.startswith("after:"))
    assert after==0
    if name=="Research":assert cnt["verified"]==1 and cnt["old_research"]==261
    assert cnt['ended']>0
    return cnt

if __name__=="__main__":
    replay("Illuminate","1.12.2",1,4,1000)
    replay("Automaton","1.12.7",1,5,571)
    replay("Terminid","1.12.8",1,5,350)
    latest=replay("Cyborg","1.13.0",2,3,488)
    assert latest["ended"]==latest["original_after"]==123
    replay("Research","1.13.1",1,2,649)
