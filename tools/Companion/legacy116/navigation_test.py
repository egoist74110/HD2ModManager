"""Check instance identity, precedence and local refinement against the actual Lua tables."""
from pathlib import Path
from lupa.luajit21 import LuaRuntime

lua=LuaRuntime()
root=Path(__file__).parent
lua.execute("\n".join((root/name).read_text("utf8") for name in ("objective_hints.lua","objectives.lua"))+"""
local function pin(k,id,x,i,entity)
    return {kind=k,key=k.."#"..id,x=x,y=1,z=2,state=0,disabled=false,entity=entity,fields={objective_index=i}}
end
local function pick(rows,models,x,old)
    return objectives.select(rows,models or {},x or 0,1,2,20,nil,old)
end
for _,k in ipairs({'bug_purge_hatchery','gen_raise_flag','gen_seismic_probe','cy_destroy_fuel','objective_293dab89'}) do
    local s={}
    local a=pin(k,1,15,1)
    local b=pin(k,2,16,2)
    local c=pin(k,3,100,1)
    assert(pick({b,a},nil,0,b)==a)
    a.closed=true
    local stale=pin(k,4,15.2,1)
    local rows=objectives.withHistory(s,{stale,b,c,a})
    assert(rows[1].closed and pick(rows)==b and pick(rows,nil,99)==c)
    assert(not pick(objectives.withHistory(s,{stale})))
    assert(pick(objectives.withHistory({},{stale}))==stale)
end
local parent=pin('gen_radar_station',1,10,7)
local terminal=pin('objective_radar_station_terminal',2,20,7,'radar_station')
terminal.terminal=true;terminal.active=true
local fallback=pin('bug_foggenerator',3,30,8)
local rows={parent,terminal,fallback}
local target,_,site,reason=pick(rows)
assert(target==terminal and site==parent and reason=='terminal')
terminal.active=false;assert(pick(rows)==parent)
terminal.active=true;terminal.fields.objective_index=8;assert(pick(rows)==parent)
parent.closed=true;assert(pick(rows)==fallback)
local station=pin('gen_destroy_research_station',1,10,3)
local m={kind='research_station',x=14,y=1,z=2,last=20,miss=0,bits='101'}
local point=pick({station},{m})
assert(point.x==14 and point.key==station.key and station.x==10)
assert(pick({station},{m})==point)
assert(pick({station},{m,m})==station)
m.last=19;assert(pick({station},{m})==station)
m.last=20;station.closed=true;assert(not pick({station},{m}))
for _,v in ipairs({{'spawner_factory_conscript_standard','factory'},{'il_spawner_ship','ship'},{'bug_spawner_shrieker','shrieker_nest'}}) do
    local dead=pin(v[1],1,10,nil,v[2]);dead.closed=true
    local duplicate=pin(v[1],2,10.8,nil,v[2])
    local nextOne=pin(v[1],3,13,nil,v[2])
    local s={}
    assert(pick(objectives.withHistory(s,{duplicate,nextOne,dead}))==nextOne)
    assert(not pick(objectives.withHistory(s,{duplicate})))
end
""")
print("PASS task identity, duplicate replicas, child terminals and model timing")
