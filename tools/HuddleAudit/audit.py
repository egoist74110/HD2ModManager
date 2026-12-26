"""Run from repository root. Supply the original local HUDdle archive via HUDDLE_ZIP."""
from pathlib import Path
from zipfile import ZipFile
from hashlib import sha256
import os, re
from lupa.luajit21 import LuaRuntime as Runtime

archive = (Path(os.environ["HUDDLE_ZIP"]) if "HUDDLE_ZIP" in os.environ else
           next((Path.home()/"Downloads").glob("HUDdle 18108 0.9.3*.zip")))
if sha256(archive.read_bytes()).hexdigest() != "a57eba0dface2770d17a60e79f572f19e4de7413d9d3f81dc1f457aafde2de23":
    raise ValueError("Review source spans before using a different HUDdle package")
with ZipFile(archive) as z:
    original = [""] + z.read("core/plain/9ba626afa44a3aa3.patch_0").decode("utf8","replace").splitlines()

ranges = [(33364,33494),(33182,33247),(30529,30546),(30949,31155),(31655,31668),(32878,32970),(51339,51339),(51344,51347),(51375,51375),(31163,31196),(31590,31641),(33288,33363),(33495,33707),(33740,33752),(31222,31408),(31416,31526),(32198,32814),(32815,32876),(32971,33155),(33717,33738),(33753,33818)]
sites = {}
measuring = False
token = re.compile(r"""'(?:\\.|[^'\\])*'|"(?:\\.|[^"\\])*"|--[^\n]*|\b(?:if|elseif|while|then|do)\b""")

def instrument(a,b):
    block = "\n".join(original[a:b+1])
    if re.search(r"\[=*\[",block):
        raise ValueError("Review Lua long strings and comments before expanding the ranges")
    pieces, pending, pos = [], None, 0
    for match in token.finditer(block):
        word = match.group()
        if word in ("if","elseif","while"):
            assert pending is None
            pending = match
        elif pending and word in ("then","do"):
            assert (word == "do") == (pending.group() == "while")
            line = a + block.count("\n",0,pending.start())
            ident = f"{line}.{pending.start()-block.rfind(chr(10),0,pending.start())}"
            sites.setdefault(ident, set())
            pieces.extend([block[pos:pending.end()], " table._observe('"+ident+"', (",
                           block[pending.end():match.start()], ")) "])
            pending,pos = None,match.start()
    assert pending is None
    return "".join(pieces+[block[pos:]]).split("\n")

def source():
    result = original.copy()
    if measuring:
        for a,b in ranges:
            result[a:b+1] = instrument(a,b)
    return result

def LuaRuntime(**kwargs):
    lua = Runtime(**kwargs)
    if measuring:
        lua.execute("local hit=...; table._observe=function(k,v) hit(k,not not v); return v end",
                    lambda key,value: sites[key].add(value))
    return lua
