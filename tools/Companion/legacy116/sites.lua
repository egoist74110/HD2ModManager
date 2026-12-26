-- Join the current world scan to the mission ledger, never to notifications.
do
local livePose={
    ["bdf743b3686eede4"]="111000011111",["a8ae6952b375ef6c"]="00011111000000111111111",
    ["2e454bd4d24eb04a"]="0001110000011111",["a83587cbff25c79e"]="0001110000011111",
    ["3b3327050e8c2c23"]="0001110000000011111",["d6a27adb179ad4ff"]="0001110000000011111",
    ["095686275a113614"]="0001110000011111",["f5f3207ca1b3a5d6"]="0001110000011111",
    ["a2a86454f67fbc47"]="11100000000000001111",["a57ae2a703c02899"]="111100000000000011111",
    ["2670e0047b2eb409"]="11100000000000000011111",["5fbf41e3daedc606"]="000111000000000000000011"
}
local function gap(a,b)
    return (a.x-b.x)^2+(a.y-b.y)^2+(a.z-b.z)^2
end
local function same(a,b)
    return b.x and a.kind==objectives.family(b) and gap(a,b)<=2.25
end
local function proof(rows,m)
    local result
    for _,o in pairs(rows) do
        if o.entity and same(m,o) and o.extra~=" retained=true" then
            if o.closed then return true end
            if o.state==0 and o.hidden~=true and o.hidden~=1 and o.active~=false and o.active~=0 and o.disabled==false and o.explicitEnabled then result=false end
        end
    end
    return result
end
function objectives.observeSite(s,m,r,t,rows)
    if m.miss and m.miss>0 then m.appearance=nil end
    appearance.observe(s,m,r,t,proof(rows,m))
    -- Small items and terminals can have a single visible mesh.
    m.visibleCount=r.bits:match("^1+$") and (m.bits==r.bits and m.miss==0
        and m.last and t-m.last<=3 and (m.visibleCount or 0)+1 or 1) or 0
end
local tasks={
    bug_central_core="central_core_drill",bug_destroy_stalker_lair="stalker_lair",
    bug_foggenerator="fog_generator fog_generator_large",bug_retrieve_larva="larva_container",
    bug_purge_hatchery="purge_hatchery",bug_shrieker_nest="shrieker_nest",
    bug_tcs_01="bug_tcs",bug_tcs_02="bug_tcs",bug_tcs_02_destroy_eggs="purge_hatchery",
    cy_aa_emplacement="cy_aa_emplacement",cy_chemicals="chemicals_backpack",
    cy_destroy_ammo="ammunition_stockpile",cy_destroy_command_bunker="command_bunker",
    cy_destroy_control_tower="control_tower control_tower_antenna",cy_destroy_detector_tower="detector_tower",
    cy_destroy_fuel="destroy_fuel_silo",cy_destroy_gunship="gunship",cy_samsite="sam_site",
    cy_destroy_stratagem_blocker="stratagem_blocker",bug_destroy_stratagem_blocker="stratagem_blocker",
    cy_mortar_emplacement="mortar_emplacement",cy_orbital_cannon="orbital_cannon",
    gen_collect_data="carry_data black_box",gen_colony_relay="colony_relay_lidar",
    gen_evacuate_civilians="evacuate_civilians",gen_extract_civilians="evacuate_civilians",
    gen_find_escape_pod="escape_pod",gen_icbm="icbm",gen_retrieve_codes="icbm_launch_codes",
    gen_military_uplink="military_uplink",gen_oil_pickup="oil_hose filling_station",gen_oilpump="oil_valve",
    gen_raise_flag="raise_flag",il_raise_flag="raise_flag",gen_restore_power="power_station carry_battery",
    gen_truth_transmitter="truth_transmitter",gen_seaf_gun="seaf_gun",
    gen_upload_data="upload_data_terminal",il_upload_data="upload_data_terminal",
    gen_seismic_probe="probe",gen_prospecting_drill="drill",gen_refueling_station="filling_station"
}
local match={}
for task,list in pairs(tasks) do
    for k in list:gmatch("%S+") do
        match[k]=match[k] or {}
        match[k][task]=true
    end
end
local anchors={bded1d9037c9f0f9={"0dd6465ae1db62b7",60},a1bdb3a13e3633dd={"e3e46678b5b441fa",35}}
local function paired(m,seen,t)
    local a=anchors[m.id]
    if not a then return true end
    for _,v in pairs(seen) do
        if v.id==a[1] and v.last==t and v.miss==0 and gap(v,m)<=a[2]^2 then return true end
    end
end
local function retired(memory,kind,o)
    for _,v in pairs(memory[kind] or {}) do
        if gap(v,o)<=2.25 then return true end
    end
end
local function flag(v) return v==1 or v==true end
local function extract(rows,live)
    local zones,beacons={},{}
    for _,o in pairs(rows) do
        if not o.entity and not o.closed then return end
        if o.x and not o.closed and not o.disabled and flag(o.active) and not flag(o.hidden) then
            if o.kind=="hellpod_extraction_beacon" then beacons[#beacons+1]=o
            elseif (o.kind=="landing_zone" or o.kind=="landing_zone_optional" or o.kind=="landing_zone_no_lights")
                and o.fields and flag(o.fields.enabled) then zones[#zones+1]=o end
        end
    end
    local found
    for _,z in ipairs(zones) do
        for _,b in ipairs(beacons) do
            if gap(z,b)<=4 then
                if found then return end
                found=z
            end
        end
    end
    if found then live[1]=found end
end
function objectives.fuse(rows,seen,t,memory,live,parents,x,y,z)
    local excluded,details={},{}
    details.excluded=excluded
    if not seen or not t then return details end
    memory=memory or {}
    local here={x=x,y=y,z=z}
    local current={}
    for _,m in pairs(seen) do
        if m.last==t and m.miss==0 and m.id then
            if m.rubble and not m.uncertain then
                memory[m.kind]=memory[m.kind] or {}
                memory[m.kind][m.key]={x=m.x,y=m.y,z=m.z}
            elseif (m.stable or 0)>=2 and not m.uncertain or
                (m.visibleCount or 0)>=2 and (m.rule=="item" or m.rule=="dwell") then
                current[#current+1]=m
            end
        end
    end
    local retiredParents={gen_destroy_research_station="research_station",
        cy_destroy_gunship="gunship",cy_destroy_detector_tower="detector_tower",cy_destroy_control_tower="control_tower"}
    table.sort(live,function(a,b) return a.key<b.key end)
    for i=#live,1,-1 do
        local o=live[i]
        local k=o.entity and objectives.family(o) or retiredParents[o.kind]
        if k and retired(memory,k,o) then excluded[o]=true end
        if o.entity then
            for j=1,i-1 do
                local other=live[j]
                if other.entity and k==objectives.family(other) and gap(o,other)<=2.25
                    and not retired(memory,k,other) then excluded[o]=true; break end
            end
        end
        if excluded[o] then table.remove(live,i) end
    end
    table.sort(current,function(a,b) return a.key<b.key end)
    local function add(m)
        if not livePose[m.id] or livePose[m.id]~=m.bits then return end
        local flagArea,nest
        for _,o in pairs(rows) do
            if same(m,o) and (o.closed or o.disabled or flag(o.hidden) or o.active==false or o.active==0) then return end
            if o.x and match[m.kind] and match[m.kind][o.kind] and gap(m,o)<=12^2 then return end
        end
        for _,p in ipairs(parents) do
            if m.kind=="hole" then
                if p.kind=="gen_raise_flag" and gap(m,p)<=80^2 then flagArea=true end
                if p.kind=="bug_purge_hatchery" and gap(m,p)<=60^2 or
                    p.kind=="bug_destroy_stalker_lair" and gap(m,p)<=35^2 then nest=true end
            end
        end
        if flagArea and not nest then return end
        for _,o in ipairs(live) do if same(m,o) then return end end
        m.entity,m.localSite=m.kind,true
        live[#live+1]=m
    end
    local best={}
    for _,m in ipairs(current) do
        if not retired(memory,m.kind,m) and paired(m,seen,t) then
            add(m)
            local allowed=match[m.kind]
            if allowed and not (m.kind=="icbm" and m.anim=="0,nil,nil,nil") then
                local owner,d
                for _,p in pairs(rows) do
                    if allowed[p.kind] and p.x then
                        local dist=gap(p,m)
                        if dist<=((m.rule=="item" or p.searchArea) and 35 or 12)^2 then
                            if not d or dist<d then owner,d=p,dist
                            elseif dist==d then owner=nil end
                        end
                    end
                end
                if owner and (not best[owner] or gap(here,m)<gap(here,best[owner])) then best[owner]=m end
            end
        end
    end
    for _,p in ipairs(parents) do
        local m=best[p]
        if m and gap(p,m)>=1 then
            local point=p.detailPoint or {key=p.key,kind=p.kind}
            p.detailPoint=point
            point.x,point.y,point.z=m.x,m.y,m.z
            point.state,point.fields,point.closed=p.state,p.fields,p.closed
            details[p]=point
        end
    end
    if #live==0 then extract(rows,live) end
    return details
end
end
