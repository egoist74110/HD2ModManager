local objectives={}
do
-- Fixed site resource IDs from HUDdle 0.9.3, excluding extraction.
local sites={
    -- A pickup must remain at the same location for successive scans.
    {"infiltration_package","2d3bc1683a54298d","item"},
    {"shoulder_mounted_camera","372481e910c05a76","item"},
    {"black_box","3de2415ea33b6897","item"},
    {"carry_data","3e993c23a25e6b88","item"},
    {"chemicals_backpack","43ec60f66e7e046b","item"},
    {"carry_battery","4aff102712823c1e","item"},
    {"cy_coordinates","8a25a08b7d4a2653","item"},
    {"briefcase","90001feac563d6a1","item"},
    {"carry_data","9e0e5e86a44c62a1","item"},
    {"larva_container","9ea89ceea6f8e766","item"},
    {"carry_data","f41432892465c5fd","item"},
    {"icbm_launch_codes","f48e9dec9cc20d8a","item"},
    {"ammunition_stockpile","b8fe3a0fe1a58465","gone"},
    {"assembly_site","48d71ca5d261c852","gone"},
    {"bug_tcs","9319f40e5bdc6155","dwell"},
    {"bug_tcs","e979fe35857c54d9","dwell"},
    {"central_core_drill","3b3ffd0bda28fac8","dwell"},
    {"central_core_drill","df3c4f91e298bfa4","dwell"},
    {"central_core_drill","e64b41f88d319d90","dwell"},
    {"colony_relay_lidar","62d2c45a8b9703cc","dwell"},
    {"colony_relay_lidar","ea014a7f47052935","dwell"},
    {"command_bunker","6e499c5c95b019fc","gone"},
    {"control_tower","5fbf41e3daedc606","gone"},
    {"control_tower_antenna","dbeec18f32bd0f0d","gone"},
    {"cooling_pipe","43b218610d5acef5","dwell"},
    {"cooling_pipe","af1bbff0be7d35de","dwell"},
    {"cooling_pipe","fe8b306de9948f67","dwell"},
    {"cooling_tower","e432929e520fddfb","gone"},
    {"cy_aa_emplacement","791cd696c88317d9","gone"},
    {"cy_aa_emplacement","a6e4f1bad23a8f36","gone"},
    {"cy_aa_emplacement","ddac869536264ef7","gone"},
    {"destroy_fuel_silo","415fb8f8013cc896","gone"},
    {"detector_tower","2670e0047b2eb409","gone"},
    {"escape_pod","019f988fa225dd1c","dwell"},
    {"evacuate_civilians","c58fa5d32a28c016","dwell"},
    {"evacuate_civilians","d6c719e3fea7cdab","dwell"},
    {"filling_station","ee85d252f2b4b03d","dwell"},
    {"fog_generator","aa28caf964d05500","gone"},
    {"fog_generator","e02e6bd34b606a85","gone"},
    {"fog_generator_large","dd2dac48bc52d2be","gone"},
    {"hack_turrets","e1ad3fb42ecd1b80","dwell"},
    {"icbm","42786dc1dd1eacad","gone"},
    {"gunship","a8ae6952b375ef6c","gone"},
    {"il_gazer_spire","1448d494665d01a0","gone"},
    {"il_monolith","691d6c666bfaccf5","gone"},
    {"il_portal_batteries","590ef15c6070de0d","gone"},
    {"military_uplink","206ac4aff536b8ff","dwell"},
    {"mortar_emplacement","6293d7ab6e681855","gone"},
    {"oil_hose","47de712d8c63c0c5","dwell"},
    {"oil_valve","813d73b22b65eb2d","dwell"},
    {"orbital_cannon","6838d8c197cc9c78","gone"},
    {"organic_soup_valve","4a4bb603a28f40ef","dwell"},
    {"platinum_rf","0dd6465ae1db62b7","dwell"},
    {"platinum_rf","bded1d9037c9f0f9","dwell"},
    {"power_station","a21f08920052c27e","dwell"},
    {"power_station","d0444f56a7d86e2b","dwell"},
    {"power_station_horde","e15bcc903a3cd973","dwell"},
    {"purge_hatchery","06d3c4720e642fc1","gone"},
    {"raise_flag","9a1f728716da05b5","dwell"},
    {"research_station","60302481eef86dd1","gone"},
    {"sam_site","a1bdb3a13e3633dd","dwell"},
    {"sam_site","e3e46678b5b441fa","dwell"},
    {"se_defense_cannon","01581038809418dd","dwell"},
    {"se_defense_cannon","ec78da1825e15a1d","dwell"},
    {"seaf_gun","4b33e6db50c42a20","dwell"},
    {"seaf_gun","9a61cd939a7e0256","dwell"},
    {"shrieker_nest","095686275a113614","gone"},
    {"stalker_lair","20c0a84619a68f1d","gone"},
    {"stalker_lair","4776a1cf3f19a13b","gone"},
    {"stratagem_blocker","cdb573e646581547","gone"},
    {"thumper","1e1ff43e60d4bb9a","dwell"},
    {"truth_transmitter","01587771e4aa46b8","gone"},
    {"truth_transmitter","2f60e948e779045f","gone"},
    {"truth_transmitter","57db57121f3e7ed2","gone"},
    {"truth_transmitter","7d96c57604e61c3a","gone"},
    {"truth_transmitter","c262f0f2c78729f4","gone"},
    {"truth_transmitter","c58b576bad92f4b1","gone"},
    {"truth_transmitter","d1717575f26cccf8","gone"},
    {"truth_transmitter","e405918464bcdb07","gone"},
    {"upload_data_terminal","8504aad5d6404d79","dwell"},
    {"water_temple","19fe882f5106dfc1","dwell"},
    {"water_temple","22e61566e4a2a4f1","dwell"},
    {"weather_device_exospire","0f17b9bdbf91862d","gone"},
    {"weather_device_exospire","31fb6b52446d42ec","gone"},
    {"weather_device_exospire","71beb419b209c173","gone"},
    {"weather_device_scrambler","1445df29152c9be2","gone"},
    {"weather_device_scrambler","bdf743b3686eede4","gone"},
}
-- Local Network.object_info inventory (stingray 47139). Recheck the fields live.
local aliases={
    {"dm7yg6s","bug_assassinate_chargers"},
    {"csigti6","bug_assassinate_commander"},
    {"0133q9h","bug_assassinate_striders"},
    {"gs16gsg","bug_central_core"},
    {"dcvjbkr","bug_destroy_stalker_lair"},
    {"cwda0fd","bug_destroy_stratagem_blocker"},
    {"csu5zvd","bug_foggenerator"},
    {"dgzkuph","bug_kill"},
    {"aq4m9m3","bug_purge_hatchery"},
    {"diaoylb","bug_retrieve_larva"},
    {"bi2stxj","bug_shrieker_nest"},
    {"ahne0wl","bug_tcs_01"},
    {"bofnu5q","bug_tcs_02"},
    {"cag5zjf","bug_tcs_02_destroy_eggs"},
    {"dg1_hmi","cy_aa_emplacement"},
    {"f4x44ky","cy_assassinate_devastator"},
    {"dxa4djb","cy_assassinate_fabricator"},
    {"dvgzk8r","cy_assassinate_lt"},
    {"a1tzz3f","cy_chemicals"},
    {"cd1k0zo","cy_destroy_airbase"},
    {"cf2vbno","cy_destroy_ammo"},
    {"cd8_vnu","cy_destroy_command_bunker"},
    {"bka3f5r","cy_destroy_communication"},
    {"d_jw57g","cy_destroy_control_tower"},
    {"chhjrgc","cy_destroy_detector_tower"},
    {"caanlow","cy_destroy_fuel"},
    {"dhmw911","cy_destroy_gunship"},
    {"c9v9t37","cy_destroy_stratagem_blocker"},
    {"a1knuwv","cy_hack_refinery"},
    {"a8ja45e","cy_kill"},
    {"b9jnk8q","cy_mortar_emplacement"},
    {"1peseww","cy_neutralize_cannon"},
    {"c8zo8wn","cy_orbital_cannon"},
    {"0fz45z9","cy_samsite"},
    {"bk62mfd","cy_shutdown_grinder"},
    {"c8k8azb","gen_collect_data"},
    {"cjg5b6k","gen_colony_relay"},
    {"d2rhdhk","gen_destroy_research_station"},
    {"ac3bhbl","gen_evacuate_civilians"},
    {"0lbp8m4","gen_extract_civilians"},
    {"aql43bq","gen_find_escape_pod"},
    {"efj7wsc","gen_horde_collect"},
    {"an_c4o1","gen_icbm"},
    {"3mfvxcj","gen_investigate_research_station"},
    {"bpudl6g","gen_military_uplink"},
    {"07ofqwl","gen_oil_pickup"},
    {"bh773zs","gen_oilpump"},
    {"dfn7291","gen_prospecting_drill"},
    {"ajb4lv4","gen_radar_station"},
    {"a2k3x9j","gen_raise_flag"},
    {"fg9_u2v","gen_refueling_station"},
    {"bdl0j8z","gen_restore_power"},
    {"cbv2_z6","gen_retrieve_codes"},
    {"bdfj4ao","gen_seaf_gun"},
    {"buc_vm8","gen_seismic_probe"},
    {"dezg77h","gen_truth_transmitter"},
    {"a0hnhzt","gen_upload_data"},
    {"beckoe5","il_flesh_labs"},
    {"bkq0ycs","il_investigate_crashed_harvester"},
    {"bep6nmz","il_raise_flag"},
    {"a12gknc","il_retrieve_artifact"},
    {"aeemb10","il_upload_data"},
    {"0ha4f0p","objective"},
}
local E=stingray or _G
objectives.sites=sites
-- Validate the live fields before trying a type. A generic objective can be a
-- parent mission or a marker, so require explicit visibility and state as well.
local build8Candidates=objectiveHints:match("candidates\n([^\n]+)") or ""
for hash,alias in objectiveHints:gmatch("(%x%x%x%x%x%x%x%x)=([%w_]+)") do
    aliases[#aliases+1]={alias,"objective_"..hash,true}
end
aliases[#aliases+1]={"ad4m4d1","tut_intro_mission",true}
-- Network entities have a different lifecycle from their parent objectives.
-- Keep unverified spawns and non-spatial components out of route selection.
local entities={
    -- Landing zones have separate IDs. Neither flag alone proves extractability.
    {"clmpcaz","landing_zone","observe"},
    {"ditulta","landing_zone_optional","observe"},
    {"ac8o8u3","landing_zone_no_lights","observe"},
    {"dr83hg_","hellpod_extraction_beacon","observe"},
    {"1uodec7","unknown_9267061a","observe"},
    {"2dpxuqf","bug_spawner_scavenger_captive","observe"},
    {"2h66nlv","cy_detector_tower","observe"},
    {"3dqooy9","mechanical_bughole","observe"},
    {"3xhihfu","spawner_factory_conscript_standard","factory"},
    {"a0xjl_8","illuminate_invasionship","observe"},
    {"ab_n8_q","il_spawner_shield","observe"},
    {"abaz9dv","civilian_spawner","observe"},
    {"ad_3l0m","bug_spawner_prowler","observe"},
    {"afg7fkp","spawner_factory_conscript_airborne","factory"},
    {"afi61s_","spawner_factory_conscript_base","factory"},
    {"afkld5a","bug_stratagem_blocker","observe"},
    {"ai64cpv","bug_spawner_warrior_tutorial","observe"},
    {"ajiaa8a","cy_stratagem_blocker","observe"},
    {"aln7rij","il_spawner_ship","ship"},
    {"ao0cl8d","mechanical_bughole_scavenger","observe"},
    {"ar9jkan","bug_spawner_spitter","observe"},
    {"asq49a3","bug_spawner_stalker","stalker_lair"},
    {"asw1x7r","bug_fog_generator_large","observe"},
    {"axaxsxt","bug_spawner_warrior","observe"},
    {"ay6p06","objective_collect_data_terminal","observe"},
    {"b13phf8","bug_spawner_boomer","observe"},
    {"baw3tyz","il_turret","observe"},
    {"bbntfye","bug_spawner_scavenger","observe"},
    {"bdq3ip8","bug_fog_generator","observe"},
    {"bf16hy9","il_spawner_portal","portal"},
    {"bntdbyn","command_bunker","observe"},
    {"boy_oto","bug_spawner_hiveguard","observe"},
    {"bpelutm","bug_spawner_hunter","observe"},
    {"buj3bz9","colony_spawner_base","observe"},
    {"cb7furn","bug_spawner_shrieker","shrieker_nest"},
    {"cbfrg2y","bug_spawner_warrior_ceiling","observe"},
    {"cg7128z","spawner","observe"},
    {"cgmsvat","bug_tcs_spawner","observe"},
    {"cj7r9bb","bug_spawner_city_mega_shrieker","shrieker_nest"},
    {"d9ql2fk","il_spawner_guy_staff","observe"},
    {"dci6a01","bug_spawner_warrior_captive","observe"},
    {"dej67pm","embryo_01","observe"},
    {"djuctsw","cyborg_gunship_spawner","gunship"},
    {"dsjrbb0","spawner_factory_conscript_phalanx","factory"},
    {"dvgaue4","bug_spawner_base","observe"},
    {"dxtlrhd","spawner_factory_conscript_assault","factory"},
    {"eoyrjg5","il_scrambler_battery","observe"},
    {"fm11gvd","objective_upload_data_main_terminal","observe"},
    {"h3i_i2b","objective_evacuate_civilians_main_terminal","observe"},
    {"h4wcqk3","bug_spawner_bile_titan","observe"},
    {"htvdegy","spawner_jammer","observe"},
    {"lval0pc","objective_refueling_terminal","observe"},
    {"lxo950a","objective_colony_relay_terminal","observe"},
    {"mw0yfwg","objective_military_uplink_terminal","observe"},
    {"o55naab","objective_orbital_cannon_terminal","observe"},
    {"oib40wa","objective_stratagem_blocker_terminal","observe"},
    {"pkufvu","objective_control_tower_terminal","observe"},
    {"qa5eg8g","objective_oil_pickup_terminal","observe"},
    {"qe6vkbb","objective_radar_station_terminal","observe"},
    {"t7pqo5b","il_monolith","observe"},
    {"twx711f","objective_grinder_terminal","observe"},
    {"ub36ce","objective_colony_relay_tower_terminal","observe"},
    {"vi9u5xb","il_obj_asset_orbital_cannon","observe"},
    {"vkviu1b","turret_mortar","observe"},
    {"vrz21mb","objective_destroy_communication_terminal","observe"},
    {"vu8eqpb","objective_extract_oil_hive_world_terminal","observe"},
    {"wsxy_0","objective_oil_pump_terminal","observe"},
    {"xc7pzu","objective_filling_station_terminal","observe"},
    {"zoqxswb","objective_tut_intro_mission_terminal","observe"},
}
for _,entry in ipairs(entities) do
    aliases[#aliases+1]={entry[1],entry[2],false,entry[3]}
end
-- HUDdle 0.9.3 marker/icon types. No evidence of an independent mission.
local markers={
    byfxe0b="deploy_flag_area_marker",aohkmt0="cy_convoy_end_marker",
    bqwdn75="deploy_flag_area_marker_bot_base",apedwj7="cy_factory_world_gate_icon",
    ad7cheo="deploy_flag_area_marker_bug_hive",ces2moc="cy_factory_world_access_point_icon"
}
for alias,kind in pairs(markers) do
    aliases[#aliases+1]={alias,kind,false,"observe"}
end
local panelFields={
    ["9276521f"]="objective_index",f922148="stage",["242dcfa5"]="progress",
    ef933666="current_count",["262eac6c"]="objectives_completed",d26871c0="objective_type",
    ["532c807a"]="objective_id",["9c38c179"]="phase"
}
local panelNames={current_stage=true,total_count=true,required_count=true,remaining_count=true,time_remaining=true}
for _,name in pairs(panelFields) do panelNames[name]=true end
-- HUDdle ob_state boolean names. Deliberately exclude progress, counters,
-- hidden and active: these can change without the objective ending.
local completionNames={
    completed=true,complete=true,done=true,finished=true,
    is_completed=true,is_complete=true,is_done=true,is_finished=true,
    objective_completed=true,objective_complete=true,cleared=true,is_cleared=true,
    succeeded=true,success=true,destroyed=true,is_destroyed=true
}
local function schema(N,entry)
    local info=N.object_info(entry[1])
    if not info or type(info.fields)~="table" then return end
    local t={entity=entry[4],alias=entry[1],kind=entry[2],generic=entry[3] or entry[2]=="objective"}
    for _,f in pairs(info.fields) do
        local id=type(f.id)=="number" and string.format("%08x",f.id%4294967296) or tostring(f.id):lower()
        id=id:gsub("^0x",""):gsub("^0+","")
        local name=type(f.name)=="string" and f.name~="" and f.name
        if id=="8bbeb160" or name=="position" then t.pos=name or "position" end
        if id=="2cbc16a4" or name=="hidden" then t.hidden=name or "hidden" end
        if id=="b19ad128" or name=="active" then t.active=name or "active" end
        if t.entity then
            if id=="ed74b77c" or name=="disabled" then t.disabled=name or "disabled" end
            if id=="9ddf0683" or name=="max_health" then t.hasHealth=true end
            if id=="82830aed" or name=="state" then t.state=name or "state" end
            if id=="42f29da2" or name=="destroyed" then t.destroyed=name or "destroyed" end
        else
            if id=="b7b56cc" or name=="objective_state" then t.state=name or "objective_state" end
            if id=="9276521f" or name=="objective_index" then t.index=true end
            if id=="42f29da2" or (completionNames[name] and not panelFields[id]
                and id~="8bbeb160" and id~="b7b56cc" and id~="2cbc16a4" and id~="b19ad128") then
                t.completion=t.completion or {}
                t.completion[name or "destroyed"]=true
            end
        end
        local label=panelFields[id] or (name and panelNames[name] and name)
        if t.entity=="observe" and (id=="f298010f" or name=="enabled") then label="enabled" end
        if label then
            t.extra=t.extra or {}
            t.extra[label]=name or label
        end
    end
    if t.entity then
        -- Some builds expose only an activation flag. Never invent coordinates.
        if t.pos and t.active and t.kind:match("^objective_.*_terminal$") then
            t.terminal=true
            t.entity=t.kind:gsub("^objective_",""):gsub("_terminal$",""):gsub("_main$","")
        end
        if t.disabled or t.state or t.active or t.destroyed or t.pos then return t end
        return
    end
    if t.pos and t.state then
        t.observeOnly=t.generic and not (t.hidden and t.index)
        return t
    end
end

-- Read only replicated objects listed for a session member. Never infer IDs.
local function enumerate(G,session,n,me,clock)
    local ok,host=pcall(G.game_session_host,session)
    if not ok or not host or host=="" then host=nil end
    n.role=host and (host==me and "host" or "guest") or "unknown"
    local members,seen={},{}
    local function include(peer)
        if peer and peer~="" and not seen[peer] and #members<8 then
            seen[peer]=true
            members[#members+1]=peer
        end
    end
    include(host)
    include(me)
    for _,method in ipairs({"peers","other_peers"}) do
        local success,list=pcall(G[method],session)
        if success and type(list)=="table" then
            for key,value in pairs(list) do
                if value==true and type(key)==type(me) then include(key)
                elseif type(key)==type(me) and type(value)=="table" then include(key)
                elseif type(value)==type(me) then include(value) end
            end
        end
    end
    local previous=n.live or {}
    n.queue,n.me,n.live,n.owned={},me,{},0
    n.remote,n.failed,n.members=0,0,#members
    -- Resolve duplicate listings during migration against the current owner.
    for i=1,#members do
        local peer=members[i]
        local success,ids=pcall(G.objects_owned_by,session,peer)
        if success and type(ids)=="table" then
            for key,value in pairs(ids) do
                local id=value==true and key or value
                if type(id)=="number" and id>=0 and id<32767 and id%1==0 then
                    if not n.live[id] then
                        n.queue[#n.queue+1]=id
                        n.live[id]=peer
                    elseif n.live[id]~=peer then
                        local valid,owner=pcall(G.game_object_owner,session,id)
                        if valid and owner==peer then n.live[id]=peer end
                    end
                end
            end
        else
            n.failed=n.failed+1
        end
    end
    -- Consume from the tail, host first even when the local list is large.
    local listed=n.queue
    n.queue={}
    for i=#listed,1,-1 do
        local id=listed[i]
        local peer=n.live[id]
        if peer==me then n.owned=n.owned+1 else n.remote=n.remote+1 end
        if previous[id]~=peer then n.known[id],n.rows[id]=nil,nil end
        local old=n.known[id]
        if not old or (old.expire and (old.expire<=clock or old.checked<#n.types)) then
            n.queue[#n.queue+1]=id
        end
    end
end

local function owned(G,session,id,peer)
    return G.game_object_exists(session,id)==true and G.game_object_owner(session,id)==peer
end

-- Yield even in the middle of an object to bound type checks per frame.
function objectives.pump(s)
    local N,G=E.Network or Network,E.GameSession or GameSession
    if not N or not N.object_info or not G or not s.session then return end
    local n=s.networkSites
    if not n then
        n={types={},known={},rows={},due=0,cursor=1,checks={},removed={}}
        s.networkSites=n
    end
    -- Metadata can arrive later than the session. Append recovered schemas
    -- without changing type indices in an in-flight scan or negative cache.
    if not n.resolved then n.resolved,n.slots={},{} end
    if n.retry and s.clock>=n.retry then n.cursor,n.retry=1,nil end
    if n.cursor<=#aliases then
        for i=n.cursor,math.min(n.cursor+11,#aliases) do
            if not n.resolved[i] then
                local entry=aliases[i]
                local ok,t=pcall(schema,N,entry)
                if ok and t then
                    n.types[#n.types+1]=t
                    n.resolved[i]=true
                    n.due=0
                end
                if build8Candidates:find("="..entry[1],1,true) then
                    local slot=n.slots[i] or (#n.checks+1)
                    n.slots[i]=slot
                    local result=entry[2].."="..(not ok and "error" or not t and "unavailable"
                        or t.observeOnly and "observe" or "matched")
                    if n.checks[slot]~=result then n.reported=nil end
                    n.checks[slot]=result
                end
            end
            n.cursor=i+1
        end
        if n.cursor>#aliases then
            n.ready=true
            n.retry=s.clock+(#n.types==0 and 2 or 8)
        elseif not n.ready then return end
    end
    if #n.types==0 then return end
    local session=s.session
    if not n.queue then
        if s.clock<n.due then return end
        n.due=s.clock+2
        local valid,me=pcall(N.peer_id)
        if not valid or not me or me=="" then
            n.live,n.known,n.rows={},{},{}
            return
        end
        enumerate(G,session,n,me,s.clock)
        for id in pairs(n.known) do
            if not n.live[id] then
                if n.rows[id] then n.removed[#n.removed+1]=n.rows[id].key end
                n.known[id]=nil
                if not (n.rows[id] and not n.rows[id].entity and n.rows[id].closed) then n.rows[id]=nil end
            end
        end
    end
    local budget=480
    for _=1,12 do
        local id=n.queue[#n.queue]
        if not id then n.queue=nil; break end
        local ok,valid=pcall(owned,G,session,id,n.live[id])
        if ok and valid then
            local old=n.known[id]
            local first=n.resume or (old and old.expire>s.clock and old.checked+1) or 1
            for i=first,#n.types do
                if budget==0 then n.resume=i; return end
                budget=budget-1
                local t=n.types[i]
                local ok,match=pcall(G.game_object_is_type,session,id,t.alias)
                if ok and match==true then n.known[id]=t; break end
                if not ok or match~=false then n.incomplete=true end
            end
            if not n.known[id] or n.known[id].expire then
                -- An exception or nil is not a negative identification.
                local expiry=old and old.expire>s.clock and old.expire or s.clock+8+id%3
                n.known[id]=nil
                if not n.incomplete then n.known[id]={expire=expiry,checked=#n.types} end
            end
        end
        table.remove(n.queue)
        n.resume,n.incomplete=nil,nil
    end
end

local function sample(G,session,id,t,owner,diagnostic,prior)
    if not owned(G,session,id,owner)
        or G.game_object_is_type(session,id,t.alias)~=true then return end
    local function read(field)
        if field then return G.game_object_field(session,id,field) end
    end
    local function flag(v) return v==false or v==true or v==0 or v==1 end
    local fields,extra={},{}
    local completed,incomplete=false,false
    if t.completion then
        for name in pairs(t.completion) do
            local ok,v=pcall(read,name)
            if ok and flag(v) then
                completed=completed or v==true or v==1
                fields[name]=v
                extra[#extra+1]=name.."="..tostring(v)
            else
                incomplete=true
                extra[#extra+1]=name.."=unavailable"
            end
        end
    end
    local function optional(field)
        local ok,v=pcall(read,field)
        if ok then return v end
    end
    local state,hidden,active=optional(t.state),optional(t.hidden),optional(t.active)
    local disabled,destroyed=read(t.disabled),read(t.destroyed)
    if not t.entity and not completed and state~=2 and state~=3 and t.hidden and not flag(hidden) then return end
    if t.entity and state~=2 and destroyed~=true and destroyed~=1 and
        ((t.hidden and not flag(hidden)) or (t.destroyed and not flag(destroyed))) then return end
    local x,y,z
    if t.pos then
        local ok,p=pcall(read,t.pos)
        if ok and p then x,y,z=E.Vector3.to_elements(p) end
        if not (x and y and z and math.abs(x)<1e6 and math.abs(y)<1e6 and math.abs(z)<1e6) or x*x+y*y+z*z<.01 then
            -- Some completed objects lose their position on the same tick.
            -- Prior coordinates can retire that instance, never create a target.
            if not prior or prior.kind~=t.kind or not prior.x or not
                (completed or state==2 or (not t.entity and state==3) or destroyed==true or destroyed==1) then return end
            x,y,z=prior.x,prior.y,prior.z
        end
    elseif not t.entity or not diagnostic then return end
    if t.extra then
        for label,name in pairs(t.extra) do
            local ok,v=pcall(read,name)
            if ok and (type(v)=="number" or type(v)=="boolean") then
                fields[label]=v
                extra[#extra+1]=label.."="..tostring(v)
            end
        end
    end
    if #extra>1 then table.sort(extra) end
    local detail=#extra>0 and (" "..table.concat(extra," ")) or ""
    if t.entity then
        detail=detail.." disabled="..tostring(disabled).." destroyed="..tostring(destroyed)
    end
    return fields,x,y,z,state,hidden,active,detail,disabled,destroyed,completed,incomplete
end

local holeSources={
    bug_spawner_scavenger=true,bug_spawner_hunter=true,bug_spawner_warrior=true,
    bug_spawner_spitter=true,bug_spawner_hiveguard=true,bug_spawner_boomer=true,
    bug_spawner_base=true,bug_spawner_prowler=true,bug_spawner_bile_titan=true
}
-- Map-scoped terminal facts win over stale snapshots and ownership churn.
-- Never treat a temporary disable, missing field or unloading as completion.
local function indexOf(o)
    local i=o.fields and o.fields.objective_index
    if type(i)=="number" and i>=0 then return i end
end
local function gap(a,b)
    return (a.x-b.x)^2+(a.y-b.y)^2+(a.z-b.z)^2
end
local function family(o)
    if not o.entity then return o.kind end
    return holeSources[o.kind] and "hole" or o.entity
end

-- Keep identities per map. A repeated index can describe distinct sites.
-- A second pass lets a terminal sample defeat simultaneous stale replicas.
function objectives.withHistory(s,rows)
    local history=s.records or {}
    s.records=history
    local merged,represented,bindings={},{},{}
    for id,o in pairs(rows) do
        if o.x and not o.terminal and (o.entity~="observe" or holeSources[o.kind]) then
            local index=indexOf(o)
            local base=family(o)
            local key=base.."#"..tostring(id)..":"..tostring(index)
            local prior=history[key]
            if prior and (o.entity or prior.closed) and gap(o,prior)>2.25 then
                key=key..string.format("@%.1f,%.1f,%.1f",o.x,o.y,o.z)
                prior=history[key]
            end
            if not prior or not prior.closed then
                history[key]={kind=o.kind,key=o.key,x=o.x,y=o.y,z=o.z,entity=o.entity,
                    state=o.state,closed=o.closed,blocked=o.blocked or o.closed,disabled=o.disabled,
                    fields={objective_index=index},extra=" retained=true"}
            end
            bindings[id]=key
            represented[key]=true
        end
        merged[id]=o
    end
    local closed={}
    for key,o in pairs(history) do
        if o.closed then
            local base=family(o)
            closed[base]=closed[base] or {}
            closed[base][#closed[base]+1]=o
        end
        if not represented[key] and (o.closed or o.disabled) then merged[key]=o end
    end
    for id,key in pairs(bindings) do
        local o=rows[id]
        if history[key].closed and not o.closed then
            merged[id]=history[key]
        elseif closed[family(o)] then
            for _,dead in ipairs(closed[family(o)]) do
                local a,b=indexOf(o),indexOf(dead)
                if gap(o,dead)<=2.25 and (a==b or (o.entity and (not a or not b))) then
                    merged[id]=dead
                    break
                end
            end
        end
    end
    return merged
end

function objectives.collect(s,lines,diagnostic)
    local n=s.networkSites
    if not n then return objectives.withHistory(s,{}) end
    for id,t in pairs(n.known) do
        if t.alias then
            local ok,fields,x,y,z,state,hidden,active,extra,disabled,destroyed,completed,incomplete=
                pcall(sample,E.GameSession or GameSession,s.session,id,t,n.live[id],diagnostic,n.rows[id])
            if ok and fields then
                local o=n.rows[id]
                if not o or o.kind~=t.kind then o={kind=t.kind,key=t.kind.."#"..id} end
                if not o.extra or state~=o.state or hidden~=o.hidden or active~=o.active or extra~=o.extra
                    or (x and (not o.x or (x-o.x)^2+(y-o.y)^2+(z-o.z)^2>1)) then
                    lines[#lines+1]=string.format("%s %s pos=%s state=%s hidden=%s active=%s",t.entity and "entity" or "objective",o.key,x and string.format("%.1f,%.1f,%.1f",x,y,z) or "none",tostring(state),tostring(hidden),tostring(active)).." alias="..t.alias.." prev="..tostring(o.state)..extra
                end
                o.x,o.y,o.z,o.state=x,y,z,state
                o.closed=completed or state==2 or state==3
                o.hidden,o.active=hidden,active
                o.extra=extra
                -- Hidden survey coordinates describe the search circle until discovery.
                o.searchArea=state==0 and x~=nil and (hidden==true or hidden==1)
                    and (o.kind=="gen_seismic_probe" or o.kind=="gen_prospecting_drill")
                o.blocked=o.closed or incomplete or t.observeOnly or active==false or active==0
                    or ((hidden==true or hidden==1) and not o.searchArea)
                    or (state~=0 and state~=1)
                    or (t.generic and not o.searchArea and hidden~=false and hidden~=0)
                    or (t.active and active~=true and active~=1)
                if o.closed and o.fields and fields.objective_index==nil then
                    fields.objective_index=o.fields.objective_index
                end
                o.fields,o.entity,o.terminal=fields,t.entity,t.terminal
                if t.entity then
                    -- Destroyed spawners can keep disabled=false. Apply the
                    -- damage-state rule only to physical spawners, never terminals.
                    local spawner=t.disabled and not t.terminal and (t.hasHealth or
                        holeSources[t.kind] or t.entity=="portal" or t.entity=="ship" or t.entity=="factory"
                        or t.entity=="shrieker_nest" or t.entity=="gunship" or t.entity=="stalker_lair")
                    o.closed=destroyed==true or destroyed==1 or (spawner and state==2) or false
                    o.explicitEnabled=disabled==false or disabled==0
                    o.disabled=disabled==true or disabled==1
                    o.blocked=not x or t.entity=="observe" or o.disabled or o.closed
                        or (not t.terminal and disabled~=false and disabled~=0) or hidden==true or hidden==1
                        or (t.active and active~=true and active~=1)
                end
                n.rows[id]=o
            else
                if not (n.rows[id] and not n.rows[id].entity and n.rows[id].closed) then n.rows[id]=nil end
                n.known[id]=nil
                lines[#lines+1]=(ok and "lost " or "field unavailable ")..t.kind.."#"..id
            end
        end
    end
    return objectives.withHistory(s,n.rows)
end

-- Previously observed tasks can have no visibility field in older schemas.
local tasks={
    bug_foggenerator=true,bug_purge_hatchery=true,gen_raise_flag=true,gen_truth_transmitter=true,
    bug_destroy_stalker_lair=true,bug_shrieker_nest=true,
    cy_destroy_ammo=true,cy_destroy_detector_tower=true,cy_destroy_fuel=true,
    cy_destroy_stratagem_blocker=true,cy_mortar_emplacement=true,cy_shutdown_grinder=true,
    gen_destroy_research_station=true,gen_evacuate_civilians=true,gen_find_escape_pod=true,
    gen_icbm=true,gen_military_uplink=true,gen_prospecting_drill=true,gen_radar_station=true,
    gen_refueling_station=true,gen_restore_power=true,gen_retrieve_codes=true,
    gen_seaf_gun=true,gen_seismic_probe=true,
    objective_09f5f3af=true,objective_293dab89=true,objective_68f16ca3=true,
    objective_850d9b7a=true,objective_9d60863b=true
}
-- Other named spatial objectives from HUDdle 0.9.3 require a live, explicit
-- visible flag. Exclude kill counters, horde totals, markers and extraction.
local visibleTasks={
    bug_assassinate_chargers=true,bug_assassinate_commander=true,bug_assassinate_striders=true,
    bug_central_core=true,bug_destroy_stratagem_blocker=true,bug_retrieve_larva=true,
    bug_tcs_01=true,bug_tcs_02=true,bug_tcs_02_destroy_eggs=true,
    cy_aa_emplacement=true,cy_assassinate_devastator=true,cy_assassinate_fabricator=true,
    cy_assassinate_lt=true,cy_chemicals=true,cy_destroy_airbase=true,
    cy_destroy_command_bunker=true,cy_destroy_communication=true,cy_destroy_control_tower=true,
    cy_destroy_gunship=true,cy_hack_refinery=true,cy_neutralize_cannon=true,
    cy_orbital_cannon=true,cy_samsite=true,
    gen_collect_data=true,gen_colony_relay=true,gen_extract_civilians=true,
    gen_investigate_research_station=true,gen_oil_pickup=true,gen_oilpump=true,gen_upload_data=true,
    il_flesh_labs=true,il_investigate_crashed_harvester=true,il_raise_flag=true,
    il_retrieve_artifact=true,il_upload_data=true
}
local buildings={
    bug_spawner_shrieker="shrieker_nest",
    spawner_factory_conscript_standard="factory",spawner_factory_conscript_phalanx="factory",
    il_spawner_portal="portal",il_spawner_ship="ship"
}

local function eligible(o)
    if o.closed or o.blocked or not o.x or not o.y or not o.z then return false end
    if o.entity then
        return buildings[o.kind]==o.entity and o.state==0 and o.disabled==false
    end
    return (tasks[o.kind] or (visibleTasks[o.kind] and (o.hidden==false or o.hidden==0)))
        and (o.state==0 or o.state==1)
end

objectives.family=family
-- Only a current task
-- can authorize a more precise approach, and ambiguous matches keep its pin.
local models={
    gen_destroy_research_station="research_station",gen_seaf_gun="seaf_gun",
    gen_military_uplink="military_uplink",gen_find_escape_pod="escape_pod",
    gen_raise_flag="raise_flag",gen_truth_transmitter="truth_transmitter",
    cy_destroy_detector_tower="detector_tower",cy_destroy_stratagem_blocker="stratagem_blocker",
    cy_destroy_fuel="destroy_fuel_silo",bug_destroy_stalker_lair="stalker_lair"
}
local terminals={
    gen_upload_data="upload_data",il_upload_data="upload_data",gen_collect_data="collect_data",
    gen_colony_relay="colony_relay",gen_oil_pickup="oil_pickup",gen_oilpump="oil_pump",
    cy_orbital_cannon="orbital_cannon",cy_destroy_control_tower="control_tower",
    cy_destroy_communication="destroy_communication",bug_destroy_stratagem_blocker="stratagem_blocker",
    gen_radar_station="radar_station",gen_refueling_station="refueling",
    gen_military_uplink="military_uplink",gen_evacuate_civilians="evacuate_civilians",
    cy_destroy_stratagem_blocker="stratagem_blocker",cy_shutdown_grinder="grinder"
}
local function approach(parent,seen,clock,rows)
    local expected=models[parent.kind]
    if not expected or not seen or not clock then return end
    local match
    for _,m in pairs(seen) do
        if m.kind==expected and m.last==clock and m.miss==0 and not m.rubble and not m.closed and not m.uncertain
            and m.bits and m.bits:find("1",1,true) and gap(parent,m)<=12^2 then
            if match then return end
            match=m
        end
    end
    if not match or gap(parent,match)<1 then return end
    for _,o in pairs(rows) do
        if o~=parent and o.kind==parent.kind and o.x and gap(o,match)<=12^2 then return end
    end
    -- Motion uses table identity to detect a destination change. Keep this
    -- waypoint stable while the same network instance remains selected.
    local point=parent.approachPoint or {key=parent.key,kind=parent.kind}
    parent.approachPoint=point
    point.state,point.fields,point.closed=parent.state,parent.fields,parent.closed
    point.x,point.y,point.z=match.x,match.y,match.z
    return point
end
local function linked(task,child)
    if not child.entity or child.blocked or child.closed or not child.x or gap(task,child)>45^2 then return end
    local a,b=indexOf(task),indexOf(child)
    if child.terminal then
        return a and a==b and terminals[task.kind]==child.entity and
            (child.active==true or child.active==1) and not child.disabled and "terminal"
    end
    if not eligible(child) then return end
    if a and b then return a==b and "index" end
    if task.kind=="objective_293dab89" and child.entity=="portal" then return "nearby" end
end

function objectives.select(rows,seen,x,y,z,clock,previous,current,memory)
    local probes,prerequisite=false,false
    local live,parents={},{}
    for _,o in pairs(rows) do
        if eligible(o) then
            live[#live+1]=o
            if not o.entity then parents[#parents+1]=o end
            if o.kind=="gen_seismic_probe" then probes=true end
            if o.kind=="gen_retrieve_codes" or o.kind=="gen_restore_power" then prerequisite=true end
        end
    end
    local details=objectives.fuse and objectives.fuse(rows,seen,clock,memory,live,parents,x,y,z) or {}
    local function distance(o) return (o.x-x)^2+(o.y-y)^2+(o.z-z)^2 end
    local function prefer(a,b)
        if not b then return true end
        local da,db=distance(a),distance(b)
        if da~=db then return da<db end
        if current and (a.key==current.key or b.key==current.key) then return a.key==current.key end
        return a.key<b.key
    end
    local best
    for _,o in ipairs(live) do
        if not (probes and o.kind=="gen_prospecting_drill" or prerequisite and o.kind=="gen_icbm")
            and prefer(o,best) then best=o end
    end
    if not best then return nil,math.huge,nil,"none" end
    local parent
    if not best.entity then parent=best
    else
        for _,o in ipairs(parents) do
            if (not details.excluded or not details.excluded[o]) and distance(o)<=28^2
                and linked(o,best) and prefer(o,parent) then parent=o end
        end
    end
    if parent and distance(parent)<=28^2 then
        local child,why,rank
        for _,o in pairs(rows) do
            local reason=(not details.excluded or not details.excluded[o]) and linked(parent,o)
            if reason then
                local priority=reason=="nearby" and 2 or 1
                if not rank or priority<rank or priority==rank and prefer(o,child) then
                    child,why,rank=o,reason,priority
                end
            end
        end
        if child then return child,math.sqrt(distance(child)),parent,why end
        local exact=details[parent] or approach(parent,seen,clock,rows)
        if exact then return exact,math.sqrt(distance(exact)),parent,"confirmed-model" end
        return parent,math.sqrt(distance(parent)),nil,parent.searchArea and "search-area" or "area"
    end
    return best,math.sqrt(distance(best)),nil,best.localSite and "live-model" or best.searchArea and "search-area" or "nearest"
end
end
