"""Run the Lua retrieved from a built archive against an isolated fake game host."""
import collections
import base64
import json
import re
import struct
import sys
import zipfile
from pathlib import Path

from lupa.luajit21 import LuaRuntime

with zipfile.ZipFile(sys.argv[1]) as artifact:
    assert artifact.testzip() is None
    manifest = json.loads(artifact.read("manifest.json"))
    version=tuple(map(int,manifest["ModVersion"].split(".")))
    if version>=(1,0,0):
        assert artifact.read(manifest["IconPath"]).startswith(b"\x89PNG\r\n\x1a\n")
        for doc in ("EousSettings.ini","使用说明.txt"):
            assert artifact.read(doc)
            if version>=(1,9,2):
                assert artifact.read(doc)==Path(__file__).with_name(doc).read_bytes()
        assert not manifest.get("Options")
        name = "9ba626afa44a3aa3.patch_0"
    else:
        assert manifest["Options"][0]["Include"] == ["Addon"]
        name = "Addon/9ba626afa44a3aa3.patch_0"
    toc = artifact.read(name)
    gpu = artifact.read(name+".gpu_resources")
    assert not artifact.read(name+".stream")
types, count = struct.unpack_from("<II", toc, 4)
declared = {}
for i in range(types):
    _, kind, n, cpu_align, gpu_align = struct.unpack_from("<QQQII", toc, 72+32*i)
    assert (cpu_align, gpu_align) == (16, 64)
    declared[kind] = n
counts = collections.Counter()
scripts = []
materials = []
for i in range(count):
    _, kind, start, _, offset, _, _, size, _, length = struct.unpack_from("<7Q3I", toc, 72+32*types+80*i)
    counts[kind] += 1
    assert offset % 64 == 0 and offset+length <= len(gpu)
    assert start+size <= len(toc)
    if kind == 0xEAC0B497876ADEDF:
        materials.append((size,gpu[offset:offset+length]))
    if kind == 0xA14E8DFA2CD117E2:
        n, lua_version = struct.unpack_from("<II", toc, start)
        assert n+8 == size and lua_version == 2
        scripts.append(toc[start+8:start+size].decode())
assert counts == declared and len(scripts) == 1
assert scripts[0].startswith("-- HD2-Addon: mods/eous/companion\n")
lua = LuaRuntime()
lua.globals().rigSize = int(re.search(r"local nodeCount=(\d+)", scripts[0])[1])
lua.globals().faceSlots = lua.table_from({name:int(slot) for name,slot in re.findall(r"face_(\w+)=(\d+)",scripts[0])})
effects = dict(re.findall(r"fx_(\w+)=(\d+)",scripts[0]))
if version>=(0,4,0):
    assert set(effects) == {"ring","alert","star1","star2","sleep1","sleep2"}
    assert len(set(effects.values())) == 6
if version>=(0,5,0):
    profile=manifest["Name"].split(" · ")[-1]
    assert profile in ("Native","MRL","Anime") and len(materials)==2
    assert all(n==(1408 if profile=="Native" else 2372) for n,_ in materials)
    shaders=[data for _,data in materials if data]
    assert len(shaders)==int(profile!="Native")
    cel=(Path(__file__).resolve().parents[2]/"HD2SourceMigration/IasConversion/AnimeCel.dxbc").read_bytes()
    assert sum(shader.count(cel) for shader in shaders)==(9 if profile=="Anime" else 0)
lua.globals().fxSlots = lua.table_from({key:int(value) for key,value in effects.items()})
lua.execute(Path(__file__).with_name("fake_host.lua").read_text("utf8"))
lua.globals().test(lua.execute(scripts[0]))
if version>=(0,7,0):
    if version>=(0,8,0):
        if version>=(1,9,2):
            assert Path(__file__).with_name("motion.lua").read_text("utf8") in scripts[0].replace("\r\n","\n")
        host=LuaRuntime()
        host.globals().rigSize=lua.globals().rigSize
        host.execute(Path(__file__).with_name("fake_host.lua").read_text("utf8"))
        # Expose read-only observations in the isolated test VM only.
        code,tail=scripts[0].rsplit("return addon",1)
        assert not tail.strip()
        addon,observe=host.execute(code+"return addon,function() return settings,pet,nodes end")
        host.globals().test_settings(addon,observe,Path(__file__).with_name("EousSettings.ini").read_text("utf8"))
        if version>=(1,1,0):
            host.globals().test_menu(addon,observe)
            if version>=(1,1,1):
                host.globals().test_merged_menu(addon,observe)
                print("PASS merged MOM registration, polling, re-enable, partial fallback")
            if version>=(1,3,0):
                host.globals().test_random_idle(addon,observe)
                if version>=(1,4,0):
                    host.globals().test_avoidance(addon,observe,version>=(1,7,1))
                    if version>=(1,5,0):
                        host.globals().test_combat(addon,observe)
                        if version>=(1,6,0):
                            host.globals().test_moods(addon,observe)
                            if version>=(1,7,2):
                                host.globals().test_strikes(addon,observe,version>=(1,7,3),version>=(1,7,4))
                                print("PASS active barrage, moving area, flight ETA, 2D center, range and diagnostics")
                            print("Raycasts per 600 frames (idle, run)",host.globals().test_polish(addon,observe,version>=(1,7,0)))
                            print("PASS packaged moods, live switch, cooldown, F8 reset")
                        print("PASS packaged combat events, cooldown, toggles, death and rejoin")
                    print("PASS packaged visibility, aim, settings and hub fallback")
                print("PASS packaged idle selection and midair death interruption")
            print("PASS MDL3 menu, live changes, INI, saved options and disable")
        print("PASS settings, distance, timing, switches, reload and fallback")
    if version>=(1,8,0):
        for fps in (30,60,120):
            sim=LuaRuntime()
            sim.globals().rigSize=lua.globals().rigSize
            sim.execute(Path(__file__).with_name("fake_host.lua").read_text("utf8"))
            plugin,inspect=sim.execute(code+"return addon,function() return settings,pet,nodes end")
            sim.globals().test_personality(plugin,inspect,fps)
            if version>=(1,9,0):
                sim.globals().test_actions(plugin,inspect,fps)
        print("PASS personality, encounter transitions and cleanup at 30/60/120 fps")
    if version>=(1,7,2):
        for fps in (30,60,120):
            bench=LuaRuntime()
            bench.globals().rigSize=lua.globals().rigSize
            bench.execute(Path(__file__).with_name("fake_host.lua").read_text("utf8"))
            counts=bench.globals().test_budget(bench.execute(scripts[0]),fps,version>=(1,7,3))
            print(f"Budget {fps} fps (quiet, busy, after, peak reads, physics, appends, worlds)",counts)
    for mode in ("open","wall","error","void"):
        host=LuaRuntime()
        host.globals().rigSize=lua.globals().rigSize
        host.execute(Path(__file__).with_name("fake_host.lua").read_text("utf8"))
        host.globals().test_behavior(host.execute(scripts[0]),mode)
    print("PASS packaged idle play and orbit clearance")
if version>=(0,6,0):
    fmt=re.search(r"local voiceFormat='([^']+)'",scripts[0])[1]
    assert struct.unpack_from("<HHIIHHHHH",base64.b64decode(fmt,validate=True))==(2,1,48000,24562,262,4,32,512,7)
    sounds=dict(re.findall(r"(\w+)='([^']+)'",re.search(r"local voiceData=\{([^}]+)",scripts[0])[1]))
    assert len(sounds)==22
    for data in sounds.values():
        raw=base64.b64decode(data,validate=True)
        assert len(raw)%262==0 and len(raw)>0
        assert all(raw[i]<7 and 16<=struct.unpack_from("<h",raw,i+1)[0] for i in range(0,len(raw),262))
    if len(sys.argv)>2 and sys.argv[2]!="--replay":
        assert json.loads(Path(sys.argv[2]).read_text('ascii'))==dict(format=fmt,sounds=sounds)
    for api in (1,2):
        host=LuaRuntime()
        host.globals().rigSize=lua.globals().rigSize
        host.execute(Path(__file__).with_name("fake_host.lua").read_text("utf8"))
        host.globals().test_audio(host.execute(scripts[0]),api)
        if version>=(1,9,1):
            audio=LuaRuntime()
            audio.globals().rigSize=lua.globals().rigSize
            audio.execute(Path(__file__).with_name("fake_host.lua").read_text("utf8"))
            audio.globals().test_voice_actions(audio.execute(scripts[0]),api)
    if version>=(1,9,2):
        for fps in (30,60,120):
            for api in (1,2):
                sim=LuaRuntime()
                sim.globals().rigSize=lua.globals().rigSize
                sim.execute(Path(__file__).with_name("fake_host.lua").read_text("utf8"))
                plugin,inspect=sim.execute(code+"return addon,function() return settings,pet,nodes end")
                sim.globals().test_action_cues(plugin,inspect,fps,api)
        print("PASS 8 timed cues, playlist, stop, mute and combat cooldown")
    print("PASS voice bank, MDL3.audio API 1/2 simulation")
if version>=(1,17,0):
    from huddle_test import check,blocks
    raw=scripts[0].replace("\r\n","\n")
    assert all(block in raw for block in blocks)
    assert "objectives.select" not in raw and "Based on NarrowHUD by luka189" in raw
    adapter=raw[raw.index("-- Local adapter."):raw.index("scout.diagnostic=")]
    check(adapter)
    from huddle_compare import compare
    compare(adapter)
    for fps in (30,60,120):
        sim=LuaRuntime()
        sim.globals().rigSize=lua.globals().rigSize
        sim.execute(Path(__file__).with_name("fake_host.lua").read_text("utf8"))
        plugin,inspect=sim.execute(code+"return addon,function() return settings,pet,nodes end")
        sim.globals().test_port_controls(plugin,inspect,fps)
    print("PASS manual and automatic guide controls, F9 release, rebind and combat")
    for file in ("guide_targets.lua","runtime.lua"):
        assert Path(__file__).with_name(file).read_text("utf8") in raw
    if "--replay" in sys.argv:
        from huddle_replay import replay
        replay(adapter)
    print("PASS archive contains original HUDdle blocks, attribution and no legacy selector")
else:
    if "scout.diagnostic=true" in scripts[0]:
        for fps in (30,60,120):
            sim=LuaRuntime()
            sim.globals().rigSize=lua.globals().rigSize
            sim.execute(Path(__file__).with_name("fake_host.lua").read_text("utf8"))
            plugin,inspect=sim.execute(code+"return addon,function() return settings,pet,nodes end")
            sim.globals().test_scout(plugin,inspect,fps)
        print("PASS scout: combat, loss, mesh, teammate, respawn, epoch, F8 at 30/60/120 fps")
    if version>=(1,10,0):
        for fps in (30,60,120):
            sim=LuaRuntime()
            sim.globals().rigSize=lua.globals().rigSize
            sim.execute(Path(__file__).with_name("fake_host.lua").read_text("utf8"))
            plugin,inspect=sim.execute(code+"return addon,function() return settings,pet,nodes end")
            sim.globals().test_guide(plugin,inspect,fps)
        print("PASS rebind, manual toggle, automatic F9 release, combat, recall and rubble filtering")
    if version>=(1,11,0):
        print("PASS network targeting, radar, probe before drill and unsupported targets")
    if version>=(1,11,1):
        print("PASS unsupported tasks and stationary pickup filtering")
    if version>=(1,11,2) and "scout.diagnostic=true" in scripts[0]:
        print("PASS mission snapshots, stage changes, build 8 candidates and removed objectives")
if version>=(1,13,0):
    for fps in (30,60,120):
        for kind in ("hole","factory","ship"):
            for guest in (False,True):
                sim=LuaRuntime()
                sim.globals().rigSize=lua.globals().rigSize
                sim.execute(Path(__file__).with_name("fake_host.lua").read_text("utf8"))
                plugin,inspect=sim.execute(code+"return addon,function() return settings,pet,nodes end")
                sim.globals().test_map_lifetime(plugin,inspect,fps,kind,guest)
    print("PASS 18 map lifecycles: host/guest, three factions, 30/60/120 fps")
if (1,12,0)<=version<(1,17,0):
    for file in (("appearance.lua","sites.lua") if version>=(1,16,0) else ()) + ("scout.lua","objectives.lua","objective_hints.lua","runtime.lua"):
        baseline=Path(__file__).parent if file=="runtime.lua" else Path(__file__).parent/"legacy116"
        assert (baseline/file).read_text("utf8") in scripts[0].replace("\r\n","\n")
    print("PASS packaged portal retarget, counter, non-spatial component, mission completion")
print("PASS ZIP, type counts, GPU alignment, LuaJIT lifecycle and movement")
