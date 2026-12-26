"""Standalone HUDdle POI classification, merging and original glyph dispatch tests."""
import audit

if not __debug__:
    raise RuntimeError("Assertions required")
lines = audit.source()
spans = [(18335,18335),(30939,30949),(30968,30976),(32971,33155),
         (33165,33280),(33345,33707)]
src = "\n".join("\n".join(lines[a:b+1]) for a,b in spans)
lua = audit.LuaRuntime(register_eval=False, register_builtins=False)
load = lua.eval("""function(src)
local env={math=math,string=string,table=table,type=type,ipairs=ipairs,pairs=pairs,
  tonumber=tonumber,tostring=tostring,pcall=pcall}
return setfenv(assert(loadstring(src)),env)() end""")
make = load("""
return function()
local function nop() end
local min,max,abs,floor,fmt=math.min,math.max,math.abs,math.floor,string.format
local T={textures={}}
local function now()return 0 end
local DATA,cfg,VS,SQ={ids={uobj={}}},{},{x=0,y=0,z=0},{list={},mates={}}
local G,CMP,LAYER={k=1},{h=0,span=50},905
local FAINT='faint'
local SQUAD_COLORS={'one','two'}
local X={PF={pois={}},UO={pois={}},session=function()return 1 end,
  gated=function()return false end,wk_tier=function()return nil,T.override end}
local LOG={ki=nop}
local logi,col=nop,nop
local function txt_w(s,cap) return #s*cap end
local trace
local function append(s) trace[#trace+1]=s end
local function txt(x,y,s) append(s) end
local chef={world_id=function()return T.world or 1 end,color=nop,arc=function()append('a')end,
  rect=function()append('r')end,triangle=function()append('t')end}
local TX={width=function(name)if T.textures[name] then return 16 end end,
  draw=function(name)if not T.fail then append(name) return true end end,
  said_path=nop,icon_w=function()return 14 end,icon=append}
""" + src + """
T.x,T.cfg,T.units=X,cfg,DATA.ids.uobj
function T.draw(id,cat)
 trace={}
 if id then X.cm_glyph(cat or 'ob',0,0,10,1,1,id)
 else X.cm_draw(960,500,8,{},400) end
 return table.concat(trace,',')
end
return T end
""")

count=0
def check(case,got,want):
    global count
    assert got==want,(case,got,want)
    count+=1

def tab(value):
    return lua.table_from(value,recursive=True)

a=make()
for label,icon,lore in [
    ('poi_text_tablet','poi_tablet',True),('poi_text_note',None,True),
    ('poi_text_bunker_cache','gm_bunker',False),('cache_button','poi_secache',False),
    ('hidden_storage','poi_smuggler',False),('armory','poi_armory',False),
    ('radar_wagon','gm_radar',False),('crashed_ship','poi_ship',False),
    ('headstone','poi_grave',False),('bunker_cache_cache_button','gm_bunker',False),
    ('BUNKER_CACHE',None,False)]:
    a.x.TY.label[label]=label
    check(label,(a.x.cm_lore(label),a.x.cm_kicon(label)),(lore,icon))
for key in [None,False]:
    check(key,(a.x.cm_generic(key),a.x.cm_lore(key),a.x.cm_kicon(key)),(False,False,None))
for label in ['point_of_interest','point_of_interest_suffix']:
    a.x.TY.label[label]=label
    check(label,a.x.cm_generic(label),label=='point_of_interest')
uid='u0123456789abcdef'
a.units[uid[1:]]=tab(['pq',1,'poi_text_tablet'])
a.x.TY.label[uid]='bunker_cache'
check('unit label priority',(a.x.cm_kicon(uid),a.x.cm_lore(uid)),('poi_tablet',True))
missing='u0000000000000000'
a.x.TY.label[missing]='bunker_cache'
check('missing unit record',(a.x.ty_label(missing),a.x.cm_kicon(missing)),('bunker_cache',None))

def scene(points):
    a=make()
    for name,_ in points:
        a.x.TY.label[name]=name
    a.x.PF.pois=tab([dict(cat='pq',t=name,x=x,y=50,z=0) for name,x in points])
    a.x.cm_update(0)
    return a

for label,radius in [('bunker_cache',60),('cache_button',40),('armory',20)]:
    for gap in [radius-1,radius]:
        a=scene([(label,0),(label,gap)])
        check((label,gap),len(a.x.CM.pois),1 if gap<radius else 2)
for first,second in [('plain','cache_button'),('cache_button','plain'),
                     ('armory','bunker_cache'),('bunker_cache','armory')]:
    a=scene([(first,0),(second,19)])
    p=a.x.CM.pois[1]
    expected='gm_bunker' if 'bunker_cache' in (first,second) else 'poi_secache'
    check((first,second),(len(a.x.CM.pois),p.t,p.kicon),(1,first,expected))
    a.textures[expected]=True
    check(('strip',first),a.draw(),'r,a,'+expected+',50')
a=scene([('poi_text_note',0),('point_of_interest',19),('armory',38)])
check('near non-lore protects generic',(len(a.x.CM.pois),a.x.CM.pois[1].kicon),(1,'poi_armory'))
a=scene([('poi_text_note',0),('point_of_interest',19)])
check('only lore strips both',len(a.x.CM.pois),0)
a=scene([('armory',0)])
a.textures['poi_loot']=True
check('default loot',a.draw(),'r,a,poi_loot,50')
a.x.CM.pois[1].vis=True
a.textures['poi_done']=True
check('visited',a.draw(),'r,poi_done,50')
a.fail=True
check('draw failure',a.draw(),'r,?,50')

for label,kind,shape in [
    ('landing_zone','ext','trr'),('flag','flag','rt'),('assassinate','kill','skull'),
    ('escape_pod','civ','att'),('destroy_radar_station','destroy','arrrra'),
    ('upload_data','data','rrrrrrr'),('unrecognized',False,'t'*10)]:
    a=make()
    a.x.TY.label['id']=label
    check((label,'fallback'),a.draw('id'),shape if kind=='kill' else ','.join(shape))
    check((label,'cache'),a.x.cm_kind('id'),kind)
a=make()
a.x.TY.label['id']='destroy_radar_station'
a.textures['gm_radar']=True
check('texture beats kind',(a.draw('id'),a.x.CM.KIND['id']),('gm_radar',None))
a.override='gm_upload'
a.textures['gm_upload']=True
check('override beats cache',a.draw('id'),'gm_upload')
a.override='missing'
check('missing override uses cache',a.draw('id'),'gm_radar')
a.cfg.game_hud_icons=False
check('disabled textures',a.draw('id'),'a,r,r,r,r,a')
a=make()
a.x.cm_update(0)
check('unknown initial',(a.x.cm_generic('k'),a.x.cm_lore('k'),a.x.cm_kicon('k'),a.x.cm_kind('k')),(False,False,None,False))
a.x.TY.label['k']='poi_text_tablet_destroy'
a.world=2
a.x.cm_update(1)
check('world switched',a.x.CM.wid,2)
check('negative cache',(a.x.cm_lore('k'),a.x.cm_kicon('k'),a.x.cm_kind('k')),(False,None,False))
a.x.TY.label['k']='point_of_interest'
check('generic cached',a.x.cm_generic('k'),False)
a=make()
check('POI bypasses glyph',a.draw('id','pq'),'')
check('enemy diamond',a.draw('id','en'),'t,t')
check('pin fallback',a.draw('id','pg'),'a,t,a')
a.textures['gm_pin']=True
check('waypoint atlas',a.draw('id','wp'),'gm_pin')
check('locked objective',a.x.cm_col(tab(dict(cat='ob',p=dict(locked=True)))),'faint')
check('unlocked objective',a.x.cm_col(tab(dict(cat='ob',p=dict(t='landing')))) is not None,True)
check('waypoint slot wrap',a.x.cm_col(tab(dict(cat='wp',slot=3))),'one')
check('distance boundary',(a.x.cm_dist(999.9),a.x.cm_dist(1000)),('1000','1.0k'))
print('PASS',count)
