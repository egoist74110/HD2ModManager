"""Offline regression for an IAS companion and the matching converted Addon."""
import os
from pathlib import Path
import re
import sys
import zipfile

import numpy as np


def check(worker, companion, addon, replay=None, aq_sdk=None):
    scripts = Path(__file__).resolve().parents[1]/"HD2SourceMigration"/"IasPackaging"/"Scripts"
    os.environ["HD2_ADDONS"] = str(worker/"addons")
    sys.path[:0] = [str(worker/"converter"), str(worker), str(scripts)]
    from export_appearance import table
    from ias_geometry import Unit
    from profile_common import LUA, UNIT
    from morph_format import decode
    from physics_preview import literal
    from ias_equipment_edit import descriptor, verify_morph
    from ias_blink import CHANNEL
    import native_morph_companion as native

    def draw_states(blob):
        return tuple(tuple(p["states"] for p in block) for block in native.models(blob))

    if aq_sdk:
        def states(name):
            return draw_states((aq_sdk/"materials"/(name+".material.gpu_resources")).read_bytes())
        allowed = {states(base+"_cull_off") for base in ("ultra", "ultra_alphaclip")}
        assert all(states(base+"_cull_back") not in allowed for base in ("ultra", "ultra_alphaclip"))

    with zipfile.ZipFile(companion) as z:
        member, = [n for n in z.namelist() if n.endswith(".hd2morph")]
        doc = decode(z.read(member))
    with zipfile.ZipFile(addon) as z:
        matched = 0
        for name in z.namelist():
            if not re.search(r"\.patch_\d+$", name):
                continue
            main = z.read(name)
            rows = table(main)[1]
            for row in rows:
                if row[1] != LUA:
                    continue
                raw = main[row[2]+8:row[2]+row[7]]
                if b"native_vertex_morph_v1" not in raw:
                    continue
                data = descriptor(raw.decode("utf8"), literal)[0]["model"]["morph"]
                verify_morph(data)
                assert data["blink"] == CHANNEL and data["automatic_default"] and data["idle_automatic_default"]
                uid, = data["profiles"]
                profile = data["profiles"][uid]
                assert list(profile["controls"]) == [CHANNEL]
                target, = [r for r in rows if r[1] == UNIT and r[0] == int(uid,16)]
                toc = main[target[2]:target[2]+target[7]]
                graphics = z.read(name+".gpu_resources")
                gpu = graphics[target[4]:target[4]+target[9]]
                private = {int(m,16) for m in profile["materials"].values()}
                shaders = [dict(id=r[0], type=r[1], toc=main[r[2]:r[2]+r[7]],
                                gpu=graphics[r[4]:r[4]+r[9]])
                           for r in rows if r[1] == native.MATERIAL and r[0] in private]
                assert {s["id"] for s in shaders} == private
                native.validate_native_entries(shaders)
                for shader in shaders:
                    for block in native.models(shader["gpu"]):
                        for program in block:
                            inputs = native.signature(program["stages"][0]["code"], b"ISGN")
                            uv = {i["index"]: i["mask"] for i in inputs if i["semantic"] == "TEXCOORD"}
                            assert uv == {0: 15, 1: 15, 15: 1}, uv
                if aq_sdk:
                    for shader in shaders:
                        assert draw_states(shader["gpu"]) in allowed, hex(shader["id"])
                unit = Unit(uid,dict(toc=toc[:8]+bytes(8)+toc[16:],gpu=gpu,stream=b""),{},allow_unnamed=True)
                for header in doc["meshes"]:
                    mesh = unit.meshes[header["mesh_index"]]
                    stream = unit.streams[mesh["stream"]]
                    assert stream["stride"] >= 80
                    points = np.ndarray((header["vertex_count"],stream["stride"]//4),dtype="<f4",
                                        buffer=gpu,offset=mesh["vertex_start"])
                    actual = points[:,[7,8,11]]
                    # UV1.w mirrors the first packed target normal in IAS's six-slot layout.
                    assert stream["stride"] == 160
                    words = points.view("<u4")
                    np.testing.assert_array_equal(words[:,12], words[:,32])
                    assert np.any(words[:,12])
                    assert np.isfinite(points[:,[1,2,3,5,6,7,8,9,10,11,13,14]]).all()
                    for section in mesh["sections"]:
                        if len(section["faces"]) and np.any(actual[np.asarray(section["faces"])]):
                            assert section["material"] in private
                    expected = np.zeros_like(actual)
                    for i,x,y,dz,*_ in header["deltas"][0]["records"]:
                        expected[i] = (x,y,dz)
                    np.testing.assert_array_equal(actual,expected)
                    assert np.any(actual)
                    if replay and header is doc["meshes"][0]:
                        faces = [f for s in mesh["sections"] for f in s["faces"]]
                        np.savez(replay, points=points[:,1:4], delta=actual, faces=faces)
                matched += 1
                print(addon,len(doc["meshes"]),"LODs",len(profile["materials"]),"materials",
                      np.count_nonzero(np.any(actual,axis=1)),"moving vertices")
        assert matched == 1


if __name__ == "__main__":
    check(*map(Path,sys.argv[1:]))
