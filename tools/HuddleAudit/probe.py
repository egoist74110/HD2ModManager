from audit import LuaRuntime, source
s=lines=source()
def part(i,j):return '\n'.join(s[i:j+1])+'\n'
L=LuaRuntime(register_eval=False,register_builtins=False)
run=L.eval("""function(src) local env={pairs=pairs,ipairs=ipairs,type=type,math=math,string=string,table=table,tonumber=tonumber,tostring=tostring,pcall=pcall,error=error,assert=assert}; return setfenv(assert(loadstring(src)),env)() end""")
test=run("""local X={UO={},count=function()return 0 end}
local chef={unit_alive=function()return true end}
local logi=function()end
local saved={}
chef.call=function(k,u,i)
 if k=='Unit.num_meshes' then if u.bits=='error' then error('invalid') end return #u.bits end
 if k=='Unit.mesh' then return u.bits:sub(i,i) end
 if k=='Mesh.visibility' then if u=='?' then return nil end return u=='1' end
 error(k)
end
chef.save_table=function(k,d)saved[k]=d end
chef.load_table=function(k)return saved[k] end
"""+part(31590,31607)+part(31615,31630)+part(31640,31641)+part(33288,33307)+"""
local function scan(ST,U,t)
 local VS={x=0,y=0}
"""+part(32368,32465)+part(32613,32624)+"""
end
return function(kind,seq,dist,fresh)
 if fresh then saved={} end
 local u,o,U={},{kind=kind,g='ob',rule='gone',x=1,y=0,t0=0,label='research_station'},{}
 if kind=='d6a27adb179ad4ff' then o.g='nest'; o.label='bug_nest_hole' end
 local ST={[u]=o}
 if dist then ST[{}]={g='ob',label='carry_data',x=100,y=0,x0=1+dist,y0=0} end
 for _,p in ipairs(seq) do u.bits=p[2];scan(ST,U,p[1]) end
 return o.done or (o.marker and 'marker') or (U.lk_bad and U.lk_bad[kind] and 'error') or o.lk0 or 'none'
end""")
def check(k,steps,want,dist=None,reset=True):
 got=test(k,L.table_from(steps,recursive=True),dist,reset)
 assert got==want,(k,steps,want,got)
 print(k,steps,dist,got)
hole='d6a27adb179ad4ff'
station='60302481eef86dd1'
dead='1110001111111100000'
unknown='1111110000011111'
check(hole,[[9,dead]],'none')
check(hole,[[10,dead]],'destroyed')
check(station,[[20,unknown]],unknown)
check(station,[[20,unknown]],'part of Retrieve Valuable Data',29)
check(station,[[20,unknown]],unknown,30)
check(station,[[10,'111']], 'none')
check(station,[[16,'111'],[18,'110']], 'destroyed')
check(station,[[20,'110']], 'destroyed',reset=False)
check(station,[[20,'110']], '110')
check(station,[[20,'110'],[22,'100']], '100')
check(station,[[20,'110'],[22,'111']], 'destroyed')
check(station,[[20,'110'],[22,'1100']], 'destroyed')
check(station,[[20,'']], 'marker')
check(station,[[20,'error'],[22,'100']], 'error')
check(station,[[20,'10?']], '10?')
check(station,[[20,'10'*20]], '10'*12)
check(hole,[[20,'0001110000000011111'],[22,'1'*19]], 'destroyed')
check(hole,[[20,'1'*19]],'destroyed',reset=False)
state=run("""local X={UO={},ty_label=tostring}
local LOG={ki=function()end}
local value
local function ck()return value end
local show_,fmt=tostring,string.format
"""+part(31531,31531)+part(31578,31580)+part(32815,32876)+"""
return function(h,n,vals,dt)
 X.UO={}
 local o={t='mock'}
 if dt>=0 then o.lx,o.ly=1,1 else dt=-dt end
 for i,v in ipairs(vals) do
  value=v
  X.ob_state(1,(i-1)*dt,10,o,{{h=h,n=n}})
 end
 return o.done~=nil,X.UO.gamedone~=nil
end""")
def verify(h,n,vals,want,dt=2):
 got=state(h,n,L.table_from(vals),dt)
 assert got==want,(h,n,vals,got)
 print(h,n,vals,dt,got)
for v in [0,1,2,3]:
 verify('0b7b56cc',None,[v],(v>=2,v>=2))
verify('82830aed','state',[2],(False,False))
verify('0b7b56cc','objective_state',[0,2],(False,False),1.99)
verify('0b7b56cc','objective_state',[0,2],(True,True))
for h,n,a,b in [('42f29da2','destroyed',False,True),('b19ad128','active',True,False),('2cbc16a4','hidden',False,True),('242dcfa5','progress',.998,.999)]:
 verify(h,n,[b],(False,False))
 verify(h,n,[a,b],(True,False))
verify('42f29da2',None,[False,True],(False,False))
verify('0b7b56cc',None,[3],(True,False),-2)
verify('8bbeb160','completed',[0,1],(False,False))
verify('49de1d41','active',[True,False],(True,False))
for alias in ['completed','complete','done','finished','is_completed','is_complete',
              'is_done','is_finished','objective_completed','objective_complete',
              'cleared','is_cleared','succeeded','success','destroyed','is_destroyed']:
 verify('other',alias,[True],(False,False))
 verify('other',alias,[0,1],(True,False))
