local world,peer,health,key,session,available=1,"me",10,0,7,true
local pos={0,0,0}
local pet,created,destroyed= nil,0,0
local errors={}
io=nil -- Fake host must never write to the game's log directory.
local function same(v) return v end
local function tuple(...) return {...} end
Vector3=setmetatable({to_elements=unpack},{__call=function(_,...) return tuple(...) end})
Quaternion={axis_angle=tuple,to_elements=unpack}
IdString64={to_hex=same,from_hex=same}
Network={peer_id=function() return peer end,game_session=function() return session end}
GameSession={
    in_session=function() return true end,
    objects_owned_by=function() return {1,2,3} end,
    game_object_owner=function(s,n) return n==3 and "other" or "me" end,
    game_object_exists=function() return true end,
    game_object_is_type=function(s,n,t) return (n==1 and t=="un6y1d") or (n==2 and t=="gl7xl2w") end,
    game_object_field=function(s,n,k)
        if n==1 and k=="fZtqDaaa" then return 2 end
        if n==2 and k=="health" then return health end
        if n==2 and k=="position" then return pos end
    end
}
Application={main_world=function() return world end,worlds=function() return {1,2} end,
    can_get=function() return available end}
local surface
PhysicsWorld={raycast=function(w,p,d)
    if d[3]==-1 then return true,Vector3(0,0,surface or pos[3]) end
    return false
end}
Keyboard={button_id=function(k) assert(k=="f8"); return 42 end,button=function() return key end}
World={
    units_by_resource=function() return {"actor"} end,
    physics_world=function(w) return w end,
    spawn_unit=function(w,name,p)
        assert(not pet)
        created=created+1
        pet={world=w,name=name,p=p,angles={}}
        return pet
    end,
    destroy_unit=function(w,u) assert(pet==u and u.world==w); destroyed=destroyed+1; pet=nil end,
    update_unit=function(w,u) assert(pet==u and w==world); u.updated=true end
}
Unit={
    alive=function(u) return u==pet or u=="actor" end,name_hash=function(u) return u.name end,
    has_animation_state_machine=function(u) return u=="actor" end,
    world_rotation=function() return {0,0,0,1} end,
    world_position=function(u) return u=="actor" and pos or u.p end,
    set_unit_visibility=function(u,v) assert(not v or u.updated); u.visible=v end,
    num_scene_graph_items=function() return rigSize end,disable_physics=function() end,
    set_local_scale=function(u,i,v)
        assert(i>=1 and i<=rigSize and v[1]==v[2] and v[2]==v[3])
        u.scale=u.scale or {}; u.scale[i]=v[1]
    end,
    set_local_position=function(u,i,p) assert(i==1); u.p=p end,
    set_local_rotation=function(u,i,q) assert(i>=1 and i<=rigSize); u.angles[i]=q[2] end
}
local function since(addon,minor,patch)
    local a,b,c=addon.version:match("^(%d+)%.(%d+)%.(%d+)")
    return tonumber(a)>1 or tonumber(b)>minor or (tonumber(b)==minor and tonumber(c)>=patch)
end

function test_guide(addon,observe,fps)
    local down,reads,events,trace={},0,{},{}
    local strict=since(addon,14,0)
    Keyboard={button_id=function(k) return k end,button=function(k)
        if k=="f9" then reads=reads+1 end
        return down[k]
    end}
    local host={settings={volume=0},log=function(msg) assert(not msg:find("Eous: error",1,true),msg);trace[#trace+1]=msg end}
    HD2Data={mission=function() return {in_mission=true,epoch=1} end,
        on=function(k,f) events[k]=f;return {unsubscribe=function() events[k]=nil end} end}
    local hole={name="2e454bd4d24eb04a",p={0,80,0},bits="0001110000011111"}
    local wreck={name="a57ae2a703c02899",p={0,-10,0},bits="000000000001111100000"}
    local ship={name="f5f3207ca1b3a5d6",p={0,100,0},bits="1110000000011111"}
    World.units_by_resource=function(_,id)
        if id=="4d1c334d294dfa97" then return {"actor"} end
        for _,o in ipairs({hole,wreck,ship}) do if o.name==id then return {o} end end
        return {}
    end
    Unit.alive=function(u) return u~=nil end
    Unit.num_meshes=function(u) return #u.bits end
    Unit.mesh=function(u,i) return u.bits:sub(i,i) end
    Mesh={visibility=function(m) return m=="1" end}
    local ships={ [90]={position=hole.p,state=0},[91]={position=ship.p,state=0} }
    if strict then
        local is,field=GameSession.game_object_is_type,GameSession.game_object_field
        GameSession.objects_owned_by=function() return {1,2,90,91} end
        GameSession.game_object_is_type=function(ss,id,k)
            if ships[id] then return k=="aln7rij" end
            return is(ss,id,k)
        end
        GameSession.game_object_field=function(ss,id,k)
            if ships[id] then
                if k=="disabled" then return false end
                return ships[id][k]
            end
            return field(ss,id,k)
        end
        Network.object_info=function(k)
            if k=="aln7rij" then return {fields={{id="8bbeb160"},{id="82830aed"},{id="ed74b77c"}}} end
        end
    end
    local function tick(n)
        for i=1,n do addon.on_update(host,1/fps) end
        local _,s=observe()
        assert(not s or not s.scoutFailed)
        return s
    end
    local function press(k)
        down[k]=true;tick(4);down[k]=false;return tick(1)
    end
    addon.on_enable(host)
    assert(press("f8") and not tick(fps).goal)
    addon.on_setting(host,"summonkey",6)
    assert(press("f8") and not press("f6") and press("f6"))
    press("f9");tick(9*fps)
    events.entity_damaged({enemy=true,local_attacker=true})
    local s=tick(3*fps)
    assert(s.goal.kind==(strict and "il_spawner_ship" or "hole") and s.engagedUntil and s.leading and s.y>4 and s.nextCall)
    ships[90].state=2
    events.bughole_destroyed({position={x=0,y=80,z=0},owned=false})
    if since(addon,16,0) then
        -- The colocated ship and notification do not close a visually live hole.
        assert(tick(3*fps).goal.kind=="hole")
        hole.bits="1110001111100000"
    end
    assert(tick(3*fps).goal.kind==(strict and "il_spawner_ship" or "ship"))
    pos[2]=-7
    s=tick(1)
    assert(s.leading and s.guideState=="recall" and s.y< -5)
    wreck.bits="1111"
    assert(tick(3*fps).goal.kind==(strict and "il_spawner_ship" or since(addon,11,0) and "factory" or "ship"))
    wreck.bits="000000000001111100000"
    tick(3*fps)
    assert(not press("f9").goal)
    addon.on_setting(host,"autoguide",true)
    reads=0
    assert(press("f9").goal and reads==0)
    if since(addon,10,2) then
        local orig=PhysicsWorld.raycast
        local raised=false
        PhysicsWorld.raycast=function(w,p,d,length)
            if d[3]==-1 and length==12 and p[3]==pos[3]+6 then
                raised=true
                return true,Vector3(0,0,3)
            end
            return orig(w,p,d,length)
        end
        pos[2]=-20
        assert(tick(3).z==3 and raised)
        PhysicsWorld.raycast=orig
        pos[2]=-32
        local ray=PhysicsWorld.raycast
        PhysicsWorld.raycast=function() return false end
        local t=tick(6*fps)
        if since(addon,12,0) then
            if since(addon,12,2) then
                assert(t.leading and t.y-pos[2]>4.9 and t.guideState=="waiting" and t.floorReason=="no-hit")
            else assert(t.leading and t.y==pos[2] and t.guideState=="footprint" and t.floorReason=="no-hit") end
        else assert(t.leading and t.y-pos[2]>4.9 and t.guideState=="waiting") end
        PhysicsWorld.raycast=ray
    end
    addon.on_setting(host,"autoguide",false)
    assert(not tick(2).goal and reads>0 and press("f9").goal)
    if since(addon,11,0) then
        local pod={name="019f988fa225dd1c",p={0,-27,0},bits="111"}
        local query=World.units_by_resource
        World.units_by_resource=function(w,id)
            if id==pod.name then return {pod} end
            return query(w,id)
        end
        assert(tick(3*fps).goal.kind==(strict and "il_spawner_ship" or since(addon,13,1) and "ship" or "escape_pod"))
        local objs={
            [4]={"aql43bq",{0,-26,0},0},[5]={"ajb4lv4",{0,-13,0},0},
            [6]={"buc_vm8",{0,15,0},0},[7]={"dfn7291",{0,-31,0},0},
            [8]={"c8zo8wn",{0,30,0},0}}
        local previousInfo=Network.object_info
        Network.object_info=function(alias)
            if strict and alias=="aln7rij" then return previousInfo(alias) end
            local fields={{id=0x8bbeb160,name="position"},{id="0b7b56cc"}}
            if alias=="ebxp9rh" or alias=="caw5wnp" then
                fields[3]={id="9276521f"}
                fields[4]={id="2cbc16a4",name="visible_flag"}
                fields[5]={id=0xb19ad128,name="active"}
                fields[6]={id="9276521f",name="objective_index"}
                fields[7]={name="stage",id="abc"}
            end
            return {fields=fields}
        end
        GameSession.objects_owned_by=function(_,owner)
            assert(owner=="me")
            return {1,2,3,4,5,6,7,8,91}
        end
        local is,field=GameSession.game_object_is_type,GameSession.game_object_field
        GameSession.game_object_is_type=function(ss,id,alias)
            if objs[id] then return objs[id][1]==alias end
            return is(ss,id,alias)
        end
        GameSession.game_object_field=function(ss,id,k)
            if objs[id] then
                if k=="position" then return objs[id][2] end
                if k=="visible_flag" then return objs[id][4] end
                if k=="active" then return objs[id][5] end
                if k=="objective_index" then return 19 end
                if k=="stage" then return objs[id][6] or 1 end
                assert(k=="objective_state")
                return objs[id][3]
            end
            return field(ss,id,k)
        end
        if strict then session=session+1 end
        assert(tick(3*fps).goal.kind==(not strict and since(addon,12,0) and "escape_pod" or "gen_find_escape_pod"))
        pos[2]=-12
        assert(tick(3*fps).goal.kind=="gen_radar_station")
        objs[4][3],objs[5][3]=2,3
        assert(tick(3*fps).goal.kind=="gen_seismic_probe")
        -- The pod mesh can outlive the network object.
        GameSession.objects_owned_by=function() return {1,2,3,5,6,7,8,91} end
        assert(tick(3*fps).goal.kind=="gen_seismic_probe")
        objs[6][3]=2
        assert(tick(3*fps).goal.kind=="gen_prospecting_drill")
        objs[7][3]=2
        assert(tick(3*fps).goal.kind==(strict and "il_spawner_ship" or "cy_orbital_cannon"))
        objs[8][3]=2
        if since(addon,11,1) then
            objs[9]={"ebxp9rh",{0,-4,0},0,false,true}
            objs[10]={"caw5wnp",{0,-10,0},1,true,true}
            GameSession.objects_owned_by=function() return {1,2,3,5,6,7,8,91,9,10} end
            assert(tick(5*fps).goal.kind==(strict and "il_spawner_ship" or "objective_545dc94f"))
            if since(addon,11,2) then
                objs[9][6]=2
                tick(fps)
                local report=table.concat(trace,"\n")
                assert(report:find("build8 objective_545dc94f=matched",1,true))
                assert(report:find("objective_index=19 stage=2",1,true))
                assert(report:find("unlisted gen_find_escape_pod#4",1,true))
                assert(report:find("snapshot ",1,true))
            end
            objs[10][4]=false
            assert(tick(3*fps).goal.kind==(strict and "il_spawner_ship" or "objective_00ebe93a"))
            objs[10][5]=false
            assert(tick(3*fps).goal.kind==(strict and "il_spawner_ship" or "objective_545dc94f"))
            objs[9][3]=2
            local box={name="3de2415ea33b6897",p={0,10,0},bits="1"}
            local prior=World.units_by_resource
            World.units_by_resource=function(w,id)
                if id==box.name then return {box} end
                return prior(w,id)
            end
            assert(tick(5*fps).goal.kind==(strict and "il_spawner_ship" or since(addon,13,1) and "ship" or "black_box"))
            box.p={0,-12,0}
        end
        assert(tick(3*fps).goal.kind==(strict and "il_spawner_ship" or "ship"))
    end
    ships[91].state=2
    ship.bits="1110001111100000"
    assert(not tick(3*fps).goal)
    if since(addon,12,0) then
        -- Fresh epoch. Real player and unknown marker positions, mock portal data.
        HD2Data.mission=function() return {in_mission=true,epoch=2} end
        pos[1],pos[2],pos[3]=-97.4,262.8,21.1
        ship.bits="1110000000011111"
        World.units_by_resource=function(_,id)
            if id=="4d1c334d294dfa97" then return {"actor"} end
            if id==ship.name then return {ship} end
            return {}
        end
        local list={
            [569]={alias="blnoslt",position={-98.1,265.2,21},objective_state=0,hidden=false,objective_index=9,stage=1,current_count=2},
            [21]={alias="bf16hy9",position={-80,270,21},disabled=false,state=0},
            [22]={alias="bf16hy9",position={-119,269,21},disabled=false,state=1},
            [23]={alias="qe6vkbb",active=true}}
        local originalType,originalField=GameSession.game_object_is_type,GameSession.game_object_field
        GameSession.objects_owned_by=function() return {1,2,3,569,21,22,23} end
        GameSession.game_object_is_type=function(ss,id,alias)
            if list[id] then return list[id].alias==alias end
            return originalType(ss,id,alias)
        end
        GameSession.game_object_field=function(ss,id,k)
            if list[id] then return list[id][k] end
            return originalField(ss,id,k)
        end
        Network.object_info=function(alias)
            if alias=="blnoslt" then
                return {fields={{id="8bbeb160"},{id="0b7b56cc"},{id="2cbc16a4"},{id="9276521f"},
                    {id="0f922148"},{id="ef933666"}}}
            elseif alias=="bf16hy9" then
                return {fields={{id="8bbeb160"},{id="82830aed"},{id="ed74b77c"}}}
            elseif alias=="qe6vkbb" then return {fields={{id="b19ad128"}}} end
        end
        local state=tick(14*fps)
        assert(state.area and state.area.fields.current_count==2 and state.goal.key=="il_spawner_portal#21")
        if since(addon,12,4) then list[21].state=2 else list[21].disabled=true end
        if strict then
            assert(tick(math.ceil(.7*fps)).goal.key=="objective_293dab89#569")
            list[22].state=0
        end
        assert(tick(math.ceil(.7*fps)).goal.key=="il_spawner_portal#22")
        list[22].disabled=true
        assert(tick(math.ceil(.7*fps)).goal.key=="objective_293dab89#569")
        list[569].objective_state=2
        local endState=tick(math.ceil(.7*fps))
        if strict then assert(not endState.goal) else assert(endState.goal.kind=="ship") end
    end
    addon.on_disable()
end

function test_scout(addon,observe,fps)
    local events,logs,epoch,inMission={}, {},1,false
    local host={settings={volume=0},log=function(msg)
        assert(not msg:find("Eous: error",1,true),msg)
        logs[#logs+1]=msg
    end}
    HD2Data={mission=function() return {in_mission=inMission,epoch=epoch} end,
        on=function(k,fn) events[k]=fn;return {unsubscribe=function() events[k]=nil end} end}
    local hole={name="2e454bd4d24eb04a",p={30,0,0}}
    local factory={name="a2a86454f67fbc47",p={400,0,0}}
    local ship={name="f5f3207ca1b3a5d6",p={800,0,0}}
    local calls,visible,missing=0,true,false
    World.units_by_resource=function(_,id)
        if id=="4d1c334d294dfa97" then return {"actor"} end
        calls=calls+1
        if id==hole.name then return {hole} end
        if id==factory.name then return {factory} end
        if id==ship.name and not missing then return {ship} end
        if id=="22c5179731f8e503" then error("unavailable") end
        return {}
    end
    Unit.alive=function(u) return u=="actor" or u==pet or u==hole or u==factory or u==ship end
    Unit.num_meshes=function() return 1 end
    Unit.mesh=function(u) return u end
    Mesh={visibility=function(u) return u~=factory or visible end}
    local function step(n)
        for i=1,n do addon.on_update(host,1/fps);key=0 end
        local _,s=observe()
        assert(not (s and s.scoutFailed))
        return table.concat(logs,"\n")
    end
    addon.on_enable(host);key=1;step(fps*3);assert(calls==0)
    inMission=true;step(fps*9);assert(calls==0)
    events.entity_damaged({enemy=true,local_attacker=true})
    local t=step(fps*4)
    assert(t:find("hole=1 factory=1 ship=1") and t:find(since(addon,14,0) and "candidate=none" or "candidate=2e454") and t:find("query failed"))
    local batch=since(addon,15,0) and 110 or since(addon,12,0) and 97 or since(addon,11,1) and 96 or since(addon,11,0) and 84 or 10
    assert(calls==batch or calls==2*batch)
    events.bughole_destroyed({position={x=30,y=0,z=0},owned=false})
    visible,missing=false,true
    t=step(fps*5)
    assert(t:find("owned=false match=2e454") and t:find(since(addon,14,0) and "candidate=none" or "candidate=a2a86"))
    assert(t:find("appearance factory") and t:find("missing ship"))
    health=0;local before=calls;step(3*fps);assert(calls==before)
    pos[1]=799;health=100;missing=false;step(9*fps)
    if since(addon,13,0) then assert(calls>before) else assert(calls==before) end
    assert(step(2*fps):find(since(addon,14,0) and "candidate=none" or "candidate=f5f32"))
    epoch=2;before=calls;step(5*fps);assert(calls==before)
    key=1;step(3*fps);assert(not pet and calls==before)
    if since(addon,13,0) then assert(events.bughole_destroyed and not events.entity_damaged)
    else assert(not next(events)) end
    addon.on_disable()
end

function test(addon)
    local host={log=function(e) if e:find("Eous: error",1,true) then table.insert(errors,e) end end}
    local function step(n)
        for i=1,n do addon.on_update(host,1/60); assert(not errors[1],errors[1]) end
    end
    local function fx(...)
        local expected={}
        for _,name in ipairs({...}) do expected[name]=true end
        for name,slot in pairs(fxSlots) do
            local scale=assert(pet.scale[slot])
            assert(scale>=.0001 and scale<=1.2 and (scale>.0001)==(expected[name]==true),
                name.." unexpected scale "..scale)
        end
    end
    addon.on_enable(host)
    step(3); assert(not pet)
    available=false; key=1; step(4); assert(not pet)
    available=true; step(10); assert(created==1 and pet.visible and pet.p[2]>0)
    fx("ring")
    key=0; step(1)
    for i=1,120 do pos[2]=-i/30; step(1) end
    assert(pet.p[2]<-2 and pet.p[2]>-4)
    fx()
    pos={60,35,2}; step(1); assert(math.abs(pet.p[1]-60)<2)
    pos[3]=2.35; step(10); assert(pet.p[3]>2.35)
    surface=2.2; step(60); assert(math.abs(pet.p[3]-surface)<.02)
    surface=nil
    local function face(expected)
        assert(faceSlots[expected])
        for name,slot in pairs(faceSlots) do
            assert(pet.scale[slot]==(name==expected and 1 or .0001),expected.." vs "..name)
        end
    end
    local events={}
    if faceSlots.neutral then
        HD2Data={on=function(name,cb)
            events[name]=cb
            return {unsubscribe=function() events[name]=nil end}
        end}
        step(2); face("neutral")
        health=9; step(1); face("worried")
        health=100; step(1); health=70; step(1); face("angry")
        events.explosion({position={x=150,y=35,z=2}})
        step(1); face("angry"); fx()
        events.explosion({position={x=60,y=35,z=2}})
        step(1); face("startle"); fx("alert")
        step(140); events.strike_started({kind="orbital",position={x=60,y=35,z=2}})
        step(1); face("startle"); fx("alert")
        step(3650); face("blink")
        if fxSlots.sleep1 then
            for i=1,110 do
                if pet.scale[fxSlots.sleep1]>.2 and pet.scale[fxSlots.sleep2]>.2 then break end
                step(1)
            end
            fx("sleep1","sleep2")
        end
        pos[1]=63; step(1); face("startle"); fx("alert")
    end
    health=0; step(2)
    if faceSlots.dead then face("dead"); fx(); step(95) end
    assert(not pet)
    health=5; step(2); assert(pet)
    if faceSlots.smile then face("smile") end
    if fxSlots.star1 then
        fx("star1"); step(30); fx("star1","star2"); step(66); fx()
    end
    peer="other"; step(2); assert(not pet)
    peer="me"; step(2); assert(pet)
    world=2; step(1); assert(pet.world==2); fx("ring")
    session=8; step(1); assert(created==5)
    key=1; step(4); assert(not pet)
    assert(not next(events))
    key=0; step(1); key=1; step(1); assert(pet)
    addon.on_disable(host); addon.on_disable(host)
    assert(not pet and created==destroyed)
    for _,mode in ipairs({"index","constant","pressed"}) do
        local pulse=false
        Keyboard={F8=83,pressed=function(code) return code==83 and pulse end}
        if mode=="index" then Keyboard.button_index=function() return 83 end; Keyboard.F8=nil end
        if mode=="pressed" then Keyboard.button_id=function() return 42 end end
        addon.on_enable(host)
        step(1); pulse=true; step(1); assert(pet)
        pulse=false; step(1); pulse=true; step(1); assert(not pet)
        addon.on_disable(host)
    end
    local original=GameSession.game_object_field
    GameSession.game_object_field=function(s,n,k)
        if k=="position" then error("no replicated position") end
        return original(s,n,k)
    end
    local actors={1,2}
    World.units_by_resource=function() return actors end
    Unit.alive=function(u) return u~=nil end
    Unit.has_animation_state_machine=function() return true end
    Unit.world_position=function(u) return type(u)=="number" and {101,123,2} or u.p end
    addon.on_enable(host); step(1); assert(not pet)
    actors={1}; step(1); assert(pet and pet.p[1]>100 and pet.p[2]>123)
    addon.on_disable(host)
    GameSession.game_object_field=original
    addon.on_enable(host); step(1); assert(pet and pet.p[1]>100 and pet.p[2]>123)
    addon.on_disable(host); assert(created==destroyed)
end

function test_settings(addon,observe,template)
    local config,reads=nil,0
    local host={log=function(e) if e:find("Eous: error",1,true) then errors[1]=e end end}
    io={open=function(path,mode)
        if mode=="a" then return end
        reads=reads+1
        local data
        if path:match("EousSettings%.ini$") then data=config
        elseif path:match("EousVolume%.txt$") then data="27" end
        if data then return {read=function(_,n) return data:sub(1,n) end,close=function() end} end
    end}
    local function start(text)
        config=text
        addon.on_enable(host)
        return observe()
    end
    local function step(i)
        key=i==1 and 1 or 0
        addon.on_update(host,1/60)
        assert(not errors[1],errors[1])
        assert(pet and pet.visible)
    end
    local o=start(template)
    assert(o.volume==55 and o.frequency==1 and o.distance==.92 and o.wave and o.sleep)
    if o.personality then
        assert(o.personality==0 and o.encounter)
        addon.on_disable(host)
        o=start("personality=3\nrecovery=10\nencounter=false")
        assert(o.personality==3 and o.fearRecovery==15 and not o.encounter)
        addon.on_disable(host)
        o=start("personality=1.5\npersonality=5")
        assert(o.personality==0 and not o.fearRecovery)
    end
    addon.on_disable(host)
    if o.emotions~=nil then
        assert(o.emotions and o.recovery==4 and o.boredwait==20)
        o=start("emotions=false\nrecovery=1\nboredwait=120")
        assert(not o.emotions and o.recovery==1 and o.boredwait==120)
        addon.on_disable(host)
        o=start("volume=32\nrecovery=16\nboredwait=4")
        assert(o.emotions and o.recovery==4 and o.boredwait==20 and o.volume==32)
        addon.on_disable(host)
    end
    if o.cover~=nil then
        o=start("cover=false\nskywatch=0\nconcern=false\npanic=0\nrejoin=false")
        assert(o.cover==false and o.skywatch==false and o.concern==false and o.panic==false and o.rejoin==false)
        addon.on_disable(host)
    end
    o=start("volume=101\ndistance=0.79\nfrequency=nan\nplay=bad\nunknown=1")
    assert(o.volume==27 and o.distance==.92 and o.frequency==1 and o.play and not o.unknown)
    addon.on_disable(host)
    o=start("volume=0\n"..string.rep(" ",8193))
    assert(o.volume==27)
    addon.on_disable(host)
    PhysicsWorld.raycast=function(w,p,d)
        if d[3]==-1 then return true,Vector3(p[1],p[2],0) end
        return false
    end
    o=start("\239\187\191VOLUME = 0 ; mute\r\ndistance=1.3\nfrequency=.67\nlook=0\nplay=false\norbit=0\nwave=false\nsleep=0\neffects=false\nrandomidle=false")
    assert(o.volume==0 and o.frequency==.67)
    local count=reads
    for i=1,3700 do
        step(i)
        local _,s,n=observe()
        assert(s.look==0 and not s.orbit and pet.p[3]<.04 and pet.scale[n.fx_ring]==.0001)
        if i>3600 then assert(s.face~="sleepy" and pet.p[3]>0) end
    end
    assert(math.abs(math.sqrt(pet.p[1]^2+pet.p[2]^2)-1.3)<.04)
    for i=1,160 do
        pos[2]=-7*i/60
        step(0)
        local _,s=observe()
        assert(s.wave==0 and s.wake==0)
    end
    assert(reads==count)
    addon.on_disable(host)
    pos={0,0,0}
    for _,rate in ipairs({.67,1.5}) do
        o=start("volume=100\ndistance=.8\nrandomidle=false\nfrequency="..rate)
        assert(o.volume==100 and o.effects and o.wave and o.sleep)
        local hop,lap
        for i=1,1600 do
            step(i)
            local _,s=observe()
            if i==180 then assert(math.abs(math.sqrt(s.x^2+s.y^2)-.8)<.05,math.sqrt(s.x^2+s.y^2)) end
            if i>180 and pet.p[3]>.04 then hop=hop or s.anchor.time end
            if s.orbit then lap=lap or s.anchor.time end
        end
        assert(hop and math.abs(hop-(o.playwait or 7.8)/rate)<.3 and lap and math.abs(lap-14/rate)<.04)
        addon.on_disable(host)
    end
    o=start(nil)
    assert(o.distance==.92 and o.volume==27 and o.frequency==1)
    -- One simulated hour, crossing a session boundary once per minute.
    for i=1,216000 do
        if i%3600==0 then session=session+1 end
        pos[2]=-math.min(i%3600,900)/12
        step(i)
        if i%600==0 then
            local _,s=observe()
            assert(created-destroyed==1 and #s.route<=128 and pet.visible)
        end
    end
    addon.on_disable(host)
    assert(created==destroyed)
end

function test_menu(addon,observe)
    local host={settings={volume=0,look=false,distance=125,frequency=999}}
    local labels={}
    assert(#addon.options==(observe().summonkey and 42 or observe().personality~=nil and 40 or observe().emotions~=nil and 38 or observe().cover~=nil and 35 or observe().aimavoid~=nil and 30 or observe().idlemin and 26 or observe().playwait and 14 or 10))
    for _,entry in ipairs(addon.options) do
        assert(entry.label and not labels[entry.key])
        labels[entry.key]=entry
        if entry.type=="number" then
            assert(entry.step==(entry.key=="lookwait" and 100 or 1) and entry.default>=entry.min and entry.default<=entry.max)
        else assert(entry.type=="toggle" and type(entry.default)=="boolean") end
    end
    assert(labels.distance.default==92 and labels.frequency.default==100)
    local ini="volume=22\ndistance=1.10\nfrequency=1.2\nwave=false"
    io.open=function(path,mode)
        if mode=="rb" and path:match("EousSettings%.ini$") then
            return {read=function() return ini end,close=function() end}
        end
    end
    pos={0,0,0}
    addon.on_enable(host)
    local o=observe()
    assert(o.volume==0 and not o.look and not o.wave and o.distance==1.25 and o.frequency==1.2)
    local function change(k,v) addon.on_setting(host,k,v) end
    change("distance",80);change("frequency","150");change("volume",78)
    change("volume",0/0);change("distance",0);change("frequency",{});change("invalid",1)
    assert(o.distance==.8 and o.frequency==1.5 and o.volume==78 and not o.invalid)
    local function step(n)
        for i=1,n do addon.on_update(host,1/60);assert(pet and pet.visible) end
    end
    key=1;step(1);key=0
    local _,s,nodes=observe()
    assert(pet.scale[nodes.fx_ring]>.0001)
    change("effects",false);step(1);assert(pet.scale[nodes.fx_ring]==.0001)
    change("effects",true);step(1);assert(pet.scale[nodes.fx_ring]>.0001)
    step(650);assert(s.orbit)
    change("orbit",false);step(1);assert(not s.orbit and s.lapSpeed==0)
    for _,k in ipairs({"play","sleep","wave","look"}) do
        change(k,false);assert(o[k]==false);change(k,true);assert(o[k]==true)
    end
    ini="volume=11\ndistance=.95\nfrequency=.8"
    change("use_ini",true)
    assert(o.volume==11 and o.distance==.95 and o.frequency==.8)
    change("volume",30);assert(o.volume==11)
    change("use_ini",false);assert(o.volume==30 and not o.orbit)
    host.settings.volume=49;change("volume",nil);assert(o.volume==49)
    addon.on_disable(host);change("volume",0);assert(o.volume==49)
    addon.on_enable(host);assert(observe().volume==49 and observe().orbit)
    addon.on_disable(host)
    assert(created==destroyed)
end

function test_merged_menu(addon,observe)
    local saved={volume=41,look=false}
    local host={settings=saved}
    local ids,values={},{}
    local prefix="eous_companion."
    local rejected,unavailable
    local calls=0
    ModOptionsMenu={
        register_option=function(id,spec)
            if id==rejected then error("unsupported control") end
            ids[id]=spec
            if values[id]==nil then values[id]=spec.default end
            return true
        end,
        get=function(id)
            calls=calls+1
            if unavailable then error("menu busy") end
            return values[id]
        end
    }
    addon.on_enable(host)
    local count=0
    for id,spec in pairs(ids) do
        assert(spec.mod_id=="mods/eous/companion" and spec.mod==addon.name and spec.label)
        if observe().playwait then
            assert(spec.description and spec.description~=spec.label)
            assert(not spec.label:find("耍") and not spec.label:find("盹"))
        end
        if spec.type=="slider" then assert(spec.step>0 and spec.min and spec.max)
        else assert(spec.type=="toggle" and type(spec.default)=="boolean") end
        count=count+1
    end
    assert(count==(observe().summonkey and 42 or observe().personality~=nil and 40 or observe().emotions~=nil and 38 or observe().cover~=nil and 35 or observe().aimavoid~=nil and 30 or observe().idlemin and 26 or observe().playwait and 14 or 10) and #addon.options==0 and ids[prefix.."volume"].default==41)
    assert(ids[prefix.."look"].default==false and ids[prefix.."distance"].type=="slider")
    local function tick()
        for i=1,12 do addon.on_update(host,1/60) end
    end
    values[prefix.."distance"]=127
    values[prefix.."volume"]=0
    values[prefix.."play"]=false
    values[prefix.."frequency"]=135
    values[prefix.."lookwait"]=2300
    values[prefix.."playwait"]=12
    values[prefix.."orbitwait"]=35
    values[prefix.."sleepwait"]=120
    values[prefix.."randomidle"]=false
    values[prefix.."idlemin"]=3
    values[prefix.."idlemax"]=11
    values[prefix.."idlerate"]=175
    values[prefix.."stretch"]=false
    values[prefix.."emotions"]=false
    values[prefix.."recovery"]=8
    values[prefix.."boredwait"]=35
    tick()
    local o=observe()
    assert(o.distance==1.27 and o.volume==0 and not o.play and o.frequency==1.35)
    if o.playwait then assert(o.lookwait==2.3 and o.playwait==12 and o.orbitwait==35 and o.sleepwait==120) end
    if o.recovery then assert(not o.emotions and o.recovery==8 and o.boredwait==35) end
    if o.idlemin then assert(not o.randomidle and o.idlemin==3 and o.idlemax==11 and o.idlerate==1.75 and not o.stretch) end
    if o.personality then
        values[prefix.."personality"]=1;tick()
        assert(o.idlerate==2 and o.frequency==1.5 and o.volume==0 and not o.randomidle)
        values[prefix.."use_ini"]=true;tick();assert(o.personality==0 and o.volume==11)
        values[prefix.."use_ini"]=false;tick();assert(o.personality==1 and o.frequency==1.5)
        values[prefix.."personality"]=0;tick();assert(o.frequency==1.35 and o.idlerate==1.75)
    end
    unavailable=true;tick();assert(o.distance==1.27 and o.volume==0)
    unavailable=false
    values[prefix.."use_ini"]=true;tick();assert(o.volume==11)
    values[prefix.."use_ini"]=false;tick();assert(o.volume==0)
    addon.on_disable(host)
    local before=calls;tick();assert(calls==before)
    rejected=prefix.."look"
    addon.on_enable(host)
    assert(#addon.options==1 and addon.options[1].key=="look" and observe().volume==0)
    addon.on_setting(host,"look",true);assert(observe().look)
    addon.on_disable(host)
    ModOptionsMenu=nil
    addon.on_enable(host);assert(#addon.options==count and observe().volume==41)
    addon.on_disable(host)
end

function test_random_idle(addon,observe)
    local host={settings={idlemin=1,idlemax=1,idlerate=200,
        play=false,orbit=false,sleep=false,scan=false,tilt=false,rub=false,
        yawn=false,stretch=false,twitch=false,spin=false,bounce=true}}
    local function tick(n)
        for i=1,n do addon.on_update(host,1/60);assert(pet and pet.visible) end
    end
    pos={0,0,0}
    io=nil
    addon.on_enable(host)
    key=1;tick(1);key=0
    local _,s=observe()
    for i=1,240 do
        tick(1)
        if pet.p[3]>.07 then break end
    end
    assert(s.gesture and s.gesture.name=="bounce" and pet.p[3]>.07)
    health=0;tick(1)
    assert(not s.gesture and pet.p[3]<.01 and s.face=="dead")
    addon.on_disable(host)
    health=10
    assert(created==destroyed)
end

function test_behavior(addon,mode)
    local host={settings={randomidle=false},log=function(e) if e:find("Eous: error",1,true) then table.insert(errors,e) end end}
    local rays,travel,hops=0,0,0
    PhysicsWorld.raycast=function(w,p,d,len,closest,types,statics)
        assert(w==world and closest=="closest" and types=="types" and statics=="statics")
        if d[3]==-1 then
            if mode=="void" then return false end
            return true,Vector3(p[1],p[2],0)
        end
        rays=rays+1
        if mode=="error" then error("probe unavailable") end
        return mode=="wall"
    end
    addon.on_enable(host)
    for i=1,1210 do
        key=i==1 and 1 or 0
        local old=pet and pet.p
        addon.on_update(host,1/60)
        assert(not errors[1],errors[1])
        assert(pet and pet.visible)
        if i>350 and old[3]<.04 and pet.p[3]>=.04 then hops=hops+1 end
        if i>780 then
            local dx,dy=pet.p[1]-old[1],pet.p[2]-old[2]
            travel=travel+math.sqrt(dx*dx+dy*dy)
        end
    end
    assert(hops==2,"hops "..hops)
    if mode=="open" then assert(travel>4 and travel<6.4,travel)
    else assert(travel<.001,travel) end
    if mode~="void" then assert(rays>0) end
    addon.on_disable(host)
    assert(not pet and created==destroyed)
end

function test_audio(addon,version)
    local ns="mods/eous/companion"
    local uploaded,played,events={},{},{}
    local stops,releases,ready,fail,volume=0,0,false,false,55
    local host={log=function(e) if e:find("Eous: error",1,true) then table.insert(errors,e) end end}
    HD2Data={on=function(name,cb)
        events[name]=cb; return {unsubscribe=function() events[name]=nil end}
    end}
    MDL3={audio={
        api=version,
        define_format=function(n,f) return n==ns and #f==68 end,
        pool=function(n,t) return n==ns and t.voice==1 end,
        upload=function(n,k,s)
            if n~=ns or #s<100 or uploaded[k] then return false end
            uploaded[k]=true; return true
        end,
        ready=function(n,k) return ready and n==ns and uploaded[k] end,
        play=function(n,k,o)
            if fail then error("device unavailable") end
            if n~=ns or not uploaded[k] or o.volume~=volume or o.role~="voice" then return false end
            if version==2 then
                if not o.spatial or (pet and o.unit~=pet) or (not pet and not o.pos) then return false end
            elseif o.spatial or o.unit or o.pos then return false end
            played[#played+1]=k
            if version==1 then return true end
            return #played
        end,
        stop=function(n,r) if n==ns and r=="voice" then stops=stops+1 end end,
        release=function(n) if n==ns then releases=releases+1; uploaded={} end end
    }}
    local function step(n)
        for i=1,n do addon.on_update(host,1/60); assert(not errors[1],errors[1]) end
    end
    local function expect(a,b,c,d)
        local k=played[#played]
        assert(k and (k==a or k==b or k==c or k==d),"expected "..a.." or "..tostring(b).." got "..tostring(k))
    end
    local function toggle() key=1; step(1); key=0; step(9) end
    addon.on_enable(host)
    toggle(); step(28); assert(pet and #played==0)
    local count=0;for _ in pairs(uploaded) do count=count+1 end;assert(count==22)
    ready=true;step(10);expect("v01","v02")
    if addon.on_setting then
        local before=stops
        addon.on_setting(host,"volume",0)
        assert(stops==before+1)
        volume=39
        addon.on_setting(host,"volume",volume)
    end
    local first=played[1]
    toggle();expect("v03","v26");assert(not pet and stops>0)
    step(120);toggle();expect("v01","v02");assert(first~=played[#played])
    step(150);health=9;step(2);expect("v07","v20")
    local total=#played
    step(180);health=8;step(2);assert(#played==total)
    events.explosion({position={x=0,y=0,z=0}});step(2);expect("v23","v16","v14","v17")
    for i=1,190 do pos[2]=-i/10;step(1) end
    expect("v18","v10","q")
    step(630);assert(({v04=true,v09=true,q=true,giggle=true})[played[#played]])
    step(3060);expect("v12","v13")
    pos[1]=3;step(2);expect("v14","v17")
    health=0;step(2);expect("v24","v25")
    step(100);assert(not pet)
    health=10;step(2);expect("v11","v05","giggle")
    if addon.version:match("^1%.10%.") or addon.version:match("^1%.9%.") then
        addon.on_setting(host,"play",false)
        local heard={}
        for i=1,4 do
            step(600)
            local before=#played
            events.explosion({position={x=pos[1],y=pos[2],z=pos[3]}})
            step(2)
            assert(#played==before+1 and not heard[played[#played]],table.concat(played,","))
            heard[played[#played]]=true
        end
    end
    local previous=stops
    world=2;step(2);assert(stops>previous and pet.world==2)
    total=#played;fail=true;toggle();step(60);assert(not pet and #played==total)
    toggle();step(60);assert(pet and #played==total)
    addon.on_disable(host);addon.on_disable(host)
    assert(releases==1 and not next(uploaded) and created==destroyed)
    io={open=function(_,mode)
        if mode=="r" or mode=="rb" then return {read=function() return tostring(volume) end,close=function() end} end
    end}
    fail=false;volume=0
    addon.on_enable(host);toggle();step(60);assert(pet and not next(uploaded) and #played==total)
    addon.on_disable(host)
    volume=32;addon.on_enable(host);toggle();step(60);expect("v01","v02")
    assert(#played==total+1);addon.on_disable(host)
    if addon.version=="0.8.0" or addon.version=="1.0.0" or addon.on_setting then
        io.open=function(path,mode)
            if mode~="rb" then return end
            local text=path:match("EousSettings%.ini$") and "volume="..volume or "32"
            return {read=function() return text end,close=function() end}
        end
        volume=0;addon.on_enable(host);toggle();step(60)
        assert(#played==total+1 and not next(uploaded));addon.on_disable(host)
        volume=78;addon.on_enable(host);toggle();step(60);expect("v01","v02")
        assert(#played==total+2);addon.on_disable(host)
    end
end

function test_avoidance(addon,observe,keepVisible)
    local host={}
    pos={0,0,0}
    local function tick() addon.on_update(host,1/60) end
    local wall=false
    PhysicsWorld.raycast=function(w,p,d)
        if d[3]==-1 then return true,Vector3(p[1],p[2],0) end
        return wall
    end
    addon.on_enable(host)
    key=1;tick();key=0
    local cfg,s=observe()
    local original=pet
    assert(cfg.wallavoid and cfg.personalspace and cfg.cameraavoid and cfg.aimavoid)
    HD2Data={aim=function() return {camera={x=s.x,y=s.y,z=.34}} end}
    tick();assert(pet.visible==keepVisible)
    addon.on_setting(host,"cameraavoid",false)
    tick();assert(pet.visible)
    s.x,s.y,s.z,s.speed,s.route=0,.86,0,0,{}
    HD2Data.aim=function() return {aiming=true,camera={x=0,y=-1,z=1},forward={x=0,y=1,z=0}} end
    wall=true
    if keepVisible then
        for i=1,60 do tick();assert(pet.visible and pet==original and s.x==0) end
        HD2Data.aim=function() return {aiming=true,camera={x=0,y=-1,z=.4},forward={x=0,y=1,z=0}} end
    end
    tick();assert(pet.visible==keepVisible)
    wall=false
    for i=1,60 do tick() end
    assert(pet.visible and pet==original and math.abs(s.x)>.49)
    HD2Data.aim=function() error("unavailable") end
    for i=1,15 do tick() end
    assert(not s.aiming and pet.visible)
    HD2Data=nil
    addon.on_disable(host)
    assert(created==destroyed)
end


function test_combat(addon,observe)
    local events={}
    HD2Data={on=function(k,fn)
        events[k]=fn
        return {unsubscribe=function() events[k]=nil end}
    end}
    local host={settings={volume=0}}
    local function tick(n)
        for i=1,n do addon.on_update(host,1/60) end
    end
    local function state() local _,s=observe();return s end
    pos={0,0,0};health=100
    addon.on_enable(host)
    key=1;tick(1);key=0;tick(60)
    local s=state()
    local near={x=0,y=0,z=0}
    events.explosion({position={x="bad"}})
    events.strike_started({kind="eagle",position=near})
    events.strike_started({kind="barrage",center={x=90,y=0,z=0}})
    assert(not s.combat)
    events.strike_started({kind="barrage",center=near})
    tick(12);assert(s.combat=="skywatch")
    events.explosion({position=near})
    tick(10);assert(s.combat=="cover")
    local ends=s.untilTime
    events.explosion({position=near})
    assert(s.untilTime==ends)
    local oldBlast,oldStrike=events.explosion,events.strike_started
    addon.on_setting(host,"cover",false)
    assert(not s.reaction)
    tick(130);oldBlast({position=near});assert(not s.reaction)
    addon.on_setting(host,"skywatch",false)
    oldStrike({kind="orbital",position=near});assert(not s.reaction)
    health=90;tick(1);assert(s.combat=="concern")
    addon.on_setting(host,"concern",false)
    health=80;tick(1);assert(not s.reaction)
    local x,y=s.x,s.y
    health=0;tick(1)
    local start=pet.angles[1]
    local field=GameSession.game_object_field
    GameSession.game_object_field=function(session,id,k)
        if k=="fZtqDaaa" then return -1 end
        return field(session,id,k)
    end
    tick(40)
    assert(pet.angles[1]>start+1 and s.x==x and s.y==y)
    tick(55);assert(not pet)
    GameSession.game_object_field=field
    health=100;tick(1);s=state()
    assert(s.returning and s.y>1.8 and s.face=="smile")
    tick(60);assert(not s.returning and s.y<1)
    health=0;tick(2);world=world+1;health=100;tick(1)
    assert(not state().returning and state().face~="smile")
    addon.on_setting(host,"panic",false)
    addon.on_setting(host,"rejoin",false)
    health=0;tick(1);start=pet.angles[1]
    tick(32);assert(pet.angles[1]==start)
    health=100;tick(1)
    assert(not state().returning and state().jump>0 and state().face=="smile")
    addon.on_disable(host)
    assert(not next(events) and created==destroyed)
    HD2Data=nil
end

function test_moods(addon,observe)
    local events={}
    HD2Data={on=function(k,fn)
        events[k]=fn
        return {unsubscribe=function() events[k]=nil end}
    end}
    local host={settings={volume=0,randomidle=false,play=false,orbit=false,
        recovery=2,boredwait=5,sleepwait=15}}
    local function tick(n)
        for i=1,n do addon.on_update(host,1/60) end
        local _,s=observe()
        return s
    end
    pos={0,0,0};health=100
    addon.on_enable(host)
    key=1;tick(1);key=0
    assert(tick(180).mood=="curious")
    assert(tick(180).mood=="bored")
    assert(tick(300).mood=="sleepy")
    events.strike_started({kind="barrage",center={x=0,y=0,z=0}})
    assert(tick(10).mood=="afraid")
    events.explosion({position={x=0,y=0,z=0}})
    health=90
    assert(tick(120).mood=="afraid")
    assert(tick(70).mood=="worried")
    addon.on_setting(host,"emotions",false)
    assert(not tick(1).mood)
    health=85
    local s=tick(2)
    assert(not s.mood and s.face=="worried")
    addon.on_setting(host,"emotions",true)
    health=0;assert(not tick(2).mood)
    health=100;assert(tick(2).mood=="happy")
    key=1;assert(not tick(1));key=0
    assert(not next(events))
    tick(1);key=1;assert(not tick(1).mood);key=0
    addon.on_disable(host)
    assert(created==destroyed)
    HD2Data=nil
end

-- Measure the same fake scene on both versions. Keep the count separate from FPS.
function test_polish(addon,observe,current)
    local host={settings={volume=0,randomidle=false,play=false,orbit=false}}
    local events,subscribed,removed={},0,0
    HD2Data={on=function(k,cb)
        subscribed=subscribed+1
        events[k]=cb
        return {unsubscribe=function() removed=removed+1;events[k]=nil end}
    end}
    local rays=0
    PhysicsWorld.raycast=function(w,p,d)
        rays=rays+1
        if d[3]==-1 then return true,Vector3(p[1],p[2],0) end
        return false
    end
    local function tick(n)
        for i=1,n do addon.on_update(host,1/60) end
        local _,s=observe()
        return s
    end
    pos={0,0,0};health=100
    addon.on_enable(host)
    if current then
        local names={"常用","跟随","战斗","情绪","待机","随机"}
        local counts=observe().personality and {5,5,6,3,9,12} or {4,5,5,3,9,12}
        if addon.options[1].label:find("性能",1,true) then
            names={"性能","常用","跟随","战斗","情绪","待机","随机"}
            counts={12,observe().summonkey and 5 or 3,1,2,3,8,11}
        end
        local row=0
        for i,n in ipairs(names) do
            for j=1,counts[i] do
                row=row+1
                assert(addon.options[row].label:find(n.." · ",1,true)==1)
            end
        end
        assert(row==#addon.options)
    end
    key=1;tick(1);key=0;tick(120)
    rays=0
    tick(600)
    local idle=rays
    rays=0
    for i=1,600 do pos[2]=-i*.05;tick(1) end
    local running=rays
    assert(pet and pet.p[2]<-28)
    if current then
        assert(idle<200 and running<2000)
        local stale=events.explosion
        key=1;tick(1);key=0;tick(1)
        assert(not pet and not next(events))
        key=1;tick(1);key=0
        local s=tick(1)
        local near={position={x=s.x,y=s.y,z=s.z}}
        stale(near)
        assert(not s.combat)
        events.explosion(near)
        assert(s.combat=="cover")
        local t=s.untilTime
        events.explosion(near);assert(s.untilTime==t)
        health=0;tick(2)
        session=session+1;health=100
        assert(not tick(1).returning)
        for i=1,20 do
            key=1;tick(1);key=0;tick(1)
            assert(not pet and not next(events))
            key=1;tick(1);key=0;tick(1)
            assert(pet and pet.visible)
        end
    end
    addon.on_disable(host)
    assert(not next(events) and subscribed==removed and created==destroyed)
    HD2Data=nil
    return idle,running
end

function test_strikes(addon,observe,adaptive,eagles)
    local events,active,log={}, {}, {}
    local polls=0
    local host={settings={volume=0},log=function(msg) log[#log+1]=msg end}
    HD2Data={on=function(k,fn)
        events[k]=fn
        return {unsubscribe=function() events[k]=nil end}
    end,strikes=function() polls=polls+1; return active end}
    local function tick(n)
        for i=1,n do addon.on_update(host,1/60) end
        local _,s=observe()
        return s
    end
    pos={0,0,0};health=100
    addon.on_enable(host)
    key=1;tick(1);key=0
    local s=tick(60)
    local inside=false
    local strike={kind="barrage",center={x=75,y=0},
        contains=function(self,p,m) return inside and m==8 and p.x==s.x end}
    active={{kind="eagle",position=pos},strike}
    tick(60);assert(not s.combat and polls>=(adaptive and 2 or 8) and polls<=(adaptive and 6 or 11))
    inside=true
    tick(14);assert(s.combat=="skywatch")
    local ends=s.untilTime
    strike.in_flight={{lands_in=.4,x=80,y=0},{lands_in=1,x=12,y=0},{lands_in=-.1,x=1,y=0}}
    tick(20);assert(s.untilTime==ends)
    strike.in_flight[2].lands_in=.5
    tick(14);assert(s.combat=="cover")
    ends=s.untilTime
    events.explosion({position={x=s.x+11,y=s.y,z=s.z}})
    tick(60);assert(s.untilTime==ends)
    active={}
    tick(80)
    events.explosion({position={x=s.x+13,y=s.y,z=s.z}})
    assert(s.untilTime==ends)
    events.explosion({position={x=s.x+11,y=s.y,z=s.z}})
    assert(s.untilTime>ends)
    tick(260)
    events.strike_started({kind="orbital",position={x=s.x+28,y=s.y}})
    assert(s.combat=="skywatch")
    local trace=table.concat(log," ")
    for _,source in ipairs({"barrage.area","barrage.in_flight","explosion","orbital.center"}) do
        assert(trace:find(source,1,true),source)
    end
    if eagles then
        tick(380)
        local near={x=s.x+20,y=s.y}
        local far={x=s.x+90,y=s.y}
        local point={kind="eagle",shape="point",position=near,target=far}
        local before=s.untilTime
        events.strike_started(point)
        assert(s.untilTime==before)
        point.position,point.target=far,near
        events.strike_started(point)
        assert(s.combat=="skywatch" and log[#log]:find("eagle.point.center",1,true))
        local untilTime=s.untilTime
        events.strike_started(point)
        assert(s.untilTime==untilTime)
        events.explosion({position={x=s.x+6,y=s.y,z=s.z}})
        assert(s.combat=="cover")
        tick(380)
        local checks=0
        local pattern={kind="eagle",shape="pattern",target=far,contains=function(self,p,m)
            checks=checks+1
            return m==8 and p.x==s.x and p.y==s.y
        end}
        -- Missed start. A distant center still has a nearby wing of bombs.
        active={pattern}
        tick(62)
        assert(s.combat=="skywatch" and checks==1)
        assert(table.concat(log," "):find("eagle.pattern.area",1,true))
        active={}
        tick(380)
        pattern.shape="strafe"
        addon.on_setting(host,"skywatch",false)
        events.strike_started(pattern)
        assert(checks==1)
        addon.on_setting(host,"skywatch",true)
        events.strike_started(pattern)
        assert(s.combat=="skywatch" and checks==2)
        assert(log[#log]:find("eagle.strafe.area",1,true))
    end
    HD2Data.strikes=function() error("unavailable") end
    tick(30);assert(pet and pet.visible)
    addon.on_disable(host)
    assert(not next(events) and created==destroyed)
    HD2Data=nil
end

-- Run on a fresh host per sample so menu, audio and hub hooks cannot leak.
function test_budget(addon,fps,adaptive)
    local polls,events,list,reads,peak=0,{},{},0,0
    local physics,appends,worlds=0,0,0
    local host={settings={volume=0,randomidle=false,play=false,orbit=false}}
    local physicsWorld,mainWorld=World.physics_world,Application.main_world
    World.physics_world=function(w) physics=physics+1;return physicsWorld(w) end
    Application.main_world=function() worlds=worlds+1;return mainWorld() end
    io={open=function(_,mode)
        if mode=="a" then
            appends=appends+1
            return {write=function()end,close=function()end}
        end
    end}
    local opts={}
    ModOptionsMenu={
        register_option=function(id,spec) opts[id]=spec.default;return true end,
        get=function(id) reads=reads+1;return opts[id] end
    }
    HD2Data={
        on=function(k,fn) events[k]=fn;return {unsubscribe=function()events[k]=nil end} end,
        strikes=function() polls=polls+1;return list end
    }
    local function run(n)
        polls=0
        for i=1,n do
            local before,oldPhysics=reads,physics
            addon.on_update(host,1/fps)
            key=0
            peak=math.max(peak,reads-before)
            if adaptive then assert(physics-oldPhysics<=1) end
        end
        return polls
    end
    addon.on_enable(host)
    assert(run(fps)==0)
    key=1
    local quiet=run(10*fps)
    assert(pet and pet.visible)
    local shot={kind="barrage",center={x=80,y=0},in_flight={{lands_in=.5,x=80,y=0}}}
    local eagle={kind="eagle",shape="pattern",target={x=80,y=0}}
    list={shot,eagle}
    events.strike_started(shot)
    events.strike_started(eagle)
    local busy=run(10*fps)
    list={{kind="orbital",position={x=90,y=0,z=0}}}
    if events.strike_ended then events.strike_ended(shot) end
    assert(run(2*fps)>=8)
    list={}
    run(fps)
    local after=run(10*fps)
    if adaptive then
        assert(quiet==10 and busy==50 and after==10 and peak<=8 and appends==0,
            table.concat({quiet,busy,after,peak,appends},","))
    end
    opts["eous_companion.cover"]=false
    opts["eous_companion.skywatch"]=false
    run(fps)
    assert(run(fps)==0)
    opts["eous_companion.cover"]=true
    run(fps)
    key=1
    assert(run(fps)==0 and not pet)
    addon.on_disable(host)
    assert(not next(events))
    if adaptive then assert(appends==1) end
    return quiet,busy,after,peak,physics,appends,worlds
end

function test_personality(addon,observe,fps)
    local events,starts,ends={},0,0
    HD2Data={on=function(k,fn)
        events[k]=fn
        return {unsubscribe=function() events[k]=nil end}
    end}
    local host={settings={volume=0,randomidle=false,orbit=false},log=function(msg)
        if msg:find("encounter start") then starts=starts+1 end
        if msg:find("encounter quiet") then ends=ends+1 end
    end}
    local function change(k,v) addon.on_setting(host,k,v) end
    local function tick(n)
        for i=1,n do addon.on_update(host,1/fps);key=0 end
        local _,s=observe();assert(s and pet and pet.visible);return s
    end
    addon.on_enable(host)
    local o=observe()
    for i=1,5 do
        change("personality",1)
        assert(o.frequency==1.3 and o.idlerate==1.4 and o.socialDelay==.75)
        change("personality",2)
        assert(o.frequency==.75 and o.idlerate==.6 and o.boredwait==30 and o.socialDelay==2)
        change("personality",3)
        assert(o.fearRecovery==8 and math.abs(o.distance-.86)<.0001)
        change("personality",4)
        assert(o.distance==.8 and o.lookwait==.75 and not o.fearRecovery)
        change("personality",0)
        assert(o.distance==.92 and o.lookwait==1.5 and o.volume==0 and not o.orbit and not o.randomidle)
    end
    change("personality",1);change("personality",4.5);change("personality",2.1)
    key=1
    local s=tick(7*fps)
    assert(s.anchor.played and o.personality==1)
    change("personality",2)
    assert(select(2,observe())==s)
    events.entity_damaged({enemy=true,local_attacker=false})
    events.entity_died({enemy=false,local_killer=true})
    events.player_fired({local_player=true,shots=4})
    assert(not s.engagedUntil)
    events.entity_damaged({enemy=true,local_attacker=true})
    tick(1);assert(s.face=="startle" and not s.anchor.playStart)
    for i=1,100 do events.entity_died({enemy=true,local_killer=true}) end
    tick(9*fps)
    assert(s.engagedUntil and s.idle==0 and starts==1)
    events.player_fired({local_player=true,shots=1})
    tick(9*fps)
    assert(s.engagedUntil and ends==0)
    tick(fps+2);assert(not s.engagedUntil and ends==1 and s.face=="smile")
    events.entity_died({enemy=true,local_killer=true})
    events.explosion({position={x=s.x,y=s.y,z=s.z}})
    tick(1);assert(s.combat=="cover" and starts==2)
    local stale=events.entity_died
    change("encounter",false);tick(1)
    stale({enemy=true,local_killer=true})
    assert(not s.engagedUntil and not events.player_fired and events.explosion)
    change("encounter",true);tick(1)
    assert(events.entity_damaged and not s.engagedUntil)
    addon.on_disable(host)
    assert(not next(events))
end

function test_actions(addon,observe,fps)
    local values,hooks,ids,reads={},{},{},0
    local prefix="eous_companion.test_"
    local host={settings={randomidle=false,volume=0,spin=false}}
    local function set(id,value)
        values[id]=value
        if hooks[id] then hooks[id](value) end
        return true
    end
    ModOptionsMenu={
        register_option=function(id,spec)
            if values[id]==nil then values[id]=spec.default end
            ids[#ids+1]=spec.label
            return true
        end,
        get=function(id) reads=reads+1;return values[id] end,
        set=set,
        on_change=function(id,cb) hooks[id]=cb;cb(values[id]);return true end
    }
    local function tick(n)
        for i=1,n do
            local before=reads
            addon.on_update(host,1/fps)
            key=0
            assert(reads-before<=8)
        end
        local _,s=observe()
        return s
    end
    values[prefix.."scan"]=true
    addon.on_enable(host)
    local full=hooks[prefix.."all"]~=nil
    assert(#ids==(observe().summonkey and 83 or full and 81 or 48) and not tick(fps) and not values[prefix.."scan"])
    for i=1,12 do assert(ids[i]:find("性能",1,true)==1) end
    for _,k in ipairs({"scan","tilt","yawn","stretch","rub","bounce","spin","twitch"}) do
        local id=prefix..k
        set(id,true)
        assert(values[id]==false)
        local s=tick(fps*4)
        assert(s.preview and s.gesture.name==k and not s.orbit,k)
        local u=s.preview.u
        tick(fps/2);assert(s.preview.u~=u,k)
    end
    set(prefix.."twitch",true)
    assert(not tick(1).preview)
    set(prefix.."spin",true)
    tick(fps)
    pos[1]=.003
    assert(tick(1).preview)
    pos[1]=.09
    assert(not tick(1).preview)
    assert(not observe().spin and not observe().randomidle)
    if full then
        local seen={}
        local function checkMenu()
            local n=0
            for id in pairs(hooks) do n=n+1;assert(not values[id]) end
            assert(n==41)
        end
        checkMenu()
        set(prefix.."all",true)
        local current=pet
        local orbited=false
        for i=1,fps*108 do
            local s=tick(1)
            assert(pet==current and not s.dead and not s.combat and s.visible)
            local p=s.preview
            if not p then break end
            seen[p.name]=true
            if p.name=="orbit" and s.orbit then orbited=true end
            if p.name=="panic" then assert(s.face=="dead") end
            if p.name=="cover" and p.u<.9 then assert(s.face=="startle") end
        end
        assert(orbited and not tick(1).preview)
        for id in pairs(hooks) do
            local name=id:sub(#prefix+1)
            if name~="all" and name~="stop" then assert(seen[name],name) end
        end
        set(prefix.."panic",true);assert(tick(2).face=="dead")
        set(prefix.."stop",true);assert(not tick(1).preview and pet==current)
        set(prefix.."all",true);tick(fps);set(prefix.."all",true);assert(not tick(1).preview)
        set(prefix.."voice_dismiss",true);tick(2);pos[2]=.25;assert(not tick(1).preview and pet==current)
        checkMenu()
    end
    local stale=hooks[prefix.."scan"]
    addon.on_disable(host)
    addon.on_enable(host)
    stale(true)
    assert(not tick(fps))
    addon.on_disable(host)
end

function test_voice_actions(addon,api)
    local values,hooks,played={},{},{}
    local stops=0
    local function set(id,v)
        values[id]=v
        if hooks[id] then hooks[id](v) end
    end
    ModOptionsMenu={
        register_option=function(id,spec) values[id]=spec.default;return true end,
        get=function(id) return values[id] end,set=set,
        on_change=function(id,fn) hooks[id]=fn end
    }
    MDL3={audio={api=api,define_format=function()return true end,pool=function()return true end,
        upload=function()return true end,ready=function()return true end,
        play=function(ns,k,opts)
            assert(opts.volume==55 and (api==1 or opts.unit==pet))
            played[#played+1]=k
            return true
        end,stop=function() stops=stops+1 end,release=function() end}}
    local host={}
    local function tick(n)
        for i=1,n do addon.on_update(host,1/60) end
    end
    local function press(k)
        set("eous_companion.test_"..k,true)
        tick(10)
    end
    addon.on_enable(host)
    press("stop");assert(not pet)
    press("voice_dismiss")
    tick(60)
    assert(pet and #played==1 and (played[1]=="v03" or played[1]=="v26"))
    for _,key in ipairs({"summon","revive","dead","wake","alert","hurt","chase","sleep","curious"}) do
        local n=#played
        press("voice_"..key);assert(#played==n+1 and pet,key)
    end
    tick(180)
    assert(#played==11 and played[11]~=played[10])
    local before=stops
    pos[1]=.3;tick(1);assert(stops>before)
    set("eous_companion.volume",0);tick(18);press("voice_summon");tick(200)
    assert(#played==11)
    addon.on_disable(host)
end

function test_action_cues(addon,observe,fps,api)
    local values,hooks,events,played={},{},{},{}
    local frame,stops=0,0
    local host={}
    local function set(id,v)
        values[id]=v
        if hooks[id] then hooks[id](v) end
    end
    ModOptionsMenu={
        register_option=function(id,spec) values[id]=spec.default;return true end,
        get=function(id) return values[id] end,set=set,
        on_change=function(id,fn) hooks[id]=fn end
    }
    HD2Data={on=function(k,fn) events[k]=fn;return {unsubscribe=function() events[k]=nil end} end}
    local function ok() return true end
    MDL3={audio={api=api,define_format=ok,pool=ok,upload=ok,ready=ok,
        play=function(ns,k,opts)
            local _,s=observe()
            local p=s.preview
            played[#played+1]={key=k,frame=frame,name=p and p.name or "live",time=p and s.clock-p.start or 0,
                valid=opts.volume==55 and (api==1 or opts.unit==pet)}
            return true
        end,stop=function() stops=stops+1 end,release=ok}}
    local function tick(n)
        for i=1,n do frame=frame+1;addon.on_update(host,1/fps) end
    end
    local function press(k) set("eous_companion.test_"..k,true) end
    addon.on_enable(host)
    tick(fps)
    press("all");tick(106*fps)
    local clips={play={"v04","v09","q","giggle"},wave={"v18","v10","q"},sleep={"v13","v12"},
        wake={"v14","v17"},cover={"v23","v16","v14","v17"},concern={"v20","v07"},
        panic={"v25","v24"},rejoin={"v11","v05","giggle"}}
    local delays={.05,.1,.25,.4,.1,.1,0,.1}
    assert(#played==18,#played)
    for i,name in ipairs({"play","wave","sleep","wake","cover","concern","panic","rejoin"}) do
        local entry=played[i]
        assert(entry.name==name and entry.valid and entry.time>=delays[i] and entry.time<=delays[i]+1.1/fps,name)
        local found=false
        for _,clip in ipairs(clips[name]) do if entry.key==clip then found=true end end
        assert(found,name)
    end
    press("cover");tick(11*fps)
    assert(#played==20 and played[20].frame-played[19].frame>=6*fps-1)
    press("wave");tick(math.ceil(.2*fps));assert(#played==21)
    local before=stops
    pos[1]=.2;tick(1);assert(stops>before)
    press("wake");tick(math.floor(.2*fps));press("stop");tick(fps);assert(#played==21)
    press("cover");tick(math.ceil(.2*fps))
    local _,s=observe()
    events.explosion({position={x=s.x,y=s.y,z=s.z}})
    tick(1)
    assert(#played==23 and not s.preview and s.combat=="cover")
    tick(3*fps);events.explosion({position={x=s.x,y=s.y,z=s.z}})
    tick(1);assert(#played==23)
    set("eous_companion.volume",0);tick(fps)
    press("panic");tick(3*fps);assert(#played==23)
    addon.on_disable(host)
    return played
end

-- Drive the actual addon, including losing the actor before a death callback.
function test_map_lifetime(addon,observe,fps,kind,guest)
    local cfg=({
        hole={since(addon,17,0) and "a83587cbff25c79e" or "4caa534edab20521",since(addon,17,0) and "bpelutm" or "cb7furn"},
        ship={"f5f3207ca1b3a5d6","aln7rij"},
        factory={"a57ae2a703c02899","3xhihfu"}
    })[kind]
    local events,epoch,online,state,listed,loaded={},1,true,0,true,true
    local owner=guest and "host" or "me"
    local host={settings={volume=0,autoguide=true},log=function(msg)
        assert(not msg:find("Eous: error",1,true),msg)
    end}
    HD2Data={mission=function()
        if not online then error("hub loading") end
        return {epoch=epoch,in_mission=true}
    end,on=function(k,fn)
        events[k]=fn
        return {unsubscribe=function() events[k]=nil end}
    end}
    local function mesh(x) return {name=cfg[1],p={x,0,0}} end
    local a,b,c=mesh(30),mesh(33),mesh(100)
    World.units_by_resource=function(_,id)
        if id=="4d1c334d294dfa97" then return {"actor"} end
        if id==cfg[1] then return loaded and {a,b,c} or {b,c} end
        return {}
    end
    Unit.alive=function(u) return u~=nil end
    Unit.num_meshes=function() return 1 end
    Unit.mesh=function(u) return u end
    Mesh={visibility=function() return true end}
    Network.object_info=function(alias)
        if alias==cfg[2] then return {fields={{id="8bbeb160"},{id="82830aed"},{id="ed74b77c"},{id="9ddf0683"}}} end
    end
    GameSession.game_session_host=function() return owner end
    GameSession.objects_owned_by=function(_,who)
        local ids=who=="me" and {1,2} or {}
        if who==owner then ids[#ids+1]=501;ids[#ids+1]=502 end
        if listed and who==owner then ids[#ids+1]=500 end
        return ids
    end
    local is,field=GameSession.game_object_is_type,GameSession.game_object_field
    GameSession.game_object_owner=function(_,id) return id>=500 and owner or "me" end
    GameSession.game_object_is_type=function(ss,id,k)
        if id>=500 then return k==cfg[2] end
        return is(ss,id,k)
    end
    GameSession.game_object_field=function(ss,id,k)
        if id<500 then return field(ss,id,k) end
        if k=="position" then return id==500 and a.p or id==501 and b.p or c.p end
        if k=="state" then return id==500 and state or 0 end
        if k=="disabled" then return false end
    end
    local function tick(seconds)
        for i=1,math.ceil(seconds*fps) do addon.on_update(host,1/fps);key=0 end
        local _,s=observe()
        return s
    end
    local function expect(x,label,seconds)
        local s=tick(seconds or 3)
        assert(s and s.goal and s.goal.x==x,kind.." "..label.." got "..tostring(s and s.goal and s.goal.x))
    end

    addon.on_enable(host)
    key=1
    state=2
    expect(33,"join after destruction without notification",13)
    epoch=2;state=0
    expect(30,"initial",13)
    state=2
    expect(33,"destroyed",1)
    -- No health==0 frame, just a missing player and a rebuilt avatar.
    listed=false;peer="";tick(.5);peer="me"
    expect(33,"unexpected rebuild",13)
    key=1;tick(1);assert(not pet)
    listed=true;state=0;tick(3)
    key=1;expect(33,"dismiss and stale live state",13)
    health=0;tick(3);health=10;pos[1]=98
    expect(100,"reinforcement chooses nearest",13)
    pos[1]=0;online=false;tick(3);online=true
    expect(33,"hub restored",13)
    local oldEpoch=epoch
    epoch=nil;tick(.3);epoch=oldEpoch
    session=8;owner=guest and "other_host" or "me"
    expect(33,"missing epoch, session change and owner migration")
    local oldGameSession=Network.game_session
    Network.game_session=function() error("temporary transport error") end
    tick(.3);Network.game_session=oldGameSession
    expect(33,"automatic recovery after transport error",5)
    addon.on_setting(host,"autoguide",false)
    assert(not tick(1).goal)
    addon.on_setting(host,"autoguide",true)
    expect(33,"guidance off and on")
    local previous=HD2Data
    HD2Data={mission=previous.mission,on=previous.on}
    expect(33,"replaced hub, unchanged map")
    addon.on_disable();tick(0)
    addon.on_enable(host);key=1;expect(33,"reactivated without Lua reload",4)
    -- Repeat the transition while dismissed, before a mesh is available.
    epoch=3;state=0;loaded=false;listed=false;tick(3)
    key=1;tick(1);assert(not pet)
    listed=true;state=2
    tick(5);listed=false;loaded=true
    key=1;expect(33,"unobserved teammate kill",13)
    loaded=false;tick(123);loaded=true
    expect(33,"streamed back")
    epoch=4;state=0;listed=true;expect(30,"same coordinates next map",14)
    addon.on_disable()
    assert(not next(events))
end

function test_port_controls(addon,observe,fps)
    local down,reads,events={},0,{}
    Keyboard={button_id=function(k)return k end,button=function(k)
        if k=="f9" then reads=reads+1 end
        return down[k]
    end}
    local host={settings={volume=0},log=function(m)assert(not m:find("scout retry",1,true),m)end}
    HD2Data={mission=function()return {in_mission=true,epoch=11}end,
        on=function(k,f)events[k]=f;return {unsubscribe=function()events[k]=nil end}end}
    local hole={name="a83587cbff25c79e",bits="0001110000011111",p={0,80,1}}
    World.units_by_resource=function(_,id)
        if id=="4d1c334d294dfa97" then return {"actor"} end
        return id==hole.name and {hole} or {}
    end
    Unit.alive=function(u)return u~=nil end
    Unit.num_meshes=function(u)return #u.bits end
    Unit.mesh=function(u,i)return u.bits:sub(i,i)end
    Mesh={visibility=function(b)return b=="1" end}
    local function tick(n)
        for i=1,n do addon.on_update(host,1/fps) end
        local _,s=observe()
        return s
    end
    local function press(k) down[k]=true;tick(4);down[k]=false;return tick(1) end
    addon.on_enable(host)
    assert(press("f8") and not tick(fps).goal)
    addon.on_setting(host,"summonkey",6)
    assert(press("f8") and not press("f6") and press("f6"))
    press("f9")
    tick(12*fps)
    events.entity_damaged({enemy=true,local_attacker=true})
    local s=tick(fps)
    assert(s.goal and s.engagedUntil and s.leading and s.y>4)
    assert(not press("f9").goal)
    addon.on_setting(host,"autoguide",true)
    reads=0
    assert(press("f9").goal and reads==0)
    hole.bits="1110001111100000"
    assert(not tick(5*fps).goal)
    addon.on_disable()
end
