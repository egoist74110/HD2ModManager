from audit import LuaRuntime, source
s=lines=source()
def part(a,b):
    return '\n'.join(lines[a:b+1])+'\n'

lua = LuaRuntime(register_eval=False,register_builtins=False)
run = lua.eval("""function(src)
 local env={pairs=pairs,ipairs=ipairs,type=type,math=math,string=string,table=table,
 tonumber=tonumber,tostring=tostring,pcall=pcall,error=error,assert=assert}
 return setfenv(assert(loadstring(src)),env)()
end""")
src = """
local saved, results = {}, {}
local function copy(t)
 if type(t)~='table' then return t end
 local r={} for k,v in pairs(t) do r[k]=copy(v) end return r
end
local function boot()
 local X={CM={},count=function(t)local n=0 for _ in pairs(t) do n=n+1 end return n end}
 local DATA={ids={}}
 local logi=function() end
 local LOG={ki=logi}
 local VS={x=0,y=0,av=true,landed=true}
 local w={generation=1,items={},pause=logi,resume=logi}
 local api={world=1,mesh={},anim={},writes=0}
 local chef={watch=function()return w end,world_id=function()return api.world end,
 in_mission=function()return true end,unit_alive=function(u)return not u.dead end}
 function chef.call(k,u,i)
  if k=='Unit.num_meshes' then
   api.mesh[#api.mesh+1]=u.x
   if u.bits=='err' then error('mesh') end
   return #u.bits
  elseif k=='Unit.mesh' then return u.bits:sub(i,i)
  elseif k=='Mesh.visibility' then return u=='1'
  elseif k=='Unit.has_animation_state_machine' then return true
  elseif k=='Unit.animation_get_state' then
   api.anim[#api.anim+1]=u.x
   if u.a=='err' then error('animation') end
   return u.a
  end
  error(k)
 end
 function chef.save_table(k,t)
  api.writes=api.writes+1
  if api.fail then error('save') end
  saved[k]=copy(t)
 end
 function chef.load_table(k) return copy(saved[k]) end
""" + part(2280,2528)+part(31590,31641)+part(31665,31669)+part(33288,33307)+part(32198,32560)+"""
 end
 function api.add(kind,x,bits,a)
  local u={x=x,bits=bits or '100',a=a or 0}
  w.items[#w.items+1]={kind=kind,x=x,y=0,z=0,unit=u}
  return u
 end
 function api.next()
  api.world=api.world+1
  w.generation=w.generation+1
  w.items={}
 end
 function api.tick(t)
  api.mesh,api.anim={},{}
  X.uo_update(t)
  return table.concat(api.mesh,',')
 end
 function api.row(u)return X.UO.st[u] end
 return api
end
local S,H='60302481eef86dd1','d6a27adb179ad4ff'
local open,all='0001110000000011111',string.rep('1',19)
local function eq(label,v,want)
 assert(v==want,label..' got '..tostring(v)..' expected '..tostring(want))
 results[#results+1]=label..' = '..tostring(v)
end
local b=boot()
for i=1,5 do b.add(S,i*100) end
for i=1,4 do b.add(H,i) end
b.tick(0)
for i=1,19 do b.tick(i/2) assert(#b.mesh+#b.anim==0) end
eq('before 10',#b.mesh+#b.anim,0)
eq('10 fresh objectives',b.tick(10),'100,200,300,400')
eq('10 animation',#b.anim,0) b.tick(10.5) eq('10.5 animation budget',#b.anim,4)
eq('11 cooldown',b.tick(11),'500,1,2,3')
eq('12 reserved',b.tick(12),'100,200,4,300')
b=boot()
for i=1,5 do b.add(S,i*100) end
b.tick(0)
local missed=0
for i=0,9 do b.tick(10+i*1.5) assert(#b.anim==4) end
-- Keep keys stable, measure sampling coverage without assuming a specific hash order.
local seen={}
for i=10,19 do b.tick(10+i*1.5) for _,x in ipairs(b.anim) do seen[x]=true end end
for i=1,5 do if not seen[i*100] then missed=missed+1 end end
eq('animation unobserved in 10 rounds',missed,1)
b=boot()
local a=b.add(S,100,'err','err')
local z=b.add(S,200)
b.tick(0)
eq('already queued sibling',b.tick(10),'100,200')
eq('sibling baseline',b.row(z).lk0,'100')
b.next()
b.add(S,300)
b.add(H,1)
b.tick(11)
eq('next world after read failure',b.tick(21),'1')
eq('next world animation reads',#b.anim,0)
for _,fail in ipairs({true,false}) do
 saved={}
 b=boot()
 b.fail=fail
 a=b.add(S,100)
 z=b.add(H,1,open)
 b.tick(0) b.tick(10)
 a.a=1
 z.bits=all
 b.tick(12)
 eq('all-on transition',b.row(z).done,'destroyed')
 for i=25,54 do b.tick(i/2) end
 eq('no approach',b.row(a).near,0)
 eq('remote animation after 15s',b.row(a).done,'visited')
 eq('save attempts fail='..tostring(fail),b.writes,2)
 for _,cold in ipairs({false,true}) do
  if cold then b=boot() else b.next() end
  a=b.add(S,100,'100',1)
  z=b.add(H,1,all)
  b.tick(30) b.tick(40)
  local learned=not cold or not fail
  local label=' fail='..tostring(fail)..' cold='..tostring(cold)
  eq('animation'..label,b.row(a).done,learned and 'done before' or nil)
  eq('10s all-on'..label,b.row(z).done,nil)
  b.tick(45)
  eq('15s all-on'..label,b.row(z).done,learned and 'destroyed' or nil)
 end
end
for changes=4,5 do
 saved={}
 b=boot()
 a=b.add(S,100)
 b.tick(0) b.tick(10)
 for i=1,changes do
  a.a=i
  if i==changes then a.bits='110' end
  b.tick(10+i*2)
 end
 eq('writes after '..changes..' changes',b.writes,changes==4 and 2 or 1)
end
return table.concat(results,'\\n')
"""
print(run(src))



# Keep the sampler above intact for the external persistence harness.
extra = src[:src.index('local b=boot()')]
extra = extra.replace(part(31590,31641)+part(31665,31669),part(31590,31669))
extra = extra.replace(part(32198,32560)+'\n end',part(32198,32814))
extra = extra.replace(' return api\n', '''
 api.U,api.w,api.c,api.v=X.UO,w,chef,VS
 return api
''')
print(run("""
local cfg,floor,fmt={},math.floor,string.format
""" + extra.replace('local X={CM={}', 'local X={wk_group=function()end,CM={}') + """
local b=boot()
b.c.watch=nil b.tick(0)
eq('missing watch',b.U.wid,nil)
b=boot()
b.c.watch=function()return false end
b.tick(0) b.tick(2)
eq('refused watch retained',b.U.w,false)
b=boot()
b.v.x=nil
local a=b.add(S,10)
b.add('unknown',2)
b.tick(0)
eq('skip unknown without observer',#b.U.pois,1)
b=boot()
a=b.add(S,100)
b.tick(0) b.tick(10)
local call=b.c.call
b.c.call=function(k,u,i)
 if k=='Unit.has_animation_state_machine' then return false end
 return call(k,u,i)
end
b.tick(12)
eq('lost machine',b.row(a).as_sm,nil)
b.c.call=call a.a=nil b.tick(14)
eq('empty state keeps baseline',b.row(a).as,'0,nil,nil,nil')
for i=1,9 do a.a=i b.tick(14+2*i) end
eq('changes beyond log limit',b.row(a).as_n,9)
b=boot()
a=b.add(H,1) a.dead=true
local m,n=b.add(S,100,''),b.add(S,200,'')
b.tick(0) b.tick(10)
eq('dead hole skipped',#b.mesh,2)
eq('repeated markers',b.row(m).marker and b.row(n).marker,true)
b=boot()
b.c.save_table=nil
a=b.add(H,1,open)
b.tick(0) b.tick(10) a.bits=all b.tick(12)
eq('missing save still learns',b.U.lk_saved[H][all],true)
b=boot()
for i=1,3 do b.add(S,100*i,'0'..string.rep('1',23)) end
b.tick(0) b.tick(10)
for j=1,14 do
 for _,it in ipairs(b.w.items) do it.unit.bits=string.rep('0',j+1)..string.rep('1',23-j) end
 b.tick(10+2*j)
end
eq('hidden meshes beyond log limit',b.U.lk_hide,42)
local missile='42786dc1dd1eacad'
b=boot()
a=b.add(missile,100,'100',1)
b.tick(0) b.tick(10) a.a=2 b.tick(12)
eq('unrecognized post-unlock',b.row(a).done,nil)
b=boot()
a=b.add(S,100)
local p=b.add(missile,139)
b.tick(0) b.tick(10) a.a=1 b.tick(12) b.tick(27)
eq('visited clears neighbor',b.row(p).done,'site')
saved={}
b=boot()
for i=1,5 do b.add('06d3c4720e642fc1',100+i*2) end
b.tick(0)
local first=true
for _,o in pairs(b.U.st) do
 if first then first=false o.done='site'
 else o.as0='0' o.as='1' end
end
b.tick(1)
local cleared=0
for _,o in pairs(b.U.st) do if o.done=='hatchery eggs destroyed' then cleared=cleared+1 end end
eq('retain already finished egg',cleared,4)
-- Assign positions in actual traversal order, independent of table hashing.
b=boot()
for i=1,4 do b.add('a2a86454f67fbc47',i*200) end
b.tick(0)
local i=0
for _,o in pairs(b.U.st) do
 i=i+1 o.x=({0,80,51,49})[i]
 if i==2 then o.done='gone' end
end
b.tick(1)
eq('bridge merges two factories',#b.U.pois,1)
eq('bridge duplicate removed',b.U.pois[1].x,43)
return table.concat(results,'\\n')
"""))

# Direct helpers, using the original labels and grouping tables.
print(run("""
local X,DATA,cfg,chef={CM={}},{ids={}},{},{}
local function logi() end
""" + part(2280,2673)+part(30968,30976)+part(31590,31607)+part(33271,33276)+part(33288,33363)+"""
local hole,station='d6a27adb179ad4ff','60302481eef86dd1'
local mode
function chef.call(k,u,i)
 if k=='Unit.num_meshes' then return 3 end
 if k=='Unit.mesh' then
  if mode=='mesh' then error('mesh lookup') end
  if i==2 then return nil end
  return i
 end
 assert(k=='Mesh.visibility' and u~=nil)
 if mode=='visibility' then error('visibility lookup') end
 return u==1
end
for _,m in ipairs({'mesh','visibility'}) do
 mode=m
 local value,why=X.uo_look({})
 assert(value==false and why:find(m..' lookup',1,true))
end
mode=nil
assert(X.uo_look({})=='1?0')
local o={kind=station,as0='0,nil,nil,nil',as='1,nil,nil,nil'}
o.as_un=o.as
X.as_learn(o,1)
assert(X.AS_DONE==nil)
o.as_un=nil
X.as_learn(o,2)
assert(X.as_known()[station][o.as])
local count=0
function chef.save_table() count=count+1 end
X.as_learn(o,3)
assert(count==0)
o.as='2,nil,nil,nil'
X.as_learn(o,4)
assert(count==1)
assert(X.wk_tier('u'..hole)=='base')
local wk=DATA.wk
DATA.wk=nil
assert(X.cm_tier('u'..station)=='side')
cfg.cm_tiers=false
assert(X.cm_tier('u'..station)=='obj')
assert(X.cm_tier('u'..hole)=='base')
DATA.wk=wk
return 'mesh errors, missing mesh, duplicate learning and tier fallback passed'
"""))
