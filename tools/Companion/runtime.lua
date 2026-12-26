local E = stingray or _G
local V,Q,U,W,A,I = E.Vector3,E.Quaternion,E.Unit,E.World,E.Application,E.IdString64
local pet, wanted, manualGuide
local requestedPreview,buttonSession
local addon = {name="伊埃斯 · Eous Companion",version=buildVersion,author="Eous Companion"}
-- Keep the most recent diagnostic lines without touching the filesystem
-- from gameplay callbacks. The loader can still receive live diagnostics.
local last,hostContext
local lines,head,size={},1,0
local function status(msg)
    if last==msg then return end
    last=msg
    if hostContext and hostContext.log then pcall(hostContext.log,"Eous: "..msg) end
    lines[head]=msg
    head=head%128+1
    size=math.min(size+1,128)
end

local function flushLog()
    if size==0 or not io or not io.open then return end
    local ordered={}
    for i=1,size do ordered[i]=lines[(head-size+i-2)%128+1] end
    local file=io.open(os.getenv("APPDATA").."/Arrowhead/Helldivers2/EousCompanion.log","a")
    if file then
        pcall(file.write,file,table.concat(ordered,"\n"),"\n")
        file:close()
    end
    lines,head,size={},1,0
end

local voice
local function call(fn,...)
    if not fn then return end
    local ok,v=pcall(fn,...)
    if ok then return v end
end

-- Optional MDL3 Data Hub events. Do not infer extraction from mission end.
local hub,subscriptions=nil,{}
local generation=0
local function detach()
    if not hub and #subscriptions==0 then return end
    generation=generation+1
    for _,sub in ipairs(subscriptions) do call(sub.unsubscribe,sub) end
    hub,subscriptions=nil,{}
end

local function rangeTo(s,p,planar)
    if type(p)~="table" then return math.huge end
    local x,y,z=tonumber(p.x),tonumber(p.y),tonumber(p.z)
    if not x or not y or (not planar and not z) then return math.huge end
    local dz=planar and 0 or z-s.z
    return math.sqrt((x-s.x)^2+(y-s.y)^2+dz^2)
end

local function respond(s,kind,source,meters)
    if kind=="skywatch" and s.clock<(s.nextWatch or 0) then return end
    if not combat(s,kind,"startle",kind=="cover" and .95 or 1.65) then return end
    if kind=="skywatch" then s.nextWatch=s.clock+6 end
    voice.say("alert",s)
    local d=meters and meters<math.huge and string.format("%.1fm",meters) or "area"
    status(string.format("reaction %s %s %s t=%.1f",kind,source,d,s.clock))
end

-- A barrage can move after the initial beacon. Data Hub flight coordinates
-- and strike envelopes are horizontal. Do not substitute the launch origin.
local function relevant(e)
    if type(e)~="table" then return false end
    local remaining=tonumber(e.time_left)
    if remaining and remaining<=0 then return false end
    return (e.kind=="barrage" and (settings.cover or settings.skywatch))
        or ((e.kind=="orbital" or e.kind=="eagle") and settings.skywatch)
end

local function strike(s,e)
    if e.kind=="barrage" and settings.cover and type(e.in_flight)=="table" then
        for _,shot in ipairs(e.in_flight) do
            local eta=type(shot)=="table" and tonumber(shot.lands_in)
            if eta and eta>=0 and eta<=.65 then
                local near=rangeTo(s,shot,true)
                if near<=16 then
                    respond(s,"cover","barrage.in_flight",near)
                    return
                end
            end
        end
    end
    if not settings.skywatch or s.clock<(s.nextWatch or 0) then return end
    -- Eagle position is the aircraft. Only target and the Hub envelope
    -- describe the attack. No per-bomb ETA is available for Eagle runs.
    local p,source=nil,e.kind
    if e.kind=="barrage" then p=e.center
    elseif e.kind=="eagle" then
        p=e.target
        if e.shape=="point" then source="eagle.point"
        elseif e.shape=="pattern" then source="eagle.pattern"
        elseif e.shape=="strafe" then source="eagle.strafe" end
    else p=e.position end
    local d=rangeTo(s,p,true)
    if d<=30 then
        respond(s,"skywatch",source..".center",d)
    elseif e.contains then
        local probe=s.strikeProbe or {}
        s.strikeProbe=probe
        probe.x,probe.y,probe.z=s.x,s.y,s.z
        if call(e.contains,e,probe,8)==true then respond(s,"skywatch",source..".area",d) end
    end
end

local function pollStrikes(s,data)
    if not (settings.cover or settings.skywatch) or type(data)~="table"
        or type(data.strikes)~="function" then
        s.nextPoll,s.fastUntil=nil,nil
        return
    end
    if s.clock+1e-6<(s.nextPoll or 0) then return end
    local active=call(data.strikes)
    local fast=false
    if type(active)=="table" then
        for _,e in ipairs(active) do
            if relevant(e) then
                fast=true
                strike(s,e)
            end
        end
    end
    -- Start can precede publication of the first snapshot. Allow a short
    -- grace period, then trust the shared list (also handles missing ends).
    if fast then s.fastUntil=nil end
    s.lastPoll=s.clock
    s.nextPoll=s.clock+((fast or s.clock<(s.fastUntil or 0)) and .2 or 1)
end

-- Hub 0.7.5 has no documented encounter edge. Enemy damage/kill
-- establishes contact. Gunfire alone can only extend an existing encounter.
local function contact(s)
    if not s.engagedUntil then
        s.alertUntil,s.relaxedUntil=s.clock+.85,nil
        s.idle=0
        status(string.format("encounter start t=%.1f",s.clock))
    end
    s.engagedUntil=s.clock+10
end

local function listen()
    local data=rawget(_G,"HD2Data")
    if hub==data then return end
    detach()
    if type(data)~="table" or type(data.on)~="function" then return end
    hub=data
    local current=generation
    local function watch(event)
        local sub=call(data.on,event,function(e)
            local s=pet
            if current~=generation or hub~=data or not wanted or not s or s.dead or type(e)~="table" then return end
            if event=="explosion" then
                local d=rangeTo(s,e.position,false)
                if d<=12 then respond(s,"cover","explosion",d) end
            elseif event=="entity_damaged" or event=="entity_died" then
                if e.enemy==true and ((event=="entity_damaged" and e.local_attacker==true)
                    or (event=="entity_died" and e.local_killer==true)) then contact(s) end
            elseif event=="player_fired" then
                if s.engagedUntil and e.local_player==true and (tonumber(e.shots) or 0)>0 then contact(s) end
            elseif event=="strike_ended" then
                if e.kind=="barrage" or e.kind=="orbital" or e.kind=="eagle" then s.fastUntil=nil end
            elseif relevant(e) then
                -- Handle immediately. Multiple starts in one frame share a poll.
                s.fastUntil=s.clock+.6
                s.nextPoll=math.min(s.nextPoll or 0,(s.lastPoll or -1)+.2)
                strike(s,e)
            end
        end,{owner="mods/eous/companion",id="reaction_"..event})
        if type(sub)=="table" then subscriptions[#subscriptions+1]=sub end
    end
    if settings.cover then watch("explosion") end
    if settings.cover or settings.skywatch then
        watch("strike_started")
        watch("strike_ended")
    end
    if settings.encounter then
        watch("entity_damaged")
        watch("entity_died")
        watch("player_fired")
    end
end

local function emitEffect(name,value)
    local s=pet
    local scale=(settings.effects or (s.preview and s.preview.category=="特效")) and math.max(.0001,value) or .0001
    if s.fx[name]~=scale then
        U.set_local_scale(s.unit,nodes[name],V(scale,scale,scale))
        s.fx[name]=scale
    end
end
local function showFace(s,display)
    display=display or s
    local nextFace=expression(display)
    s.fx=s.fx or {}
    effects(display,nextFace,emitEffect)
    if nextFace==s.face then return end
    if s.face then
        U.set_local_scale(s.unit,nodes["face_"..s.face],V(.0001,.0001,.0001))
        U.set_local_scale(s.unit,nodes["face_"..nextFace],V(1,1,1))
        s.face=nextFace
        return
    end
    for name,slot in pairs(nodes) do
        if name:sub(1,5)=="face_" then
            local scale=name=="face_"..nextFace and 1 or .0001
            U.set_local_scale(s.unit,slot,V(scale,scale,scale))
        end
    end
    s.face=nextFace
end

local summonButton,guideButton={},{}
local function active(v) return v==true or (tonumber(v) or 0)>.5 end
local function hotkey(button,name)
    local k=E.Keyboard or Keyboard
    if not k then status("keyboard unavailable"); return false end
    if k~=button.device or name~=button.name then
        button.device,button.name=k,name
        button.alt=k[name]
        button.code=call(k.button_index,name:lower()) or call(k.button_id,name:lower()) or button.alt
        if not button.code then status(name.." unavailable") end
    end
    local key=button.code
    if not key then return false end
    local down=active(call(k.button,key)) or active(call(k.pressed,key))
    if not down and button.alt and button.alt~=key then down=active(call(k.pressed,button.alt)) end
    local hit=down and not button.held
    button.held=down
    return hit
end

-- Only query objects owned by the local peer. Never write network state.
local function player(world)
    local N,G = E.Network or Network,E.GameSession or GameSession
    if not N or not G then status("network API unavailable"); return end
    local session=N.game_session()
    if not session or session==0 or not G.in_session(session) then status("waiting for session"); return end
    local me=N.peer_id()
    if not me or me=="" then status("waiting for peer"); return end
    local owner
    for _,id in pairs(G.objects_owned_by(session,me) or {}) do
        if G.game_object_exists(session,id) and G.game_object_is_type(session,id,"un6y1d")
            and G.game_object_owner(session,id)==me then
            if owner and owner~=id then status("ambiguous player"); return end
            owner=id
        end
    end
    if not owner then status("waiting for player"); return end
    local id=G.game_object_field(session,owner,"fZtqDaaa")
    if not id or id<0 or id>=32767 or not G.game_object_exists(session,id)
        or G.game_object_owner(session,id)~=me then status("waiting for avatar"); return end
    if not (G.game_object_is_type(session,id,"gl7xl2w") or G.game_object_is_type(session,id,"Gv1GRtER")) then status("unknown avatar type"); return end
    local hp=G.game_object_field(session,id,"health")
    if not hp then return end
    if hp<=0 then return nil,session,nil,nil,nil,nil,hp end
    -- Session coordinates identify the local actor. Follow its rendered scene root.
    local actor
    if pet and pet.world==world and pet.id==id and pet.session==session and pet.actor
        and U.alive(pet.actor) and U.has_animation_state_machine(pet.actor) then
        actor=pet.actor
    else
        local net=call(G.game_object_field,session,id,"position")
        local nx,ny,nz
        if net then nx,ny,nz=V.to_elements(net) end
        local first,second,count=math.huge,math.huge,0
        local candidates=W.units_by_resource(world,I.from_hex("4d1c334d294dfa97")) or {}
        for _,u in pairs(candidates) do
            if U.alive(u) and U.has_animation_state_machine(u) then
                count=count+1
                local x,y,z=V.to_elements(U.world_position(u,1))
                local d=nx and math.sqrt((x-nx)^2+(y-ny)^2+(z-nz)^2) or 0
                if d<first then second,first,actor=first,d,u
                elseif d<second then second=d end
            end
        end
        if not actor then status("waiting for scene avatar"); return end
        if count>1 and (not nx or first>1.6 or second-first<.7) then
            status("ambiguous scene avatars"); return
        end
        status(string.format("scene actors=%d network offset=%.2f",count,first))
    end
    local x,y,z=V.to_elements(U.world_position(actor,1))
    if math.abs(x)<1e6 and math.abs(y)<1e6 and math.abs(z)<1e6 then return id,session,x,y,z,actor,hp end
    status("invalid scene position")
end

local function ours(u)
    return U.alive(u) and I.to_hex(U.name_hash(u)):lower():sub(-16)==unitHex
end

local function clear()
    local old=pet
    pet=nil
    if not old then return end
    voice.stop()
    local live=A.main_world()==old.world
    if not live and A.worlds then
        for _,world in pairs(A.worlds()) do if world==old.world then live=true end end
    end
    if live and ours(old.unit) then
        call(U.set_unit_visibility,old.unit,false)
        W.destroy_unit(old.world,old.unit)
    end
end

-- Engine handles are only valid for this update. Query lazily on the
-- first actual ray, never retain a physics handle across frame boundaries.
local frameWorld,framePhysics
local function rayAPI()
    return E.PhysicsWorld or rawget(_G,"PhysicsWorld")
end
local function physics()
    if framePhysics==nil then framePhysics=call(W.physics_world or (rawget(_G,"World") or {}).physics_world,frameWorld) or false end
    return framePhysics
end
local function surface(x,y,z,tx,ty,guide)
    local api=rayAPI()
    if not api or not api.raycast then return nil,nil,"no-ray-api" end
    local pw=physics()
    if not pw then return nil,nil,"no-world" end
    local valid,hit,point=pcall(api.raycast,pw,V(x,y,z+(guide and 6 or .6)),V(0,0,-1),guide and 12 or 1.6,
        "closest","types","statics")
    if valid and hit and point then
        local ok,_,_,height=pcall(V.to_elements,point)
        if not ok or type(height)~="number" or not (math.abs(height-z)<=6) then return nil,true,"bad-hit" end
        if guide then return height end
        if math.abs(height-z)>=.95 then return nil,true end
        if tx then
            -- Test ahead at body height. Only the optional lap needs clearance.
            local tested,blocked=pcall(api.raycast,pw,V(x,y,height+.31),V(tx,ty,0),
                .39,"closest","types","statics")
            if not tested or blocked then return nil end
        end
        return height
    end
    if valid and not hit then return nil,true,"no-hit" end
    return nil,nil,valid and "no-point" or "ray-error"
end

local function clearPath(x,y,z,dx,dy,length)
    local api=rayAPI()
    if not api or not api.raycast then return end
    local pw=physics()
    if not pw then return end
    local ok,hit=pcall(api.raycast,pw,V(x,y,z+.39),V(dx,dy,0),length,
        "closest","types","statics")
    if ok then return not hit end
end

local function rotateJoint(name,axis,angle)
    local dir
    if type(axis)=="table" then dir=V(axis[1],axis[2],axis[3])
    elseif type(axis)=="number" then dir=V(math.cos(axis),math.sin(axis),0)
    else dir=V(1,0,0) end
    U.set_local_rotation(pet.unit,nodes[name],Q.axis_angle(dir,angle))
end
local function applyPose(s)
    local dz=pose(s,rotateJoint)
    U.set_local_position(s.unit,1,V(s.x,s.y,s.z+dz))
    U.set_local_rotation(s.unit,1,Q.axis_angle(V(0,0,1),displayYaw(s)))
end

local respawn
local seed=(call(os and os.time) or 137)%2147483646+1
local mission,scoutRetry
local function update(dt)
    dt=math.min(.12,math.max(0,dt))
    local data=rawget(_G,"HD2Data")
    if scout then
        if scoutRetry then scoutRetry=math.max(0,scoutRetry-dt) end
        if not scoutRetry or scoutRetry==0 then
            local ok,result=pcall(scout.advance,data,dt,hostContext and hostContext.log)
            if ok then mission=result
            else
                mission,scoutRetry=nil,1
                status("scout retry "..tostring(result))
            end
        end
    end
    local request=requestedPreview
    requestedPreview=nil
    if request and request[1]~="stop" then wanted=true end
    if hotkey(summonButton,settings.summonName) then
        wanted=not wanted
        manualGuide=false
        status(settings.summonName..(wanted and " summon" or " dismiss"))
        if not wanted and pet then
            local old=pet
            clear()
            if not old.dead then voice.say("dismiss",old) end
        end
    end
    if not wanted then respawn=nil; clear(); detach(); return end
    if not settings.autoguide and hotkey(guideButton,"F9") then
        manualGuide=not manualGuide
        status(manualGuide and "F9 guide on" or "F9 guide off")
    end
    listen()
    local world=A.main_world()
    if not world then respawn=nil; clear(); status("waiting for world"); return end
    local playerOk,id,session,x,y,z,actor,hp=pcall(player,world)
    if not playerOk then
        status("waiting for player data "..tostring(id))
        clear()
        return
    end
    if not session and (respawn or (pet and pet.dead)) then
        local n=E.Network or Network
        session=n and call(n.game_session)
    end
    if respawn and (respawn.world~=world or respawn.session~=session) then respawn=nil end
    if pet and pet.world==world and pet.session==session and ours(pet.unit)
        and ((hp and hp<=0) or (pet.dead and not id)) then
        if not pet.dead then
            respawn={session=session,world=world}
            voice.say("dead",pet)
        end
        mourn(pet,dt)
        if pet.dead<=1.5 then
            showFace(pet)
            applyPose(pet)
            W.update_unit(world,pet.unit)
            return
        end
    end
    if pet and pet.dead then clear() end
    if pet and (pet.world~=world or pet.session~=session or pet.id~=id or pet.actor~=actor or not ours(pet.unit)) then clear() end
    if not id then return end
    frameWorld=world
    if not pet then
        local resource=I.from_hex(unitHex)
        if not A.can_get("unit",resource) then status("unit unavailable "..unitHex); return end
        local a,b,c,d=Q.to_elements(U.world_rotation(actor,1))
        local fx,fy=2*(a*b-c*d),1-2*(a*a+c*c)
        local len=math.sqrt(fx*fx+fy*fy)
        if len>.01 then fx,fy=fx/len,fy/len else fx,fy=0,1 end
        local sx,sy=x+1.25*fx+.68*fy,y+1.25*fy-.68*fx
        local sz=z
        if respawn then
            local rx,ry,rz=returnPoint(x,y,z,fx,fy,surface,clearPath)
            if rx then sx,sy,sz=rx,ry,rz end
        end
        local yaw=math.atan2(x-sx,sy-y)
        local u=W.spawn_unit(world,resource,V(sx,sy,sz),Q.axis_angle(V(0,0,1),yaw))
        if not u then status("spawn returned nil"); return end
        seed=(seed*48271)%2147483647
        pet={unit=u,world=world,session=session,id=id,actor=actor,x=sx,y=sy,z=sz,yaw=yaw,seed=seed,
             speed=0,phase=0,clock=0,idle=0,brake=0,jump=0}
        assert(ours(u),"unexpected unit identity")
        U.set_unit_visibility(u,false)
        local count=U.num_scene_graph_items(u)
        assert(count==nodeCount,"unexpected rig "..tostring(count).." expected "..nodeCount)
        U.disable_physics(u)
    end
    if respawn then
        voice.say("revive",pet)
        react(pet,"smile",1.6)
        pet.returning=settings.rejoin
        if not pet.returning then pet.jump=.38 end
        pet.celebrate=true
    elseif pet.hp and hp<pet.hp then
        if combat(pet,"concern",hp<pet.hp-20 and "angry" or "worried",1.15) then
            voice.say("hurt",pet)
        end
    end
    respawn=nil
    pet.hp=hp
    if pet.returning and (not settings.rejoin or pet.clock>1.2 or
        distance(pet.x-x,pet.y-y)<settings.distance+.13) then pet.returning=nil end
    if pet.celebrate and not pet.returning and pet.jump<=0 then pet.jump=.38; pet.celebrate=nil end
    pet.clock=pet.clock+dt
    local idle,wake=pet.idle,pet.wake or 0
    local guiding=settings.autoguide or manualGuide
    pet.candidate,pet.area=nil,nil
    if mission and mission.session==session and (guiding or scout.diagnostic) then
        if pet.scoutMap~=mission then
            pet.scoutMap=mission
            mission.attached=nil
        end
        local ok,err=pcall(scout.tick,mission,world,x,y,z)
        if ok then
            pet.candidate,pet.area=mission.candidate,mission.area
            pet.scoutState,pet.scoutLog=mission.scoutState,mission.scoutLog
        else
            mission.attached=nil
            mission,scoutRetry=nil,1
            status("scout retry "..tostring(err))
        end
    end
    pet.goal=guiding and pet.candidate or nil
    local mode=settings.autoguide and "auto" or manualGuide and "F9" or "off"
    if mode~=pet.guideMode then
        if guiding and not pet.preview and not reacting(pet) and not pet.returning then
            pet.jump=.38
            voice.say("curious",pet)
        end
        pet.guideMode=mode
    end
    pollStrikes(pet,data)
    if pet.engagedUntil and pet.clock>=pet.engagedUntil and not reacting(pet) then
        pet.engagedUntil,pet.alertUntil=nil,nil
        pet.relaxedUntil=pet.clock+1.25
        status(string.format("encounter quiet t=%.1f",pet.clock))
    end
    local view
    if (settings.aimavoid or settings.cameraavoid) and type(data)=="table" then view=call(data.aim) end
    local previous=pet.preview
    if request then previewGesture(pet,request,x,y,z) end
    advance(pet,dt,x,y,z,surface,surface,view,clearPath)
    if mission and scout.diagnostic then pcall(scout.report,pet,mode,x,y,z) end
    if pet.callPlayer then pet.callPlayer=nil; voice.say("curious",pet) end
    local preview=pet.preview
    if previous~=preview and previous and previous.voice then voice.stopPreview() end
    if preview and preview.voice and not preview.spoken and pet.speed<.1 and
        pet.clock-preview.start>=(preview.cueOffset or 0) then
        -- One chance per cycle. Only action previews share the six-second
        -- repeat limit; selecting a new action always starts with its cue.
        preview.spoken=true
        if not preview.nextCue or pet.clock>=preview.nextCue then
            if preview.cueOffset then preview.nextCue=pet.clock+6 end
            voice.say(preview.voice,pet,true)
        end
    end
    if settings.sleep and idle<settings.sleepwait and pet.idle>=settings.sleepwait then voice.say("sleep",pet)
    elseif wake==0 and pet.wake>0 then voice.say("wake",pet)
    end
    local a=pet.anchor
    if a and a.playStart and not a.spoken and playTime(pet)>0 then
        a.spoken=true
        voice.say("curious",pet)
    end
    pet.running=pet.speed>3.6 and ((pet.running or 0)+dt) or 0
    if settings.wave and pet.running>=1.8 and pet.running-dt<1.8 then voice.say("chase",pet) end
    local u=pet.unit
    local display=preview and previewPose(pet,surface,clearPath) or pet
    showFace(pet,display)
    applyPose(display)
    W.update_unit(world,u)
    if pet.visible~=(not pet.hidden) then
        pet.visible=not pet.hidden
        U.set_unit_visibility(u,pet.visible)
    end
    if pet.visible and not pet.shown then
        pet.shown=true
        if not pet.celebrate and not preview then voice.say("summon",pet) end
        status("visibility enabled")
    end
    if not pet.checked and pet.clock>.2 then
        local rx,ry,rz=V.to_elements(U.world_position(u,1))
        local mx,my,mz=V.to_elements(U.world_position(u,meshNode))
        status(string.format("player %.2f %.2f %.2f root %.2f %.2f %.2f mesh %.2f %.2f %.2f",
            x,y,z,rx,ry,rz,mx,my,mz))
        pet.checked=true
    end
end

local function readSetting(name)
    local ok,data=pcall(function()
        local f=io.open(os.getenv("APPDATA").."/Arrowhead/Helldivers2/"..name,"rb")
        if not f then return end
        local success,value=pcall(f.read,f,8193)
        f:close()
        if success and value and #value<=8192 then return value end
    end)
    if ok then return data end
end

-- MDL3 owns its saved values. The portable INI is never rewritten by the menu.
local function readOptions()
    return settingsFrom(readSetting("EousSettings.ini"),readSetting("EousVolume.txt"))
end
local fileValues=readOptions()
local specs={
    {"summonkey","召唤键（1–8 对应 F1–F8，9–11 对应 F10–F12）",1,11,1},
    {"autoguide","自动寻路（关闭时按 F9）"},
    {"personality","性格（0 默认 1 活泼 2 安静 3 胆小 4 黏人）",0,4,1},
    {"volume","语音音量",0,100,1},
    {"distance","跟随距离（厘米）",80,130,100},
    {"frequency","互动频率（%）",67,150,100},
    {"look","抬头看你"},{"lookwait","抬头等待（毫秒）",500,10000,1000,100},
    {"play","待机双跳"},{"playwait","双跳等待（秒）",2,60,1},
    {"orbit","平地绕圈"},{"orbitwait","绕圈等待（秒）",3,90,1},
    {"sleep","睡觉与惊醒"},{"sleepwait","入睡等待（秒）",10,300,1},
    {"wave","追赶挥手"},{"effects","提示特效"},
    {"emotions","情绪变化"},{"recovery","情绪恢复（秒）",1,15,1},
    {"boredwait","无聊等待（秒）",5,120,1},
    {"randomidle","随机待机"},{"idlemin","最短休息（秒）",1,60,1},
    {"idlemax","最长休息（秒）",1,60,1},{"idlerate","随机动作频率（%）",50,200,100}
}
local help={
    summonkey="默认 F8，按一次召唤，再按收回。F9 留给手动寻路。",
    autoguide="开启后自动带路，不读取 F9。关闭后按 F9 开始或停止带路。",
    personality="调节互动、语音间隔、跟随或受惊恢复。菜单显示基础值，选 0 恢复。",
    volume="设为 0 立即静音，其他值从下一声生效。",
    distance="数值越大，跟随时离你越远。",
    frequency="只影响双跳和绕圈。数值越大，等待越短。",
    look="停下后，伊埃斯会抬头看你。",
    lookwait="从停稳开始计时，1000 毫秒等于 1 秒。",
    play="停留时连续跳两次，并发出好奇的声音。",
    playwait="从停稳开始计时，互动频率为 100% 时按此值触发。",
    orbit="每次停留最多绕一圈，前方有障碍时跳过。",
    orbitwait="从停稳开始计时，双跳期间会推迟。",
    sleep="停留过久会睡着，跟上你之前先醒来。",
    sleepwait="不受互动频率影响，睡前时间不足会跳过动作。",
    wave="落后时一边跑一边挥手，并发出声音。",
    effects="显示召唤光圈、星星和睡眠等提示。",
    emotions="根据战斗、追赶和停留改变表情与待机动作偏好。",
    recovery="事件结束后，开心、害怕和担忧逐渐消退。",
    boredwait="停留多久开始无聊。接近睡觉时优先表现困倦。",
    randomidle="在固定动作之间随机做小动作。",
    idlemin="从停稳或上个动作结束开始等待。",
    idlemax="在两个时间之间随机选择，填反会自动交换。",
    idlerate="只影响随机动作。200% 时等待时间减半。",
    use_ini="开启时读取 EousSettings.ini，关闭后恢复菜单值。"
}
for _,g in ipairs(gestures) do
    specs[#specs+1]={g[1],g[3]}
    help[g[1]]=g[4]
end
for _,item in ipairs({
    {"encounter","交战与放松","命中或击杀敌人时警觉，停止交火约 10 秒后放松。需要 Data Hub。"},
    {"cover","近爆护头","12 米内爆炸或 16 米内齐射炮弹即将落地时护头。需要 Data Hub。"},
    {"skywatch","轨道与飞鹰预警","靠近轨道或飞鹰目标，或进入打击范围时张望。需要 Data Hub。"},
    {"concern","受伤担忧","你受伤时伊埃斯会担心，停下时转向你。"},
    {"panic","阵亡后转圈","你阵亡后伊埃斯原地转一圈再消失。"},
    {"rejoin","复活后跑回","复活时从附近安全位置跑回，靠近后跳起。"},
    {"aimavoid","瞄准让路","瞄准线经过身体时侧移，无路时保持可见。需要 Data Hub。"},
    {"cameraavoid","镜头避让","镜头贴近时尝试挪开，受阻时保持可见。需要 Data Hub。"},
    {"personalspace","近身让路","你靠近时，伊埃斯会向空处移动。"},
    {"wallavoid","跟随避障","检查跟随路线前方的静态墙面和落差。"}
}) do
    specs[#specs+1]={item[1],item[2]}
    help[item[1]]=item[3]
end
specs[#specs+1]={"use_ini","仅用文件配置"}
-- Both menu backends use the same ordering, identifiers and saved values.
local groups={
    {"性能","wallavoid","aimavoid","cameraavoid","personalspace","orbit","rejoin","cover","skywatch","encounter","volume","effects","randomidle"},
    {"常用","summonkey","autoguide","personality","distance","use_ini"},
    {"跟随","wave"},
    {"战斗","concern","panic"},
    {"情绪","emotions","recovery","boredwait"},
    {"待机","frequency","look","lookwait","play","playwait","orbitwait","sleep","sleepwait"},
    {"随机","idlemin","idlemax","idlerate"}
}
for _,g in ipairs(gestures) do table.insert(groups[#groups],g[1]) end
local order,section={},{}
local count=0
for _,group in ipairs(groups) do
    for i=2,#group do
        count=count+1
        order[group[i]],section[group[i]]=count,group[1]
    end
end
table.sort(specs,function(a,b) return order[a[1]]<order[b[1]] end)
local optionMap,menuValues={},nil
addon.options={}
addon.description="默认 F8 召唤或收回，F9 开关寻路。自动寻路时释放 F9。"
for i,spec in ipairs(specs) do
    local key,label,low,high,scale=unpack(spec)
    local entry={key=key,label=section[key].." · "..label,type=scale and "number" or "toggle",
        min=low,max=high,step=scale and (spec[6] or 1) or nil,description=help[key]}
    entry.default=scale and math.floor(fileValues[key]*scale+.5) or fileValues[key] or false
    addon.options[i]=entry
    optionMap[key]=spec
end

local function acceptOption(key,value)
    local spec=optionMap[key]
    if not spec then return false end
    if spec[5] then
        if type(value)~="number" and type(value)~="string" then return false end
        local n=tonumber(value)
        if not n or n~=n or n<spec[3] or n>spec[4] then return false end
        if (key=="personality" or key=="summonkey") and n%1~=0 then return false end
        value=math.floor(n+.5)/spec[5]
    elseif type(value)~="boolean" then
        if value==1 or value=="true" then value=true
        elseif value==0 or value=="false" then value=false
        else return false end
    end
    menuValues[key]=value
    return true
end

-- Apply once after merging the unmodified menu/file values. Never write
-- derived parameters back to either source or stack them on the last preset.
local personalities={
    [0]={},
    [1]={frequency=1.30,idlerate=1.40,boredwait=.75,social=.75},
    [2]={frequency=.75,idlerate=.60,boredwait=1.50,social=2},
    [3]={fear=2,distance=-.06,lookwait=.8,frequency=.85},
    [4]={distance=-.12,lookwait=.5,social=.8}
}
local function applyPersonality()
    local p=personalities[settings.personality]
    settings.socialDelay=p.social or 1
    settings.fearRecovery=p.fear and math.min(15,settings.recovery*p.fear) or nil
    if settings.personality==0 then return end
    for key,factor in pairs(p) do
        local spec=optionMap[key]
        if spec then
            local value=settings[key]
            value=key=="distance" and value+factor or value*factor
            settings[key]=math.max(spec[3]/spec[5],math.min(spec[4]/spec[5],value))
        end
    end
end

local function applyOptions()
    local previousAuto=settings.autoguide
    local previousEncounter,previousCover,previousWatch=settings.encounter,settings.cover,settings.skywatch
    for key,base in pairs(fileValues) do
        local value=menuValues[key]
        if menuValues.use_ini or value==nil then value=base end
        settings[key]=value
    end
    applyPersonality()
    settings.summonName="F"..tostring(settings.summonkey>=9 and settings.summonkey+1 or settings.summonkey)
    if previousAuto~=settings.autoguide then manualGuide=false; guideButton={} end
    if previousEncounter~=settings.encounter or previousCover~=settings.cover or previousWatch~=settings.skywatch then
        detach()
        if wanted then listen() end
    end
    if previousEncounter~=settings.encounter then
        if pet then pet.engagedUntil,pet.alertUntil,pet.relaxedUntil=nil,nil,nil end
    end
    if voice and settings.volume==0 then voice.stop() end
    if pet then
        if not settings.emotions then resetMood(pet) end
        if pet.combat and not settings[pet.combat] then
            pet.combat,pet.reaction=nil,nil
        end
        if not settings.orbit then pet.orbit=nil; pet.lapSpeed=0 end
        if not settings.sleep then pet.wake=0 end
        if not settings.wave then pet.lag,pet.wave=0,0 end
    end
end

-- MDL3.6 exposes its merged MOD Settings section through ModOptionsMenu.
-- Registered controls are read through get(); only native options use on_setting.
local nativeOptions=addon.options
local menuApi,registered,pollIn=nil,{},0
local menuCursor=1
local function pollMenu(limit)
    local changed=false
    for i=1,limit do
        local key=nativeOptions[menuCursor].key
        menuCursor=menuCursor%#nativeOptions+1
        local id=registered[key]
        local previous=menuValues[key]
        local value=id and call(menuApi.get,id)
        if value~=nil and acceptOption(key,value) and menuValues[key]~=previous then
            if key=="use_ini" and menuValues.use_ini then fileValues=readOptions() end
            status("menu "..key.."="..tostring(menuValues[key]))
            changed=true
        end
    end
    if changed then applyOptions() end
end

-- MDL merged menu momentary actions. No persistent option or poll slot.
local function registerPreviews(api)
    if type(api.on_change)~="function" or type(api.set)~="function" then return end
    local session={}
    buttonSession=session
    for _,item in ipairs(previews) do
        local g=item
        local id="eous_companion.test_"..g[1]
        local ok=call(api.register_option,id,{
            mod=addon.name,mod_id="mods/eous/companion",type="toggle",default=false,
            label="测试 · "..g[4].." · "..g[3],
            description=g[1]=="all" and "按菜单顺序播放一轮，移动或再次点击停止。"
                or g[1]=="stop" and "退出当前演示，恢复正常跟随。"
                or g[6] and "动作配有拟声，循环时至少间隔 6 秒。再点或移动停止。"
                or "点击循环播放，再点或移动停止。未召唤时自动召唤。"})
        if ok==true then
            local ready=false
            if call(api.get,id) then call(api.set,id,false) end
            call(api.on_change,id,function(value)
                if ready and buttonSession==session and (value==true or value==1 or value=="true") then
                    requestedPreview=g
                    ready=false
                    call(api.set,id,false)
                    ready=true
                end
            end)
            ready=true
        end
    end
end

local function registerMenu()
    local api=rawget(_G,"ModOptionsMenu")
    menuApi,registered,pollIn=nil,{},0
    addon.options={}
    if type(api)=="table" and type(api.register_option)=="function" and type(api.get)=="function" then
        menuApi=api
    end
    for _,entry in ipairs(nativeOptions) do
        local key=entry.key
        local id="eous_companion."..key
        local scale=optionMap[key][5]
        local value=menuValues[key]
        if value==nil then value=fileValues[key] end
        local default=scale and math.floor(value*scale+.5) or value or false
        entry.default=default
        local ok=menuApi and call(menuApi.register_option,id,{
            mod=addon.name,mod_id="mods/eous/companion",label=entry.label,
            type=scale and "slider" or "toggle",default=default,
            min=entry.min,max=entry.max,step=entry.step,
            description=entry.description
        })
        if ok==true then registered[key]=id
        else addon.options[#addon.options+1]=entry end
    end
    if not next(registered) then menuApi=nil end
    status(string.format("options merged=%d native=%d",#nativeOptions-#addon.options,#addon.options))
    menuCursor=1
    if menuApi then pollMenu(#nativeOptions); registerPreviews(menuApi) end
end

function addon.on_setting(host,key,value)
    if not menuValues then return end
    if registered[key] then return end
    if value==nil and type(host)=="table" and type(host.settings)=="table" then
        value=host.settings[key]
    end
    if not acceptOption(key,value) then return end
    if key=="use_ini" and menuValues.use_ini then fileValues=readOptions() end
    applyOptions()
    status("setting "..key.."="..tostring(menuValues[key])..(menuValues.use_ini and " (INI)" or ""))
end

function addon.on_enable(host)
    requestedPreview,buttonSession=nil,nil
    summonButton,guideButton={},{}
    hostContext=host
    manualGuide=false; wanted=false; respawn=nil; clear(); detach()
    if voice then voice.release() end
    fileValues=readOptions()
    menuValues={}
    local saved=type(host)=="table" and host.settings
    if type(saved)=="table" then
        for key in pairs(optionMap) do acceptOption(key,saved[key]) end
    end
    registerMenu()
    applyOptions()
    status(string.format("settings %s volume=%d distance=%.2f frequency=%.2f",
        menuValues.use_ini and "ini" or "merged",settings.volume,settings.distance,settings.frequency))
    voice=newVoice(status)
    status("enabled "..addon.version)
end
function addon.on_disable()
    if scout then scout.detach() end
    mission,scoutRetry=nil,nil
    requestedPreview,buttonSession=nil,nil
    menuValues=nil
    menuApi,registered=nil,{}
    wanted=false; respawn=nil; detach(); clear()
    if voice then voice.release() end
    pcall(flushLog)
    hostContext=nil
end
function addon.on_update(host,dt)
    if menuApi then
        pollIn=pollIn-dt
        if pollIn<=0 then
            -- Spread the same full scan over five slices instead of one spike.
            pollIn=math.max(0,pollIn+.03)
            pollMenu(8)
        end
    end
    local ok,err=pcall(update,dt)
    frameWorld,framePhysics=nil,nil
    if not ok then
        wanted=false
        detach()
        pcall(clear)
        voice.release()
        status("error "..tostring(err))
    else
        local audioOk,why=pcall(voice.tick,math.max(0,dt),A.main_world)
        if not audioOk then status("audio unavailable "..tostring(why)) end
    end
end
return addon
