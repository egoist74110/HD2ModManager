"""Feed snapshots through the same adapter used in the archive."""
import re,os
from port_source import root,LuaRuntime,source,blocks
def instance(script=None):
    vm=LuaRuntime()
    vm.execute((root/'fake_host.lua').read_text("utf8"))
    a=vm.execute((script or source+'\n'+(root/'guide_targets.lua').read_text('utf8'))+"""
local epoch=1
local data={mission=function()return {in_mission=true,epoch=epoch}end}
local rows,units={},{}
local G=GameSession
Network.object_info=function(alias)
    for _,o in pairs(rows) do if o.alias==alias then
        return {fields={{id="8bbeb160",name="position"},{id="0b7b56cc",name="objective_state"},
            {id="2cbc16a4",name="hidden"},{id="82830aed",name="state"}}}
    end end
end
G.game_session_host=function()return guest and "other" or "me" end
G.objects_owned_by=function(_,peer)
    local ids={}
    if peer==G.game_session_host() then for id in pairs(rows) do ids[#ids+1]=id end end
    return ids
end
G.game_object_exists=function(_,id)return rows[id]~=nil end
G.game_object_is_type=function(_,id,k)return rows[id] and rows[id].alias==k end
G.game_object_field=function(_,id,k)return rows[id][k] end
World.units_by_resource=function(_,id)
    local r={};for _,u in pairs(units) do if u.name==id then r[#r+1]=u end end;return r
end
Unit.alive=function(u)return not u.dead end
Unit.num_meshes=function(u)return #u.bits end
Unit.mesh=function(u,i)return u.bits:sub(i,i)end
Mesh={visibility=function(m)return m=="1" end}
local s
return {rows=rows,units=units,next=function()epoch=epoch+1 end,
 step=function(seconds,x,y,z)
    for i=1,math.floor(seconds*30+.5) do
        s=scout.advance(data,1/30)
        scout.tick(s,1,x or 0,y or 0,z or 0)
    end
    return s
 end,select=scout.selectGoal}
""")
    return vm,a
def obj(v,a,id,alias,x,state=0,hidden=False,y=0,z=1):
    a.rows[id]=v.table_from(dict(alias=alias,position=v.table_from([x,y,z]),objective_state=state,hidden=hidden,state=state,disabled=False))
def unit(v,a,i,id,x,bits,y=0,z=1):
    a.units[i]=v.table_from(dict(name=id,p=v.table_from([x,y,z]),bits=bits))
def key(s):return s.candidate and s.candidate.key
def check(script=None):
    for guest in (False,True):
        v,a=instance(script)
        v.globals().guest=guest
        obj(v,a,560,"xo0i2t",174)
        obj(v,a,559,"bdl0j8z",88.9,0,True,-239.4,10.1)
        unit(v,a,1,"a21f08920052c27e",180.1,"111111111",-212.2,11.8)
        unit(v,a,2,"d0444f56a7d86e2b",189.8,"111111111",-176.3,8.9)
        unit(v,a,3,"a21f08920052c27e",-65.8,"111111111",280.5,4.2)
        s=a.step(16,61,-260.9,13.9)
        assert key(s)=="gen_restore_power#559" and s.candidate.x==189.8,(key(s),s.area.pick)
        # 1.18 log #560 reported "network" even with a unique, distant pair.
        for value in (False,None,0):
            a.rows[559].hidden=value
            s=a.step(5,89.1,-238.4,11)
            assert s.area.pick=="inferred-pair" and s.candidate.x==189.8,(value,s.area.pick)
        a.units[2]=None
        assert a.step(12,91.5,-232.6,11.8).area.pick=="last-pair"
        unit(v,a,2,"d0444f56a7d86e2b",189.8,"111111111",-176.3,8.9)
        unit(v,a,4,"d0444f56a7d86e2b",186,"111111111",-184,9)
        assert a.step(4).area.pick=="ambiguous"
        a.rows[559].hidden=False
        assert a.step(5).area.pick=="ambiguous"
        a.rows[560].active=True
        a.rows[560].objective_index=a.rows[559].objective_index=4
        assert a.step(6).area.pick=="terminal"
        a.rows[560].active=False
        a.units[4]=None
        assert a.step(12,189.8,-176.3,8.9).area.pick=="inferred-pair"
        a.step(24,189.8,-176.3,8.9)
        assert a.step(20,89.1,-238.4,11).candidate.x==189.8
        a.rows[559].objective_state=2
        assert not key(a.step(6))
        v,a=instance(script)
        v.globals().guest=guest
        obj(v,a,398,"bdl0j8z",-165.7,0,False,34.6,5.5)
        unit(v,a,1,"a21f08920052c27e",-155,"111111111",5.6,1.7)
        unit(v,a,2,"d0444f56a7d86e2b",-163.8,"111111111",42,4.2)
        assert a.step(15).area.pick=="network"
        v,a=instance(script)
        v.globals().guest=guest
        obj(v,a,10,"ajb4lv4",20)
        obj(v,a,11,"qe6vkbb",87)
        obj(v,a,12,"qe6vkbb",28)
        a.rows[10].objective_index=7
        a.rows[12].objective_index=8
        a.rows[12].active=True
        assert key(a.step(16,20))=="gen_radar_station#10"
        a.rows[11].objective_index=7
        a.rows[11].active=True
        assert key(a.step(1,20))=="objective_radar_station_terminal#11"
        assert key(a.step(2,70))=="objective_radar_station_terminal#11"
        a.rows[11].disabled=True
        assert key(a.step(1,20))=="gen_radar_station#10"
        a.rows[12].objective_index=None
        assert key(a.step(1,20))=="objective_radar_station_terminal#12"
        a.rows[10].objective_state=2
        assert key(a.step(6,20)) is None
        v,a=instance(script)
        v.globals().guest=guest
        obj(v,a,2,"ajb4lv4",20,2)
        obj(v,a,3,"buc_vm8",45,0,True)
        obj(v,a,4,"bf16hy9",1)
        obj(v,a,5,"dfn7291",10,1,True)
        assert key(a.step(12,0,0,900)) is None
        s=a.step(15)
        assert key(s)=="gen_seismic_probe#3",(guest,key(s))
        a.rows[3].objective_state=2
        assert not key(a.step(6))
        a.rows[3].objective_state=0
        assert not key(a.step(6))
        a.next()
        assert key(a.step(16))=="gen_seismic_probe#3"
    for rid,live,dead,family in [
        ("a83587cbff25c79e","0001110000011111","1110001111100000","bug"),
        ("a57ae2a703c02899","111100000000000011111","000000000001111100000","bot"),
        ("f5f3207ca1b3a5d6","0001110000011111","1110001111100000","squid")]:
        v,a=instance(script)
        unit(v,a,1,rid,80,live)
        unit(v,a,2,rid,100,dead)
        s=a.step(18)
        assert key(s).startswith(family+"_base"),key(s)
        assert key(a.step(1,70))==rid+"@80.0,0.0,1.0"
        a.units[1].bits=dead
        assert not key(a.step(5,70)),key(s)
    v,a=instance(script)
    obj(v,a,1,"blnoslt",100)
    obj(v,a,2,"bf16hy9",90)
    assert key(a.step(14))=="objective_293dab89#1"
    assert key(a.step(1,82))=="il_spawner_portal#2"
    a.rows[2].state=2
    assert key(a.step(1,82))=="objective_293dab89#1"
    print("PASS upstream network/scene, guest join, drop, reset, three factions, local portals")
if __name__=='__main__':check()
