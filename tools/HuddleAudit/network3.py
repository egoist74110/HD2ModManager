from audit import LuaRuntime, source
lines=source()
def section(a,b):
    return '\n'.join(lines[a:b+1])+'\n'

src = """
local DATA={avatar={}} local X={BC={fr=0},LOWQ={},lowq=string.lower,bc=function()end,LAND_W=1}
local cfg,parts={guest_host=true,guest_mates=true},{cur='squad reading'}
local t,w,host,me,peers,value,fail,joining=0,1,'h','m',{'h','m','q'},10,nil,0
local function now()return t end
local os={clock=now}
local function logi()end
local logk=logi
local lists={h={11},m={4100,4101,4102},q={8200},r={12300}}
local n={h=0,q=0,r=0,ex=0,f=0,b=0}
local chef={time=now,world_id=function()return w end,joining=function()return joining end}
local own,ex,fd,bt='GameSession.objects_owned_by','GameSession.game_object_exists','GameSession.game_object_field','GameSession.game_object_field_batched'
function chef.call_kind(name,kind,s,p,arg)
 if name==own then
   n[p]=(n[p] or 0)+1
   if fail==p then error('list failure') end
   return lists[p]
 elseif name=='GameSession.peers' then return peers
 elseif name=='GameSession.game_session_host' then return host
 elseif name==ex then
   n.ex=n.ex+1
   if fail=='throw' then error('exception') end
   if fail=='nil' then return nil end
   return fail~='false'
 elseif name=='GameSession.game_object_is_type' then return true
 elseif name==fd then n.f=n.f+1 return value
 elseif name==bt then n.b=n.b+1 return {value}
 end
 error(name)
end
""" + section(5719,5721)+section(9387,9387)+section(9470,10054)+"""
local function config(mates)
 cfg.guest_mates=mates
""" +section(51591,51598)+"""
end
local session,blocked={}, {n=0}
local function call(kind,name,...)return ck(name,kind,...)end
""" +section(15401,15419)+"""
end
local function frame(at,tick)
 t=at X.BC.fr=X.BC.fr+1
 if tick then ck('__tick',1,true) end
end
local function ids(p)return ck(own,'owned',1,p)end
local function kit()
 X.HOST_KIT_CALL=true
 local a=ids(host)
 X.HOST_KIT_CALL=nil
 return a
end
local function field(id,key)return ck(fd,'field',1,id,key or 'health')end
local function exists(id)return ck(ex,'exists',1,id)end
local count=0
local function check(ok,label)
 assert(ok,label)
 count=count+1
end
config(true) ck('__me',me) scan(1,me) frame(0,true)
"""

cases = {
'host':"""
check(ids('h')==nil and n.h==0,'ordinary')
check(kit()[1]==11 and n.h==1,'first')
frame(1) host='q' fail='m' scan(1,me)
check(X.guest_host=='h','own failure')
fail=nil scan(1,me)
check(X.guest_host=='q' and kit()[1]==11 and n.q==0,'migration')
frame(5) fail='q'
check(kit()==nil and n.q==1,'failed refresh')
frame(6) fail=nil
check(kit()[1]==11 and n.q==1,'old list')
frame(10) check(kit()[1]==8200 and n.q==2,'renew')
frame(11) host=me scan(1,me)
check(not ck('__guest?') and X.guest_host==nil,'promotion')
frame(12) host='h' scan(1,me)
check(ck('__guest?') and kit()[1]==8200 and n.h==1,'demotion')
""",
'permissions':"""
check(ids('q')==nil and n.q==1,'settling')
frame(1) check(ids('q')[1]==8200 and n.q==1,'list')
parts.cur='points of interest'
check(exists(8200)==nil and n.ex==0,'poi')
parts.cur='squad reading'
check(exists(8200)==true and n.ex==1,'squad')
config(false)
check(ids('q')==nil and exists(8200)==nil and n.ex==1,'off')
check(exists(4109) and n.ex==2,'inferred mine')
check(exists(11) and n.ex==3,'low')
config(true) frame(5) lists.q={}
check(#ids('q')==0 and exists(8200)==nil and n.ex==3,'vanished')
frame(10) lists.q={8200}
check(#ids('q')==0 and exists(8200),'new id hidden but readable')
frame(11) check(ids('q')[1]==8200,'visible')
""",
'quiet':"""
check(field(11)==10,'warm')
ck('__quiet',4,'fixture','h')
value=20 frame(0.2)
check(field(11)==10 and n.f==1,'cached')
check(field(12)==20 and X.OCS.qreal>0,'cold')
check(ck(bt,'batch',1,11,{'health'})[1]==20 and n.b==1,'batch')
frame(1) check(not ck('__quiet?',11),'unknown owner')
frame(5) kit() ck('__quiet',4,'fixture','h')
frame(6) check(ck('__quiet?',11) and not ck('__quiet?',12),'targeted')
check(field(11)==10 and not ck('__free',11),'held')
frame(9) check(field(11)==20,'resumed')
""",
'untyped':"""
check(field(11)==10,'init')
frame(1) value=20 check(field(11)==20,'period')
frame(1.71,true) value=30
check(X.OCS.pre==1 and n.f==2 and field(11)==30 and n.f==3,'without type')
""",
'prefetch':"""
check(ck('GameSession.game_object_is_type','type',1,11,'unit') and field(11)==10,'init')
frame(1) value=20 check(field(11)==20,'period')
frame(1.71,true) value=30
check(X.OCS.pre==1 and n.f==3 and field(11)==20,'prefetched')
frame(15,true) check(field(11)==30 and n.f==4,'gc')
""",
'leave':"""
ids('q') ck('GameSession.peers','peers',1)
frame(1) peers={'m','h'} ck('GameSession.peers','peers',1)
check(ck('__leaving','h') and ck('__leaving','q'),'global')
check(ids('m')[1]==4100 and exists(8200)==nil,'excluded')
frame(4) check(not ck('__leaving','h') and ids('q')==nil,'individual')
frame(9) check(exists(8200) and not ck('__leaving','q'),'expiry')
""",
'fail':"""
ids('q') kit()
fail='throw' check(exists(12)==nil,'exception')
fail=nil frame(1) check(exists(12),'retry')
fail='false' check(exists(8200)==false,'false')
fail='nil' check(exists(11)==nil,'nil')
fail=nil frame(2) check(exists(8200)==nil and exists(11)==nil and n.ex==4,'gone')
frame(5) ids('q') kit()
check(exists(8200) and exists(11)==nil,'only teammate reset')
frame(20,true) check(exists(11)==nil,'gc does not repair')
w=2 frame(21,true) check(exists(11),'world reset')
""",
'mark':"""
frame(630,true) check(kit()[1]==11,'before')
frame(631,true) check(ck('__quiet?',11) and field(12)==nil and n.f==0,'cold')
check(ck(bt,'batch',1,11,{'health'})==nil and n.b==0,'batch')
frame(636,true) check(kit()[1]==11 and n.h==1,'reuse')
frame(645,true) check(kit()==nil and n.h==1,'expiry')
frame(675,true) frame(675.5,true) check(field(12)==nil,'tail')
frame(676,true) check(field(12)==10 and kit()[1]==11 and n.h==2,'end')
""",
'joining':"""
joining=1 frame(1,true) check(ck('__quiet?',11),'start')
frame(20.5,true) check(ck('__quiet?',11),'extended')
frame(21,true) check(ck('__quiet?',11),'tail')
frame(22,true) check(not ck('__quiet?',11),'cap')
"""
}
cases['shared-list']= """
local min,abs,log=math.min,math.abs,logi
local VS={av=1,hp=100,landed=true,land_t=0}
local NHC={context=function()return 1,me,{},{} end}
local function vec(v) if type(v)=='table' then return unpack(v) end end
local T={info={flag={pos='position',{h='0b7b56cc',n='objective_state'}}},name={flag='flag'}}
X.ty_label=function()return 'raise_flag' end
X.UO={wid=w,st={{label='raise_flag'}}}
""" +section(31416,31526)+"""
local function flags(at)
 frame(at)
 parts.cur='points of interest'
 X.hf_update(t,1,T,{'flag'})
end
frame(40) check(kit()[1]==11 and n.h==1,'first owner lookup')
flags(40) check(n.h==1 and X.HF.prev[11],'first flag sample reused')
lists.h={12}
fail='h' frame(45) check(kit()==nil and n.h==2,'failed owner refresh')
fail=nil
flags(46) check(n.h==2 and X.HF.nboth==1 and X.HF.ids[1]==11,'same cached list twice')
value={5,3,1}
flags(47)
check(#X.HF.marks==1 and X.HF.marks[1].g==11 and X.HF.marks[1].x==5,'stale id still queryable')
value=2
flags(76) check(not X.HF.marks[1].done,'not due')
flags(77) check(X.HF.marks[1].done,'status refresh')
"""
total=0
for name,case in cases.items():
    runtime=LuaRuntime(register_eval=False,register_builtins=False,max_memory=64000000)
    checks=runtime.execute(src+case+'\nreturn count')
    print(name,checks)
    total+=checks
print('total',total)
