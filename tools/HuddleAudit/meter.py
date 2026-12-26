from pathlib import Path
import collections,re
from runtime import L,run,s
M,opts,c=run('\n'*15+'\n'.join(s[16:51611]))
X=M._X
h=L.execute("""local J=require'jit.util';jit.off()
local hits,all={},{}
local function walk(f)
 local a=J.funcinfo(f)
 for i=1,a.bytecodes do local v=J.funcinfo(f,i).currentline; if v then all[v]=true end end
 for j=-1,-a.gcconsts,-1 do local c=J.funck(f,j);if type(c)=='proto' then walk(c) end end
end
walk(assert(loadstring(...,'core')))
debug.sethook(function(_,line) if line and debug.getinfo(2,'S').source=='core' then hits[line]=true end end,'l')
return {hits=hits,all=all, get=function(f,k)for i=1,100 do local n,v=debug.getupvalue(f,i);if n==k then return v end end end}
""",'\n'*15+'\n'.join(s[16:51611]))
play=L.execute("""local M,c,h=...
local X=M._X
local V=h.get(X.uo_update,"VS")
local clock,wid,w,mission=0,0,{generation=0,items={},pause=function()end,resume=function()end},true
c.watch=function()return w end
c.time=function()return clock end
c.in_mission=function()return mission end
c.world_id=function() return wid end
c.unit_alive=function()return true end
c.call=function(k,u,i)
 if k=='Unit.num_meshes' then if u.bits=='err' then error('mock') end return #u.bits end
 if k=='Unit.mesh' then return u.bits:sub(i,i) end
 if k=='Mesh.visibility' then return u=='1' end
 if k=='Unit.has_animation_state_machine' then return u.anim~=nil end
 if k=='Unit.animation_get_state' then return u.anim end
end
c.save_table=function()end;c.load_table=function()return {k={}} end
X.session=function()return 1 end
X.gated=function()return false end
V.x,V.y,V.z,V.hp,V.landed,V.av=0,0,1,100,true,1
return function(items,reset,dt,inm,pf)
 if reset then wid=wid+1 end
 X.BC.fr=X.BC.fr+1;clock=clock+dt
 mission=inm
 w.items=items;w.generation=w.generation+1
 X.PF.pois=pf or {}
 X.uo_update(clock)
 X.cm_update(clock)
 local marks=X.om_list()
 return #X.UO.pois,#X.CM.pois,#marks,marks[1] and marks[1].tier
end""",M,c,h)
def unit(k,x=60,bits='101'):
 return L.table_from(dict(kind=k,unit=dict(bits=bits),x=x,y=1,z=1),recursive=True)
def step(batch,new=False,dt=2,mission=True,pf=None):
 return play(L.table_from(batch),new,dt,mission,pf)
def st(u):return X.UO.st[u.unit]
# Compare network completion before the first census, with a model and before late loading.
observe=L.execute("""
local X=...
local slot
for i=1,100 do
 local key=debug.getupvalue(X.ob_state,i)
 if key=='ck' then slot=i;break end
end
assert(slot)
return function(o,g,t,v)
 local _,old=debug.getupvalue(X.ob_state,slot)
 debug.setupvalue(X.ob_state,slot,function()return v end)
 X.ob_state(1,t,g,o,{{h='0b7b56cc',n='objective_state'}})
 debug.setupvalue(X.ob_state,slot,old)
end
""",X)
for key in ['06d3c4720e642fc1','9a1f728716da05b5','60302481eef86dd1']:
 for mode in ['first','ready','late']:
  if mode!='first':step([],True)
  o=L.table_from(dict(t='8ae2545d',lx=60,ly=1))
  u=unit(key)
  observe(o,518,20,2)
  assert o.done and X.UO.gamedone
  if mode=='late':step([])
  result=step([u],mode=='first')
  observe(o,518,24,2)
  again=step([u])
  expected=0 if mode=='ready' else 1
  assert result[:3]==again[:3]==(expected,)*3
  assert bool(X.UO.st[u.unit].done)==(mode=='ready')

# One completed hatchery, a distinct flag on either side of the cutoff.
for offset in (49,50):
 step([],True)
 primary=unit('06d3c4720e642fc1',60)
 other=unit('9a1f728716da05b5',60+offset)
 o=L.table_from(dict(t='8ae2545d',lx=60,ly=1))
 observe(o,518,20,2)
 step([primary,other])
 assert st(primary).done and bool(st(other).done)==(offset<50)
print('9 timing cases and 2 cross-type distance cases passed')

rows=[]
for k in sorted(M._DATA.ids.uobj.keys()):
 o=M._DATA.ids.uobj[k]
 item=unit(k)
 b=step([item],True)
 a=step([item],False,12)
 rows.append((k,o[1],o[2],o[3],*a))
print(len(rows),collections.Counter((r[1],*r[4:7]) for r in rows))
def summary():
 for a,b in [(32198,32814),(32815,32876),(32971,33155),(33717,33738)]:
  lines=set(range(a,b+1))&set(h.all.keys())
  hit=lines&set(h.hits.keys())
  print(a,len(hit),len(lines),sorted(lines-hit)[:40])
matrix=Path('docs/agent/external/huddle-093-matrix.md').read_text('utf8').splitlines()
expected=[line.split('|')[1:9] for line in matrix if re.match(r'^\|[0-9a-f]{16}\|',line)]
assert expected==[[str(v if v is not None else '—') for v in row] for row in rows]
assert len(rows)==247 and len({r[0] for r in rows})==247
def group(k,n):return [unit(k,60+2*i) for i in range(n)]
hole='d6a27adb179ad4ff'; pod='60302481eef86dd1'; gun='9a61cd939a7e0256'
for a,b,lim in [('bded1d9037c9f0f9','0dd6465ae1db62b7',60),('a1bdb3a13e3633dd','e3e46678b5b441fa',35),('2670e0047b2eb409','a2a86454f67fbc47',60),('9a1f728716da05b5',hole,80),('06d3c4720e642fc1',hole,60),('4776a1cf3f19a13b',hole,35),(pod,'6ef13a2eaca2f67a',30)]:
 print(a,[step([unit(a),unit(b,60+d)],True)[0] for d in (lim-1,lim,lim+1)])
for k in [pod,hole,gun,'3e993c23a25e6b88','42786dc1dd1eacad']:
 u=unit(k);step([u],True)
 u.unit.anim=0;step([u],dt=12)
 u.unit.anim=1;u.x=100;step([u]);step([u],dt=16)
for k in [pod,hole]:
 for bits in ['', '1110001111111100000','110','100','err']:
  u=unit(k)
  step([u],True);step([u],dt=12);u.unit.bits=bits;step([u])
for x in [119,121]:
 u=unit(pod,x)
 step([u],True); step([]);step([]);step([unit(pod,x)]);step([],mission=False)
for k in [hole,'a2a86454f67fbc47','f5f3207ca1b3a5d6']:
 data=[unit(k,60+x) for x in [0,1,5,65,95,135,170,220,280,320,330]]
 step(data,True)
u=unit(pod,10);step([u],True)
for _ in range(41):step([u],dt=.5)
u.x=100;step([u]);step([u],dt=16)
print('visit',st(u).done)
for n in [4,5,19,20]:
 batch=group('06d3c4720e642fc1',n)
 step(batch,True)
 for u in batch[:-1]:st(u).as0='A';st(u)['as']='B'
 step(batch);print('egg',n,st(batch[-1]).done)
for k in [pod,'3e993c23a25e6b88']:
 for d in [49,50]:
  u=unit(k,60+d);step([u],True)
  X.UO.gamedone=L.table_from([[60,1,'x']],recursive=True)
  step([u]);print('near',k,d,st(u).done)
for d in [39,40]:
 step([],True); X.UO.cleared=L.table_from([[60,1]],recursive=True)
 pf=L.table_from([dict(cat='ob',x=60+d,y=1,z=1,t='u'+pod)],recursive=True)
 print('rev',d,step([],pf=pf))
vs=h.get(X.uo_update,'VS')
u=unit(hole); step([u],True);vs.hp=0;step([u]);vs.hp=100;step([u])
poi=unit(next(r[0] for r in rows if r[1]=='poi'))
step([poi],True);step([])
a=unit('42786dc1dd1eacad');a.unit.anim=0
b=unit('a21f08920052c27e',99)
step([a,b],True);step([a,b],dt=12);a.unit.anim=1;step([a,b])
print('chain',st(b).done)
assert st(b).done=='steps done'
late=unit('f48e9dec9cc20d8a',150)
step([a,b,late]);print('late',st(late).done)
assert not st(late).done
X.as_known()[a.kind]=L.table_from({'2,nil,nil,nil':True})
a.unit.anim=2;step([a,b,late])
print('chain-end',st(a).done)
step([a],True);step([a],dt=12)
print('cold',st(a).done)
for k in [pod,hole]:
 u=unit(k);step([u],True)
 X.UO.gamedone=L.table_from([[60,1,'x']],recursive=True)
 step([u]);print('nearby',k,st(u).done)
for k in ['2670e0047b2eb409','f5f3207ca1b3a5d6']:
 data=[unit(k,60),unit(k,80),unit(k,90),unit(pod,50)]
 step(data,True);step(data,dt=12);data[0].unit.bits='110';step(data)
print('status')
step([unit(hole,60),unit(hole,130)],True)
a=unit('06d3c4720e642fc1');b=unit(hole);step([a,b],True);st(b).done='test';step([a,b])
assert st(a).done=='holes closed'
L.execute("""local X,h,c=...
 c.call_kind=function(k,kind,u)return c.call(k,u) end
 c.unit_kind=function()return 'mock' end
 local function stub(f,key,cb)
 for i=1,100 do local n,v=debug.getupvalue(f,i); if n==key then debug.setupvalue(f,i,cb);return end end
 error(key)
 end
 local val
 stub(X.ob_state,'ck',function()return val end)
 for _,r in ipairs({{'0b7b56cc',nil,0,2},{'42f29da2','destroyed',false,true},{'b19ad128','active',true,false},{'2cbc16a4','hidden',false,true},{'242dcfa5','progress',0,1}}) do
 local o={t='mock',lx=1,ly=1}
 for i=3,4 do val=r[i];X.ob_state(1,i*2,99,o,{{h=r[1],n=r[2]},{h='unknown'}}) end
 assert(o.done)
 end
 local sq=h.get(X.cm_update,'SQ')
 sq.list={'a','b'};sq.mates={a={av=2,x=55,y=1,z=1,slot=1,unread=true},b={av=3,x=155,y=1,z=1,slot=2}}
 local n=h.get(X.cm_update,'NHC')
 n.avatars=function()return {{unit=888}}end
 X.upos=function()return 55,1,1 end
 X.GT4=true
 X.gated=function()return true end
 stub(X.cm_update,'vec',function(v) if v then return unpack(v) end end)
 stub(X.cm_update,'vread',function(s,av,ty,k)return {val,1,1}end)
 X.pp_start=function() end
 X.PF.pois={{x=11,y=1,z=1,t='uddcdbd97',cat='pq'}}
 for i=1,3 do val=i;X.cm_update(100000+i);X.gated=function()return false end end
 X.UO.pois,X.UO.cleared={},{}
 X.PF.pois={{x=55,y=1,z=1,t='uddcdbd97',cat='pq'},
            {x=56,y=1,z=1,t='uddcdbd97',cat='pq'},
            {x=95,y=1,z=1,t='test',cat='pg',peer='b'}}
 X.cm_update(100004)
 local pq,pg=0,0
 for _,p in ipairs(X.CM.pois) do
   if p.cat=='pq' then assert(p.vis);pq=pq+1 end
   if p.cat=='pg' then assert(p.slot==2);pg=pg+1 end
 end
 assert(pq==1 and pg==1)
""",X,h,c)
u=unit(gun);u.unit.anim=1
step([u],True);step([u],dt=11)
summary()
samples={pod:'0001111111100000','2e454bd4d24eb04a':'1110001111100000',
         'a83587cbff25c79e':'1110001111100000',hole:'1'*19}
for learned in [False,True]:
 for key,bits in samples.items():
  X.UO.lk_saved=None
  X.UO.lk_bad=None
  X.UO.lk_t=None
  saved={key:{bits:True}} if learned else {}
  L.execute("""local c,data=...
    c.load_table=function(k) if k=='minimal_hud_nest_looks' then return {k=data} end end
  """,c,L.table_from(saved,recursive=True))
  obj=unit(key,bits=bits)
  step([obj],True)
  step([obj],dt=12)
  assert bool(st(obj).done)==(learned and key!=hole),(key,learned,st(obj).done)
  step([obj],dt=8)
  print('sample',key,learned,st(obj).done)
  assert bool(st(obj).done)==learned,(key,learned,st(obj).done)
