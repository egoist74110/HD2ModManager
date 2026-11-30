-- Generated names are deliberately unrelated to character anatomy.
local M=assert(loadfile(arg[1] or "HD2PhysBoneCompat/src/physbone_compat.lua"))()
local function check(label,condition)
	assert(condition,label)
	print("PASS "..label)
end
local function joint(name,k,x)
	return {name=name,slot=k,rest={x,.1*k,0},radius=.01,group=1,mask=1,stiffness=1,damping=1,
		limit=0,angle=0,angle2=0,mode=0,ref={0,1,0},axis={1,0,0},driver=""}
end
local function program(label)
	local c={anchor="fixed",swing=false,bend=true,force={0,0,-4},stiffness=6,damping=.25,
		joints={joint("",0,0),joint(label,1,0),joint(label.."²",2,0)}}
	return {step=1/120,chains={c},links={},shapes={},poses={}}
end
local function bind(g)
	local s={chain={},tip={}}
	for _,c in ipairs(g.chains) do
		for _,j in ipairs(c.joints) do if j.name~="" then s.chain[#s.chain+1]={name=j.name} end end
	end
	for _,r in ipairs(g.poses) do if r.output~="" then s.chain[#s.chain+1]={name=r.output} end end
	return M.bind_ias_graphs({g},{s},function(n) return n=="turn" and 2 or 1 end,error)[1]
end
local function pose(n)
	if n==2 then return {0,0,0,0,0,math.sqrt(.5),math.sqrt(.5)} end
	return {0,0,0,0,0,0,1}
end
local function run(g,n)
	local s=bind(g)
	for i=1,n or 90 do assert(M.advance_ias(s,1/60,pose,.25)) end
	return s.chains[1].points[3],s
end
local p=run(program("任意名"),89)
check("HD2PhysBonePreview static oracle at frame 89",math.abs(p.draw[2]-.199270755)<.00001 and math.abs(p.draw[3]+.016190281)<.00001)
-- Model-space translations recorded from HD2PhysBonePreview with the same bind, force and time series.
local oracle={[1]={0,.199999660,-.000264230},[120]={-.000304587,.199270502,-.016190223},
	[240]={-.000406078,.199270308,-.016190182}}
local moving=bind(program("轨迹"))
for frame=1,240 do
	local x=frame>=90 and .02*math.sin(frame/20) or 0
	assert(M.advance_ias(moving,1/60,function() return {x,0,0,0,0,0,1} end,.25))
	if oracle[frame] then
		local v=moving.chains[1].points[3].draw
		local ref=oracle[frame]
		check("native preview trajectory frame "..frame,(v[1]-x-ref[1])^2+(v[2]-ref[2])^2+(v[3]-ref[3])^2<1e-12)
	end
end
local renamed=run(program("α"))
check("renaming the entire simulated skeleton preserves motion",math.abs(renamed.pos[3]-p.pos[3])<1e-5)
local function endpoint(v,anchor) return {anchor=anchor or "fixed",slot=-1,offset=v,driver=""} end
local plane={kind=2,flags=0,group=1,mask=1,radius=0,a=endpoint({0,0,-.01}),b=endpoint({0,0,1})}
local g=program("x")
g.shapes={plane}
check("authored plane supports node radius",run(g).pos[3]>=-1e-7)
g.chains[1].joints[3].mask=0
check("per-joint exclusion passes through the plane",run(g).pos[3]<-.001)
g=program("κ")
g.chains[1].force={8,0,4}
local lifted=run(g)
check("sideways and upward force survives",lifted.pos[1]>.01 and lifted.pos[3]>.005)
for _,kind in ipairs({1,2,3}) do
	g=program("β")
	for k=2,3 do
		local j=g.chains[1].joints[k];j.limit=kind;j.mode=2
	end
	check("zero authored half angle locks limit "..kind,math.abs(run(g).pos[3])<1e-6)
end
g=program("球")
g.shapes={{kind=0,flags=1,group=1,mask=1,radius=.07,a=endpoint({0,.15,0}),b=endpoint({0,0,0})}}
p=run(g)
check("inside sphere keeps the particle inside its authored radius",p.pos[1]^2+(p.pos[2]-.15)^2+p.pos[3]^2<=.060001^2)
g=program("胶囊")
g.shapes={{kind=1,flags=4,group=1,mask=1,radius=.04,a=endpoint({-.1,.2,-.03}),b=endpoint({0,-.1,-.03},"turn")}}
p=run(g)
check("two bone capsule follows each endpoint",p.pos[3]>=.019)
g=program("联")
local other=program("接").chains[1]
for _,j in ipairs(other.joints) do j.rest[1]=.07;j.slot=j.slot+3 end
other.force={12,0,0}
g.chains[2]=other
local free,state=run(g)
local function gap(s)
	local a,b=s.chains[1].points[3].pos,s.chains[2].points[3].pos
	return math.sqrt((a[1]-b[1])^2+(a[2]-b[2])^2+(a[3]-b[3])^2)
end
local loose=gap(state)
g.links={{a=1,b=2,coupling=1,cap=.05,strip=true,contacts={}}}
p,state=run(g)
check("strip link restrains two separately named chains",math.abs(gap(state)-.07)<math.abs(loose-.07))
g=program("动态")
other=program("接触").chains[1]
for _,j in ipairs(other.joints) do j.rest[1]=.03;j.slot=j.slot+3 end
g.chains[1].force,other.force={0,0,0},{0,0,0}
g.chains[2]=other
local attaching=endpoint({0,.2,0})
attaching.slot=2
g.shapes={{kind=0,flags=2,group=1,mask=1,radius=.045,a=attaching,b=attaching}}
p,state=run(g,1)
check("dynamic collider excludes its owner",#p.shapes==0)
check("dynamic contact moves both owners",p.pos[1]<0 and state.chains[2].points[3].pos[1]>.03)
local function input(bone) return {src={anchor=bone,q={0,0,0,1}},ref={anchor="fixed",q={0,0,0,1}},neutral={0,0,0,1}} end
for mode=0,3 do
	g=program("服")
	local zero={flags=0,secondary=3,curve={{-90,0,0,0},{90,0,0,0}}}
	local axis={flags=0,secondary=3,curve={{-90,0,0,-30},{90,0,0,30}}}
	g.poses={{name="支撑",output="衣",parent="",anchor="fixed",pivot={0,0,0},basis={0,0,0,1},weight=1,
		mode=mode,primary=input("turn"),secondary=mode>0 and input("fixed") or nil,axes={zero,zero,axis}}}
	p,state=run(g,1)
	local expected=mode==2 and 0 or math.sin(math.rad(15))
	check("pose rotation uses mode "..mode,math.abs(state.poses[1].worldQ[3]-expected)<1e-8)
end
check("truncated extension rejected",M.parse_ias_graph("IASGRF01")==nil)

local function member(g,source,consumer,reader)
	g.pack,g.source,g.consumer="arbitrary pack",source,consumer
	return {state=bind(g),pose=reader or pose}
end
local a=member(program("one"),"shared","a")
local b=member(program("two"),"shared","b",function() return {.4,0,0,0,0,0,1} end)
local w=M.ias_equipment_world({a,b})
check("two consumer Units keep one authority",#w.chains==1 and #w.followers==1)
for frame=1,240 do assert(M.advance_ias_world(w,1/60,.25)) end
local v1=a.state.chains[1].points[3].draw
local v2=b.state.chains[1].points[3].draw
check("follower projects onto its own translated anchor",math.abs(v2[1]-v1[1]-.4)<1e-8 and math.abs(v2[3]-v1[3])<1e-8)
check("shared chain retains the native trajectory",math.abs(v1[3]+.0161903)<1e-5)
local reference={
	[117]={.013858136,.198723912,-.017155554},
	[122]={.065307416,.178568721,-.036496777}
}
local root,consumerRoot
a=member(program("first"),"shared","a",function()return root end)
b=member(program("second"),"shared","b",function()return consumerRoot end)
w=M.ias_equipment_world({a,b})
for frame=1,123 do
	local t=(frame-1)/60
	local x,y,z=.015*math.sin(4*math.pi*t),2*t,.025*math.sin(6*math.pi*t)
	local angle=math.pi/2*math.min(1,math.max(0,(frame-116)/6))
	root={x,y,z,0,0,math.sin(angle/2),math.cos(angle/2)}
	consumerRoot={-y,x,z,0,0,math.sin(angle/2+math.pi/4),math.cos(angle/2+math.pi/4)}
	assert(M.advance_ias_world(w,1/60,.25))
	if reference[frame] then
		local tip=a.state.chains[1].points[3].draw
		local other=b.state.chains[1].points[3].draw
		local co,si=math.cos(angle),math.sin(angle)
		local dx,dy=tip[1]-x,tip[2]-y
		local ref=reference[frame]
		check("native abrupt turn at frame "..frame,
			(co*dx+si*dy-ref[1])^2+(-si*dx+co*dy-ref[2])^2+(tip[3]-z-ref[3])^2<(.0005)^2)
		check("rotated follower keeps local motion at frame "..frame,
			(other[1]+tip[2])^2+(other[2]-tip[1])^2+(other[3]-tip[3])^2<1e-12)
	end
end
local function contact(mask,step)
	local ga,gb=program("body"),program("helmet")
	local ep=endpoint({0,.2,0});ep.slot=2
	ga.shapes={{kind=0,flags=2,group=1,mask=1,radius=.045,a=ep,b=ep}}
	ga.chains[1].force,gb.chains[1].force={0,0,0},{0,0,0}
	gb.step=step
	for _,j in ipairs(gb.chains[1].joints) do j.rest[1]=.03;j.mask=mask end
	local body,helmet=member(ga,"s1","body"),member(gb,"s2","helmet")
	local world=M.ias_equipment_world({body,helmet})
	for frame=1,2 do assert(M.advance_ias_world(world,1/60,.25)) end
	return body.state.chains[1].points[3].pos[1],helmet.state.chains[1].points[3].pos[1],world
end
local bx,hx,split=contact(1,1/60)
check("independent sources keep overlapping palette slots separate",#split.chains==2 and #split.domains==2)
check("helmet and body exchange a dynamic contact at different authored rates",bx<0 and hx>.03)
bx,hx=contact(0,1/120)
check("cross-Unit contact honors masks",math.abs(bx)<1e-10 and math.abs(hx-.03)<1e-10)

local api={Unit={alive=function()return true end,world_position=function()return {0,0,0} end,
	world_rotation=function()return {0,0,0,1} end},Vector3={to_elements=unpack},Quaternion={to_elements=unpack}}
local function session(m,owner) return {S=api,unit={},owner=owner,iasStates={m.state}} end
local sa,sb=session(a,{}),session(b,{})
local function advance(list,frame)
	return M.prepare_ias_equipment(list,function(s)return s.owner end,1/60,frame)
end
check("nearby different players stay isolated",advance({sa,sb},1)==0)
sb.owner=sa.owner
check("scheduler groups distinct consumers of one player",advance({sb,sa},2)==1 and a.state.worldFrame==2)
local old=a.state.equipmentWorld
check("discovery order does not reinitialize the world",advance({sa,sb},3)==1 and old==b.state.equipmentWorld)
check("removing a Unit releases the old authority",advance({sa},4)==0 and a.state.equipmentWorld==nil and a.state.chains[1].root==nil)
check("reattach starts a new world",advance({sa,sb},5)==1 and old~=a.state.equipmentWorld)
b.state.g.consumer=a.state.g.consumer
local count,reason=advance({sa,sb},6)
check("ambiguous consumers fall back with a diagnostic",count==0 and reason and b.state.equipmentWorld==nil)
b.state.g.consumer,b.state.g.pack="b","other pack"
check("unrelated packages never share slots",advance({sa,sb},7)==0)
