local scout={}
do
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

local current
local function call(f,...)
    if f then local ok,v=pcall(f,...); if ok then return v end end
end
local function yes(a) return a==true or a==1 end
local function no(a) return a==false or a==0 end
local function reset(s)
    s.candidate,s.area,s.attached,s.nextPick,s.scanAt,s.areaKey=nil,nil,nil,nil,nil,nil
end
function scout.detach()
    if current then reset(current) end
end
function scout.advance(data,dt,log)
    local m=call(data and data.mission)
    if not m or m.in_mission~=true or m.epoch==nil then scout.detach();return end
    if not current or current.scoutEpoch~=m.epoch then
        current={clock=0,scoutEpoch=m.epoch,scoutState="mission",scoutLog=log}
        current.hud=huddle(current,write)
        write(current,"mission epoch="..tostring(m.epoch).." warmup=10 HUDdle=0.9.3")
    end
    local s=current
    s.clock=s.clock+dt
    local E=stingray or _G
    local N,G=E.Network or Network,E.GameSession or GameSession
    local session=call(N and N.game_session)
    local me=call(N and N.peer_id)
    if not session or session==0 or not me or not call(G and G.in_session,session) then
        reset(s);s.session=nil;return
    end
    local host=call(G.game_session_host,session)
    if s.session~=session or s.host~=host then
        reset(s)
        local P=s.hud.PF
        P.wid,P.host_prev,P.host_of,P.read_at=nil,nil,nil,0
        s.hud.HF={marks={}}
    end
    s.session,s.me,s.host,s.guest=session,me,host,host~=nil and host~=me
    if s.clock>=(s.netAt or 0) then
        s.netAt=s.clock+1/60
        s.hud.network()
    end
    return s
end
local function gap(p,q)
    return math.sqrt((p.x-q.x)^2+(p.y-q.y)^2+((p.z or 0)-(q.z or 0))^2)
end
local terminal={gen_collect_data="collect_data",gen_upload_data="upload_data_main",
    gen_oilpump="oil_pump",gen_oil_pickup="oil_pickup",gen_military_uplink="military_uplink",
    gen_radar_station="radar_station",cy_orbital_cannon="orbital_cannon",
    gen_evacuate_civilians="evacuate_civilians_main",cy_shutdown_grinder="grinder",
    cy_destroy_stratagem_blocker="stratagem_blocker",gen_refueling_station="refueling"}
local extraTerminal={
    gen_restore_power={restore_power_terminal=true},
    gen_colony_relay={objective_colony_relay_terminal=true,objective_colony_relay_tower_terminal=true},
    gen_icbm={icbm_terminal=true},gen_seaf_gun={seaf_gun_terminal=true},
    cy_samsite={sam_site_launcher_terminal=true},gen_truth_transmitter={truth_transmitter_tower_terminal=true},
    gen_radar_station={gen_radar_terminal=true},cy_hack_refinery={refinery_terminal=true},
    cy_destroy_communication={objective_destroy_communication_terminal=true},
    cy_destroy_control_tower={objective_control_tower_terminal=true}
}
local facilityKind={colony_relay_lidar="gen_colony_relay",sam_site="cy_samsite",
    seaf_gun="gen_seaf_gun",icbm="gen_icbm",power_station="gen_restore_power"}
local function indexOf(X,p)
    local n=tonumber((X.field(p,"objective_index")))
    if n and n>=0 then return n end
end
-- Never let proximity override conflicting task indices. Unindexed facilities
-- must be unique, active, and near the site or its resolved physical anchor.
local function findTerminal(X,area)
    local kind=facilityKind[area.kind] or area.kind
    local suffix,extra=terminal[kind],extraTerminal[kind]
    if not suffix and not extra then return end
    local idx=indexOf(X,area.source)
    local exact,near,n=nil,nil,0
    for _,q in ipairs(X.PF.pois) do
        local k=X.ty_label(q.t)
        if q.cat=="child" and ((suffix and k=="objective_"..suffix.."_terminal") or (extra and extra[k]))
            and not q.done and X.tomb[q.g]~=q.t and yes(X.field(q,"active"))
            and not yes(X.field(q,"disabled")) and not yes(X.field(q,"destroyed")) then
            local other=indexOf(X,q)
            if idx and other then
                if idx==other then
                    if exact then return nil,"ambiguous" end
                    exact=q
                end
            elseif math.min(gap(q,area),gap(q,area.source))<=45 then
                near,n=q,n+1
            end
        end
    end
    if exact then return exact,"terminal" end
    if n==1 then return near,"local-terminal" end
end
local function powerPoint(X,p)
    X.powerSites=X.powerSites or {}
    local saved=X.powerSites[p.g]
    local hidden=X.PF.objs[p.g].fv["2cbc16a4"]
    local revealed=hidden=="0" or hidden=="false"
    local first,second={},{}
    for _,u in pairs(X.UO.st) do
        if u.label=="power_station" and u.miss==0 and not u.done and not u.kept and not u.no_anch then
            if u.kind=="a21f08920052c27e" then first[#first+1]=u
            elseif u.kind=="d0444f56a7d86e2b" then second[#second+1]=u end
        end
    end
    local found,nearest
    for _,a in ipairs(first) do
        for _,b in ipairs(second) do
            if gap(a,b)<=45 and math.min(gap(a,p),gap(b,p))<=100 then
                if found then X.powerSites[p.g]=nil;return p,"ambiguous" end
                found,nearest=b,math.min(gap(a,p),gap(b,p))
            end
        end
    end
    -- A revealed marker can still be the centre of a search circle.
    if found and (not revealed or nearest>45) then
        X.powerSites[p.g]={pin={x=p.x,y=p.y,z=p.z},x=found.x,y=found.y,z=found.z}
        return found,"inferred-pair"
    end
    -- HUDdle can retire both meshes after a visit or scene unload.
    -- Only reuse the location while the same live network pin remains.
    if not found and saved and gap(saved.pin,p)<1 then return saved,"last-pair" end
    X.powerSites[p.g]=nil
    if revealed then return p,"network" end
    return p,"search"
end
local function selectGoal(s,list,player)
    local X=s.hud
    local pool,probes,codes,collect,power={},false,false,false,false
    local function push(p,label,key)
        local d=gap(p,player)
        if d<1e6 then
            pool[#pool+1]={x=p.x,y=p.y,z=p.z,key=key,kind=label,d=d,source=p}
        end
    end
    local zones,beacons={},{}
    local powerKnown=false
    for g,t in pairs(X.tomb) do
        if X.ty_label(t)=="gen_restore_power" then
            powerKnown=true
            if X.powerSites then X.powerSites[g]=nil end
        end
    end
    for _,o in pairs(X.PF.objs) do
        if o.t and X.ty_label(o.t)=="gen_restore_power" then powerKnown=true;break end
    end
    for _,p in ipairs(X.PF.pois) do
        local name=X.ty_label(p.t)
        if name:match("^landing_zone") and yes(X.field(p,"enabled")) and yes(X.field(p,"active")) then
            zones[#zones+1]=p
        elseif name=="hellpod_extraction_beacon" and yes(X.field(p,"active")) then
            beacons[#beacons+1]=p
        end
    end
    -- HUDdle suppresses every nearby network marker after a completion.
    -- Restore a separate, positively live instance when its icon was lost.
    local shown={}
    for _,e in ipairs(list) do shown[e.p.g]=true end
    for _,p in ipairs(X.PF.pois) do
        if p.cat=="ob" and not shown[p.g] and not p.done then
            local paired=false
            for _,e in ipairs(list) do
                if e.p.uo and gap(p,e.p)<30 then paired=true;break end
            end
            if not paired or X.ty_label(p.t)=="gen_restore_power" then list[#list+1]={p=p,tier=X.cm_tier(p.t)} end
        end
    end
    for _,entry in ipairs(list) do
        local p=entry.p
        local label=X.ty_label(p.t)
        if p.t:sub(1,3)=="cb_" then label=p.t:match("^cb_(%a+)").."_base" end
        local valid=not p.locked and entry.tier~="ext" and not label:match("^landing_zone")
            and label~="hellpod_extraction_beacon" and label~="objective"
            and not label:find("_marker",1,true) and not label:match("_kill$")
            and not label:match("_icon$") and X.tomb[p.g]~=p.t
        if powerKnown and label=="power_station" then valid=false end
        if valid and not p.uo then
            local obj=X.PF.objs[p.g]
            local state=obj and obj.fv and obj.fv["0b7b56cc"]
            valid=state=="0" or state=="1"
            if valid and (obj.fv["2cbc16a4"]=="true" or obj.fv["2cbc16a4"]=="1") and state=="1" then valid=false end

        end
        if valid then
            if label:find("seismic_probe") then probes=true end
            if label=="gen_retrieve_codes" or label=="icbm_launch_codes" then codes=true end
            if label=="gen_collect_data" or label=="carry_data" then collect=true end
            if label=="gen_restore_power" then power=true end
            local key=p.uo and label.."@"..position(p.x,p.y,p.z) or label.."#"..p.g
            push(p,label,key)
        end
    end
    -- A hidden search pin may be tens of metres away from its real object.
    -- Only bind a unique surviving model from the pre-merge objective list.
    local precise={gen_collect_data="carry_data",gen_destroy_research_station="research_station",
        gen_retrieve_codes="icbm_launch_codes",gen_seismic_probe="seismic_probe"}
    local consumed={}
    for _,o in ipairs(pool) do
        if o.kind=="gen_restore_power" and not o.source.uo then
            local anchor,reason=powerPoint(X,o.source)
            o.x,o.y,o.z,o.pick=anchor.x,anchor.y,anchor.z,reason
            local q,why=findTerminal(X,o)
            if q then o.x,o.y,o.z,o.pick=q.x,q.y,q.z,why end
            o.hidden=X.PF.objs[o.source.g].fv["2cbc16a4"] or "unknown"
            o.d=gap(o,player)
        end
        local kind=precise[o.kind]
        if kind and not o.source.uo then
            local match,n=nil,0
            for _,q in ipairs(X.UO.pois) do
                if q.cat=="ob" and not q.locked and X.ty_label(q.t)==kind and gap(o,q)<=100 then
                    match,n=q,n+1
                end
            end
            if n==1 then
                o.x,o.y,o.z=match.x,match.y,match.z
                o.d=gap(o,player)
                consumed[match]=true
            end
        end
    end
    local best,old
    for _,o in ipairs(pool) do
        local k=o.kind
        if not consumed[o.source] and not ((probes and k:find("prospecting_drill")) or ((codes or power) and k:find("icbm$"))
            or ((collect or power) and (k:find("upload_data") or k=="drop_off"))) then
            if not best or o.d<best.d or (o.d==best.d and o.key<best.key) then best=o end
            if s.areaKey==o.key then old=o end
        end
    end
    if old and best and best.d+5>=old.d then best=old end
    if not best and #pool==0 and #zones>0 then
        for _,p in ipairs(zones) do
            for _,b in ipairs(beacons) do
                if gap(p,b)<=2 then
                    if best then return nil end
                    best={key="extract#"..p.g,kind="extract",x=p.x,y=p.y,z=p.z,d=gap(p,player),source=p}
                end
            end
        end
    end
    if not best then return nil end
    local child,previousChild
    local function offer(o,k,id)
        local d=gap(o,player)
        local pick={x=o.x,y=o.y,z=o.z,key=id,kind=k,d=d}
        if s.candidate and s.candidate.key==id then previousChild=pick end
        if not child or d<child.d or d==child.d and id<child.key then child=pick end
    end
    local family=({bug_base="nest",bot_base="fab",squid_base="warp"})[best.kind]
    if family then
        for _,o in pairs(X.UO.st) do
            if o.g==family and not o.done and not o.marker and not o.flag_hole and o.miss==0
                and not o.kept and gap(o,best)<=65 and (best.d<=65 or gap(o,player)<=45) then
                offer(o,o.label,o.kind.."@"..position(o.x,o.y,o.z))
            end
        end
    elseif best.kind=="objective_293dab89" or best.kind=="extraction_secondary" then
        for _,p in ipairs(X.PF.pois) do
            local k=X.ty_label(p.t)
            if p.cat=="child" and k=="il_spawner_portal" and gap(p,best)<=45
                and (best.d<=28 or gap(player,p)<=28 or (s.candidate and s.candidate.key==k.."#"..p.g))
                and X.tomb[p.g]~=p.t and p.st==0 and no(X.field(p,"disabled"))
                and not yes(X.field(p,"destroyed")) then offer(p,k,k.."#"..p.g) end
        end
    elseif best.kind~="gen_restore_power" then
        local p,why=findTerminal(X,best)
        if p then
            local k=X.ty_label(p.t)
            local id=k.."#"..p.g
            if best.d<=28 or gap(player,p)<=28 or (s.candidate and s.candidate.key==id) then
                offer(p,k,id)
                best.pick=why
            end
        end
    end
    if previousChild and child and child.d+5>=previousChild.d then child=previousChild end
    return child or best,best
end
scout.selectGoal=selectGoal
function scout.tick(s,world,x,y,z)
    if not s.attached or z>=899 then
        reset(s)
        s.attached=z<899
        if not s.attached then s.hud.vs.land_t=nil;return end
        s.hud.vs.land_t=s.hud.vs.land_t or s.clock
    end
    if s.clock<(s.nextPick or 0) then return end
    s.nextPick=s.clock+.25
    local list=s.hud.refresh(world,x,y,z)
    if s.clock-s.hud.vs.land_t<10 then return end
    local goal,area=selectGoal(s,list,{x=x,y=y,z=z})
    local changed=(goal and goal.key)~=(s.candidate and s.candidate.key)
    if changed then s.candidate=goal
    elseif goal then
        s.candidate.x,s.candidate.y,s.candidate.z=goal.x,goal.y,goal.z
        s.candidate.pick,s.candidate.d,s.candidate.hidden=goal.pick,goal.d,goal.hidden
    end
    s.area,s.areaKey=area,area and area.key
    if changed or s.clock>=(s.reportAt or 0) then
        s.reportAt=s.clock+2
        local rows={}
        if scout.diagnostic then
            for _,v in ipairs(list) do
                local p=v.p
                rows[#rows+1]=s.hud.ty_label(p.t).."#"..p.g.."@"..position(p.x,p.y,p.z)..(p.locked and "/locked" or "")
            end
        end
        if area and area.pick then
            rows[#rows+1]=(area.hidden and "hidden="..area.hidden.." power=" or "facility=")
                ..area.pick.."@"..position(goal.x,goal.y,goal.z)
        end
        write(s,string.format("player=%s candidate=%s role=%s area=%s failed=%d hud=%d %s",
            position(x,y,z),goal and string.format("%s@%.1fm",goal.key,goal.d) or "none",
            s.guest and "guest" or "host",s.areaKey or "none",s.failed or 0,#list,table.concat(rows," ")))
    end
end
end
