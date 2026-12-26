-- A local visual hint only. Never change network state or mission completion.
local appearance={}
do
-- Exact model and visibility matches from the HUDdle 0.9.3 comparison,
-- with the two locally observed 16-mesh variants and legacy factory poses.
local hole19,hole16="1110001111111100000","1110001111100000"
local factory20,factory21="00011100000111110000","000000000001111100000"
local presets={
    ["60302481eef86dd1"]={"0001111111100000"}, -- local destroyed station sample
    ["095686275a113614"]={hole16},
    ["2670e0047b2eb409"]={"00011111111111111100000"},
    ["2e454bd4d24eb04a"]={hole19,hole16},
    ["3b3327050e8c2c23"]={hole19},
    ["5fbf41e3daedc606"]={"111000111111111111111100"},
    ["691d6c666bfaccf5"]={"111000111111111111111110"},
    ["a2a86454f67fbc47"]={"11111100000111111111",factory20,factory21},
    ["a57ae2a703c02899"]={factory20,factory21},
    ["a83587cbff25c79e"]={hole19,hole16},
    ["a8ae6952b375ef6c"]={"11100000111111000000000"},
    ["aa28caf964d05500"]={"11100011111000000"},
    ["bdf743b3686eede4"]={"000111100000"},
    ["d6a27adb179ad4ff"]={hole19},
    ["e02e6bd34b606a85"]={"11100011111000000"},
    ["f5f3207ca1b3a5d6"]={hole16}
}
local function valid(bits)
    return type(bits)=="string" and #bits<=24 and bits:match("^[01]+$")
        and bits:find("0",1,true) and bits:find("1",1,true)
end

-- Append only bounded, plain data records. No dependency on Chef's storage.
local known,path,loaded,count={},nil,false,0
local function loadSamples()
    if not (io and io.open and os and os.getenv) then return end
    local dir=os.getenv("APPDATA")
    if not dir or dir=="" then return end
    path=dir.."/Arrowhead/Helldivers2/EousAppearance.v1.txt"
    local f=io.open(path,"rb")
    if not f then return end
    local ok,data=pcall(f.read,f,16385)
    pcall(f.close,f)
    if not ok or (data and #data>16384) then path=nil; return end
    if data and data:sub(-1)~="\n" then path=nil end
    for line in (data or ""):gmatch("([^\n]*)\n") do
        local id,bits=line:match("^([0-9a-f]+) ([01]+)$")
        if id and #id==16 and valid(bits) then
            known[id..bits]=true
            count=count+1
            if count>=256 then break end
        end
    end
end
local function remember(id,bits)
    if count>=256 or #id~=16 or not id:match("^[0-9a-f]+$") then return end
    known[id..bits]=true
    count=count+1
    if not path then return end
    local f=io.open(path,"ab")
    if f then
        pcall(f.write,f,id," ",bits,"\n")
        pcall(f.close,f)
    end
end

-- confirmedDead is tri-state: false = verified live, nil = unknown, true =
-- independently confirmed destroyed. Notifications are never a training input.
function appearance.observe(s,o,r,clock,confirmedDead)
    if not loaded then
        loaded=true
        if not pcall(loadSamples) then path=nil end
    end
    local a=o.appearance
    if not a or a.epoch~=s.scoutEpoch or a.id~=o.id or a.key~=o.key
        or clock<a.time or clock-a.time>3 then
        a={epoch=s.scoutEpoch,id=o.id,key=o.key}
        o.appearance=a
    end
    if a.time and clock-a.time<1.5 then return end
    local bits,anim=r.bits,r.anim
    local same=a.bits==bits and a.anim==anim
    a.time,a.bits,a.anim=clock,bits,anim
    o.rubble,o.uncertain=false,true
    if not valid(bits) then
        o.stable,a.votes,a.live,a.baseline=0,0,0,nil
        return
    end
    o.stable=same and (o.stable or 0)+1 or 1
    a.live=confirmedDead==false and (same and (a.live or 0)+1 or 1) or 0
    a.votes=confirmedDead==true and (same and (a.votes or 0)+1 or 1) or 0
    if o.stable<2 then return end
    o.uncertain=false
    for _,preset in ipairs(presets[o.id] or {}) do
        if preset==bits then o.rubble=true; return end
    end
    local key=o.id..bits
    if a.live>=2 then a.baseline=bits end
    if not known[key] and a.votes>=3 and a.baseline and #a.baseline==#bits
        and a.baseline~=bits then
        pcall(remember,o.id,bits)
    end
    o.rubble=known[key]==true
end
end
