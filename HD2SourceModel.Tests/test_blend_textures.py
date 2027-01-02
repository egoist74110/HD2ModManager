"""Run with python -B HD2SourceModel.Tests/test_blend_textures.py (no Blender required)."""
import runpy
import unittest
from pathlib import Path
from types import SimpleNamespace

export = runpy.run_path(str(Path(__file__).resolve().parents[1]/"HD2SourceModel"/"blend_export.py"))
plan = export["plan_textures"]
category = export["category"]


def record(name, side=4096, area=.1):
    rank,cap,_ = category(name, True, area)
    return dict(name=name, rank=rank, cap=cap, area=area, original=(side,side))


class TextureTests(unittest.TestCase):
    def test_fine_masks_keep_detail_within_budget(self):
        records={name:dict(record(name,side),kind=category(name,False,.1)[2])
                 for name,side in (("skirt",1024),("stocking",2048),("jacket",2048))}
        self.assertEqual(plan(records,6*1024**2),
                         {"skirt":(1024,1024),"stocking":(2048,2048),"jacket":(1024,1024)})

    def test_priority_and_stable_order(self):
        records = {name:record(name) for name in ["cf_m_body","cf_m_face_00","cf_m_hitomi_00","top_1","shoes","belt"]}
        sizes = plan(records, 53*1024**2)
        self.assertEqual(sizes, plan(dict(reversed(list(records.items()))),53*1024**2))
        self.assertEqual(sizes["cf_m_body"], (4096,4096))
        self.assertEqual(sizes["cf_m_face_00"], (4096,4096))
        self.assertEqual(sizes["cf_m_hitomi_00"], (4096,4096))
        self.assertLessEqual(sum(w*h for w,h in sizes.values()),53*1024**2)

    def test_caps_and_aspect(self):
        self.assertEqual(category("cf_m_face_00_3",False,.01)[1],2048)
        self.assertEqual(category("cf_m_panst_01",False,.1)[1],2048)
        self.assertEqual(category("button",False,.001)[1],512)
        r=record("cf_m_glove_short")
        r["original"]=(4096,2048)
        self.assertEqual(plan({0:r,1:record("iris",512)}),{0:(1024,512),1:(512,512)})

    def test_shared_image_uses_highest_priority_once(self):
        class Item:
            def __init__(self,name):
                self.name=name
                self.size=(64,64)
        image=Item("shared")
        records=export["texture_records"]([],{Item("glove"):image,Item("body"):image})
        self.assertEqual(len(records),1)
        self.assertEqual(records[image]["kind"],"skin")

    def test_flat_rgb_with_alpha_detail_is_not_solid(self):
        class Pixels(list):
            def foreach_get(self,out):
                out[:]=self
        pixels=Pixels([.5,.5,.5,1.]*1024)
        image=SimpleNamespace(channels=4,pixels=pixels)
        self.assertTrue(export["solid"](image))
        pixels[7]=0
        self.assertFalse(export["solid"](image))

    def test_budget_pressure(self):
        records={i:record("other"+str(i)) for i in range(90)}
        records[90]=record("skin")
        result=plan(records)
        self.assertEqual(result[90],(4096,4096))
        self.assertLessEqual(sum(w*h for w,h in result.values()),export["PIXEL_BUDGET"])


if __name__=="__main__":
    unittest.main()
