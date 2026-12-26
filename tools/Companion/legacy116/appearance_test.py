"""Offline LuaJIT checks. All persistence is redirected to a temporary directory."""
from pathlib import Path
from tempfile import TemporaryDirectory

from lupa.luajit21 import LuaRuntime

source = Path(__file__).with_name("appearance.lua").read_text("utf8")


def run(root, checks):
    lua = LuaRuntime()
    lua.globals().root = str(root)
    lua.execute("""
    os.getenv=function(name) assert(name=="APPDATA");return root end
    """ + source + """
    local s={scoutEpoch=1}
    local function observe(o,t,bits,dead,anim)
        appearance.observe(s,o,{bits=bits,anim=anim},t,dead)
        return o.rubble
    end
    local o={id="60302481eef86dd1",key="station"}
    """ + checks)


with TemporaryDirectory() as temp:
    root = Path(temp)
    folder = root / "Arrowhead" / "Helldivers2"
    folder.mkdir(parents=True)
    path = folder / "EousAppearance.v1.txt"
    run(root, """
    for _,entry in ipairs({
        {"095686275a113614","1110001111100000"},
        {"2670e0047b2eb409","00011111111111111100000"},
        {"2e454bd4d24eb04a","1110001111111100000"},
        {"2e454bd4d24eb04a","1110001111100000"},
        {"3b3327050e8c2c23","1110001111111100000"},
        {"5fbf41e3daedc606","111000111111111111111100"},
        {"691d6c666bfaccf5","111000111111111111111110"},
        {"a2a86454f67fbc47","11111100000111111111"},
        {"a2a86454f67fbc47","00011100000111110000"},
        {"a57ae2a703c02899","000000000001111100000"},
        {"a83587cbff25c79e","1110001111111100000"},
        {"a83587cbff25c79e","1110001111100000"},
        {"a8ae6952b375ef6c","11100000111111000000000"},
        {"aa28caf964d05500","11100011111000000"},
        {"bdf743b3686eede4","000111100000"},
        {"d6a27adb179ad4ff","1110001111111100000"},
        {"e02e6bd34b606a85","11100011111000000"},
        {"f5f3207ca1b3a5d6","1110001111100000"}
    }) do
        local m={id=entry[1]}
        assert(not observe(m,0,entry[2]) and m.uncertain)
        assert(observe(m,2,entry[2]) and not m.uncertain)
        assert(not observe(m,4,entry[2],nil,"changed") and m.stable==1)
        assert(not observe(m,8,entry[2],nil,"changed") and m.stable==1)
    end
    for _,bits in ipairs({"1111111111111111111","0000","?10","error","",("10"):rep(13)}) do
        for i=1,4 do assert(not observe(o,i*2,bits,true) and o.uncertain and o.stable==0) end
    end
    for i=1,4 do assert(not observe(o,i*2,"1110001111100000",true)) end
    observe(o,10,"1001",false)
    observe(o,12,"1001",false)
    for i=1,3 do assert(not observe(o,14,"0110",true)) end
    assert(not observe(o,16,"0110",true))
    assert(not observe(o,18,"0110"))
    for i=1,3 do assert(not observe(o,18+i*2,"010",true)) end
    """)
    assert not path.exists()
    run(root, """
    observe(o,0,"1001",false)
    observe(o,2,"1001",false)
    assert(not observe(o,4,"0110",true))
    assert(not observe(o,6,"0110",true))
    assert(observe(o,8,"0110",true))
    """)
    assert path.read_bytes() == b"60302481eef86dd1 0110\n"
    with path.open("ab") as f:
        f.write(b"executed=true\n60302481eef86dd1 1?0\n60302481eef86dd1 1001")
    run(root, """
    observe(o,0,"0110")
    assert(observe(o,2,"0110") and not executed)
    observe(o,4,"1001")
    assert(not observe(o,6,"1001"))
    o.id="d6a27adb179ad4ff"
    observe(o,8,"0110")
    assert(not observe(o,10,"0110"))
    """)
    with path.open("ab") as f:
        f.write(b"x" * 16385)
    run(root, 'observe(o,0,"0110");assert(not observe(o,2,"0110"))')
    assert list(folder.iterdir()) == [path]
print("PASS appearance presets, debounce, independent evidence, scoped persistence and corrupt input")
