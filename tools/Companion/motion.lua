-- Duration in seconds. Keep the order stable for reproducible playback.
local gestures={
    {"scan",2.5,"左右张望","转头观察两侧。"},
    {"tilt",1.9,"歪头看你","侧过头看着你。"},
    {"yawn",2.2,"打哈欠","闭眼仰头，耳朵放松。"},
    {"stretch",2.4,"伸展身体","向两侧举起手臂。"},
    {"rub",2.1,"揉眼睛","抬手轻轻擦眼睛。"},
    {"bounce",1.15,"原地小跳","开心地向上跳一次。"},
    {"spin",1.8,"开心转身","原地转一圈，不绕玩家移动。"},
    {"twitch",1.6,"耳朵摆动","左右耳朵交替轻动。"}
}
-- Shared menu order and playlist. The first eight IDs stay compatible.
-- Columns: id, duration, label, category, optional voice group and cue offset.
local previews={}
for _,g in ipairs(gestures) do previews[#previews+1]={g[1],g[2],g[3],"待机"} end
for _,g in ipairs({
    {"look",2,"抬头","日常"},{"play",1.6,"双跳","日常","curious",.05},{"orbit",4.15,"绕圈","日常"},{"wave",2,"挥手","日常","chase",.1},
    {"drowsy",2,"犯困","睡眠"},{"sleep",3,"睡觉","睡眠","sleep",.25},{"wake",1.5,"惊醒","睡眠","wake",.4},
    {"skywatch",1.65,"抬头预警","战斗"},{"cover",1.2,"受惊护头","战斗","alert",.1},{"concern",1.2,"受伤担忧","战斗","hurt",.1},
    {"panic",1.5,"阵亡转圈","特殊","dead",0},{"rejoin",1.6,"复活重逢","特殊","revive",.1},
    {"happy",2,"开心","情绪"},{"afraid",2,"害怕","情绪"},{"worried",2,"担忧","情绪"},
    {"bored",2.5,"无聊","情绪"},{"curious",2,"好奇","情绪"},
    {"ring",1,"召唤光圈","特效"},{"stars",1.6,"星星","特效"},{"alert",1.4,"感叹号","特效"},{"bubbles",2,"睡眠气泡","特效"}
}) do previews[#previews+1]=g end
for _,v in ipairs({{"summon","召唤"},{"dismiss","收回"},{"revive","复活"},{"dead","阵亡"},
    {"wake","惊醒"},{"alert","警告"},{"hurt","受伤"},{"chase","追赶"},{"sleep","入睡"},{"curious","好奇"}}) do
    previews[#previews+1]={"voice_"..v[1],2.65,v[2],"语音",v[1]}
end
local previewCount=#previews
previews[#previews+1]={"all",0,"全部依次演示","演示"}
previews[#previews+1]={"stop",0,"停止演示","演示"}

-- Plain data only. Never execute a user's configuration as Lua.
local function settingsFrom(text,legacy)
    local opt={summonkey=8,autoguide=false,personality=0,volume=55,distance=.92,frequency=1,look=true,play=true,
        orbit=true,wave=true,sleep=true,effects=true,
        lookwait=1.5,playwait=8,orbitwait=14,sleepwait=60,
        emotions=true,recovery=4,boredwait=20,
        encounter=true,cover=true,skywatch=true,concern=true,panic=true,rejoin=true,
        aimavoid=true,cameraavoid=true,personalspace=true,wallavoid=true,
        randomidle=true,idlemin=4,idlemax=9,idlerate=1}
    for _,g in ipairs(gestures) do opt[g[1]]=true end
    local limits={summonkey={1,11},personality={0,4},recovery={1,15},boredwait={5,120},volume={0,100},distance={.8,1.3},frequency={.67,1.5},
        lookwait={.5,10},playwait={2,60},orbitwait={3,90},sleepwait={10,300},
        idlemin={1,60},idlemax={1,60},idlerate={.5,2}}
    local function assign(k,v)
        local range=limits[k]
        if range then
            local n=tonumber(v)
            if n and n>=range[1] and n<=range[2] and ((k~='personality' and k~='summonkey') or n%1==0) then
                opt[k]=k=="volume" and math.floor(n) or n
            end
        elseif type(opt[k])=="boolean" then
            if v=="true" or v=="1" then opt[k]=true end
            if v=="false" or v=="0" then opt[k]=false end
        end
    end
    if legacy then assign("volume",legacy) end
    for line in (text or ""):gsub("^\239\187\191",""):gmatch("[^\r\n]+") do
        local k,v=line:lower():gsub("[;#].*$",""):match("^%s*(%a+)%s*=%s*(%S+)%s*$")
        if k then assign(k,v) end
    end
    return opt
end
local settings=settingsFrom()

-- Model space is Z up, facing -Y. Angles are local radians around bind axes.
local function distance(x,y)
    return math.sqrt(x*x+y*y)
end

local function turn(s,dx,dy,dt)
    if distance(dx,dy)>.00001 then
        local angle=math.atan2(dx,-dy)-s.yaw
        s.yaw=s.yaw+math.atan2(math.sin(angle),math.cos(angle))*(1-math.exp(-15*dt))
    end
end

local function reacting(s)
    return s.reaction and s.clock<s.untilTime
end

-- Keep one stillness timer for the player. A lap must not restart the sleep
-- countdown, enqueue circular waypoints, or repeat until the player moves.
local function idleMotion(s,dt,x,y,z,probe)
    local a=s.anchor
    if not a or distance(x-a.x,y-a.y)>.09 or math.abs(z-a.z)>.08 then
        a={x=x,y=y,z=z,time=0}
        s.anchor=a
        s.orbit=nil
    end
    s.lapSpeed=0
    local demo=s.preview
    if demo and demo.name=="orbit" and not demo.tried and s.speed<.1 and probe
        and not s.aiming and not reacting(s) and not s.engagedUntil then
        demo.tried=true
        local r=distance(s.x-x,s.y-y)
        if r>=.69 and r<=settings.distance+.08 and math.abs(s.z-z)<.10 then
            s.orbit={start=math.atan2(s.y-y,s.x-x),radius=r,t=0}
        end
    end
    if (demo and not s.orbit) or s.engagedUntil or s.aiming or s.speed>=.1 or s.wake>0 or s.jump>0 or reacting(s) then
        s.orbit=nil
        a.time,a.playStart=0,nil
        return false
    end
    a.time=a.time+dt
    -- Start each action once. Finish the current action before starting the next.
    local remaining=not demo and settings.sleep and settings.sleepwait-1-s.idle or math.huge
    if remaining<=0 then s.orbit=nil; a.playStart=nil; return false end
    if a.playStart and (not settings.play or a.time-a.playStart>=1.6) then a.playStart=nil end
    if not demo and not s.orbit and not a.playStart and settings.play and not a.played
        and a.time>=settings.playwait/settings.frequency and remaining>1.6 then
        a.played,a.playStart=true,a.time
    end
    if not demo and settings.orbit and not a.tried and not a.playStart
        and a.time>=settings.orbitwait/settings.frequency and remaining>4 then
        a.tried=true
        local r=distance(s.x-a.x,s.y-a.y)
        if probe and r>=.69 and r<=settings.distance+.08 and math.abs(s.z-z)<.10 then
            s.orbit={start=math.atan2(s.y-a.y,s.x-a.x),radius=r,t=0}
        end
    end
    local lap=s.orbit
    if not lap then return false end
    lap.t=math.min(4,lap.t+dt)
    local u=lap.t/4
    local angle=lap.start+2*math.pi*u*u*(3-2*u)
    local nx,ny=a.x+lap.radius*math.cos(angle),a.y+lap.radius*math.sin(angle)
    local dx,dy=nx-s.x,ny-s.y
    local height=probe and probe(nx,ny,a.z,-math.sin(angle),math.cos(angle))
    if not height or math.abs(height-a.z)>.10 or math.abs(height-s.z)>.055 then
        s.orbit=nil
        return false
    end
    local step=distance(dx,dy)
    s.x,s.y,s.z=nx,ny,height
    s.lapSpeed=step/dt
    s.phase=(s.phase+step/.61*2*math.pi)%(2*math.pi)
    turn(s,dx,dy,dt)
    s.idle=demo and 0 or s.idle+dt
    s.speed,s.brake=0,0
    if u==1 then s.orbit=nil end
    return true
end

-- The floor callback distinguishes a real miss from an unavailable query.
local function traversable(s,dx,dy,surface,clear,optional)
    if not surface or not clear then return not optional end
    local len=distance(dx,dy)
    if len<1e-7 then return true end
    local free=clear(s.x,s.y,s.z,dx/len,dy/len,len+.35)
    if free==false then return false end
    local h,miss=surface(s.x+dx,s.y+dy,s.z)
    if not h then return not optional and not miss end
    return (not optional or free==true) and math.abs(h-s.z)<=.42,h
end

-- Allow room for the ears and scarf before turning at rest. Check only
-- intermittently, and never push towards another wall or an unverified floor.
local axes={{1,0},{-1,0},{0,1},{0,-1}}
local function wallMargin(s,surface,clear)
    if not settings.wallavoid or not clear or not surface or s.speed>=.1 or s.orbit
        or s.jump>0 or s.clock<(s.nextMargin or 0) then return end
    s.nextMargin=s.clock+.4
    for _,axis in ipairs(axes) do
        local ax,ay=axis[1],axis[2]
        if clear(s.x,s.y,s.z,ax,ay,.35)==false then
            local dx,dy=-.10*ax,-.10*ay
            local ok,h=traversable(s,dx,dy,surface,clear,true)
            if ok and h and math.abs(h-s.z)<.06 then
                s.x,s.y,s.z=s.x+dx,s.y+dy,h
                return
            end
        end
    end
end

local function vector(v)
    if type(v)~="table" then return end
    local x,y,z=tonumber(v.x),tonumber(v.y),tonumber(v.z)
    if x and y and z and math.abs(x)+math.abs(y)+math.abs(z)<1e7 then return x,y,z end
end

local emptyView={}
local function avoid(s,dt,x,y,z,surface,clear,view)
    if type(view)~="table" then view=emptyView end
    local cx,cy,cz=vector(view.camera)
    local fx,fy,fz=vector(view.forward)
    local len=fx and distance(fx,fy) or 0
    if settings.aimavoid and view.aiming==true then s.aimUntil=s.clock+.15 end
    s.aiming=settings.aimavoid and s.clock<(s.aimUntil or 0)
    -- Only the teleport fallback may hide an unplaced unit. Camera movement
    -- and failed probes must never toggle visibility.
    s.hidden=false
    local radius=s.nearCamera and .66 or .49
    s.nearCamera=settings.cameraavoid and cx~=nil and
        (s.x-cx)^2+(s.y-cy)^2+(s.z+.34-cz)^2<radius^2
    local dx,dy=s.x-x,s.y-y
    local gap=distance(dx,dy)
    local side
    if s.aiming and cx and len>.05 then
        fx,fy=fx/len,fy/len
        local depth=(s.x-cx)*fx+(s.y-cy)*fy
        local offset=(s.x-cx)*fy-(s.y-cy)*fx
        -- depth is measured in the horizontal plane, not along the 3D ray.
        local height=cz+depth*fz/len-s.z
        local overlaps=height>=-.08 and height<=.80+(s.jump>0 and .13 or 0)
        if gap<1.65 and depth>0 and overlaps and math.abs(offset)<(s.side and .72 or .49) then
            side=s.side or (offset<0 and -1 or 1)
            dx,dy=fy*side,-fx*side
        end
    end
    if not side and s.nearCamera and gap<1.65 then
        local ax,ay=s.x-cx,s.y-cy
        local d=distance(ax,ay)
        if d>.01 then dx,dy=ax/d,ay/d
        elseif len>.05 then dx,dy=fy/len,-fx/len
        else dx,dy=1,0 end
    end
    local cameraStep=s.nearCamera and gap<1.65
    if not side and not cameraStep then s.aimBlocked=nil end
    s.side=side
    s.yielding=settings.personalspace and gap<(s.yielding and .74 or .50) and math.abs(s.z-z)<.65
    if not side and not cameraStep and not s.yielding then return false end
    if not side and not cameraStep then
        if gap<.001 then dx,dy=1,0 else dx,dy=dx/gap,dy/gap end
    end
    if s.aimBlocked and s.clock<s.aimBlocked then return false end
    local step=dt*2.6
    for attempt=1,2 do
        local ok,h=traversable(s,dx*step,dy*step,surface,clear,true)
        if ok and h then
            s.x,s.y,s.z=s.x+dx*step,s.y+dy*step,h
            s.speed,s.idle,s.jump,s.brake,s.lapSpeed=2.6,0,0,0,0
            s.phase=(s.phase+step/.61*2*math.pi)%(2*math.pi)
            s.route,s.anchor,s.orbit={},nil,nil
            turn(s,dx,dy,dt)
            return true
        end
        if side then
            if s.reversed then break end
            s.reversed=true
            s.side=-side
            dx,dy=-dx,-dy
        else dx,dy=-dy,dx end
    end
    if side or cameraStep then
        s.aimBlocked=s.clock+.10
        -- Recheck both directions when a blocked corridor opens up.
        s.reversed=nil
    end
    return false
end

-- Sample the player's path by travelled distance, independent of frame rate.
local function pathSample(q,back)
    local last=q[#q]
    local at=last.arc-back
    for i=#q,2,-1 do
        local a,b=q[i-1],q[i]
        if a.arc<=at then
            local k=(at-a.arc)/(b.arc-a.arc)
            return a.x+(b.x-a.x)*k,a.y+(b.y-a.y)*k,a.z+(b.z-a.z)*k
        end
    end
    return q[1].x,q[1].y,q[1].z
end

local function recordGrade(s,x,y,z,dt,reset)
    local q=s.trail
    local p=q and q[#q]
    local d=p and distance(x-p.x,y-p.y) or 0
    if reset or not p or d>7 or math.abs(z-p.z)>2 then
        s.trail={{x=x,y=y,z=z,arc=0}}
        s.gx,s.gy,s.rough=0,0,0
        return
    end
    if z-p.z>.18 and s.jump==0 and s.clock>=(s.nextStepHop or 0) then
        s.jump,s.nextStepHop=.38,s.clock+.55
    end
    if d>=.045 then
        q[#q+1]={x=x,y=y,z=z,arc=p.arc+d}
        while #q>2 and q[2].arc<q[#q].arc-1.6 do table.remove(q,1) end
    end
    local ax,ay,az=pathSample(q,1.35)
    local bx,by,bz=pathSample(q,.28)
    local span=distance(x-ax,y-ay)
    local grade=math.max(-.55,math.min(.55,(z-az)/math.max(span,.4)))
    local localGrade=math.min(.75,math.abs(z-bz)/math.max(.28,distance(x-bx,y-by)))
    local k=1-math.exp(-14*dt)
    local scale=grade/math.max(span,.4)
    s.gx=s.gx+((x-ax)*scale-s.gx)*k
    s.gy=s.gy+((y-ay)*scale-s.gy)*k
    local rough=math.min(1,math.max(0,(math.max(math.abs(grade),localGrade)-.08)/.24))
    s.rough=math.max(rough,s.rough-dt*1.6)
end

local function guideFloor(s,surface,px,py,x,y,z,dt)
    local h,_,reason
    if surface then h,_,reason=surface(px,py,z,nil,nil,true) end
    if type(h)=="number" and math.abs(h-z)<=6 then
        s.floorReason="hit"
        return h
    end
    -- No world ray on current hosts. Project only the measured component
    -- along the path, never the altitude of the distant objective.
    s.floorReason=reason or "no-height"
    local rise=math.max(-1.45,math.min(1.45,(px-x)*s.gx+(py-y)*s.gy))
    -- Small contact margin for the short feet of this rig.
    local bias=.022*math.min(.55,distance(s.gx,s.gy))
    local estimate=z+rise+bias
    if math.abs(estimate-s.z)>2 then return estimate end
    return math.max(s.z-dt*4.6,math.min(estimate,s.z+dt*8))
end

-- Guide independently of the player's route. Only the player can recall us.
local function lead(s,dt,x,y,z,gap,surface)
    local g=s.goal
    if not g or g.closed then s.guideState="no-target"; return false end
    if s.preview or s.returning or s.celebrate then s.guideState="preview-or-rejoin"; return false end
    local dx,dy=g.x-x,g.y-y
    local range=distance(dx,dy)
    if range<1 then s.guideState="arrived"; return false end
    local moved=s.guideX and distance(x-s.guideX,y-s.guideY) or 0
    s.guideX,s.guideY=x,y
    local recall=gap>10 and (moved>9 or gap>20) and s.clock>=(s.nextRecall or 0)
    if recall then s.nextRecall=s.clock+2 end
    recordGrade(s,x,y,z,dt,recall)
    local limit=5
    if s.floorReason~="hit" then limit=5-2.5*s.rough end
    if s.leading~=g or recall then
        s.route,s.anchor,s.orbit,s.floorCache={},nil,nil,nil
        s.idle,s.look,s.wave,s.wake,s.lapSpeed,s.stuck=0,0,0,0,0,0
        s.hidden,s.side,s.yielding,s.reversed=false,nil,nil,nil
        s.leading,s.waiting=g,nil
        if recall then
            s.x,s.y,s.z=x,y,z
            s.speed,s.jump,gap=0,0,0
        end
    end
    s.jump=math.max(0,s.jump-dt)
    s.brake=s.brake*math.exp(-8*dt)
    -- Rebuild the lead point from the diver every frame, even while waiting.
    local ux,uy=dx/range,dy/range
    local px,py=s.x-x,s.y-y
    local ahead,side=px*ux+py*uy,math.abs(px*uy-py*ux)
    local reach=math.min(limit,range)
    local ax,ay=reach*ux-px,reach*uy-py
    local remaining=distance(ax,ay)
    local aligned=range>=limit and ahead>limit*.6 and ahead<=reach and side<.12
    if remaining<.001 or (s.waiting and aligned) then
        local h=guideFloor(s,surface,s.x,s.y,x,y,z,dt)
        s.z=h
        s.guideState=distance(g.x-s.x,g.y-s.y)<.05 and "arrived" or "waiting"
        s.speed=0
        s.waiting=s.waiting or s.clock
        turn(s,x-s.x,y-s.y,dt)
        if s.clock-s.waiting>.25 and s.clock>=(s.nextCall or 0) and s.jump==0 and not reacting(s) then
            s.jump,s.callPlayer,s.nextCall=.38,true,s.clock+10
        end
        return true
    end
    s.waiting=nil
    s.speed=math.min(11,math.max(8,s.speed+(11-s.speed)*(1-math.exp(-12*dt))))
    local step=math.min(remaining,s.speed*dt,.4)
    ax,ay=ax*step/remaining,ay*step/remaining
    local h=guideFloor(s,surface,s.x+ax,s.y+ay,x,y,z,dt)
    s.guideState=recall and "recall" or "leading"
    turn(s,ax,ay,dt)
    if h and h-s.z>.18 and s.jump==0 then s.jump=.38 end
    s.x,s.y,s.z=s.x+ax,s.y+ay,h
    s.phase=(s.phase+math.min(step/.61,dt*4.6)*2*math.pi)%(2*math.pi)
    return true
end

-- Keep corners until the pet actually reaches them. The live endpoint is not
-- committed on every frame, so a stationary player cannot grow the queue.
local function follow(s, dt, x, y, z, surface, probe, view, clear)
    s.wake=s.wake or 0
    if dt<=0 then return end
    local q=s.route or {}
    s.route=q
    local last=q[#q]
    local gap=distance(x-s.x,y-s.y)
    if lead(s,dt,x,y,z,gap,surface) then return end
    s.leading,s.waiting,s.guideX,s.guideY=nil,nil,nil,nil
    s.floorReason,s.trail=nil,nil
    if gap>12 or math.abs(z-s.z)>4 or #q>=128 or ((s.stuck or 0)>1 and gap>2.5) then
        local r=math.max(.70,settings.distance-.17)
        local dx,dy,h=-r,0,z
        if settings.wallavoid and clear and surface then
            local origin={x=x,y=y,z=z}
            local found=false
            for _,v in ipairs({{-r,0},{r,0},{0,-r},{0,r}}) do
                local ok,height=traversable(origin,v[1],v[2],surface,clear,true)
                if ok and height then
                    dx,dy,h,found=v[1],v[2],height,true
                    break
                end
            end
            if not found and gap<=12 and #q<128 and math.abs(z-s.z)<=4 then
                s.stuck=0
                return
            end
            if not found then dx,dy=0,0 end
        end
        s.x,s.y,s.z=x+dx,y+dy,h
        s.floorCache,s.aimBlocked,s.nearCamera=nil,nil,nil
        s.side,s.reversed,s.yielding,s.stuck=nil,nil,nil,0
        s.hidden=dx==0 and dy==0
        s.speed,s.jump,s.idle,s.brake=0,0,0,0
        s.route={}
        s.wake,s.look,s.wave,s.lag,s.lapSpeed=0,0,0,0,0
        s.anchor,s.orbit=nil,nil
        return
    end
    wallMargin(s,surface,clear)
    if avoid(s,dt,x,y,z,surface,clear,view) then s.stuck=0; s.guideState="yield"; return end
    if not s.side then s.reversed=nil end
    local lagging=settings.wave and gap>settings.distance+.76 and s.speed>3.6 and not reacting(s)
    s.lag=lagging and (s.lag or 0)+dt or 0
    local wave=s.lag>.45 and s.lag<2.25 and 1 or 0
    s.wave=(s.wave or 0)+(wave-(s.wave or 0))*(1-math.exp(-12*dt))
    local look=settings.look and s.idle>settings.lookwait and s.idle<24
        and (not settings.sleep or s.idle<settings.sleepwait-1)
        and gap<settings.distance+.43 and not reacting(s) and not s.orbit
        and math.min(.36,.27*math.atan2(1.25+z-s.z,math.max(.15,gap))) or 0
    s.look=(s.look or 0)+(look-(s.look or 0))*(1-math.exp(-6*dt))
    if idleMotion(s,dt,x,y,z,probe) then
        if not s.anchor.rebased then
            s.route={{x=s.anchor.x,y=s.anchor.y,z=s.anchor.z}}
            s.anchor.rebased=true
        end
        return
    end
    if not last or distance(last.x-x,last.y-y)>=.105 then
        last={x=x,y=y,z=z}
        q[#q+1]=last
    else
        last.z=z
    end
    local d=distance(x-last.x,y-last.y)
    local px,py=s.x,s.y
    for _,p in ipairs(q) do
        d=d+distance(p.x-px,p.y-py)
        px,py=p.x,p.y
    end
    local target = math.min(11, math.max(0,(d-settings.distance)*6))
    if settings.sleep and s.idle>=settings.sleepwait and target>.35 then s.wake=.32 end
    s.wake=math.max(0,(s.wake or 0)-dt)
    if s.wake>0 then target=0 end
    local previous = s.speed
    s.speed = previous+(target-previous)*(1-math.exp(-12*dt))
    local step = math.min(math.max(0,d-.72),s.speed*dt)
    -- Stop residual sub-millimetre chasing once braking has settled.
    if target<.08 and s.speed<.08 then step,s.speed=0,0 end
    local budget,ox,oy=step,s.x,s.y
    local landing
    local blocked=false
    while #q>0 do
        local point=q[1]
        local dx,dy=point.x-s.x,point.y-s.y
        local length=distance(dx,dy)
        if budget<=0 and length>.00001 then break end
        if settings.wallavoid and clear and length>.00001 and budget>0 then
            local f=math.min(1,budget/length)
            local ok,height=traversable(s,dx*f,dy*f,surface,clear,false)
            if not ok then
                s.speed=0
                step=step-budget
                blocked=true
                break
            end
            landing=height
        end
        if length>budget+.00001 then
            s.x,s.y=s.x+dx*budget/length,s.y+dy*budget/length
            break
        end
        s.x,s.y=point.x,point.y
        budget=math.max(0,budget-length)
        table.remove(q,1)
    end
    s.stuck=blocked and (s.stuck or 0)+dt or 0
    if #q==0 then step=step-budget end
    local dx,dy=s.x-ox,s.y-oy
    if s.speed<.1 then dx,dy=x-s.x,y-s.y end
    turn(s,dx,dy,dt)
    s.idle = not s.preview and not s.engagedUntil and s.speed < .1 and s.wake==0 and (s.idle+dt) or 0
    s.brake = math.min(1,s.brake*math.exp(-8*dt)+math.max(0,previous-s.speed)*.32)
    local floor=q[1] and q[1].z or z
    -- Reuse the last accepted segment, including at a partially blocked turn.
    -- Cache static ground only at rest, invalidating on movement or height change.
    if blocked or landing then
        floor=landing or s.z
        s.floorCache=nil
    elseif surface then
        local c=s.floorCache
        if clear and c and c.x==s.x and c.y==s.y and c.z==floor and s.clock<c.expires then
            floor=c.height
        else
            local height=surface(s.x,s.y,floor)
            if clear and height and step==0 then
                s.floorCache={x=s.x,y=s.y,z=floor,height=height,expires=s.clock+.12}
            else s.floorCache=nil end
            floor=height or floor
        end
    end
    if s.jump<=0 and floor-s.z>.18 then s.jump=.38 end
    s.jump = math.max(0,s.jump-dt)
    s.z = floor
    s.phase = (s.phase + math.min(step/.61,dt*4.6)*2*math.pi)%(2*math.pi)
end

-- Timers belong to this summon. Keep separate expiry times so a hit during
-- a blast can be expressed after the immediate danger has passed.
local function resetMood(s)
    s.feelings,s.mood,s.strength=nil,nil,0
end

local function remember(s,name,duration)
    if not settings.emotions or s.dead then return end
    local t=s.feelings or {}
    s.feelings=t
    t[name]=s.clock+duration
end

local moodPriority={"afraid","worried","happy"}
local function updateMood(s,dt)
    if not settings.emotions or s.dead then resetMood(s); return end
    if s.orbit or (s.anchor and s.anchor.playStart) then
        remember(s,"happy",0)
    elseif settings.wave and (s.wave or 0)>.35 then
        remember(s,"worried",0)
    end
    local t=s.feelings
    local name,level=nil,1
    if t then
        for _,kind in ipairs(moodPriority) do
            local untilTime=t[kind]
            if untilTime then
                local recovery=kind=='afraid' and settings.fearRecovery or settings.recovery
                local remaining=1-(s.clock-untilTime)/recovery
                if remaining<=0 then t[kind]=nil
                elseif not name then name,level=kind,math.min(1,remaining) end
            end
        end
    end
    if (settings.sleep and s.idle>=settings.sleepwait) or s.wake>0 then
        resetMood(s)
        return
    end
    if not name and not s.aiming and s.speed<.1 and s.jump<=0 then
        if settings.sleep and s.idle>=settings.sleepwait*2/3 then name="sleepy"
        elseif s.idle>=settings.boredwait then name="bored"
        elseif settings.look and s.idle>=settings.lookwait then name="curious" end
    end
    if s.mood~=name then s.mood,s.strength=name,0 end
    s.strength=name and math.min(level,(s.strength or 0)+dt*3) or 0
end

local preferences={
    happy={bounce=true,spin=true,twitch=true},
    curious={tilt=true,scan=true,twitch=true},
    sleepy={yawn=true,rub=true}, bored={stretch=true,scan=true,yawn=true}
}

-- Independent stream: do not reseed the game's Lua RNG.
local function roll(s)
    s.seed=((s.seed or 137)*48271)%2147483647
    return s.seed/2147483647
end

local function pickGesture(s)
    local pool={}
    for _,g in ipairs(gestures) do
        if settings[g[1]] and g[1]~=s.lastGesture then
            local preferred=preferences[s.mood]
            local weight=preferred and preferred[g[1]] and 4 or 1
            for i=1,weight do pool[#pool+1]=g end
        end
    end
    if #pool==0 then
        for _,g in ipairs(gestures) do if settings[g[1]] then return g end end
        return nil
    end
    return pool[1+math.floor(roll(s)*#pool)]
end

local function updateGesture(s)
    local preview=s.preview
    if preview then
        if s.aiming or s.engagedUntil or reacting(s) or s.dead then
            s.preview,s.orbit=nil,nil
        else
            if s.speed>=.1 or s.wake>0 or s.jump>0 then
                preview.start=s.clock
                s.gesture=nil
                return
            end
            preview.u=math.min(1,(s.clock-preview.start)/preview.duration)
            s.gesture=preview.category=="待机" and preview or nil
            return
        end
    end
    local a=s.anchor
    if s.engagedUntil or s.mood=="afraid" or s.mood=="worried" or s.aiming or not settings.randomidle or not a or s.dead or s.speed>=.1 or s.jump>0 or s.wake>0
        or reacting(s) or s.orbit or a.playStart or (s.lapSpeed or 0)>0
        or (settings.sleep and s.idle>=settings.sleepwait-1) then
        s.gesture=nil
        if a then a.delay=nil end
        return
    end
    local active=s.gesture
    if active then
        if active.anchor~=a or not settings[active.name] then s.gesture=nil
        else
            active.u=math.min(1,(s.clock-active.start)/active.duration)
            if active.u<1 then return end
            s.gesture=nil
        end
    end
    if not a.delay then a.delay=roll(s); a.since=a.time end
    local lo,hi=math.min(settings.idlemin,settings.idlemax),math.max(settings.idlemin,settings.idlemax)
    if a.time-a.since<(lo+(hi-lo)*a.delay)/settings.idlerate then return end
    a.delay=nil
    local g=pickGesture(s)
    if not g then return end
    local finish=a.time+g[2]+.1
    if (settings.play and not a.played and finish>=settings.playwait/settings.frequency)
        or (settings.orbit and not a.tried and finish>=settings.orbitwait/settings.frequency)
        or (settings.sleep and s.idle+g[2]+1.1>=settings.sleepwait) then return end
    s.lastGesture=g[1]
    s.gesture={name=g[1],duration=g[2],anchor=a,start=s.clock,u=0,side=roll(s)<.5 and -1 or 1}
end

local function spinAngle(g)
    if not g or g.name~="spin" then return 0 end
    return g.side*2*math.pi*g.u*g.u*(3-2*g.u)
end

local function displayYaw(s)
    if s.dead and (settings.panic or s.demo) then
        local t=math.min(1,s.dead/1.5)
        return s.yaw+2*math.pi*t*t*(3-2*t)
    end
    return s.yaw+spinAngle(s.gesture)
end

local function sleepPose(s)
    return settings.sleep and math.min(1,math.max(0,(s.idle-settings.sleepwait+1)*1.3)) or 0
end

local function setPreview(s,g,x,y,z,index)
    s.idle,s.anchor,s.orbit,s.lapSpeed=0,nil,nil,0
    if not g then s.preview=nil; return end
    s.preview={name=g[1],duration=g[2],category=g[4] or "待机",voice=g[5],cueOffset=g[6],index=index,
        start=s.clock,u=0,side=1,x=x,y=y,z=z}
end

local function previewGesture(s,g,x,y,z)
    if not g or g[1]=="stop" or (s.preview and
        ((s.preview.index and g[1]=="all") or (not s.preview.index and s.preview.name==g[1]))) then
        if s.preview then setPreview(s,nil) end
        return
    end
    if s.dead or s.engagedUntil or reacting(s) then return end
    if g[1]=="all" then setPreview(s,previews[1],x,y,z,1)
    else setPreview(s,g,x,y,z) end
end

local function advance(s,dt,x,y,z,surface,probe,view,clear)
    local old=s.gesture
    local p=s.preview
    if p then
        if (p.x-x)^2+(p.y-y)^2+(p.z-z)^2>.08^2 or s.engagedUntil or reacting(s) or s.dead then
            setPreview(s,nil)
        elseif s.clock-p.start>=p.duration+.35 and
            (not p.index or not p.cueOffset or s.clock-p.start>=2.55+p.cueOffset) then
            if p.index then
                local i=p.index+1
                setPreview(s,i<=previewCount and previews[i] or nil,p.x,p.y,p.z,i)
            else
                p.start,p.u,p.tried,p.spoken,p.display=s.clock,0,nil,nil,nil
            end
        end
    end
    follow(s,dt,x,y,z,surface,probe,view,clear)
    if dt<=0 then return end
    if s.combat=="concern" and reacting(s) and s.speed<.1 then
        turn(s,x-s.x,y-s.y,dt)
    end
    -- Combat cancels idle timers immediately. Ease out the visual pose
    -- independently, without holding movement or delaying a reaction.
    s.seated=math.max(sleepPose(s),(s.seated or 0)-dt/.32)
    updateMood(s,dt)
    updateGesture(s)
    -- An interrupted turn should ease back through the normal follow controller.
    if old and old~=s.gesture and old.u<1 then
        s.yaw=s.yaw+spinAngle(old)
        if not s.gesture then s.outgoing,s.fadeStart=old,s.clock-dt end
    end
    if s.gesture or (s.outgoing and s.clock-s.fadeStart>=.18) then s.outgoing=nil end
end

local function playTime(s)
    if s.demoPlay then return s.demoPlay end
    if not settings.play or not s.anchor or not s.anchor.playStart or s.speed>=.1 or s.orbit or s.jump>0 or reacting(s) then return 0 end
    return math.min(1,(s.anchor.time-s.anchor.playStart)/1.6)
end

local function expression(s)
    if s.demoFace then return s.demoFace end
    if s.dead then return "dead" end
    if s.wake>0 then return "startle" end
    if s.reaction and s.clock<s.untilTime then return s.reaction end
    if s.alertUntil and s.clock<s.alertUntil then return "startle" end
    if s.relaxedUntil and s.clock<s.relaxedUntil and s.mood~="afraid" and s.mood~="worried" then return "smile" end
    if settings.sleep and s.idle>=settings.sleepwait then return "blink" end
    if (s.wave or 0)>.35 then return "worried" end
    if s.mood=="afraid" or s.mood=="worried" then
        return s.clock%4.37<.115 and "blink" or "worried"
    end
    local g=s.gesture
    if g and g.u>.1 and g.u<.9 then
        if g.name=="rub" or g.name=="yawn" then return "blink" end
        if g.name=="scan" or g.name=="tilt" then return "neutral" end
        return "smile"
    end
    if s.orbit or (playTime(s)>0 and playTime(s)<1) then return "smile" end
    if s.clock%4.37<.115 and s.clock>.15 then return "blink" end
    if s.mood=="happy" then return "smile" end
    if s.mood=="sleepy" then return "sleepy" end
    if s.mood=="bored" then return s.clock%3<.32 and "blink" or "neutral" end
    if s.mood=="curious" then return "neutral" end
    if settings.sleep and s.idle>settings.sleepwait*25/60 then return "sleepy" end
    if s.idle>5 and s.idle%10<2 then return "smile" end
    if s.speed>3.6 then return "focus" end
    return "neutral"
end

local function react(s,face,seconds)
    s.reaction,s.untilTime=face,s.clock+seconds
    s.combat=nil
    if face=="smile" then remember(s,"happy",seconds) end
end

-- Never let a salvo restart the pose every frame. A close blast wins
-- over a distant strike and simultaneous damage.
local function combat(s,kind,face,seconds)
    if not settings[kind] or s.dead then return false end
    local active=reacting(s) and s.combat
    if active=="cover" and kind~="cover" then
        if kind=="concern" then remember(s,"worried",seconds+1) end
        return false
    end
    if active=="concern" and kind=="skywatch" then return false end
    if kind~="concern" then
        s.cooldowns=s.cooldowns or {}
        if s.clock<(s.cooldowns[kind] or 0) then return false end
        s.cooldowns[kind]=s.clock+2
    end
    remember(s,kind=="concern" and "worried" or "afraid",seconds)
    local start=active==kind and s.combatStart or s.clock
    react(s,face,seconds)
    s.combat,s.combatStart=kind,start
    s.idle,s.wake,s.look,s.wave,s.jump=0,0,0,0,0
    s.orbit,s.anchor,s.celebrate=nil,nil,nil
    return true
end

local function intensity(s,kind)
    if s.combat~=kind or not reacting(s) then return 0 end
    return math.min(1,(s.clock-s.combatStart)/.16,(s.untilTime-s.clock)/.26)
end

-- Stay at the last known safe location. Never query the dead actor for a pose.
local function mourn(s,dt)
    if not s.dead then
        resetMood(s)
        s.yaw=displayYaw(s)
        s.outgoing=nil
        s.anchor,s.gesture,s.orbit,s.combat,s.reaction=nil,nil,nil,nil,nil
        s.idle,s.jump,s.wake,s.look,s.wave,s.brake,s.speed=0,0,0,0,0,0,0
    end
    s.dead=(s.dead or 0)+dt
    s.clock=s.clock+dt
    s.lapSpeed=settings.panic and 2*math.sin(math.pi*math.min(1,s.dead/1.5)) or 0
    s.phase=s.dead*8*math.pi
end

local function returnPoint(x,y,z,fx,fy,surface,clear)
    if not settings.rejoin then return end
    local origin={x=x,y=y,z=z}
    for _,side in ipairs({1,-1}) do
        local dx,dy=2*fx+side*.85*fy,2*fy-side*.85*fx
        local ok,h=traversable(origin,dx,dy,surface,clear,true)
        if ok and h then
            local mid=surface(x+dx*.5,y+dy*.5,z)
            if mid and math.abs(mid-z)<.35 then return x+dx,y+dy,h end
        end
    end
end

-- Local to the pet Unit, so dismissal and world changes remove every effect.
local function effects(s,face,emit)
    local alive=not s.dead
    local sleep=alive and (settings.sleep or s.demo) and s.idle>=settings.sleepwait and face=="blink"
    local happy=alive and face=="smile" and s.reaction=="smile" and s.clock<s.untilTime
    local function pulse(t)
        return math.sin(math.pi*math.max(0,math.min(1,t)))
    end
    emit("fx_ring",alive and s.clock<.48 and not s.reaction and (.45+.72*s.clock/.48) or 0)
    emit("fx_alert",alive and face=="startle" and (1+.12*math.sin(25*s.clock)) or 0)
    local t=(s.idle-settings.sleepwait)%1.8
    emit("fx_sleep1",sleep and .76*pulse(t/1.24) or 0)
    emit("fx_sleep2",sleep and pulse((t-.51)/1.27) or 0)
    local elapsed=happy and 1.6-(s.untilTime-s.clock) or 0
    emit("fx_star1",happy and pulse(elapsed/.87) or 0)
    emit("fx_star2",happy and .84*pulse((elapsed-.32)/.95) or 0)
end

local limbs={}
local scarfNames={}
for side=1,-1,-2 do
    local prefix=side==1 and "left" or "right"
    local limb={hip=prefix.."Hip",knee=prefix.."Knee",foot=prefix.."Foot",arm=prefix.."Arm"}
    for i=1,5 do limb[i]=prefix.."Ear"..i end
    limbs[side]=limb
end
for i=1,5 do scarfNames[i]="scarf"..i end

local function pose(s,rotate)
    local sin = math.sin
    local air = sin(math.pi*s.jump/.38)
    local asleep=s.seated or sleepPose(s)
    local sit=math.max(asleep,(s.wake or 0)/.32)
    local curious=settings.look and math.min(1,math.max(0,s.idle-settings.lookwait-.5))*(1-sit) or 0
    local cover=intensity(s,"cover")
    local sky=intensity(s,"skywatch")
    local worry=intensity(s,"concern")
    local alarm=not s.combat and s.reaction=="startle" and s.clock<s.untilTime and 1 or 0
    local play=playTime(s)
    local hop=math.abs(sin(2*math.pi*play))
    if play>0 then
        s.hopAt,s.hopHeight,s.hopPhase=s.clock,hop,play
    elseif s.hopAt then
        local u=(s.clock-s.hopAt)/.16
        if u>=1 or s.dead then s.hopAt=nil
        else
            hop=s.hopHeight*(1-u*u*(3-2*u))
            play=s.hopPhase
        end
    end
    local run = math.min(1,math.max(s.speed,s.lapSpeed or 0)/3.2)*(1-air)
    local swing = sin(s.phase)*run
    local bounce = math.abs(swing)
    local breath = sin(s.clock*3)
    local g=s.gesture or s.outgoing
    local mix=1
    if s.outgoing then
        local p=math.min(1,(s.clock-s.fadeStart)/.18)
        mix=(1-p*p*(3-2*p))*(1-math.max(cover,worry,sky))
    end
    local name,u,dir=g and g.name,g and g.u or 0,g and g.side or 1
    local t=math.pi*u
    local fade=sin(t)^2*mix
    local stretch=name=="stretch" and fade or 0
    local yawn=name=="yawn" and fade or 0
    local rub=name=="rub" and fade or 0
    local spin=name=="spin" and fade or 0
    local scan=name=="scan" and .72*dir*sin(2*t)*sin(t)*mix or 0
    local tilt=name=="tilt" and .32*dir*fade or 0
    local lift=0
    if name=="bounce" then
        local flight=math.max(0,math.min(1,(u-.28)/.42))
        lift=4*flight*(1-flight)*mix
    end
    local lean = -.16*cover-.08*worry-.19*run+.25*s.brake+.14*yawn+.11*stretch-.13*rub
    -- The short arms cannot reach a forward-facing eye. Turn the cheek into the hand.
    scan=scan+dir*.86*rub
    if sky>0 then scan=scan+.59*sky*sin(5.1*(s.clock-s.combatStart)) end
    tilt=tilt+.21*worry
    rotate("waist","x",lean)
    local pitch=.23*cover-.48*sky-.31*worry-lean*.6+.035*breath-(s.look or 0)*(1-rub)+.29*asleep+.12*alarm+.10*hop-.25*yawn+.28*rub
    -- Leave authored gestures, aim avoidance and combat poses in control.
    local mood=s.mood
    local amount=(not g and not reacting(s) and not s.aiming and not s.orbit
        and play==0 and s.jump<=0 and s.speed<.1) and (s.strength or 0) or 0
    local ears=0
    if mood=="happy" then
        pitch=pitch-.08*amount
        ears=-.06*amount
    elseif mood=="curious" then
        tilt=tilt+.16*amount*sin(2.1*s.clock)
        ears=-.045*amount
    elseif mood=="afraid" then
        pitch=pitch+.12*amount
        ears=amount*(.12+.025*sin(22*s.clock))
    elseif mood=="worried" then
        tilt=tilt+.15*amount
        ears=.085*amount
    elseif mood=="sleepy" then
        pitch=pitch+.24*amount*(.65+.35*sin(2*s.clock))
        ears=.13*amount
    elseif mood=="bored" then
        scan=scan+.34*amount*sin(1.38*s.clock)
        ears=.065*amount
    end
    if scan~=0 or tilt~=0 then
        local length=math.sqrt(pitch*pitch+tilt*tilt+scan*scan)
        rotate("head",{pitch/length,tilt/length,scan/length},length)
    else rotate("head","x",pitch) end
    for side=1,-1,-2 do
        local limb=limbs[side]
        local leg = side*swing+.32*side*spin*sin(8*t)
        local bend = .62*math.max(0,leg)+.63*air+.35*lift
        rotate(limb.hip,"x",-.60*leg-.42*air-1.26*sit)
        rotate(limb.knee,"x",bend+.33*sit)
        rotate(limb.foot,"x",.36*leg-.5*bend)
        local wave=side==1 and (s.wave or 0) or 0
        local arm=(s.dead and (settings.panic or s.demo) and (-1.14+.34*side*sin(14*s.dead)) or 0)+.42*leg+.35*run-.44*sit-1.45*alarm
        -- Sweep the raised arm clear of the scarf. Numeric axes are XY azimuths.
        local hand=side==dir and rub or 0
        local spread=-.81*cover-.28*worry+1.5*stretch+.82*spin+.74*lift
        rotate(limb.arm,.68*wave+side*(spread-.74*hand),
            arm*(1-wave)*(1-cover)-2.44*cover-1.12*worry+wave*(-1.86+.48*sin(15*s.clock))
            -hop*(.9+.42*sin(2*math.pi*play+side*math.pi))
            -1.82*stretch-1.10*spin-1.32*lift-.68*yawn-hand*(2.46+.11*sin(12*t)))
        for i=1,5 do
            rotate(limb[i],"x",ears+.06*run+.055*sin(2*s.phase-i*.48)*run+
                .025*sin(s.clock*3-i*.6+side)-.12*s.brake+.23*asleep+
                .055*curious*sin(s.clock*2+side)-.12*(s.wake or 0)/.32+
                .24*cover+.095*worry-.055*sky+.085*yawn-.044*stretch+.06*lift+.035*tilt*side+
                (name=="twitch" and .14*fade*sin(7*t-i*.47+side*1.5) or 0))
        end
    end
    for i=1,5 do
        rotate(scarfNames[i],"x",.09*sin(2*s.phase-i*.52)*run+.025*breath+
            .053*fade*sin(4*t-i*.5)+.095*spin+.06*lift)
    end
    -- Compensate for the soles rolling during braking and hip flexion.
    local stance=.010*yawn+.008*stretch-.006*rub
    return .002+.016*bounce+.13*air+.012*s.brake+sit*(.014-.049*sit)+.067*hop+.102*lift+stance
end

-- Preview only feeds the renderer. Never put simulated death, combat,
-- playback timers or emotions on the live companion.
local function previewPose(s,surface,clear)
    local p=s.preview
    if not p or p.category=="待机" or (p.voice and not p.cueOffset) or p.name=="orbit" or s.speed>=.1 then return s end
    local k,t=p.name,math.min(p.duration,s.clock-p.start)
    local d=p.display
    if not d then
        d={demo=true,unit=s.unit,idle=0,wake=0,jump=0,speed=0,phase=0,brake=0,seated=0}
        p.display=d
        if k=="rejoin" then
            local dx,dy=s.x-p.x,s.y-p.y
            local len=distance(dx,dy)
            if len>.1 then
                dx,dy=dx*.8/len,dy*.8/len
                local ok,h=traversable(s,dx,dy,surface,clear,true)
                local mid=ok and surface and surface(s.x+dx*.5,s.y+dy*.5,s.z)
                if mid and h and math.abs(mid-s.z)<.08 and math.abs(h-s.z)<.08 then
                    d.dx,d.dy,d.dz=dx,dy,h-s.z
                end
            end
        end
    end
    d.x,d.y,d.z,d.yaw,d.clock=s.x,s.y,s.z,s.yaw,t+1
    local envelope=math.min(1,t/.25,(p.duration-t)/.25)
    if k=="look" then d.look=.31*envelope
    elseif k=="play" then d.demoPlay=p.u
    elseif k=="wave" then d.wave=envelope
    elseif k=="drowsy" then d.mood,d.strength="sleepy",envelope
    elseif k=="sleep" or k=="bubbles" then
        d.idle,d.seated,d.demoFace=settings.sleepwait+t,k=="sleep" and envelope or 0,"blink"
    elseif k=="wake" then
        d.seated=math.max(0,1-math.max(0,t-.4)/.32)
        d.demoFace=t<.4 and "blink" or "startle"
    elseif p.category=="战斗" then
        d.combat,d.combatStart,d.untilTime,d.reaction=k,1,1+p.duration,k=="concern" and "worried" or "startle"
    elseif k=="panic" then
        d.dead,d.phase,d.lapSpeed=math.max(.001,t),t*8*math.pi,2*math.sin(math.pi*p.u)
    elseif k=="rejoin" then
        if d.dx and t<.8 then
            local remaining=1-t/.8
            d.x,d.y,d.z=s.x+d.dx*remaining,s.y+d.dy*remaining,s.z+d.dz*remaining
            d.speed,d.phase=1,t/.61*2*math.pi
        else d.speed=0 end
        d.jump=t>=.8 and math.max(0,1.18-t) or 0
        d.reaction,d.untilTime="smile",2.6
    elseif p.category=="情绪" then d.mood,d.strength=k,envelope
    elseif k=="ring" then d.clock=t
    elseif k=="stars" then d.reaction,d.untilTime="smile",2.6
    elseif k=="alert" then d.demoFace="startle" end
    return d
end
