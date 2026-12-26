"""Check standalone structure selection in an isolated LuaJIT mission."""
from pathlib import Path

from lupa.luajit21 import LuaRuntime

root = Path(__file__).parent
source = "\n".join((root / (name + ".lua")).read_text("utf8")
                   for name in ("objective_hints", "objectives", "appearance", "sites"))
lua = LuaRuntime()
lua.execute("io=nil; os=nil")
lua.execute(source + """
local cases={
    {"weather_device_scrambler","bdf743b3686eede4","111000011111","000111100000"},
    {"gunship","a8ae6952b375ef6c","00011111000000111111111","11100000111111000000000"},
    {"hole","2e454bd4d24eb04a","0001110000011111","1110001111100000"},
    {"factory","a2a86454f67fbc47","11100000000000001111","11111100000111111111"},
    {"ship","f5f3207ca1b3a5d6","0001110000011111","1110001111100000"}
}
for _,case in ipairs(cases) do
    local kind,id,live,dead=unpack(case)
    local s,seen,rows
    local function mission(epoch)
        seen,rows={},{}
        s={scoutEpoch=epoch,records={},siteMemory={},destroyedSites={},scoutSeen=seen}
    end
    local function sample(clock,x,bits)
        s.clock=clock
        local key=id..string.format("@%.1f,20.0,3.0",x)
        local o=seen[key] or {key=key,id=id,kind=kind,x=x,y=20,z=3}
        seen[key]=o
        local r={x=x,y=20,z=3,bits=bits}
        objectives.observeSite(s,o,r,clock,rows)
        o.bits,o.miss,o.last=r.bits,0,clock
        return o
    end
    local function expect(x,why)
        local target=objectives.select(rows,seen,0,20,3,s.clock,nil,nil,s.siteMemory)
        assert((target and target.x)==x,kind.." "..why..": expected "..tostring(x)
            ..", got "..tostring(target and target.x))
    end
    mission(1)
    sample(10,60,live)
    expect(nil,"first frame")
    sample(12,60,live)
    expect(60,"stable live model without network rows")
    sample(14,60,string.rep("1",#live))
    expect(nil,"all visible transition")
    sample(16,60,live)
    sample(18,60,live)
    expect(60,"transition is reversible")
    sample(20,60,dead)
    expect(nil,"first rubble frame")
    local old=sample(22,60,dead)
    expect(nil,"confirmed rubble")
    seen[old.key]=nil
    for t=24,26,2 do
        sample(t,60,live)
        sample(t,63,live)
    end
    expect(63,"same-site reload suppressed, adjacent model remains eligible")
    mission(2)
    sample(10,60,live)
    sample(12,60,live)
    expect(60,"new mission at identical coordinates")
    rows[1]={kind="gen_raise_flag",state=0,x=100,y=20,z=3,key="flag"}
    if kind=="hole" then
        expect(100,"flag spawner excluded")
        rows[2]={kind="bug_purge_hatchery",state=0,x=85,y=20,z=3,key="nest"}
        expect(60,"hatchery overrides flag")
    end
    rows={[1]={kind=kind=="hole" and "bug_spawner_hunter" or "base",entity=kind=="hole" and "observe" or kind,
        closed=true,state=2,key="net",x=60,y=20,z=3}}
    expect(nil,"closed network veto")
    rows={}
    s.clock=14
    expect(nil,"stale model")
    mission(3)
    sample(10,60,dead)
    sample(12,60,dead)
    expect(nil,"late join at rubble")
end
local function pick(rows,seen)
    return (objectives.select(rows,seen or {},0,0,0,2,nil,nil,{}))
end
local zone={key="z",kind="landing_zone",entity="observe",x=10,y=0,z=0,active=true,fields={enabled=true}}
local other={key="zz",kind="landing_zone_optional",entity="observe",x=11,y=0,z=0,active=true,fields={enabled=true}}
local beacon={key="b",kind="hellpod_extraction_beacon",entity="observe",x=10,y=0,z=0,active=true}
assert(not pick({zone,other,beacon}))
other.fields.enabled=false
assert(pick({zone,other,beacon})==zone)
zone.active=false
assert(not pick({zone,other,beacon}))
local parent={key="codes",kind="gen_retrieve_codes",x=10,y=0,z=0,state=0}
local item={key="item",kind="icbm_launch_codes",id="f48e9dec9cc20d8a",rule="item",x=15,y=0,z=0,last=2,miss=0,visibleCount=2}
assert(pick({parent},{item}).x==15)
parent.state=2
assert(not pick({parent},{item}))
local station={key="r",kind="gen_destroy_research_station",state=0,x=10,y=0,z=0}
local debris={key="r1",kind="research_station",id="60302481eef86dd1",x=10,y=0,z=0,last=2,miss=0,rubble=true}
assert(not pick({station},{debris}))
""")
print("PASS three factions, transitions, reload, adjacent sites, mission reset and late join")
