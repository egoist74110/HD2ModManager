-- Local adapter. Source blocks come only from the user's pinned archive.
-- HUDDLE_RANGES 2280-2673 5741-7702 19977-20108 18335-18335 30939-30976 31083-31155 31161-31196 31222-31408 31416-31526 31531-31531 31578-31580 31590-31669 32198-32814 32815-32876 32971-33155 33165-33224 33271-33280 33288-33363 33717-33738
local function huddle(s,emit)
local E=stingray or _G
local U,W,V,I=E.Unit,E.World,E.Vector3,E.IdString64
local abs,min,max,floor,fmt=math.abs,math.min,math.max,math.floor,string.format
local function noop() end
local function now() return s.clock end
local function vec(p) if p then return V.to_elements(p) end end
local function safe(f,...)
    if f then local ok,a,b,c=pcall(f,...); if ok then return a,b,c end end
end
local DATA,VS,SQ={ids={}},{},{list={},mates={}}
local cfg={bd_on=false,guest_host=true,guest_mates=true}
local X={PR={objs={}},OLS={},session=function()return s.session,s.me end,
    count=function(a)local n=0 for _ in pairs(a) do n=n+1 end return n end,
    pp_step=noop,pp_start=noop,pf_say=noop,peer_tag=function()return "peer" end,
    jk_type=noop,gated=function()return false end}
local log,logi,logk,show_,vread=noop,noop,noop,tostring,noop
local LOG={ki=function(k,_,pattern,...)
    if k:match("^obdone|") or k:match("^uod|") then emit(s,fmt(pattern,...)) end
end}
local NHC={guest=function()return s.guest end,context=function()return s.session,s.me,{},{} end,
    norm_id=function(h)
        if type(h)=="number" then return fmt("%08x",h%4294967296) end
        if type(h)=="string" then return h:lower():match("^0?x?(%x+)$") end
    end}
local function ck(name,kind,...)
    if name=="__free" then return true end
    if name=="__vec" then return end
    local ns,fn=name:match("^(%w+)%.([%w_]+)$")
    local api=ns and (E[ns] or _G[ns])
    if not api then return end
    local a=safe(api[fn],...)
    if fn=="objects_owned_by" and type(a)=="table" then
        local out={}
        for k,v in pairs(a) do
            local id=v==true and k or v
            if type(id)=="number" and id>=0 and id<32767 then out[#out+1]=id end
        end
        return out
    end
    return a
end
local watch={generation=0,items={},pause=noop,resume=noop}
local chef={world_id=function()return s.scoutEpoch end,in_mission=function()return s.session~=nil end,
    watch=function() return watch end,unit_alive=function(u)return safe(U.alive,u)==true end}
function chef.call(name,...)
    local ns,fn=name:match("^(%w+)%.([%w_]+)$")
    return E[ns][fn](...)
end
-- Plain, bounded, separate save files. Never execute persisted text.
local function fileFor(key)
    if not (io and io.open and os and os.getenv) then return end
    local base=os.getenv("APPDATA")
    if base then return base.."/Arrowhead/Helldivers2/EousHUD-"..key..".txt" end
end
function chef.load_table(key)
    local path=fileFor(key)
    local f=path and io.open(path,"rb")
    local k={}
    if f then
        local data=f:read(65536) or ""
        f:close()
        for id,value in data:gmatch("(%x+) ([%w,%.%-]+)\n") do
            if #id==16 and #value<=128 then k[id]=k[id] or {};k[id][value]=true end
        end
    end
    return {v=1,k=k}
end
function chef.save_table(key,t)
    local path=fileFor(key)
    if not path then return end
    local old=chef.load_table(key).k
    local lines={}
    for id,values in pairs(t.k) do
        for v in pairs(values) do
            if not (old[id] and old[id][v]) and #v<=128 and v:match("^[%w,%.%-]+$")
                and not v:match("^1+$") and not v:match("^0+$") then
                lines[#lines+1]=id.." "..v.."\n"
            end
        end
    end
    local f=io.open(path,"ab")
    if f then
        local size=f:seek("end")
        local data=table.concat(lines)
        if size and size+#data<=65536 then f:write(data) end
        f:close()
    end
end
-- HUDDLE_CORE

-- Preserve 16-mesh wrecks verified in local traces. Never import all-on transitions.
for _,id in ipairs({"2e454bd4d24eb04a","a83587cbff25c79e"}) do
    table.insert(X.UO.DEAD[id],"1110001111100000")
end
X.UO.DEAD["60302481eef86dd1"]={"0001111111100000"}
table.insert(X.UO.DEAD["a2a86454f67fbc47"],"00011100000111110000")
X.UO.wid,X.UO.st,X.UO.said=s.scoutEpoch,{},{}
local T=X.ty_build()
local probe={}
-- MDL3 exposes the same five anonymous spatial tasks, absent from upstream's ob category.
for _,id in ipairs({"09f5f3af","293dab89","68f16ca3","850d9b7a","9d60863b"}) do
    if T.name[id] then T.cat[id],T.label[id]="ob","objective_"..id end
end
local observed={restore_power_terminal=true,icbm_terminal=true,seaf_gun_terminal=true,
    sam_site_launcher_terminal=true,truth_transmitter_tower_terminal=true,gen_radar_terminal=true,
    refinery_terminal=true,il_spawner_portal=true,landing_zone_optional=true,il_spawner_ship=true}
for _,id in ipairs(T.probe) do
    local label=T.label[id] or ""
    if observed[label] or label:match("^bug_spawner_") or label:match("^objective_.*_terminal$") or label:match("^spawner_factory_conscript_") then
        T.cat[id]="child"
        probe[#probe+1]=id
    end
    if T.cat[id]=="ob" then probe[#probe+1]=id end
end
T.probe,T.nfirst=probe,#probe
local kinds={}
for id,entry in pairs(DATA.ids.uobj) do
    if entry[1]~="poi" then kinds[#kinds+1]=id end
end
table.sort(kinds)
local function units(world,id,items)
    local list=W.units_by_resource(world,I.from_hex(id))
    if type(list)~="table" then return false end
    for _,u in pairs(list) do
        if U.alive(u) and I.to_hex(U.name_hash(u)):lower():sub(-16)==id then
            local x,y,z=vec(U.world_position(u,1))
            if x and abs(x)<1e6 and abs(y)<1e6 and abs(z)<1e6 then
                items[#items+1]={kind=id,unit=u,x=x,y=y,z=z}
            end
        end
    end
    return true
end
local function scan(world)
    local items,failed={},{}
    for _,id in ipairs(kinds) do
        if not safe(units,world,id,items) then failed[id]=true end
    end
    -- Failed queries cannot serve as evidence of unloading.
    for _,it in ipairs(watch.items) do
        if failed[it.kind] then items[#items+1]=it end
    end
    watch.generation,watch.items=watch.generation+1,items
    s.failed=X.count(failed)
    SQ.list,SQ.mates={},{}
    local team={}
    if safe(units,world,"4d1c334d294dfa97",team) then
        for i,a in ipairs(team) do
            if (a.x-VS.x)^2+(a.y-VS.y)^2>1 and abs(a.z)<899 then
                a.av,a.unread=i,true
                SQ.mates[i]=a
                SQ.list[#SQ.list+1]=i
            end
        end
    end
end
local tomb,ruins={},{}
local function retire()
    for _,p in ipairs(X.PF.pois) do
        if p.cat=="child" and p.st==2 then
            local k=X.ty_label(p.t)
            local g=k=="il_spawner_ship" and "warp" or k:match("^spawner_factory_conscript_") and "fab"
                or k:match("^bug_spawner_") and not k:find("shrieker") and not k:find("stalker") and "nest"
            if g then ruins[p.g]={g=g,x=p.x,y=p.y,z=p.z} end
            if k=="il_spawner_portal" then tomb[p.g]=p.t end
        end
    end
    for u,o in pairs(X.UO.st or {}) do
        if o.g=="nest" or o.g=="fab" or o.g=="warp" then
            for _,r in pairs(ruins) do
                if o.g==r.g and (o.x-r.x)^2+(o.y-r.y)^2+(o.z-r.z)^2<=2.25 then
                    -- The upstream 4 m cluster dedup can pick a dead model
                    -- before a live neighbour. Remove only the exact network ruin.
                    X.UO.st[u]=nil
                    break
                end
            end
        end
    end
end
function X.field(p,name)
    if not p.uo and T.name[p.t] and ck("GameSession.game_object_exists","exists",s.session,p.g)
        and ck("GameSession.game_object_is_type","type",s.session,p.g,T.name[p.t]) then
        return ck("GameSession.game_object_field","field",s.session,p.g,name)
    end
end
function X.network()
    local t=now()
    X.guest_host=s.guest and s.host or nil
    if not T.done then X.ty_probe(t) end
    if not T.done then return end
    -- Chef limits guest lookups to pings/loot. MDL3 can expose replicated
    -- objective fields for listed remote owners; feed those IDs to its queues.
    local tl=X.pf_types()
    X.PF.TLQ,X.PF.TLG=tl,tl
    X.pf_update(t)
    -- Keep the two-list guest confirmation while updating on the world scan cadence.
    if s.guest then X.PF.scan_at=min(X.PF.scan_at,t+2) end
    if s.clock>=(s.retireAt or 0) then retire();s.retireAt=s.clock+.25 end
    for g,o in pairs(X.PF.objs) do
        if o.done then tomb[g]=o.t end
        if o.host and o.cat=="child" then o.rd_at=0 end
    end
end
function X.refresh(world,x,y,z)
    local t=now()
    VS.x,VS.y,VS.z,VS.av,VS.landed=x,y,z,true,true
    if t>=(s.scanAt or 0) then
        scan(world)
        s.scanAt=t+2
    end
    if next(ruins) and watch.generation~=X.UO.gen then
        for i=#watch.items,1,-1 do
            local it=watch.items[i]
            for _,r in pairs(ruins) do
                if DATA.ids.uobj[it.kind][1]==r.g and (it.x-r.x)^2+(it.y-r.y)^2+(it.z-r.z)^2<=2.25 then
                    table.remove(watch.items,i)
                    break
                end
            end
        end
    end
    X.uo_update(t)
    X.cm_update(t)
    return X.om_list()
end
X.watch,X.tomb,X.vs=watch,tomb,VS
return X
end
