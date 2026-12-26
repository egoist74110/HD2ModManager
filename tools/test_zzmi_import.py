import json
import struct
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace

import numpy as np
from PIL import Image

from zzmi_import import candidates, draws, groups, inside, run, settings, supplement
from zzmi_glb import Glb
from zzmi_trial import choices


class WardrobeTests(unittest.TestCase):
    def test_shader_inherits_draw_inputs(self):
        lines = ["ib = mesh", "ps-t0 = skin", "run = customshader1"]
        shaders = {"customshader1": ["run = customshader2"], "customshader2": ["drawindexed = 6,3,0"]}
        self.assertEqual(list(draws(lines, {}, shaders=shaders)), [("mesh", "skin", 3, 6, 0)])

    def test_preset_validation(self):
        model = dict(path="a.ini", controls=[dict(id="a", variable="$a", values=[1, 2], default=0)])
        row = dict(path="a.ini", values={"a": 2})
        self.assertEqual(choices([row], model), {"a": 2})
        for state in ({}, {"a": True}, {"a": 3}):
            with self.assertRaises(ValueError):
                choices([dict(row, values=state)], model)


class ImportTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name).resolve() / "input"
        self.folder = self.root / "nested"
        self.folder.mkdir(parents=True)
        self.path = self.folder / "renamed.ini"
        self.path.write_text(r"""
[Constants]
global persist $Style = 1
[TextureOverrideOutside]
ib = ResourceSampleCIB
if $Style == 0
 Resource\ZZMI\Diffuse = ref ResourceDark
 drawindexed = 3,0,0
elif $Style == 1 || $Style == 2
 if $Style != 2 && $Style >= 1
  Resource\ZZMI\Diffuse = ref ResourceBright
  drawindexed = 3,3,1
 endif
endif
[ResourceSamplePosition]
stride = 40
filename = a
[ResourceSampleTexcoord]
stride = 20
filename = b
[ResourceSampleBlend]
stride = 32
filename = c
[ResourceSampleCIB]
format = DXGI_FORMAT_R32_UINT
filename = d
[ResourceBright]
filename = ..\white.dds
[ResourceDark]
filename = ..\black.dds
""", encoding="utf8")
        pos = np.zeros((4, 10), "<f4")
        pos[1:4, :3] = np.eye(3)
        pos[:, 5] = 1
        pos.tofile(self.folder / "a")
        uv = np.zeros((4, 10), "<f2")
        uv[:, 2:4] = [.25, .75]
        uv.tofile(self.folder / "b")
        (self.folder / "c").write_bytes(bytes(128))
        np.array([0, 1, 2]*2, "<u4").tofile(self.folder / "d")
        for color in ("white", "black"):
            Image.new("RGB", (4, 4), color).save(self.root / (color+".dds"))
        self.args = SimpleNamespace(folder=self.root, list=False, ini=[], set=[], supplement=[], texture_limit=4096, face_library=None,
                                    output=self.root.parent/"model.glb", allow_extra_endif=False, pack=None)

    def test_real_binary_roundtrip(self):
        run(self.args)
        data = self.args.output.read_bytes()
        magic, version, size, length = struct.unpack_from("<4sIII", data)
        self.assertEqual((magic, version, size), (b"glTF", 2, len(data)))
        doc = json.loads(data[20:20+length])
        def payload(index):
            view = doc["bufferViews"][index]
            start = 28+length+view["byteOffset"]
            return data[start:start+view["byteLength"]]
        self.assertTrue(payload(doc["images"][0]["bufferView"]).startswith(b"\x89PNG"))
        attrs = doc["meshes"][0]["primitives"][0]["attributes"]
        def read(key):
            return np.frombuffer(payload(doc["accessors"][attrs[key]]["bufferView"]), "<f4")
        np.testing.assert_array_equal(read("POSITION"), [1,0,0, 0,0,-1, 0,1,0])
        np.testing.assert_array_equal(read("TEXCOORD_0"), [.25,.75]*3)
        with self.assertRaises(ValueError):
            run(self.args)

    def test_supplement_uv_and_index_validation(self):
        path = self.folder / "mesh.npz"
        np.savez(path, pos=np.eye(3), uv=np.full((3, 2), .25), tri=[[0, 1, 2]])
        np.testing.assert_array_equal(supplement(path)["uv"][:, 1], [.75]*3)
        np.savez(path, pos=np.eye(3), uv=np.full((3, 2), .25), tri=[[0, 1, 3]])
        with self.assertRaises(ValueError):
            supplement(path)

    def test_switch_and_renamed_input(self):
        _, doc = next(candidates(self.root))
        values = settings(doc)
        self.assertEqual(values, {"style": 1})
        _, batches = groups(doc, {"style": 0}, [])
        self.assertEqual(next(iter(batches))[2], "resourcedark")
        self.assertFalse(groups(doc, {"style": 2}, [])[1])

    def test_budget_counts_repeated_texture_once(self):
        glb = Glb(2)
        path = self.root/"white.dds"
        glb.budget([path, path])
        self.assertEqual(glb.material(path), glb.material(path))
        self.assertEqual(len(glb.resizes), 1)
        self.assertEqual(glb.resizes[0]["output"], (2, 2))

    def test_scope_and_malformed_inputs(self):
        with self.assertRaises(ValueError):
            inside(self.folder, self.root/"white.dds")
        for lines in [["if $unknown == 1", "endif"], ["if true"], ["endif"], ["drawindexed = auto"]]:
            with self.assertRaises(ValueError):
                list(draws(lines, {}))
        notes = []
        self.assertEqual(list(draws(["endif"], {}, notes)), [])
        self.assertEqual(len(notes), 1)

    def test_invalid_index_or_missing_texture(self):
        for indices in [[0], [0,1,2,0,1,3]]:
            np.array(indices, "<u4").tofile(self.folder/"d")
            with self.assertRaises(ValueError):
                run(self.args)
        np.array([0,1,2]*2, "<u4").tofile(self.folder/"d")
        self.path.write_text(self.path.read_text().replace("white.dds", "absent.dds"))
        with self.assertRaises(FileNotFoundError):
            run(self.args)
        self.assertFalse(self.args.output.exists())


if __name__ == "__main__":
    unittest.main()
