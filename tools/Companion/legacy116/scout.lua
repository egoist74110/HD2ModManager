-- Retain plain coordinates only. Unloading a unit does not prove destruction.
local scout={}
do
local E=stingray or _G
local U,W,I,V=E.Unit,E.World,E.IdString64,E.Vector3
local targets={
    {"hole","2e454bd4d24eb04a"},{"hole","3b3327050e8c2c23"},
    {"hole","4caa534edab20521"},{"hole","a83587cbff25c79e"},
    {"hole","d6a27adb179ad4ff"},{"factory","a2a86454f67fbc47"},
    {"factory","a57ae2a703c02899"},{"ship","f5f3207ca1b3a5d6"},
    {"probe","22c5179731f8e503"},{"drill","7d8498cc8b90135b"},
    -- HUDdle 0.9.3 model observations. These do not establish the current step.
    {"landing_zone_no_lights","01f7cbd8f74ffcae","observe"},
    {"landing_zone_optional","6518266a4837f788","observe"},
    {"landing_zone","7d8876ea6f29b7f6","observe"},
    {"extraction_secondary","7a3f213c2f58b5fa","observe"},
    {"extraction_secondary","f6dbfef0b94f41b2","observe"},
    {"drop_off","6ef13a2eaca2f67a","observe"},
    {"drop_off","e6d3a961347be4e3","observe"},
    {"footage","9117bf8b035c9618","observe"},
    {"footage","b6e76076e5c6fe44","observe"},
    {"cargo_container","db59777f0abaf6af","observe"},
    {"invasionship","8fda04d2d85e87ae","observe"},
    {"invasionship_overship","baf9dbd86b22270a","observe"},
    {"il_harvester","bb2984b9b83ebfd1","observe"}
}
for _,entry in ipairs(objectives.sites) do targets[#targets+1]=entry end
local function write(s,msg)
    if not scout.diagnostic then return end
    local stamp=""
    if os and os.date then
        local ok,v=pcall(os.date,"%H:%M:%S")
        if ok and type(v)=="string" then stamp=" local="..v end
    end
    local line=string.format("v%s t=%.1f %s%s",buildVersion,s.clock,msg,stamp)
    if io and io.open and os and os.getenv then
        local path=os.getenv("APPDATA")
        local f=path and io.open(path.."/Arrowhead/Helldivers2/EousScout.log","a")
        if f then
            local ok,result=pcall(f.write,f,line,"\n")
            pcall(f.close,f)
            if ok and result then return end
        end
    end
    if s.scoutLog then pcall(s.scoutLog,"Eous scout "..line) end
end

local function position(x,y,z)
    return string.format("%.1f,%.1f,%.1f",x,y,z)
end

function scout.report(s,mode,x,y,z)
    if not scout.diagnostic or s.scoutState~="mission" then return end
    if mode==s.loggedMode and s.clock<(s.nextReport or 0) then return end
    s.loggedMode,s.nextReport=mode,s.clock+2
    write(s,string.format("guide=%s state=%s pet=%s gap=%.2f target=%s",
        mode,mode=="off" and "follow" or s.guideState or "pending",
        position(s.x,s.y,s.z),math.sqrt((s.x-x)^2+(s.y-y)^2+(s.z-z)^2),
        s.goal and s.goal.key or "none").." floor="..(s.floorReason or "idle"))
end

-- Event matches are diagnostic only. Routing uses current snapshots and stable visual evidence. Coordinates
-- are rounded exactly as mesh keys are. Do not guess another nearby hole.
local function eventKey(kind,x,y,z)
    if kind=="hole" or kind=="shrieker_nest" or kind=="stalker_lair" then
        return "event:"..kind.."@"..position(x,y,z)
    end
end

function scout.hole(s,event)
    local p=event.position
    if not p or not p.x or not p.y or not p.z then return end
    local kind=event.hole=="shrieker" and "shrieker_nest"
        or event.hole=="stalker" and "stalker_lair" or "hole"
    local key=eventKey(kind,p.x,p.y,p.z)
    s.destroyedSites=s.destroyedSites or {}
    if s.destroyedSites[key] then return end
    s.destroyedSites[key]=true
    local match
    for _,o in pairs(s.scoutSeen or {}) do
        if eventKey(o.kind,o.x,o.y,o.z)==key then
            o.eventSeen=true
            match=o.key
        end
    end
    write(s,string.format("bughole_destroyed pos=%s owned=%s match=%s kind=%s",
        position(p.x,p.y,p.z),tostring(event.owned),match or "pending",kind))
end

local function look(u)
    if not E.Mesh or not E.Mesh.visibility or not U.num_meshes or not U.mesh then return "unavailable" end
    local bits={}
    for i=1,math.min(24,U.num_meshes(u)) do
        local mesh=U.mesh(u,i)
        if not mesh then return "unknown" end
        local visible=E.Mesh.visibility(mesh)
        if type(visible)~="boolean" then return "unknown" end
        bits[i]=visible and "1" or "0"
    end
    return #bits>0 and table.concat(bits) or "empty"
end

local function animation(u)
    if U.has_animation_state_machine and U.animation_get_state and U.has_animation_state_machine(u) then
        local a,b,c,d=U.animation_get_state(u)
        if a~=nil then return tostring(a)..","..tostring(b)..","..tostring(c)..","..tostring(d) end
    end
end
local function read(world,id)
    local units=W.units_by_resource(world,I.from_hex(id))
    if type(units)~="table" then error("no list") end
    local rows={}
    for _,u in pairs(units) do
        if U.alive(u) and I.to_hex(U.name_hash(u)):lower():sub(-16)==id then
            local x,y,z=V.to_elements(U.world_position(u,1))
            if math.abs(x)<1e6 and math.abs(y)<1e6 and math.abs(z)<1e6 then
                local ok,bits=pcall(look,u)
                local good,anim=pcall(animation,u)
                rows[#rows+1]={x=x,y=y,z=z,anim=good and anim or nil,bits=ok and bits or "error"}
            end
        end
    end
    return rows
end

-- The Data Hub mission epoch owns the ledger. No pet, avatar, or world
-- reference is required to keep receiving destruction notifications.
local ledger,source,subscription
local function readMission(data)
    if type(data)~="table" or type(data.mission)~="function" then return end
    local ok,m=pcall(data.mission)
    if ok and type(m)=="table" and m.in_mission==true
        and (type(m.epoch)=="number" or type(m.epoch)=="string") then return m.epoch end
end

local function enter(epoch,log)
    if not ledger or ledger.scoutEpoch~=epoch then
        ledger={clock=0,scoutEpoch=epoch,scoutState="mission",scoutSeen={},siteMemory={},
            records={},destroyedSites={},scoutDue=10,scoutLog=log}
        write(ledger,"mission epoch="..tostring(epoch).." warmup=10")
    end
    return ledger
end

local function activeSession(N,G)
    local id=N and N.game_session and N.game_session()
    if id and id~=0 and G and G.in_session and G.in_session(id) then return id end
end

local function clearSession(s)
    if not s then return end
    s.session,s.host,s.networkSites,s.observeDue,s.networkRetry=nil,nil,nil,nil,nil
    s.candidate,s.area,s.attached,s.refresh=nil,nil,nil,nil
    s.scoutSeen={}
end

function scout.detach()
    clearSession(ledger)
    local old=subscription
    subscription,source=nil,nil
    if old then pcall(old.unsubscribe,old) end
end

local function subscribe(data,log)
    if data~=source then scout.detach() end
    if subscription or type(data.on)~="function" then return end
    source=data
    local token
    local ok,sub=pcall(data.on,"bughole_destroyed",function(e)
        if source~=data or not token or subscription~=token or type(e)~="table" then return end
        local epoch=readMission(data)
        if not epoch or (e.mission~=nil and tostring(e.mission)~=tostring(epoch)) then return end
        local state=enter(epoch,log)
        local good,err=pcall(scout.hole,state,e)
        if not good then write(state,"hole event error "..tostring(err)) end
    end,{owner="mods/eous/companion",id="mission_hole"})
    if ok and type(sub)=="table" then token,subscription=sub,sub end
end

-- Advance network discovery even when the player is dead or the pet is dismissed.
-- Only the short-lived query cache is session-specific.
function scout.advance(data,dt,log)
    local epoch=readMission(data)
    if not epoch then
        if source and source~=data then scout.detach() end
        if ledger and ledger.session then clearSession(ledger) end
        return
    end
    local s=enter(epoch,log)
    s.clock=s.clock+dt
    s.scoutLog=log
    if source~=data or (not subscription and s.clock>=(s.subscribeDue or 0)) then
        s.subscribeDue=s.clock+1
        subscribe(data,log)
    end
    local N,G=E.Network or Network,E.GameSession or GameSession
    local ok,session=pcall(activeSession,N,G)
    if not ok or not session then
        if s.session then clearSession(s) end
        return
    end
    if s.session~=session then
        clearSession(s)
        s.session=session
    end
    if s.clock>=(s.observeDue or 0) and s.clock>=(s.networkRetry or 0) and G.game_session_host then
        local valid,host=pcall(G.game_session_host,session)
        if valid and host and host~="" then
            if s.host and s.host~=host then clearSession(s) end
            s.session,s.host=session,host
        end
    end
    if s.clock>=(s.networkRetry or 0) then
        local ok,err=pcall(objectives.pump,s)
        if not ok then
            -- A schema retry inside a valid session must not keep resetting
            -- consecutive visual observations or retain an old network lock.
            s.networkSites,s.networkRetry=nil,s.clock+2
            s.refresh=objectives.withHistory(s,{})
            write(s,"objective API unavailable "..tostring(err))
        end
    end
    if s.networkSites and s.clock>=(s.observeDue or 0) then
        s.observeDue=s.clock+.5
        local changes={}
        local rows=objectives.collect(s,changes,scout.diagnostic)
        s.refresh=rows
        if #changes>0 then
            write(s,"observe epoch="..tostring(epoch).."\n  "..table.concat(changes,"\n  "))
        end
    end
    return s
end

function scout.tick(s,world,x,y,z)
    if not s.attached then
        s.candidate,s.area,s.attached=nil,nil,true
        if s.lastScan then
            s.scoutDue=0
            s.scoutSeen={}
        end
    end
    if s.clock<(s.scoutDue or 0) then
        if s.refresh and s.lastScan then
            local rows=s.refresh
            local target,_,area,why=objectives.select(rows,s.scoutSeen,x,y,z,s.lastScan,s.area,s.candidate,s.siteMemory)
            if target~=s.candidate then write(s,"retarget "..(target and target.key or "none").." reason="..why) end
            s.candidate,s.area=target,area
        end
        s.refresh=nil
        return
    end
    s.refresh=nil
    s.scoutDue=s.clock+2
    local lines,failed,counts={},{},{hole=0,factory=0,ship=0,probe=0,drill=0}
    local start=os and os.clock and os.clock()
    local rowsById=objectives.collect(s,lines,scout.diagnostic)
    s.observeDue=s.clock+.5
    local n=s.networkSites
    if scout.diagnostic and n then
        if not n.reported and #n.checks==5 then
            lines[#lines+1]="build8 "..table.concat(n.checks," ")
            n.reported=#n.checks==5
        end
        for _,key in ipairs(n.removed) do lines[#lines+1]="unlisted "..key end
        n.removed={}
    end
    for _,spec in ipairs(targets) do
        local kind,id=spec[1],spec[2]
        local valid,rows=pcall(read,world,id)
        if not valid then
            failed[id]=true
            lines[#lines+1]="query failed "..id.." "..tostring(rows)
        else
            for _,r in ipairs(rows) do
                local key=id.."@"..position(r.x,r.y,r.z)
                local o=s.scoutSeen[key]
                local change=not o and "found" or o.miss>0 and "returned" or o.bits~=r.bits and "appearance"
                if not o then o=r; o.key,o.kind,o.id=key,kind,id; s.scoutSeen[key]=o end
                local d=math.sqrt((x-r.x)^2+(y-r.y)^2+(z-r.z)^2)
                if change then
                    lines[#lines+1]=string.format("%s %s %s d=%.1f mesh=%s",change,kind,key,d,r.bits)
                end
                if o.last~=s.clock then
                    o.rule=spec[3]
                    objectives.observeSite(s,o,r,s.clock,rowsById)
                    o.bits,o.miss,o.last,o.anim=r.bits,0,s.clock,r.anim
                elseif o.bits~=r.bits or o.anim~=r.anim then
                    o.uncertain,o.appearance=true,nil
                end
                o.eventSeen=s.destroyedSites[eventKey(kind,o.x,o.y,o.z)]
                if not o.eventSeen and not o.rubble then
                    counts[kind]=(counts[kind] or 0)+1
                end
            end
        end
    end
    for key,o in pairs(s.scoutSeen) do
        if o.last~=s.clock then
            o.miss=o.miss+1
            if o.miss==2 and not failed[o.id] then
                lines[#lines+1]=string.format("missing %s %s d=%.1f",o.kind,key,
                    math.sqrt((x-o.x)^2+(y-o.y)^2+(z-o.z)^2))
            end
            if s.clock-o.last>120 then s.scoutSeen[key]=nil end
        end
    end
    s.lastScan=s.clock
    local nearest,dist,area,why=objectives.select(rowsById,s.scoutSeen,x,y,z,s.clock,s.area,s.candidate,s.siteMemory)
    s.area=area
    s.candidate=nearest
    if not scout.diagnostic then return end
    local total,ended,blocked,entities=0,0,0,0
    local snapshot=s.clock>=(s.snapshotDue or 0)
    if snapshot then s.snapshotDue=s.clock+30 end
    for _,o in pairs(rowsById) do
        if o.entity then entities=entities+1
        else
            total=total+1
            if o.closed then ended=ended+1 elseif o.blocked then blocked=blocked+1 end
        end
        if snapshot then
            lines[#lines+1]=string.format("snapshot %s pos=%s state=%s hidden=%s active=%s blocked=%s%s",
                o.key,o.x and position(o.x,o.y,o.z) or "none",tostring(o.state),tostring(o.hidden),tostring(o.active),tostring(o.blocked),o.extra or "")
        end
    end
    local ms=start and (os.clock()-start)*1000 or -1
    local summary=string.format("player=%s hole=%d factory=%d ship=%d probe=%d drill=%d candidate=%s scan_ms=%.2f",
        position(x,y,z),counts.hole,counts.factory,counts.ship,counts.probe,counts.drill,
        nearest and string.format("%s@%.1fm",nearest.key,dist) or "none",ms)
    summary=summary.." kind="..(nearest and nearest.kind or "none").." schemas="..(s.networkSites and #s.networkSites.types or 0)
    summary=summary..string.format(" role=%s owned=%d pending=%d objectives=%d ended=%d blocked=%d",
        n and n.role or "unknown",n and n.owned or 0,n and n.queue and #n.queue or 0,total,ended,blocked)
    summary=summary..string.format(" members=%d remote=%d peer_errors=%d",
        n and n.members or 0,n and n.remote or 0,n and n.failed or 0)
    local remembered=0
    for _ in pairs(s.records) do remembered=remembered+1 end
    summary=summary.." epoch="..tostring(s.scoutEpoch).." records="..remembered
    summary=summary.." entities="..entities.." reason="..why.." area="..(area and area.key or "none")
    write(s,summary..(#lines>0 and "\n  "..table.concat(lines,"\n  ") or ""))
end
end
