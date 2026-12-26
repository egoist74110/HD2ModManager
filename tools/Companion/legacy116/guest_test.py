"""Replicated objectives, host migration, and co-located mesh regressions."""
from pathlib import Path
from lupa.luajit21 import LuaRuntime

root = Path(__file__).parent
source = "\n".join((root/name).read_text("utf8") for name in ("objective_hints.lua","objectives.lua"))
lua = LuaRuntime()
lua.execute(source + """
Vector3={to_elements=unpack}
Network={peer_id=function() return 'local' end,
 object_info=function(a)
    if a=='bdfj4ao' then return {fields={{id='8bbeb160'},{id='0b7b56cc'},{id='2cbc16a4'}}} end
 end}
local host,owner,state='host','host',0
local calls={}
GameSession={
 game_session_host=function() return host end,
 peers=function() return {'local',host,'peer'} end,
 other_peers=function() return {peer=true,bad=true} end,
 objects_owned_by=function(_,who)
    calls[who]=(calls[who] or 0)+1
    if who=='bad' then error('disconnected') end
    if who=='local' then return {4} end
    if who=='peer' then return {2,2} end
    return {1,3,-1,32767}
 end,
 game_object_owner=function(_,i) return ({owner,'peer','unlisted','local'})[i] end,
 game_object_exists=function(_,i) return i>=1 and i<=4 end,
 game_object_is_type=function(_,i,a) assert(i~=3);return a=='bdfj4ao' end,
 game_object_field=function(_,i,k)
    if k=='position' then return {i*50,1,2} end
    if k=='hidden' then return false end
    if k=='objective_state' then return i==1 and state or 0 end
 end}
local s={session=1,clock=0}
local function scan()
    for i=1,40 do objectives.pump(s) end
    return objectives.collect(s,{},true)
end
local rows=scan()
assert(rows[1] and rows[2] and rows[4] and not rows[3],'host/peer/local replication')
assert(calls.host==1 and calls.peer==1 and calls.bad==1)
assert(objectives.select(rows,{},50,1,2,0)==rows[1])
local models={
    {id="gun1",key="base",kind="seaf_gun",rule="dwell",x=50,y=1,z=2,last=0},
    {id="gun2",key="top",kind="seaf_gun",rule="dwell",x=50,y=1,z=4.2,last=0}}
local memory={}
local target=objectives.select(rows,models,50,1,2,0,nil,nil,memory)
assert(target==rows[1])
state=2
assert(objectives.select(scan(),models,50,1,2,0,nil,target,memory)==rows[2])
assert(not objectives.select(objectives.withHistory(s,{}),{models[2]},50,1,4,0,nil,target,memory))
host,owner='new','new'
s.clock=3
state=0
rows=scan()
assert(rows[1] and rows[1].closed and calls.new==1)
GameSession.peers=nil
GameSession.other_peers=nil
s.clock=6
rows=scan()
assert(rows[1] and not rows[2] and rows[4])
GameSession.game_session_host=nil
s.clock=9
rows=scan()
assert(rows[1]==nil and rows[4] and objectives.select(rows,models,50,1,2,0,nil,nil,memory)==rows[4])
""")
print("PASS guest reads, completion, owner checks, migration, disconnect and local fallback")
