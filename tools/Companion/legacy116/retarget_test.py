"""Strict snapshot eligibility tests. No events or pre-join history."""
from pathlib import Path
from lupa.luajit21 import LuaRuntime

root = Path(__file__).parent
source = "\n".join((root/name).read_text("utf8") for name in ("objective_hints.lua","objectives.lua"))
LuaRuntime().execute(source + """
for kind,role in pairs({bug_spawner_shrieker="shrieker_nest",il_spawner_ship="ship",
    il_spawner_portal="portal",spawner_factory_conscript_standard="factory",spawner_factory_conscript_phalanx="factory"}) do
    local function row(x,state)
        return {x=x,y=1,z=0,kind=kind,key=kind..x,state=state,entity=role,disabled=false,closed=state==2}
    end
    local function pick(s,rows,current)
        return (objectives.select(objectives.withHistory(s,rows),{},0,1,0,1,nil,current))
    end
    local s={}
    local a,b=row(10,2),row(13,0)
    assert(pick(s,{a,b})==b)
    a=row(10,0)
    assert(pick(s,{a,b},a)==b)
    assert(not pick(s,{}))
    assert(pick({},{a,b})==a)
    a.disabled=true
    assert(pick({},{a,b},a)==b)
    for _,st in ipairs({1,2,3,4}) do assert(not pick({},{row(10,st)})) end
    assert(not pick({},{row(10,nil)}))
end
for _,kind in ipairs({"bug_spawner_bile_titan","spawner_factory_conscript_assault","cyborg_gunship_spawner","bug_spawner_stalker"}) do
    assert(not objectives.select({{kind=kind,entity="factory",key="bad",x=1,y=1,z=0,state=0,disabled=false}}, {},0,0,0))
end
local a={kind="gen_radar_station",state=0,key="a",x=50,y=0,z=0}
local b={kind="gen_evacuate_civilians",state=0,key="b",x=-51,y=0,z=0}
-- The incumbent only breaks an exact tie. One metre closer must win.
assert(objectives.select({a,b},{},-.5,0,0,1,nil,a)==a)
assert(objectives.select({a,b},{},-.5,0,0,1,nil,b)==b)
assert(objectives.select({a,b},{},-1,0,0,1,nil,a)==b)
assert(objectives.select({a,b},{},-10,0,0,1,nil,a)==b)
a.state=nil
assert(objectives.select({a,b},{},40,0,0,1,nil,a)==b)
""")
print("PASS first snapshot already destroyed, no events, stale updates, neighbor, reset and unknown types")
