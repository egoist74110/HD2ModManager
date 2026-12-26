from audit import LuaRuntime, source
s=lines=source()
def snippet(a,b):
    return "\n".join(lines[a:b+1])+"\n"

lua = LuaRuntime(register_eval=False,register_builtins=False,max_memory=64000000)
source = """
local X={OLS={},PR={objs={}},CM={CATN={}},PING_TYPES={}}
local parts={cur='points of interest'}
local cfg={guest_host=true,guest_mates=true}
local function noop() end
local min,abs,fmt,show_,log,logi=math.min,math.abs,string.format,tostring,noop,noop
local LOG={ki=noop}
local guest_host,owner,mine,K,VS,clock,world,session,lists,kindOf,states,fail,requests
local chef={world_id=function()return world end,in_mission=function()return true end}
local NHC={guest=function()return K.guest end,context=function()return session,mine,{},{} end}
local function now()return clock end
local function vec(v) if v then return unpack(v) end end
X.session=function()return session,mine end
X.ty_build=function()return X.TY end
X.ty_label=function(id)return id end
X.pf_say,X.jk_type,X.peer_tag=noop,noop,tostring
""" + snippet(5719,5721)+snippet(9490,9491)+"""
local function ck(name,kind,...)
 if name=='Network.object_info' then
   requests.info=(requests.info or 0)+1
   return X.fixtureInfo[(...)]
 end
 if name=='__vec' then X.fixtureVec=kind return end
 if name=='__free' then return not fail.busy end
""" +snippet(9778,9778)+snippet(9782,9785)+"""
""" +snippet(9884,9927)+"""
 local s,g,f=...
 if name=='GameSession.peers' then if fail.noPeers then return nil end return fail.peers or {'h','m','q'} end
 if name=='GameSession.game_session_host' then return fail.host or 'h' end
 if name=='GameSession.objects_owned_by' then
   requests[g]=requests[g]+1
   if fail[g] then return nil end
   local a=lists[g]
""" +snippet(10030,10032)+"""
   return a
 end
 if name=='GameSession.game_object_exists' then
   if g==11 then requests.flag=(requests.flag or 0)+1 end
   return not fail[g] and kindOf[g]~=nil
 end
 if name=='GameSession.game_object_is_type' then
   if fail.type==g then return nil end
   return kindOf[g]==f
 end
 if name=='GameSession.game_object_field' then
   if f=='pos' then return fail.pos or {g,20,30} end
   if f=='objective_state' then return states[g] end
 end
 error(name)
end
""" +snippet(31161,31196)+snippet(31222,31408)+snippet(31416,31526)+snippet(31531,31531)+snippet(31578,31580)+snippet(32815,32876)+"""
local function reset(guest)
 mine=guest and 'm' or 'h'
 guest_host=guest and 'h' or nil
 K={guest=guest}
 world,session,VS=1,1,{av=1,landed=true,land_t=0}
 cfg.guest_host,cfg.guest_mates=true,true
""" +snippet(14496,14496)+"""
 lists={h={11},m={4100},q={8200}}
 kindOf={[11]='raise_flag',[4100]='ob',[8200]='en'}
 states,fail,requests,owner={},{},{h=0,m=0,q=0},{}
 X.UO={wid=world,st={}}
 X.guest_host=guest_host
 X.OLS,X.HOST_IDS,X.HOST_IDS_T,X.HOST_LIST_AT={},nil,nil,nil
 X.TY={nfirst=4,probe={'raise_flag','ob','en','sample'},
    cat={raise_flag='ob',ob='ob',en='en',sample='ob'},
    name={raise_flag='raise_flag',ob='ob',en='en',sample='sample'},
    info={raise_flag={pos='pos',{h='0b7b56cc'}},ob={pos='pos',{h='0b7b56cc'}},en={pos='pos'},sample={pos='pos'}}}
""" +snippet(31161,31162)+snippet(31416,31416)+"""
end
local function tick(t)
 clock=t
""" +snippet(51591,51598)+"""
 X.pf_update(t)
 local a={}
 for _,o in ipairs(X.PF.pois)do a[#a+1]=o.g end
 table.sort(a)
 return table.concat(a,',')
end
local n=0
local function test(label,ok)
 assert(ok,label)
 n=n+1
end
reset(false)
test('host all',tick(1)=='11,4100,8200')
states[11]=2
test('state cooldown',tick(2)=='11,4100,8200')
test('state terminal',tick(3)=='4100,8200' and #X.UO.gamedone==1)
fail.q=true
test('list nil removes',tick(5)=='4100' and X.PF.seen[8200]==nil)
fail.q=nil
test('list back',tick(7)=='4100,8200' and X.PF.objs[8200].new)
reset(false)
states[11]=3
test('late terminal',tick(300)=='4100,8200' and X.PF.objs[11].done:find('first read'))
fail.pos={0,0,0}
test('zero position',tick(301)=='')
fail.pos=nil
test('position back',tick(301.5)=='4100,8200')
reset(true)
test('guest self only',tick(1)=='4100' and requests.h==0 and requests.q==1)
test('mate blocked after listing',X.OLS.no_other>0 and X.PF.seen[8200]==true)
cfg.guest_mates=false
test('mate switch off',tick(7)=='4100' and requests.q==1 and X.PF.seen[8200]==nil and X.OLS.no_list>0)
session=nil
test('no session',tick(8)=='' and X.PF.objs[4100]~=nil)
session=1
test('session restored',tick(9)=='4100')
reset(true)
fail[4100]=true
test('initial exists fails',tick(1)=='' and X.PF.seen[4100]==true)
fail[4100]=nil
test('continuous id no retry',tick(7)=='' and tick(13)=='')
fail.m=true
test('listing gap',tick(19)=='' and X.PF.seen[4100]==nil)
fail.m=nil
test('reappears',tick(25)=='4100')
fail[4100]=true
test('known object temporary loss',tick(26)=='' and X.PF.objs[4100]~=nil)
fail[4100]=nil
test('known object recovers',tick(26.5)=='4100')
reset(true)
states[11]=2
test('no local flag',tick(300)=='4100' and requests.h==0)
X.UO.st={{label='raise_flag'}}
test('first host list',tick(302)=='4100' and requests.h==1)
test('second host list',tick(308)=='4100' and requests.h==2)
test('finished flag initially shown',tick(309)=='11,4100')
test('stays for 29s',tick(338)=='11,4100')
test('removed at 30s',tick(339)=='4100' and not X.UO.gamedone)
reset(true)
X.UO.st={{label='raise_flag'}}
test('landing wait',tick(39)=='4100' and requests.h==0)
tick(40)
X.HOST_LIST_AT=50
tick(46)
test('cached list reused',requests.h==1 and X.HF.nboth==1 and tick(47)=='11,4100')
fail[11]=true
test('flag lost on check',tick(77)=='4100')
fail[11]=nil
test('flag does not recover',tick(78)=='4100' and X.HF.over and tick(150)=='4100')
reset(true)
X.UO.st={{label='raise_flag'}}
fail.h=true
for t=40,58,6 do tick(t) end
test('four misses stop',X.HF.over and requests.h==4)
fail.h=nil
test('host back too late',tick(80)=='4100' and requests.h==4)
world=2
X.UO.wid=2
tick(81)
tick(87)
test('new world resets flag search',tick(88)=='11,4100')
cfg.guest_host=false
states[11]=3
test('switch off leaves existing flag',tick(120)=='11,4100')
cfg.guest_host=true
test('switch on resumes check',tick(121)=='4100')
reset(true)
X.UO.st={{label='raise_flag'}}
X.TY.info.raise_flag={pos='pos'}
tick(40)
tick(46)
tick(47)
fail[11]=true
test('no field no recheck',tick(200)=='11,4100')
reset(true)
X.UO.st={{label='raise_flag'}}
tick(40)
lists.h={12}
kindOf[12]='raise_flag'
tick(46)
test('empty intersection',tick(47)=='4100' and X.HF.nboth==0 and X.HF.over)
test('later flag ignored',tick(60)=='4100' and X.HF.over and requests.h==2)
reset(true)
X.UO.st={{label='raise_flag'}}
cfg.guest_host=false
test('host switch off from start',tick(60)=='4100' and requests.h==0)
cfg.guest_host=true
tick(61)
tick(67)
fail[11]=true
test('flag absent during type probe',tick(68)=='4100' and X.HF.over)
fail[11]=nil
test('probe loss permanent',tick(120)=='4100' and requests.h==2)
reset(true)
X.UO.st={{label='raise_flag'}}
tick(40)
tick(46)
tick(47)
states[11]=3
VS.hp=0
test('dead pauses recheck',tick(80)=='11,4100')
VS.hp=100
test('alive resumes recheck',tick(81)=='4100')
reset(false)
kindOf[4100]='sample'
test('sample excluded',tick(1)=='11,8200' and not X.PF.TS.sample)
kindOf[4100]='ob'
test('id reuse without gap',tick(3)=='11,8200')
world=2
test('world clears seen',tick(4)=='11,4100,8200')
reset(false)
X.TY.info.sample=nil
test('types pending',tick(1)=='' and requests.h==0)
reset(false)
fail.noPeers=true
test('missing peer table',tick(1)=='11' and X.PF.peers==1)
reset(true)
fail.peers={'q','q',4}
lists.m={4100,'invalid'}
test('dedupe and supplement',tick(1)=='4100' and X.PF.peers==3 and requests.q==1 and X.PF.total==2)
test('reader interval',tick(1.1)=='4100' and X.PF.read_at==1.25)
reset(false)
fail.busy=true
test('defer remote',tick(1)=='11' and #X.PF.pend==2)
lists.m={}
fail.busy=nil
test('drop queued missing',tick(3)=='11,8200' and #X.PF.pend==0)
reset(false)
X.PR.objs={[8200]={t='en'}}
X.jk_type=function(s,g) if g==11 then return 'raise_flag' else return 'sample' end end
test('jk selected and excluded, pr ready',tick(1)=='11,8200' and X.PF.seen[4100]==true and X.PF.seen[8200]=='en')
X.PR.objs={} X.jk_type=noop
reset(false)
lists.h={} lists.m={} lists.q={}
for g=1,16 do lists.h[g]=g kindOf[g]='en' end
kindOf[1]='ob'
test('budget partial',tick(1)~='' and #X.PF.pend==1 and X.PF.typed==15 and X.PF.pend[1].k==0)
test('budget resumes',tick(1.3)~='' and #X.PF.pois==16 and X.PF.done)
reset(false)
X.TY.cat.en='pq' X.TY.info.en={st='objective_state'}
X.unit_of=function(s,g)return g end
X.upos=function(g)return g,2,3 end
local bands=0
X.pf_band=function()bands=bands+1 end
states[8200]=1
test('unit position',tick(1)=='11,4100,8200' and bands==1 and X.PF.objs[8200].st==1)
states[8200]=2
test('state updated',tick(1.3)=='11,4100,8200' and X.PF.objs[8200].st==2)
fail.pos={0,0,0}
test('repeat origin',tick(2)=='8200' and tick(2.5)=='8200')
reset(true)
local guests,beacons=0,0
X.bd_guest=function()guests=guests+1 end
X.br_read=function()beacons=beacons+1 end
X.TY.cat.ob='br'
test('beacon dispatch',tick(1)=='' and guests==1 and beacons==1)
test('beacon throttle',tick(1.5)=='' and guests==2 and beacons==1)
test('beacon resumes',tick(2)=='' and beacons==2)
X.bd_guest=nil
reset(true)
cfg.host_hp=true
lists.h={11,12} kindOf[12]='en'
test('optional host first',tick(1)=='4100' and not X.PF.seen[12])
test('optional host eligible only',tick(7)=='12,4100' and X.PF.seen[11]==true and X.PF.objs[12].rd_at==10)
fail[12]=true
test('cached position',tick(8)=='12,4100')
X.PF.objs[12].done=true
test('cached completed hidden',tick(8.5)=='4100')
X.PF.objs[12].done=nil
cfg.host_hp=false
test('host disabled',tick(9)=='4100')
cfg.host_hp=true fail[12]=nil fail.h=true
test('failed list retained',tick(13)=='12,4100' and X.PF.host_of[12])
fail.h=nil lists.h={}
test('confirmed removal',tick(19)=='4100' and not X.PF.host_of[12])
reset(true)
X.guest_host=nil
test('unknown host',tick(40)=='4100' and not X.HF.ft)
X.guest_host='h'
X.ty_label=function(id)return 'other' end
test('no flag type',tick(41)=='4100' and X.HF.over)
X.ty_label=function(id)return id end
reset(true)
X.UO.st={{label='other'}}
tick(40)
test('site cooldown',tick(41)=='4100' and X.HF.site_t==42)
test('repeat empty census',tick(42)=='4100' and X.HF.nosite==1 and requests.h==0)
X.UO.st={{label='raise_flag'}}
lists.h={'invalid'}
for g=11,26 do lists.h[#lists.h+1]=g kindOf[g]='en' end
kindOf[26]='raise_flag'
X.TY.info.raise_flag[2]={h='unused'}
tick(44) tick(50)
VS.landed=false
test('hold queued search',tick(51)=='4100' and X.HF.nboth==16 and X.HF.k==0)
VS.landed=true
test('probe budget',tick(52)=='4100' and X.HF.k==15 and not X.HF.over)
test('second batch flag',tick(53)=='26,4100' and X.HF.marks[1].os=='objective_state')
states[26]=1
test('active recheck',tick(83)=='26,4100' and X.HF.marks[1].at==113)
reset(true)
X.UO.st={{label='raise_flag'}}
tick(40) tick(46)
fail.pos={0,0,0}
test('origin rejected',tick(47)=='' and X.HF.over and #X.HF.marks==0)
local function migration()
 reset(true)
 X.ty_build=function()return X.TY end
 X.ty_label=function(id)return id end
 X.jk_type=noop
 local game=session
 local session,blocked={}, {n=0}
 local function call(kind,name,...)return ck(name,kind,...)end
""" +snippet(15342,15342)+snippet(15401,15419)+"""
 end
 NHC.guest=guest
 local function role(p)
   fail.host=p
   scan(game,mine)
   assert(session.host==p and session.peer==mine and K.guest==guest())
 end
 local function establish()
   role('h')
   X.UO.st={{label='raise_flag'}}
   tick(40) tick(46)
   assert(tick(47)=='11,4100')
   local f=X.HF.marks[1]
   assert(f.peer=='h' and f.at==77 and X.PF.objs[11]==nil)
   lists.h={} lists.q={}
   states[11]=3
   return f
 end
 local f=establish()
 local probes=requests.flag
 local previous=X.PF.pois
 role('m')
 test('promoted role',not guest() and X.guest_host==nil and mine=='m')
 test('rebuilt output includes old mark',tick(78)=='11,4100' and X.PF.pois~=previous and X.PF.pois[2]==f and not X.PF.objs[11] and f.at==77)
 cfg.guest_host=false
 test('host switch off while promoted',tick(79)=='11,4100' and not cfg.host_flag and not f.done)
 cfg.guest_host=true
 test('restore while promoted',tick(80)=='11,4100' and cfg.host_flag and not f.done and requests.flag==probes)
 world=2
 test('new world while promoted',tick(81)=='4100' and X.HF.wid==2 and #X.HF.marks==0)
 reset(true)
 f=establish()
 states[11]=1
 probes=requests.flag
 local before=requests.q
 role('q')
 test('new remote host identity',guest() and X.guest_host=='q' and tick(48)=='11,4100' and X.PF.pois[2]==f and f.peer=='h')
 cfg.guest_host=false
 test('disabled during migration',tick(78)=='11,4100' and not f.done and f.at==77)
 cfg.guest_host=true
 test('restored after migration',tick(79)=='4100' and f.done and f.at==109 and not X.HF.over and owner[11]=='h' and requests.flag==probes and X.OLS.no_other>0)
 test('no replacement search',tick(80)=='4100' and X.HF.over and requests.q==before)
 world=2 X.UO.wid=2
 lists.q={21} kindOf[21]='raise_flag'
 tick(81) tick(87)
 test('new world new host flag',tick(88)=='21,4100' and X.HF.marks[1].peer=='q' and requests.q==before+2)
end
-- Real type discovery and learning with synthetic type catalog and object_info.
reset(false)
local DATA={ids={throw={['07']=true}}}
local NH_ALLTYPES='01 duplicate 08 rest 07 throw'
X.TYPES2='01 flag raise_flag ob 02 missing missing ob 03 empty empty en 04 bad bad ob 05 unit unit pq 06 sample sample ob'
X.fixtureInfo={
 flag={fields={{id='008BBEB160'},{id=0x82830aed,name='stage'},{id='a'}}},
 empty={fields={false,{}}},bad={},unit={fields={}},sample={fields={{id='8bbeb160',name='loc'}}},
 throw={fields={}},rest={fields={}}
}
X.O={names=function()return {['0000000a']='alias'} end}
local found
NHC.add_found_types=function(list) found=list error('synthetic registration failure') end
""" +snippet(14889,14893)+snippet(30949,31155)+r"""
NHC.norm_id=norm_id
session=nil
X.ty_probe(0)
test('catalog built without session',X.TY.nfirst==6 and #X.TY.probe==8 and X.TY.probe[7]=='07' and X.TY.name['01']=='flag' and not requests.info)
test('metadata pending',X.pf_types()==nil)
session=1
X.jk_offer(11,1)
X.ty_probe(1)
local T,J=X.TY,X.JK
test('first six',requests.info==6 and T.pi==7 and not T.done and T.info['02']==false and T.info['04']==false)
local fi=T.info['01']
test('normalize fields',fi.pos=='position' and fi.st=='stage' and fi[3].n=='alias' and X.fixtureVec=='loc')
local tl=X.pf_types()
test('ready before all probes',#tl==2 and tl[1]=='01' and tl[2]=='05' and X.PF.UPOS['05'] and not X.PF.TS['06'])
X.jk_learn(1)
test('learning waits',J.qn==1 and J.lcalls==0 and X.jk_type(1,11,1)==nil)
X.fixtureInfo.missing=X.fixtureInfo.flag
X.ty_probe(2)
test('registration failure contained',T.done and T.ok==6 and #found==6 and found[1].fields['8bbeb160'] and requests.info==8)
kindOf[11]='flag'
session=nil X.jk_learn(2)
test('session needed for learning',J.qn==1 and J.lcalls==0)
session=1 X.jk_learn(3)
test('learned first',J.n==1 and J.qn==0 and J.lcalls==1 and X.jk_type(1,11,3)=='01' and J.calls==0)
kindOf[12]='flag' fail.type=12
test('negative cache',X.jk_type(1,12,4)==false and J.calls==1)
fail.type=nil
test('negative retained',X.jk_type(1,12,11.99)==false and J.calls==1)
test('retry boundary',X.jk_type(1,12,12)=='01' and J.calls==2)
kindOf[12]='empty'
test('positive retained',X.jk_type(1,12,13)=='01' and J.calls==2)
X.jk_offer(13,13)
X.jk_learn(13)
test('missing object discarded',J.qn==0 and J.n==1)
X.jk_offer(14,13)
world=2
X.ty_probe(14)
test('world does not reprobe',requests.info==8 and T.info['02']==false and X.pf_types()==tl)
test('new world flushes memo and queue only',X.jk_type(1,12,14)==false and J.calls==3 and J.qn==0 and J.n==1)
X.jk_offer(12,15)
X.jk_learn(15)
test('relearn after negative',J.n==2 and X.jk_type(1,12,15)=='03')
DATA.ids.uobj={['0000000000000001']={'','','unit name'}}
test('label lookup',X.ty_label(false)=='' and X.ty_label('u0000000000000001')=='unit name' and X.ty_label('u0000000000000002')=='?')
kindOf[15]='empty' kindOf[16]='empty'
test('promote frequent',X.jk_type(1,15,16)=='03' and X.jk_type(1,16,16)=='03' and J.ty[1].id=='03')
X.jk_learn(17)
X.jk_offer(15,17) X.jk_offer(15,17)
test('duplicate offer',J.qn==1)
X.jk_learn(17)
test('known skips learning',J.qn==0 and J.n==2)
X.jk_offer(15,18) world=3 X.jk_learn(18)
test('new world while waiting',J.qn==0 and not J.cur)
kindOf[17]='unknown'
X.jk_offer(17,19)
X.jk_learn(19)
test('all candidates missed',J.qn==0 and not J.off)
-- Synthetic full table. First no slot is old enough, then only slot 9 qualifies.
for i=3,10 do
 local id='extra'..i
 J.ty[i]={id=id,name=id,kind='jk.'..id,n=i==9 and 1 or 3,born=20}
 J.set[id]=true
end
J.n=10
J.ty[1].n,J.ty[2].n=3,3
kindOf[18]='unit'
X.jk_offer(18,80) X.jk_learn(80)
test('no eligible slot at 60',J.qn==0 and J.n==10 and J.set.extra9 and not J.set['05'])
X.jk_offer(18,81) X.jk_learn(81)
test('weak slot replaced',J.n==10 and J.ty[9].id=='05' and not J.set.extra9 and J.set['05'])
-- Enlarge the fixture catalog to force a second learn tick.
for i=10,19 do
 local id='other'..i
 T.probe[#T.probe+1]=id T.info[id]={} T.name[id]=id T.ok=T.ok+1
end
J.pi=9
X.jk_offer(17,150)
local before=J.lcalls
X.jk_learn(150)
test('eight per tick',J.cur==17 and J.cur_n==8 and J.lcalls==before+8)
X.jk_learn(151)
test('budget boundary',J.qn==1 and J.cur_n==16)
X.jk_learn(151.5)
test('continued misses',J.qn==0 and J.lcalls==before+T.ok)
J.lcalls=19999
X.jk_offer(17,152) X.jk_learn(152) X.jk_offer(18,153)
test('stop learning',J.lcalls==20000 and J.off and J.qn==0 and X.jk_type(1,18,153)=='05')
-- The sandbox has no real io/os. Supply only in-memory doubles.
local envDir,opened,writes,closed,allow,registrations
os={getenv=function(k)assert(k=='APPDATA') return envDir end}
io={open=function(path,mode)
 assert(mode=='w')
 opened=path
 if not allow then return nil end
 return {write=function(self,...) writes=writes..table.concat({...}) end,close=function()closed=true end}
end}
local function reprobe(dir,app,ok)
 chef.log_directory,envDir,allow=dir,app,ok
 opened,writes,closed=nil,'',false
 X.TY={built=false,id={},name={},label={},cat={},info={},probe={},pi=1,done=false,ok=0}
 X.ty_probe(160) X.ty_probe(161)
 assert(X.TY.done)
end
cfg.debug=true
NHC.add_found_types=nil
reprobe(nil,nil,true)
test('no directory',not opened and not closed)
registrations=0
NHC.add_found_types=function(list)registrations=registrations+1 end
reprobe(nil,'app',false)
test('open failure',opened==[[app\Arrowhead\Helldivers2\minimal_hud_types.txt]] and writes=='' and not closed and registrations==1)
reprobe('logs','unused',true)
test('memory dump',opened==[[logs\minimal_hud_types.txt]] and closed and writes:find('no answer',1,true) and writes:find('82830aed=stage',1,true) and registrations==2)
migration()
return n
"""
run=lua.eval("""function(src)
 local env={}
 for k in string.gmatch('assert error ipairs next pairs pcall select tonumber tostring type unpack math string table print','%S+') do env[k]=_G[k] end
 return setfenv(assert(loadstring(src,'guest2')),env)()
end""")
print("Passed",run(source))
