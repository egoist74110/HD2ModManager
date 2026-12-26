from audit import LuaRuntime, source
s=lines=source()
ranges = [(2280,2673),(18335,18335),(29019,29033),(30939,30976),
          (31590,31669),(32198,32814),(32971,33155),(33165,33224),
          (33271,33280),(33288,33363),(33469,33818)]
src = "\n".join("\n".join(lines[a:b+1]) for a,b in ranges)
lua = LuaRuntime(register_eval=False,register_builtins=False)
load = lua.eval("""function(src)
local env={rawequal=rawequal,select=select,math=math,string=string,table=table,type=type,ipairs=ipairs,pairs=pairs,
  tonumber=tonumber,tostring=tostring,pcall=pcall,assert=assert,error=error}
return setfenv(assert(loadstring(src)),env)() end""")
make = load("""
return function()
local function nop() end
local min,max,abs,floor,fmt=math.min,math.max,math.abs,math.floor,string.format
local DATA,cfg,VS,SQ={ids={}},{},{av=1,x=0,y=0,z=0},{list={},mates={}}
local G,CMP,LAYER={k=1,w=1920,h=1080,alpha=1},{h=0,span=50},905
local RED,WARN,YELLOW,CREAM,SQUAD_COLORS=1,2,3,4,{1}
local function vnum(x) return type(x)=='number' end
local function centre() return 960,540 end
local function txt_w(s,cap) return #s*cap*.7 end
local part=nop
local trace
local function txt(x,y,s)
 trace.labels[#trace.labels+1]=s
 if s=='DONE' then trace.flash=trace.flash+1 end
end
local logi,logk,col,vec,vread=nop,nop,nop,nop,nop
local w={generation=0,items={},pause=nop,resume=nop}
local T={wid=1,time=0,inm=true,bits={}}
local NHC={my_unit=function()return 1 end,avatars=function()return T.avatars end}
local function now()return T.time end
local X={PF={pois={}},pp_step=nop,session=function()return 1 end,gated=function()return false end,
count=function(t)local n=0 for _ in pairs(t)do n=n+1 end return n end}
local LOG={ki=function(key,_,_,reason)
 if key=='om_err' then
  if T.failProjection and tostring(reason):find('test projection failure',1,true) then trace.failed=true
  else error('om_draw failed: '..tostring(reason)) end
 end
end}
local chef={world_id=function()return T.wid end,in_mission=function()return T.inm end,
 watch=function()return w end,unit_alive=function()return true end,
 arc=function()trace.arc=trace.arc+1 end,color=nop,rect=function()trace.rect=trace.rect+1 end,
 triangle=function()trace.tri=trace.tri+1 end}
function chef.world_to_screen(x,y,z)
 if T.failProjection then error('test projection failure') end
 trace.proj[#trace.proj+1]={x,y,z}
 if T.off then return -1,-1 end
 return 420,540
end
function chef.call(k,u,i)
 if k=='Unit.num_meshes' then return #(T.bits[u] or '111') end
 if k=='Unit.mesh' then return (T.bits[u] or '111'):sub(i,i) end
 if k=='Mesh.visibility' then return u=='1' end
 error(k)
end
""" + src + """
function X.cm_glyph(cat,x,y,r,c,slot,id)trace.icons[#trace.icons+1]=id end
function X.cm_gdraw(id)
 if id==T.texture then trace.texture=id return true end
 return false
end
function T.tick(t,items)
 T.time=t
 if items then w.items=items w.generation=w.generation+1 end
 local function run(p,f,tm) f(tm) end
""" + "\n".join(lines[51344:51348]) + """
end
function T.draw(compass,first)
 trace={icons={},proj={},tri=0,flash=0,arc=0,rect=0,labels={}}
 if first then X.om_frame() end
 if compass then X.cm_draw(960,500,8,T.camera or {},400) end
 trace.strip=trace.icons
 trace.mateTriangles=trace.tri
 trace.icons={} trace.tri=0
 if not first then X.om_frame() end
 trace.n=X.OM_N
 return trace
end
T.x,T.cfg,T.v,T.w=X,cfg,VS,w
T.sq,T.chef=SQ,chef
function T.gate()
 X.gated=function()return true end
 X.upos=function(u)if u==2 then return 10,30,0 end end
end
function T.disconnect() X.session=nop end
return T end
""")
def table(a):
    return lua.table_from(a, recursive=True)
def point(u,x,g='nest',y=30,z=0):
    return dict(unit=u,x=x,y=y,z=z,kind={'nest':'d6a27adb179ad4ff','fab':'a2a86454f67fbc47',
                'warp':'f5f3207ca1b3a5d6','mark':'4caa534edab20521'}[g])
def scene(items):
    a=make()
    a.tick(0,table(items))
    return a
count=0
def eq(name,got,want):
    global count
    assert got==want,(name,got,want)
    count+=1
    print(count,name,got)
def ids(p):
    return [v.t for v in p.values()]
def ux(a):
    return sorted(v.x for v in a.x.UO.pois.values())
def px(d):
    return sorted(v[1] for v in d.proj.values())
for g,gaps in [('nest',[49,50,89,90,91]),('fab',[3,4,49,50]),('warp',[49,50])]:
    for gap in gaps:
        a=scene([point(1,0,g),point(2,gap,g,z=600)])
        eq((g,gap),ux(a),[0] if gap<4 else ([gap/2] if gap<(90 if g=='nest' else 50) else [0,gap]))
for g,thresholds in [('nest',[(3,'light'),(6,'medium'),(12,'heavy'),(13,'mega')]),
                     ('fab',[(1,'light'),(3,'medium'),(5,'heavy'),(6,'fortress')]),
                     ('warp',[(1,'light'),(2,'medium'),(3,'heavy')])]:
    for n in range(1,thresholds[-1][0]+1):
        a=scene([point(i,i*4,g) for i in range(1,n+1)])
        expected=next(s for lim,s in thresholds if lim>=n)
        eq((g,n),expected in ids(a.x.UO.pois)[0],True)
# Live state changes via the original generation and mesh readers.
for g,n in [('nest',7),('fab',6),('warp',3)]:
    pts=[point(i,i*10,g,z=i) for i in range(1,n+1)]
    a=scene(pts)
    uid=ids(a.x.UO.pois)
    a.tick(2,table(pts[-1:]))
    eq((g,'one miss'),a.x.UO.st[1].miss,1)
    a.tick(3,None)
    eq((g,'unchanged gen'),a.x.UO.st[1].done,None)
    a.tick(4,table(pts[-1:]))
    d=a.draw(True)
    eq((g,'one alive'),(ids(a.x.UO.pois),ux(a),a.x.UO.pois[1].z,a.x.UO.st[1].done),(uid,[5*(n+1)],(n+1)/2,'gone'))
    eq((g,'strip vs screen'),(list(d.strip.values()),px(d)),(uid,[10*n if g=='nest' else 5*(n+1)]))
    a.tick(6,table([]))
    a.tick(8,table([]))
    d=a.draw(True)
    eq((g,'last gone'),(ux(a),len(a.x.CM.pois),px(d),d.flash,a.x.UO.cleared),([],0,[],0,None))
a=scene([point(1,10)])
a.bits[1]='1110001111111100000'
a.tick(10,None)
eq('dead mesh',(a.x.UO.st[1].done,ux(a),px(a.draw(True))),('destroyed',[],[]))
a=scene([point(1,10,'mark')])
eq('marker unit',(ux(a),px(a.draw(True))),([],[]))
a=scene([point(1,10)])
a.bits[1]=''
a.tick(10,None)
eq('no meshes',(a.x.UO.st[1].marker,ux(a),px(a.draw(True))),(True,[],[]))
for dist in [119,120,121]:
    a=scene([point(1,dist,y=0)])
    a.tick(2,table([]));a.tick(4,table([]))
    eq(('watch lost',dist),ux(a),[] if dist<120 else [dist])
    a.tick(6,table([point(1,dist,y=0)]))
    eq(('same unit returned',dist),(a.x.UO.st[1].kept,ux(a)),(None,[]) if dist<120 else (True,[dist]))
a=scene([point(1,130)])
a.tick(2,table([]));a.tick(4,table([point(2,131)]))
eq('stream back new id',(a.x.UO.st[1].done,ux(a),px(a.draw(True))),('streamed in again',[],[131]))
for xs in [[0,80,160],[80,0,160],[160,80,0]]:
    a=scene([point(i,x) for i,x in enumerate(xs,1)])
    eq(('order',xs),ux(a),{0:[40,160],80:[80],160:[0,120]}[xs[0]])

for gap in [79,80]:
    a=scene([point(1,10)])
    a.x.TY.label['flag']='deploy_flag'
    a.x.PF.pois=table([dict(cat='ob',x=10+gap,y=30,z=0,t='flag')])
    a.tick(1,None)
    eq(('flag',gap),(ux(a),px(a.draw(True))),([] if gap==79 else [10],[10,10+gap]))
    a.x.PF.pois=table([]);a.tick(2,None)
    eq(('flag removed',gap),ux(a),[10])
for gap in [0,29,30]:
    a=scene([point(1,0,'fab'),point(2,gap,'warp')])
    eq(('factions',gap),(len(a.x.UO.pois),len(a.x.CM.pois)),(2,1 if gap<30 else 2))
    eq(('first kept',gap),a.x.CM.pois[1].t.startswith('cb_bot_'),True)
a=scene([point(1,0,'fab'),point(2,0,'fab',y=110)])
d=a.draw(True)
eq('overlap strip screen',(a.x.CM.drawn.hid,len(d.strip),len(d.proj),len(d.icons),d.tri),(1,1,2,1,2))
a.cfg.om_range=2
eq('range 100',len(a.draw(True).proj),1)
a.cfg.om_bases=False
eq('hide bases',(len(a.draw(True).strip),len(a.draw(True).proj)),(1,0))
a=scene([point(1,0),point(2,1)])
a.cfg.om_bases=False
eq('om_bases independent holes',(ux(a),px(a.draw(True))),([0],[0,1]))
a.cfg.om_holes=False
eq('hide holes',(len(a.draw(True).strip),px(a.draw(True))),(1,[]))
a.cfg.om_holes=True;a.off=True
d=a.draw(True)
eq('offscreen candidates',(d.n,len(d.proj),d.tri),(2,2,0))
a.cfg.uo_nests=False;a.tick(1,None)
eq('hide nests',(ux(a),px(a.draw(True))),([],[]))
for gap in [34,35]:
    a=scene([point(1,0,'fab')])
    a.x.PF.pois=table([dict(cat='pg',x=gap,y=30,z=0,t='pin',peer=1)])
    a.tick(1,None);a.draw(True)
    eq(('pin',gap),a.x.OM_OL[1].mk is not None,gap==34)
a=scene([point(1,0,'fab')])
a.x.PF.pois=table([dict(cat='ob',x=1,y=30,z=0,t='net')])
a.tick(1,None)
eq('network suppressed',ids(a.x.CM.pois),ids(a.x.UO.pois))
a.tick(2,table([]));a.tick(4,table([]))
eq('network resurfaces',(ux(a),ids(a.x.CM.pois),px(a.draw(True))),([],['net'],[1]))
a=scene([point(1,10,'fab')])
a.draw(True)
a.wid=2;a.tick(.1,table([]))
eq('world change +.1',(ux(a),len(a.x.CM.pois),px(a.draw(False)),a.x.UO.bsaid is not None),([],1,[10],True))
a.tick(.25,None)
eq('world change +.25',(ux(a),len(a.x.CM.pois),px(a.draw(False))),([],0,[]))
a=scene([point(1,15)])
a.inm=False;a.tick(1,None)
eq('mission off same world',(ux(a),len(a.x.CM.pois),px(a.draw(True))),([],0,[15]))
a.wid=2;a.tick(2,None)
eq('new world',(ux(a),len(a.x.CM.pois),px(a.draw(True))),([],0,[]))
a=scene([point(1,0,'fab'),point(2,50,'fab'),point(3,100,'fab')])
eq('3 separate fabs',ux(a),[0,50,100])
a=scene([point(1,0,'fab'),point(2,49,'fab'),point(3,98,'fab')])
a.tick(2,table([point(1,0,'fab'),point(3,98,'fab')]))
a.tick(4,table([point(1,0,'fab'),point(3,98,'fab')]))
eq('dead bridge still links',(ux(a),a.x.UO.st[2].done),([49],'gone'))
a=scene([point(1,10,'fab')])
a.draw(True,True)
a.wid=2
a.cfg.uo=False
a.tick(1,table([]))
eq('uo disabled cross world',(a.x.UO.wid,a.x.CM.wid,ux(a),px(a.draw(False))),(1,2,[10],[10]))
a.cfg.uo=True;a.tick(2,None)
eq('uo resumed',(a.x.UO.wid,ux(a),px(a.draw(False))),(2,[],[]))
for g in ['fab','nest']:
    # Run a drawing-only frame just before the next UO tick, on fresh data.
    a=scene([point(1,10,g)])
    a.tick(2,table([]))
    a.time=3.9
    a.draw(True,True)
    a.tick(4,table([]))
    eq(('compass previous frame',g),(ux(a),len(a.x.CM.pois),px(a.draw(True,True))),([],0,[10] if g=='fab' else []))
    a.time=4.05
    eq(('next frame',g),px(a.draw(True,True)),[])
a=scene([point(1,12,'fab')])
a.tick(2,table([]));a.time=3.9
a.draw(False)
a.tick(4,table([]))
eq('om own cache',px(a.draw(False)),[12])
a.time=4.16
eq('om own expired',px(a.draw(False)),[])
a=scene([point(1,10,'fab'),point(2,60,'fab')])
a.bits[1]='11111100000111111111'
a.tick(10,None)
eq('fab mesh one left',(ux(a),px(a.draw(True))),([60],[60]))
a=scene([point(1,130)])
a.tick(2,table([]));a.tick(4,table([point(1,130)]))
a.bits[1]='1110001111111100000'
a.tick(10,None)
eq('kept ignores dead mesh',(ux(a),a.x.UO.st[1].kept,a.x.UO.st[1].lk0),([130],True,None))
a=scene([point(1,10,'fab')])
a.x.UO.cleared=table([[10,30]])
eq('explicit cleared flashes',a.draw(True).flash,1)
a.time=2.5
eq('flash expiry',a.draw(True).flash,0)
a=scene([point(1,0,'fab',y=50),point(2,0,'fab',y=100)])
d=a.draw(True)
eq('50m not icon',(len(d.icons),d.tri),(0,4))
for gap in [2,3,4]:
    a=scene([point(1,130)])
    a.tick(2,table([]));a.tick(4,table([point(2,130+gap)]))
    eq(('stream gap',gap),(ux(a),px(a.draw(True))),{2:([],[132]),3:([130],[130,133]),4:([132],[130,134])}[gap])
a=scene([point(1,0,'fab',y=18),point(2,0,'fab',y=150)])
a.x.PF.pois=table([dict(cat='pg',x=0,y=150,z=0,t='pin',peer=1)])
a.tick(1,None)
d=a.draw(True)
eq('marked distant wins',(a.x.CM.drawn.hid,len(d.strip),len(d.proj)),(1,2,2))
a=scene([point(1,0,'fab',y=18),point(2,0,'fab',y=150)])
a.x.PF.pois=table([dict(cat='ob',x=0,y=250,z=0,t='network')])
a.tick(1,None);d=a.draw(True)
eq('main beats near base',(list(d.strip.values()),list(d.icons.values()),len(d.proj)),(['network'],[ids(a.x.UO.pois)[0],'network'],3))
a=scene([point(1,10,'fab')])
a.tick(2,table([]));a.tick(4,table([]))
a.tick(6,table([point(2,11,'fab')]))
eq('new nearby fab after gone',(ux(a),px(a.draw(True))),([],[]))
a=scene([point(1,0,'fab',y=30),point(2,0,'fab',y=150)])
a.x.PF.pois=table([dict(cat='ob',x=0,y=300,z=0,t='network')])
a.tick(1,None);a.cfg.om_bases=False
eq('only network under om_bases off',len(a.draw(True).proj),1)
# Feed synthetic POI labels through the original classification and merge logic.
def poi(t,x,cat='pq'):
    return dict(cat=cat,t=t,x=x,y=30,z=0)
for gap,show in [(19,False),(20,False),(19,True)]:
    a=scene([])
    a.cfg.cm_lore=show
    a.x.TY.label['generic']='point_of_interest'
    a.x.TY.label['story']='poi_text_tablet'
    a.x.PF.pois=table([poi('story',0),poi('generic',gap)])
    a.x.cm_update(1)
    eq(('lore',gap,show),ids(a.x.CM.pois),['story'] if show else (['generic'] if gap==20 else []))
for gap in [19,20]:
    a=scene([])
    a.x.TY.label['vault']='bunker_cache'
    a.x.PF.pois=table([poi('plain',100),poi('vault',100+gap)])
    a.x.cm_update(1)
    eq(('mixed bunker',gap),ids(a.x.CM.pois),['plain'] if gap==19 else ['plain','vault'])
a=scene([])
a.x.TY.label['vault']='bunker_cache'
a.x.PF.pois=table([poi('plain',100),poi('vault',115)])
a.sq.list=table([1,2,3])
a.sq.mates=table([{},dict(av=2,x=10,y=30,slot=2,unread=True),dict(av=3)])
a.v.av=None
a.x.WPH[2]=table(dict(at=0,x=1,y=1,z=0))
a.x.cm_update(1)
eq('vault merged unvisited',(ids(a.x.CM.pois),a.x.CM.pois[1].kicon,a.x.CM.pois[1].vis),(['plain'],'gm_bunker',False))
a.x.WP_N=60
a.x.WPH[2].x=2
a.x.cm_update(2)
eq('pin beyond log cap',(a.x.WP_N,ids(a.x.CM.pois)),(60,['plain','4b7fae39']))
a.x.cm_update(50)
eq('host pin expires',ids(a.x.CM.pois),['plain'])
a.gate()
a.avatars=table([dict(unit=i) for i in (1,2,3)])
a.x.GT4=True
a.x.cm_update(51)
eq('gated missing and self',(len(a.x.CM.mates),a.x.CM.mates[1].slot),(1,2))
a.disconnect()
a.x.cm_update(52)
eq('session lost',len(a.x.CM.pois),0)
a=scene([])
a.x.CM.pois=table([poi(t,x,'ob') for t,x in [('main',0),('ext',50),('side',100)]])
for t in ['main','ext','side']:
    a.x.CM.TIER[t]=t
for late,side,want in [(True,True,['main','side']),(False,False,['main','ext'])]:
    a.cfg.cm_ext_late,a.cfg.cm_side=late,side
    eq(('screen tiers',late,side),[e.tier for e in a.x.om_list().values()],want)
a.v.x=None
eq('missing position',(len(a.x.om_list()),len(a.draw(False).proj)),(0,0))
a=scene([point(1,0,'fab')])
a.chef.world_to_screen=None
eq('missing projector',len(a.draw(False).proj),0)
for bk in [0,100,101]:
    a=scene([point(1,0,'fab'),point(2,0,'nest',y=101)])
    a.cfg.om_back=bk
    a.cfg.om_range=2
    d=a.draw(False)
    eq(('backing and range',bk),(len(d.proj),d.arc,d.rect),(1,int(bk>0),int(bk>100)))
a=scene([point(1,0,'nest')])
a.cfg.om_back=101
d=a.draw(False)
eq('hole backing',(d.arc,d.rect,d.tri),(1,1,2))
a=scene([])
a.v.x=None
a.x.CM.mates=table([dict(x=x,y=y,slot=1) for x,y in [(0,0),(0,30),(100,0)]])
a.x.CM.pois=table([poi('near',0),poi('far',200),dict(poi('here',0),y=0)])
eq('no camera',a.draw(True).mateTriangles,0)
a.camera=table(dict(x='0',y='0',z='0'))
d=a.draw(True)
eq('camera mates and range',(d.mateTriangles,a.x.CM.drawn.m,a.x.CM.drawn.s,a.x.CM.drawn.e),(2,2,1,0))
for late,expected in [(True,['main']),(False,['main','ext'])]:
    a=scene([])
    a.cfg.cm_side=False
    a.cfg.cm_ext_late=late
    for t in ('main','ext','side'):
        a.x.CM.TIER[t]=t
    a.x.CM.pois=table([poi('main',0,'ob'),poi('ext',20,'ob'),poi('side',-20,'ob')])
    a.draw(True)
    eq(('strip filtered',late),[e.tier for e in a.x.OM_OL.values()],expected)
for texture,visited in [('gm_bunker',False),('poi_done',True),('gm_unknown',False),(None,False)]:
    a=scene([])
    a.texture=texture
    a.x.CM.pois=table([dict(poi('loot',0),locked=True,kicon='gm_bunker',vis=visited)])
    d=a.draw(True)
    eq(('poi fallback',texture),(d.texture,'?' in d.labels.values(),d.arc),(texture,texture is None,int(not visited)))
a=scene([])
a.x.UO.cleared=table([[100,0]])
a.x.CM.pois=table([poi('loot',100),poi('loot2',110),poi('pin',-100,'wp')])
d=a.draw(True)
eq('edge counts pin and off-axis flash',(list(d.strip.values()),'?x2' in d.labels.values(),d.flash,len(a.x.CM.fl)),(['pin'],True,0,1))
a.cfg.cm_done_flash=False
a.x.UO.cleared=table([[0,30]])
eq('disable flash',a.draw(True).flash,0)
a=scene([point(1,0,'fab')])
a.failProjection=True
eq('projection error logged',a.draw(False).failed,True)
a.failProjection=False
eq('projection resumes',len(a.draw(False).proj),1)
print("PASS",count)
