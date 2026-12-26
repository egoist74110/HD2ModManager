-- MDL3.audio public API. Never use FFI, shell playback, or game-bank replacement.
local function newVoice(log)
    local ns="mods/eous/companion"
    local groups={
        summon={1.0,"v01","v02"}, dismiss={1.0,"v26","v03"},
        revive={2,"v11","v05","giggle"}, dead={2,"v25","v24"},
        wake={5,"v14","v17"}, alert={9,"v23","v16","v14","v17"},
        hurt={12,"v20","v07"}, chase={25,"v18","v10","q"},
        sleep={35,"v13","v12"}, curious={35,"v04","v09","q","giggle"}
    }
    local order={"summon","dismiss","revive","dead","wake","alert","hurt","chase","sleep","curious"}
    local keys,seen={},{}
    for _,event in ipairs(order) do
        for i=2,#groups[event] do
            local key=groups[event][i]
            if not seen[key] then keys[#keys+1]=key; seen[key]=true end
        end
    end
    local api,stage,pending,previewing
    local now,busy,retry,probe=0,0,0,0
    local last,cooldown,sequence={},{},0
    local random=73
    local function invoke(name,...)
        if not api or type(api[name])~="function" then return false,"unavailable" end
        local ok,value,why=pcall(api[name],...)
        if not ok then return false,tostring(value) end
        return value,why
    end
    local function stop()
        pending=nil
        if busy>now then invoke("stop",ns,"voice") end
        busy,previewing=0,nil
    end
    local function release()
        stop()
        if api then invoke("release",ns) end
        api,stage,retry,probe=nil,nil,0,0
    end
    local function say(event,s,preview)
        local group=groups[event]
        if not group or settings.volume<=0 or (not preview and now<(cooldown[event] or 0)) then return end
        if previewing then stop() end
        local priority=preview or event=="summon" or event=="dismiss" or event=="revive" or event=="dead" or event=="wake"
        if not priority and (pending or now<busy+.65) then return end
        if priority then stop() end
        random=(random*48271+math.floor(now*1000)+1)%2147483647
        -- Least recently heard, across all events. Break ties randomly.
        local i,oldest=nil,math.huge
        for offset=0,#group-2 do
            local index=2+(random+offset)%(#group-1)
            local stamp=last[group[index]] or 0
            if stamp<oldest then i,oldest=index,stamp end
        end
        previewing=preview
        pending={event=event,index=i,expires=now+(preview and 2.5 or event=="summon" and 3 or .65),
            unit=(preview or event~="dismiss") and s.unit or nil,world=s.world,pos={s.x,s.y,s.z},attempt=now}
    end
    local function tick(dt,getWorld)
        if settings.volume==0 then return end
        now=now+dt
        if pending and (now>pending.expires or pending.world~=getWorld()) then pending=nil end
        if now>=probe then
            probe=now+1
            local service=type(MDL3)=="table" and MDL3.audio or nil
            if type(service)~="table" or (tonumber(service.api) or 0)<1 then service=nil end
            if service~=api then
                local saved,wasPreview=pending,previewing
                release()
                pending,api,stage,probe=saved,service,0,now+1
                previewing=wasPreview
                if api then log("audio api "..tostring(api.api)) end
            end
        end
        if not api then return end
        -- Only one registration per frame. Put summon/dismiss first and allow
        -- them to play while the loader uploads less urgent reactions.
        if stage<#keys+2 and now>=retry then
            local ok,why
            if stage==0 then ok,why=invoke("define_format",ns,voiceFormat)
            elseif stage==1 then ok,why=invoke("pool",ns,{voice=1})
            else
                local key=keys[stage-1]
                ok,why=invoke("upload",ns,key,voiceData[key])
            end
            if ok then stage=stage+1
            else retry=now+2; log("audio registration waiting "..tostring(why)) end
        end
        local p=pending
        if not p or stage<3 or now<p.attempt then return end
        p.attempt=now+.08
        local group=groups[p.event]
        local key=group[p.index]
        if not invoke("ready",ns,key) then
            if last[key] then return end
            local alternate=2+(p.index-1)%(#group-1)
            if last[group[alternate]] or not invoke("ready",ns,group[alternate]) then return end
            p.index,key=alternate,group[alternate]
        end
        local opts={role="voice",volume=settings.volume}
        if tonumber(api.api)>=2 then
            if p.unit then opts.unit=p.unit; opts.node=1 else opts.pos=p.pos end
            opts.spatial={min=2,max=16,rolloff="linear",doppler=false}
        end
        local accepted=invoke("play",ns,key,opts)
        if not accepted then return end
        pending=nil
        sequence=sequence+1
        last[key]=sequence
        local social=p.event=="curious" or p.event=="chase" or p.event=="sleep"
        if not previewing then cooldown[p.event]=now+group[1]*(social and settings.socialDelay or 1) end
        local data=voiceData[key]
        local padding=data:sub(-2)=="==" and 2 or (data:sub(-1)=="=" and 1 or 0)
        busy=now+(#data/4*3-padding)/262*512/48000+.1
        log("audio submitted "..p.event.." "..key)
    end
    local function stopPreview() if previewing then stop() end end
    return {say=say,stop=stop,release=release,tick=tick,stopPreview=stopPreview}
end
