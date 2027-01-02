import runpy
import struct
import sys
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch

blink = runpy.run_path(str(Path(__file__).resolve().parents[1] /
                           "HD2SourceMigration/IasPackaging/Scripts/ias_blink.py"))


class BlinkMapping(unittest.TestCase):
    def setUp(self):
        self.mesh = dict(vertices=range(4), vertex_start=56,
                         sections=[dict(faces=[(0,1,2)]),dict(faces=[(3,1,2)])])
        self.gpu = bytearray(5*56)
        for i,p in enumerate(((0,0,0),(1,0,0),(0,1,0),(0,0,0))):
            struct.pack_into("<3f",self.gpu,56*(i+1)+4,*p)
        self.row = dict(vertexCount=4, blink=[[i,0,0,0,0,0,.02] for i in (0,3)])

    def test_split_vertices_and_neighbor_normals(self):
        native = SimpleNamespace(_normal=lambda bits: (0.,0.,1.))
        with patch.dict(sys.modules, native_morph_companion=native):
            records = blink["records_for"](self.mesh,self.row,self.gpu)
        self.assertEqual([0,1,2,3],[r[0] for r in records])
        self.assertEqual([.02,0,0,.02],[r[3] for r in records])
        self.assertTrue(any(records[1][4:]))

    def test_reordered_or_missing_vertices_rejected(self):
        for change in (dict(vertexCount=3),dict(blink=[[1,0,0,0,0,0,.02]])):
            with self.assertRaises(ValueError):
                blink["records_for"](self.mesh,dict(self.row,**change),self.gpu)
