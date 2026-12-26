"""Original per-frame gates, session caching and diagnostic-only functions."""
from audit import source, LuaRuntime
s = source()
def piece(a,b):
    return "\n".join(s[a:b+1]) + "\n"
runtime = LuaRuntime(register_eval=False,register_builtins=False)
run = runtime.eval("""function(src)
 local env={assert=assert,tostring=tostring,type=type,tonumber=tonumber,math=math,string=string,
            table=table,pairs=pairs,ipairs=ipairs,pcall=pcall,select=select,error=error}
 return setfenv(assert(loadstring(src)),env)() end""")
print(run("""
local X={PF={},PR={host='h'},mask_id=tostring,ty_label=tostring}
local SQ={mates={h={tag='P2'}}}
local cfg,VS,chef,NHC={},{},{},{}
local wid=10
chef.world_id=function()return wid end
chef.in_mission=function()return true end
local session,peer,on=1,'me',nil
local function cc(k) if k=='Network.game_session' then return session end return peer end
local function ck()return on end
local function log() end
local fmt,min=string.format,math.min
local function dist3(x,y,z,a,b,c)return math.sqrt((x-a)^2+(y-b)^2+(z-c)^2) end
local logs={}
local function logi(f,...) logs[#logs+1]=fmt(f,...) end
local LOG={ki=function(a,b,...)logi(...)end}
""" + piece(30529,30546)+piece(32878,32970)+"""
assert(X.session(1)==1)
on=false
assert(X.session(1)==1 and X.session(2)==nil)
session=nil
assert(X.session(3)==nil)
session,on=2,true
assert(X.session(4)==2 and X.session(5)==2)
assert(X.peer_tag('me')=='mine' and X.peer_tag('h')=='P2 (host)')
local p={t='type',peer='other',x=1,y=2,z=3,cat='pq'}
local function band(x) X.pf_band(2,1,9,p,{},x,0,0,1) end
band(22);assert(p.band==nil)
VS.x,VS.y,VS.z=0,0,0
band(301);assert(p.band==0)
for i,d in ipairs(X.PF.BANDS) do band(d);assert(p.band==i);band(d) end
band(301);assert(p.band==0)
X.PF.objs,X.PF.pois,X.PF.typed,X.PF.peers={p},{p},1,1
X.pf_say(1,'first')
X.pf_say(2,'second')
assert(X.PF.said_at==1)
X.pf_say(3,'forced',true);assert(X.PF.said_at==3)
X.pp_step(0)
X.pp_start(0,0,0,1)
X.pp_step(2);assert(X.PINP.due)
X.pp_step(3);assert(not X.PINP.due)
local units={}
for i=1,401 do units[i]=i end
chef.call=function(k,u) if k=='World.units' then return units end return 'test' end
chef.unit_alive=function(u)return u~=1 end
X.upos=function(u)return u==2 and 3 or 1,0,0 end
X.pp_start(0,0,0,4);X.pp_step(6)
X.pp_start(3,3,3,7);assert(X.PINP.n==2)
X.pp_step(7);assert(X.PINP.i==400 and #X.PINP.hits==12)
X.pp_step(8);assert(X.PINP.seen==400 and not X.PINP.units)
for i=1,5 do X.pp_start(0,0,0,9) end
assert(X.PINP.n==5)
wid=11;X.pp_start(0,0,0,10);assert(X.PINP.n==1)
local seen,t={},0
X.pf_update,X.uo_update,X.cm_update='PF','UO','CM'
local function run(_,id) seen[id]=true end
X.opw=function()seen.OM=true end
local function frame()
""" + piece(51339,51339)+piece(51344,51347)+piece(51375,51375)+"""
end
local function flag(n,i)return math.floor(n/2^i)%2==1 end
for n=0,255 do
 seen={}
 local guest,compass,markers,term,om,bd,uo,ring=flag(n,0),flag(n,1),flag(n,2),flag(n,3),flag(n,4),flag(n,5),flag(n,6),flag(n,7)
 NHC.guest=function()return guest end
 cfg={compass=compass,markers=markers,term_hide=term,om_on=om,bd_on=bd,uo=uo,ring_only=ring}
 frame()
 local strip=compass and markers
 assert((not not seen.PF)==(strip or term or (not guest and (om or bd))))
 assert((not not seen.CM)==(strip or om))
 assert((not not seen.UO)==(uo and (strip or om)))
 assert((not not seen.OM)==(om and not ring))
end
return 'session, POI bands, pin diagnostics and 256 outer gate combinations passed'
"""))
