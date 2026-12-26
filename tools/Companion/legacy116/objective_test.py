"""Check schema coverage and bounded discovery without starting the game."""
from pathlib import Path
from lupa.luajit21 import LuaRuntime
import re
import sys

root = Path(__file__).parent
source = "\n".join((root/name).read_text("utf8") for name in ("objective_hints.lua","objectives.lua"))
lua = LuaRuntime()
api = lua.execute(source+"\nreturn objectives")
lua.execute("""
Network={peer_id=function() return "me" end}
GameSession={
 objects_owned_by=function() return ids end,
 game_object_owner=function(_,id) return id==1001 and "other" or "me" end,
 game_object_exists=function() return true end,
 game_object_is_type=function(_,id,alias)
    assert(id~=1001)
    count=count+1
    return expected[id]==alias
 end,
 game_object_field=function(_,id,k)
    if k=="position" then return {id,1,0} end
    if k=="objective_state" then return 0 end
    if k=="hidden" then return false end
    if k=="active" then return true end
    error(k)
 end
}
Vector3={to_elements=unpack}
""")
g = lua.globals()
schemas = {}
aliases = re.findall(r'\{"([a-z0-9_]+)","[a-z_0-9]+"\}',source.split('local aliases={')[1].split('local E=')[0])
aliases += re.findall(r'[0-9a-f]{8}=([a-z0-9_]+)',source.split('local aliases={')[0])+['ad4m4d1']
assert len(set(aliases))==len(aliases)==299
entities=re.findall(r'\{"(\w+)","(\w+)","(\w+)"\}',source.split("local entities={")[1].split("}\nfor _,entry")[0])
assert len(entities)==69 and not set(aliases).intersection(a for a,_,_ in entities)
markers=re.findall(r'(\w+)="\w+"',source.split("local markers={")[1].split("}")[0])
assert len(markers)==6 and len(set(aliases+markers+[a for a,_,_ in entities]))==374
if len(sys.argv)>1:
    for line in Path(sys.argv[1]).read_text("utf8").splitlines():
        if "8bbeb160" not in line or "0b7b56cc" not in line: continue
        alias=line.split()[1]
        schemas[alias]=[k.split("=")[0] for k in line.split(": ")[1].split()]
    assert len(schemas)==214 and set(schemas)<=set(aliases)
else:
    schemas={a:["8bbeb160","0b7b56cc","2cbc16a4","9276521f"] for a in aliases}
g.expected=lua.table_from(list(schemas))
g.ids=lua.table_from(list(range(1,len(schemas)+1))+[1001])
def info(alias):
    fields=[lua.table_from({"id":i}) for i in schemas.get(alias,[])]
    return lua.table_from({"fields":lua.table_from(fields)})
g.Network.object_info=info
s=lua.table_from({"session":1,"clock":0})
for frame in range(400):
    g.count=0
    s.clock=frame/30
    api.pump(s)
    assert g.count<=480
    if s.networkSites.ready and s.networkSites.queue is None: break
rows=api.collect(s,lua.table())
assert len(list(rows.keys()))==len(schemas)
assert not any(o.blocked for o in rows.values())
if len(sys.argv)==1:
    eligible={o.kind for o in rows.values() if api.select(lua.table_from([o]),lua.table(),0,0,0,0)[0] is not None}
    catalog=(root.parents[1]/"docs/agent/external/huddle-093-object-types.md").read_text("utf8")
    named=set(re.findall(r"\|[a-f0-9]{8} \w+\|(\w+)\|",catalog))
    excluded={"objective","bug_kill","cy_kill","gen_horde_collect","landing_zone",
              "landing_zone_no_lights","hellpod_extraction_beacon","deploy_flag_area_marker",
              "deploy_flag_area_marker_bot_base","deploy_flag_area_marker_bug_hive",
              "cy_convoy_end_marker","cy_factory_world_gate_icon","cy_factory_world_access_point_icon"}
    verified={"objective_"+h for h in ("09f5f3af","293dab89","68f16ca3","850d9b7a","9d60863b")}
    assert len(eligible)==64 and eligible==(named-excluded)|verified,eligible
    for hidden in (None,True,1):
        for o in rows.values():
            o.hidden=hidden
        assert sum(api.select(lua.table_from([o]),lua.table(),0,0,0,0)[0] is not None
                   for o in rows.values())==29
    for o in rows.values():
        o.hidden=False
        for state in (2,3,None):
            o.state=state
            assert api.select(lua.table_from([o]),lua.table(),0,0,0,0)[0] is None
        o.state=0
    print("PASS 59 named spatial tasks, 5 verified anonymous tasks, 35 require explicit visibility")
print("PASS",len(schemas),"types matched in",frame+1,"frames, remote owner skipped")
for o in rows.values():
    o.closed=True
assert api.select(rows,lua.table(),0,0,0,0)[0] is None
# Every discovered task schema must survive unloading and a stale active snapshot.
ledger=lua.table()
api.withHistory(ledger,rows)
for o in rows.values():
    o.closed=False
for observed in (lua.table(),rows):
    retained=api.withHistory(ledger,observed)
    assert len(list(retained.keys()))==len(schemas)
    assert api.select(retained,lua.table(),0,0,0,0)[0] is None
assert api.select(api.withHistory(lua.table(),rows),lua.table(),0,0,0,0)[0] is not None
print("PASS completion retention and map reset for",len(schemas),"schemas")

# Replay the player/marker geometry. Buildings and panel values are synthetic.
if len(sys.argv)>1:
    all_types={line.split()[1]:line for line in Path(sys.argv[1]).read_text("utf8").splitlines() if ": " in line}
    for alias,name,role in entities:
        line=all_types[alias]
        assert name==line.split()[2][:-1] or name.startswith("unknown_")
        if role!="observe":
            assert "=position" in line and "=disabled" in line
    for alias,line in all_types.items():
        if "=disabled" in line and "=position" in line:
            assert alias in {a for a,_,_ in entities},line
    print("PASS 69 local entity schemas, all position+disabled types accounted for")
g.api=api
lua.execute("""
local units={}
local s={session=1,clock=0}
local function spawn(alias,x,y,disabled,index)
    return {alias=alias,position={x,y,21},disabled=disabled,state=0,objective_index=index}
end
local area={alias="blnoslt",position={-98.1,265.2,21},objective_state=0,hidden=false,
    objective_index=9,stage=1,current_count=2,total_count=3}
local p=spawn("bf16hy9",-80,270,false)
local t=spawn("bf16hy9",-119,269,false)
local remote=spawn("aln7rij",145.2,176.7,false)
local objs={[569]=area,[12]=p,[13]=t,[14]=remote,
    [15]=spawn("h4wcqk3",-97,263,false),[16]={alias="qe6vkbb",active=true},
    [17]=spawn("djuctsw",200,190,false),[18]=spawn("cb7furn",270,200,false),
    [19]=spawn("3xhihfu",310,220,false)}
local fields={position="8bbeb160",state="82830aed",disabled="ed74b77c",hidden="2cbc16a4",
    objective_state="0b7b56cc",objective_index="9276521f",stage="0f922148",
    current_count="ef933666",total_count="abc",active="b19ad128"}
Network.object_info=function(alias)
    for _,o in pairs(objs) do
        if alias==o.alias then
            local info={fields={}}
            for key,id in pairs(fields) do
                if o[key]~=nil or key=="objective_index" then
                    local f={id=id}
                    if key=="total_count" then f.name=key end
                    table.insert(info.fields,f)
                end
            end
            return info
        end
    end
end
GameSession.objects_owned_by=function()
    local ids={}
    for id in pairs(objs) do table.insert(ids,id) end
    return ids
end
GameSession.game_object_is_type=function(_,id,a) return objs[id] and objs[id].alias==a end
GameSession.game_object_field=function(_,id,k) return objs[id][k] end
for i=1,80 do s.clock=i/30;api.pump(s) end
local function choose(x,y,prev)
    local rows=api.collect(s,{},true)
    return api.select(rows,units,x,y,21,s.clock,prev)
end
do
    local saved=objs
    local probe={alias="buc_vm8",position={15.2,216.3,4},objective_state=0,hidden=true,objective_index=1,stage=0}
    local drill={alias="dfn7291",position={231.9,-166.2,8},objective_state=1,hidden=true,objective_index=0,stage=0}
    objs={[491]=probe,[447]=drill}
    local mission={session=2,clock=0}
    for i=1,80 do mission.clock=i/30;api.pump(mission) end
    local function survey()
        return api.select(api.collect(mission,{},true),{},230,-166,8,3)
    end
    local pick,_,_,why=survey()
    assert(pick and pick.kind=="gen_seismic_probe" and why=="search-area")
    probe.hidden=false
    probe.position={-81.5,170.4,4}
    assert(survey().x==-81.5)
    probe.objective_state=2
    assert(not survey())
    drill.objective_state=0
    assert(survey().kind=="gen_prospecting_drill")
    objs=saved
end
do
    local saved=objs
    fields.enabled="f298010f"
    local main={alias="clmpcaz",position={1,1,21},enabled=true,active=true}
    local optional={alias="ditulta",position={2,2,21},enabled=false,active=false}
    local dark={alias="ac8o8u3",position={3,3,21},enabled=true,active=false}
    local beacon={alias="dr83hg_",position={4,4,21}}
    objs={main,optional,dark,beacon,area,p}
    local sim={session=3,clock=0}
    for i=1,80 do sim.clock=i/30;api.pump(sim) end
    local function landing()
        local rows=api.collect(sim,{},true)
        for i=1,4 do assert(rows[i].blocked and rows[i].entity=="observe") end
        assert(rows[1].fields.enabled==main.enabled and rows[2].fields.enabled==optional.enabled)
        return api.select(rows,{},-97,263,21,3)
    end
    assert(landing().entity=="portal")
    area.objective_state=2;p.state=2
    main.active=false;optional.enabled=true;optional.active=true
    assert(not landing())
    area.objective_state=0;p.state=0
    objs=saved
end
local o,d,a,why=choose(-97.4,262.8)
assert(o.kind=="il_spawner_portal" and o.x==-80 and why=="nearby" and a)
assert(a.fields.current_count==2 and a.fields.total_count==3 and a.fields.stage==1)
assert(s.networkSites.rows[16].blocked and not s.networkSites.rows[16].x)
p.state=2
o,d,a,why=choose(-81,269,a)
assert(o.x==-119 and a and not a.closed)
p.state=0
p.objective_index=11
t.objective_index=9
o,d,a,why=choose(-97.4,262.8,a)
assert(o.x==-119 and why=="index")
t.disabled=true
assert(choose(-97.4,262.8,a).key==a.key)
p.disabled=true
area.objective_state=2
assert(choose(-97.4,262.8,a).entity=="ship")
assert(choose(200,190).entity=="ship" and s.networkSites.rows[17].kind=="cyborg_gunship_spawner")
assert(choose(270,200).entity=="shrieker_nest")
assert(choose(310,220).entity=="factory")
units[1]={x=145.2,y=176.7,z=21,last=s.clock,key="mesh",kind="ship"}
remote.state=2
assert(choose(145,176).entity=="shrieker_nest")
local backup=objs[14]
objs[14]=nil
assert(choose(145,176).entity=="shrieker_nest")
objs[14]=backup
remote.state=0
assert(choose(145,176).entity=="shrieker_nest","stale live state resurrected a destroyed ship")
-- Same locations are valid on the next map.
s={session=1,clock=0}
for i=1,80 do s.clock=s.clock+1/30;api.pump(s) end
units[1].last=s.clock
assert(choose(145,176).entity=="ship")
remote.disabled=true
assert(choose(145,176).entity=="shrieker_nest")
remote.disabled=false
units[1].rubble=true
assert(choose(145,176).entity=="ship")
units[1]=nil
t.disabled=nil
assert(choose(-119,269).entity=="ship")
-- Simulate a later build exposing an active terminal with an actual location.
s={session=1,clock=0}
objs[16].position={-88,265,21}
objs[16].objective_index=9
area.objective_state=1
for i=1,80 do s.clock=s.clock+1/30;api.pump(s) end
assert(choose(-97.4,262.8).key==a.key)
objs[16].active=false
assert(choose(-97.4,262.8).key==a.key)
objs[16].active=true
objs[16].objective_index=99
assert(choose(-97.4,262.8).key==a.key)
""")
print("PASS network task, survey order, portal, extraction, stale update, mesh ignored")

lua.execute("""
local field,metadata
local obj={position={12,2,1},objective_state=0,hidden=false,active=true,progress=1}
Network.object_info=function(alias)
    if alias~="c8zo8wn" then return end
    return {fields={{name="position"},{name="objective_state"},{name="hidden"},{name="active"},
        {name="progress"},metadata}}
end
GameSession.objects_owned_by=function() return {4} end
GameSession.game_object_is_type=function(_,id,a) return a=="c8zo8wn" end
GameSession.game_object_field=function(_,id,k) return obj[k] end
local function fresh(name,meta,value)
    field=name
    metadata=meta or {name=name}
    obj[field]=value
    local s={session=1,clock=0}
    for i=1,40 do api.pump(s) end
    return s
end
local function read(s,closed,allowed)
    local rows=api.collect(s,{},true)
    assert(rows[4] and rows[4].closed==closed,field)
    assert((api.select(rows,{},0,0,0,0)~=nil)==allowed,field)
end
for _,name in ipairs({"completed","complete","done","finished","is_completed","is_complete",
    "is_done","is_finished","objective_completed","objective_complete","cleared","is_cleared",
    "succeeded","success","destroyed","is_destroyed"}) do
    read(fresh(name,nil,true),true,false)
    local s=fresh(name,nil,false)
    read(s,false,true)
    obj[name]=nil
    read(s,false,false)
    obj[name]=2
    read(s,false,false)
    obj[name]=0
    obj.active=false
    read(s,false,false)
    obj.active=true
    obj.hidden=true
    read(s,false,false)
    obj.hidden=false
    read(s,false,true)
    obj[name]=1
    obj.position=nil
    read(s,true,false)
    obj.position={12,2,1}
    obj[name]=false
    read(s,true,false)
end
read(fresh("destroyed",{id="42f29da2"},1),true,false)
read(fresh("completed",{id="242dcfa5",name="completed"},1),false,true)
""")
print("PASS independent completion flags, unavailable fields, progress and stale reactivation")
