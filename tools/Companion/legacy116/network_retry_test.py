"""Exercise delayed replication and ownership churn in the actual Lua module."""
from pathlib import Path
import re

from lupa.luajit21 import LuaRuntime

root = Path(__file__).parent
source = "\n".join((root / name).read_text("utf8") for name in ("objective_hints.lua", "objectives.lua"))
catalog = (root.parents[1] / "docs/agent/external/huddle-093-object-types.md").read_text("utf8")
aliases = re.findall(r"\|[a-f0-9]{8} (\w+)\|", catalog)
assert len(set(aliases)) == 72
lua = LuaRuntime()
lua.globals().expected = lua.table_from(aliases)
lua.execute(source + """
Vector3={to_elements=unpack}
local s={session=1,clock=0}
local calls,first={},nil
local host,owner,hidden,state='host','host',false,0
local down,denied,missing=false,false,false
local function info(alias)
    calls[alias]=(calls[alias] or 0)+1
    if s.clock<2 then error('metadata not loaded') end
    if alias=='byfxe0b' then return {fields={{name='position'},{name='active'}}} end
    if alias=='bdfj4ao' and s.clock>=10 then
        return {fields={{name='position'},{name='objective_state'},{name='hidden'}}}
    end
end
Network={object_info=info,peer_id=function() return 'me' end}
GameSession={
    game_session_host=function() return host end,
    peers=function() return {peer={}} end,
    objects_owned_by=function(_,p)
        if p==host then
            if down then error('sync') end
            return {[5]=true,[6]=true,[7]=true}
        end
        if p=='peer' then return {8} end
        return {9,8}
    end,
    game_object_exists=function(_,id)
        if id==6 and denied then error('gone') end
        return true
    end,
    game_object_owner=function(_,id)
        if id==7 and denied then error('gone') end
        if id==8 then return 'peer' end
        if id==9 then return 'me' end
        return owner
    end,
    game_object_is_type=function(_,id,a)
        first=first or id
        if id==5 and denied then error('type unavailable') end
        return a==(id==6 and 'byfxe0b' or 'bdfj4ao')
    end,
    game_object_field=function(_,id,k)
        if k=='position' then return {id,1,1} end
        if k=='active' then return true end
        if k=='hidden' then return hidden end
        if k=='objective_state' and not missing then return id==7 and 3 or id==8 and 2 or state end
    end
}
local function scan(clock)
    s.clock=clock
    for i=1,40 do objectives.pump(s) end
    assert(#s.networkSites.checks==5)
    return objectives.collect(s,{},true)
end
assert(not next(scan(0)))
for _,a in ipairs(expected) do assert(calls[a]==1,a) end
local rows=scan(2)
assert(first<=7 and rows[6].blocked and not rows[5])
assert(not objectives.select(rows,{},6,1,1,2))
denied=true
rows=scan(10)
assert(not rows[5] and not rows[6] and not rows[7] and rows[8].closed and rows[9])
denied=false
rows=scan(12)
assert(rows[5] and rows[6].blocked and rows[7].closed and rows[8].closed)
assert(objectives.select(rows,{},5,1,1,12)==rows[5])
down=true
assert(not scan(14)[5])
down=false
host,owner='new','new'
assert(scan(16)[5])
hidden=nil
assert(not objectives.select(scan(18),{},5,1,1,18))
hidden=false
missing=true
assert(not objectives.select(scan(20),{},5,1,1,20))
missing=false
assert(scan(22)[5])
assert(calls.bdfj4ao==3 and calls.byfxe0b==2)
""")
print("PASS 72 HUDdle aliases, metadata recovery, guest retries, ownership and incomplete fields")
