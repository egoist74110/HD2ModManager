"""Strict snapshot eligibility tests. No events or pre-join history."""
from pathlib import Path
from lupa.luajit21 import LuaRuntime

root = Path(__file__).parent
source = "\n".join((root/name).read_text("utf8") for name in ("objective_hints.lua","objectives.lua"))
LuaRuntime().execute(source + """
local task={kind="gen_evacuate_civilians",key="goal",x=25.9,y=259.4,z=11.1,state=0}
local function pick(rows,models,current)
    return (objectives.select(rows,models,174.8,-223.8,14,1,nil,current))
end
local models={}
for _,spec in ipairs(objectives.sites) do
    local m={id=spec[2],key=spec[2],kind=spec[1],rule=spec[3],x=175,y=-223,z=14,last=1,stable=5}
    models[#models+1]=m
    assert(not pick({},models,m),spec[1])
    assert(pick({task},models,m)==task,spec[1])
end
for _,k in ipairs({"hole","factory","ship","drill","probe"}) do
    models[#models+1]={key=k,kind=k,x=175,y=-223,z=14,last=1}
end
local residual={kind="research_station",key="mesh",x=-118.6,y=-130.4,z=11.5,last=1,rule="gone"}
models[#models+1]=residual
local network={kind="gen_destroy_research_station",key="station",x=-118.6,y=-130.4,z=11.5,state=0}
assert(pick({task,network},models,residual)==network)
network.state=2
assert(pick({task,network},models,network)==task)
task.state=2
assert(not pick({task,network},models,task))
assert(not pick({},models))
""")
print("PASS every unbound site, pickup, spawner mesh, destroyed station and live mission fallback")
