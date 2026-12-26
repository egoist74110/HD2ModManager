"""Local JSON surrogate for two Chef callbacks. No game or user settings."""
import contextlib, io, json, runpy, subprocess, sys, tempfile
from pathlib import Path
from lupa.luajit21 import lua_type

HERE = Path(__file__).resolve()
A, L = 'minimal_hud_done_states', 'minimal_hud_nest_looks'
S, H = '60302481eef86dd1', 'd6a27adb179ad4ff'

def plain(t):
    return {k: plain(v) for k,v in t.items()} if lua_type(t)=='table' else t

def worker(mode):
    with contextlib.redirect_stdout(io.StringIO()):
        fixture = runpy.run_path(str(HERE.with_name('learn2.py')))
    lua, src = fixture['lua'], fixture['src']
    reads, writes = [], []
    def load(k):
        assert k in (A,L)
        reads.append(k)
        path = Path(k)
        if path.exists():
            return lua.table_from(json.loads(path.read_text()),recursive=True)
        return None
    def save(k,t):
        assert k in (A,L)
        writes.append(k)
        if mode=='false' and k==L: return False
        if mode=='throw' and k==A: raise OSError('simulated')
        Path(k).write_text(json.dumps(plain(t)))
        return True
    src = src[:src.index(' function chef.save_table')] + """
 function chef.load_table(k) return load(k) end
 function chef.save_table(k,t) return save(k,t) end
""" + src[src.index('DATA.',src.index(' function chef.load_table')):]
    src = src[:src.index('local function eq')] + """
local b=boot()
if train then
 local a,z=b.add(S,100),b.add(H,1,open)
 b.tick(0) b.tick(10)
 a.a=1 z.bits=all b.tick(12)
 for i=25,54 do b.tick(i/2) end
 assert(b.row(a).done=='visited' and b.row(z).done=='destroyed')
 b.next()
end
local a,z=b.add(S,100,'100',1),b.add(H,1,all)
b.tick(30) b.tick(40) b.tick(45)
return tostring(b.row(a).done)..'/'..tostring(b.row(z).done)
"""
    run=lua.eval("""function(src,load,save,train)
 local env={load=load,save=save,train=train,pairs=pairs,ipairs=ipairs,type=type,math=math,
 string=string,table=table,tonumber=tonumber,tostring=tostring,pcall=pcall,error=error,assert=assert}
 return setfenv(assert(loadstring(src)),env)()
end""")
    result=run(src,load,save,mode!='cold')
    assert sorted(reads)==[A,L],reads
    assert writes==([] if mode=='cold' else [L,A]),writes
    print(result)

def test():
    both='done before/destroyed'
    with tempfile.TemporaryDirectory(dir=HERE.parent) as d:
        def check(mode,want):
            actual=subprocess.check_output([sys.executable,str(HERE),mode],cwd=d,text=True).strip()
            print(mode,actual)
            assert actual==want
        a,l=Path(d,A),Path(d,L)
        check('cold','nil/nil')
        check('false',both)
        assert not l.exists()
        check('cold','done before/nil')
        a.unlink()
        check('throw',both)
        assert not a.exists()
        check('cold','nil/destroyed')
        l.unlink()
        check('train',both)
        aa,ll=json.loads(a.read_text()),json.loads(l.read_text())
        assert aa=={'v':1,'k':{S:{'1,nil,nil,nil':True}}}
        assert ll['v']==1 and ll['k'][H]['1'*19] and ll['k']['095686275a113614']['1110001111100000']
        print('look kinds',len(ll['k']))
        check('cold',both)
        aa['v']=999
        del ll['v']
        a.write_text(json.dumps(aa))
        l.write_text(json.dumps(ll))
        check('cold',both)
        for p in (a,l):
            p.write_text(json.dumps({'v':999,'extra':True,'k':{'old':{'sample':True}}}))
        check('train',both)
        for p in (a,l):
            data=json.loads(p.read_text())
            assert data['v']==1 and 'extra' not in data and data['k']['old']=={'sample':True}
        check('cold',both)
        a.write_text('{')
        l.write_text('{"v":1,"k":0}')
        check('cold','nil/nil')

if __name__=='__main__':
    if len(sys.argv)==1: test()
    elif Path.cwd().parent==HERE.parent and Path.cwd().name.startswith('tmp'): worker(sys.argv[1])
