"""Run mission lifecycle and late model checks with a simulated GameSession."""
from pathlib import Path

from lupa.luajit21 import LuaRuntime

root = Path(__file__).parent
lua = LuaRuntime()
lua.execute("""
Unit={alive=function() return true end,name_hash=function(u) return u.id end,
      world_position=function(u) return u.pos end,num_meshes=function(u) return #u.bits end,
      mesh=function(u,i) return u.bits:sub(i,i) end}
IdString64={from_hex=function(id) return id end,to_hex=function(id) return id end}
Mesh={visibility=function(bit) return bit=="1" end}
Vector3={to_elements=unpack}
World={units_by_resource=function(_,id)
    if not loaded then return {} end
    return {{id=id,pos={10,20,3},bits=bits}}
end}
Network={game_session=function() return session end}
GameSession={in_session=function() return connected end,game_session_host=function() return host end}
""")
source = "\n".join((root / (name + ".lua")).read_text("utf8")
                   for name in ("objective_hints", "objectives", "appearance", "sites", "scout"))
lua.execute(source + """
local epoch,callback=1
local data={mission=function() return {in_mission=true,epoch=epoch} end,
    on=function(_,fn) callback=fn;return {unsubscribe=function() end} end}
local rows={}
objectives.pump=function(s) s.networkSites=s.networkSites or {} end
objectives.collect=function(s) return objectives.withHistory(s,rows) end
session,connected,host,bits=1,true,"a","1"
local function step(dt)
    local s=scout.advance(data,dt)
    if s then scout.tick(s,1,0,0,0) end
    return s
end
local s=step(10)
assert(not s.candidate and not next(s.scoutSeen))
callback({position={x=10,y=20,z=3},mission=1})
loaded=true
step(2)
local extra=0
for _,o in pairs(s.scoutSeen) do
    if o.rule=="observe" then extra=extra+1 end
    if o.kind=="hole" then assert(o.eventSeen and not o.closed) end
end
assert(extra>=13 and not s.candidate and not next(s.records))
bits="1110001111100000"
step(2)
for _,o in pairs(s.scoutSeen) do assert(not o.closed) end
assert(not s.candidate and not next(s.records))
rows[1]={key="gen_radar_station#1",kind="gen_radar_station",state=0,x=120,y=1,z=2}
step(.5)
assert(s.candidate and s.candidate.x==120)
rows[1]=nil
step(.5)
assert(not s.candidate)
rows[2]={key="gen_radar_station#2",kind="gen_radar_station",state=0,x=-120,y=1,z=2}
step(.5)
assert(s.candidate and s.candidate.x==-120)
local records=s.records
assert(next(records))
-- The pet is recreated after death. Discovery continues in the meantime.
rows,loaded={},false
scout.advance(data,.5)
s.attached=nil
assert(step(.1)==s and not s.candidate and not next(s.scoutSeen))
assert(s.records==records and next(s.destroyedSites))
for _,loss in ipairs({false,"nil","error","missing"}) do
    local fn=GameSession.in_session
    if loss=="missing" then GameSession.in_session=nil
    elseif loss=="error" then GameSession.in_session=function() error("offline") end
    elseif loss=="nil" then connected=nil
    else connected=false end
    assert(not step(.5) and not s.networkSites and not s.candidate)
    connected,GameSession.in_session=true,fn
    assert(step(.1)==s and s.records==records and s.networkSites)
end
local cache=s.networkSites
host="b"
assert(step(.5)==s and s.networkSites~=cache and s.records==records)
cache=s.networkSites
session=2
assert(step(.1)==s and s.networkSites~=cache and s.records==records)
epoch=2
local fresh=step(.1)
callback({position={x=10,y=20,z=3},mission=1})
assert(fresh~=s and not next(fresh.destroyedSites) and not next(fresh.records))
objectives.pump=function() error("network schema unavailable") end
loaded,bits=true,"0001110000011111"
step(10)
assert(step(2).candidate.localSite)
""")
print("PASS late models, network refresh, respawn, disconnect, migration and new mission")
