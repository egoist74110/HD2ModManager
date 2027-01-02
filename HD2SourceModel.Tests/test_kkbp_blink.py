"""Transient KKBP export contract, without a Blender installation."""
import runpy
import unittest
from pathlib import Path
from types import SimpleNamespace

import numpy as np

prepare = runpy.run_path(str(Path(__file__).resolve().parents[1]/"HD2SourceModel"/"blend_export.py"))["prepare_blink"]


class Points:
    def __init__(self, points):
        self.values = np.array(points,dtype=np.float32).reshape(-1)

    def __len__(self):
        return len(self.values)//3

    def foreach_get(self, attr, target):
        target[:] = self.values

    def foreach_set(self, attr, source):
        self.values[:] = source


class Mesh:
    def __init__(self, **deltas):
        self.data = self
        self.vertices = Points([0.]*6)
        basis = SimpleNamespace(data=self.vertices)
        self.keys = {name:SimpleNamespace(name=name, data=Points(points),relative_key=basis)
                     for name,points in deltas.items()}
        self.shape_keys = SimpleNamespace(key_blocks=self.keys.values(),reference_key=basis,use_relative=True)
        class Blocks(dict):
            def __iter__(self):
                return iter(self.values())
        self.shape_keys.key_blocks = Blocks(self.keys)

    def shape_key_clear(self):
        self.keys.clear()

    def shape_key_add(self,name,from_mix):
        key = self.keys[name] = SimpleNamespace(data=Points([0.]*6))
        return key


class Blink(unittest.TestCase):
    def test_layers_brows_and_static(self):
        face = Mesh(**{"Eye Closed":[0,1,0,0,0,0],"Eyebrow Default, Closed":[0,0,0,0,2,0]})
        tears = Mesh(**{"Eye Closed":[0,0,1,0,0,0]})
        self.assertTrue(prepare([face,tears]))
        np.testing.assert_array_equal(face.keys["HD2MM_KK_Blink"].data.values,[0,1,0,0,2,0])
        self.assertIn("HD2MM_KK_Blink",tears.keys)
        self.assertFalse(prepare([Mesh(**{"Eye Closed":[0]*6})]))
        self.assertFalse(prepare([Mesh(**{"Eyebrow Default, Closed":[1]*6})]))

    def test_split_requires_both_and_rejects_overlap(self):
        left = {"Eye Winking L":[1,0,0,0,0,0]}
        self.assertFalse(prepare([Mesh(**left)]))
        for right,expected in (([0,0,0,1,0,0],True),([0,1,0,0,0,0],False)):
            self.assertEqual(expected,prepare([Mesh(**left,**{"Eye Winking R":right})]))
