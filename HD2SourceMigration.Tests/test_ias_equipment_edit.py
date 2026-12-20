import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "HD2SourceMigration/IasPackaging/Scripts"))
from ias_equipment_edit import process, pack, unpack
from physics_preview import literal, encode

A, B = "123456789abcdef0", "00000000000000ab"
POSE = [1,0,0,.01,0,1,0,0,0,0,1,0]
FRAME = dict(Parent="chest", Pose=POSE, Driver="support", Motion=POSE, Offsets={B:POSE})


def owner(sockets=None, second="chest"):
    obj = dict(schema=1, routes={1:{1:A, 2:"body"},2:{1:B,2:"body"}},
               model=dict(shapes=dict(body={1:{1:1},2:{1:2}}), domains={}),
               profiles={uid:{1:{2:bone},2:{2:"spine1"}} for uid,bone in [(A,"chest"),(B,second)]})
    if sockets is not None:
        obj["equipmentSockets"] = sockets
    return "local model = " + encode(obj) + " -- keep\nreturn model"


def edit(text, **changes):
    return process(dict(equipmentOwner=text,changes=changes),literal,encode)


class EquipmentEditorTests(unittest.TestCase):
    def test_add_replace_reset(self):
        native = dict(Parent="native", Pose=None, Driver=None, Motion=None, Offsets={A:POSE})
        text = edit(owner(), support=FRAME, pistol=native)
        self.assertTrue(text.endswith(" -- keep\nreturn model"))
        self.assertEqual(text, edit(text, support=FRAME))
        self.assertEqual(process(dict(equipmentOwner=edit(text,support=None)),literal,encode)["Frames"],
                         {"pistol":native})
        self.assertEqual(FRAME,unpack(pack(FRAME)))

    def test_protect_variants(self):
        other = dict(FRAME,Offsets={})
        text = owner({A:{"support":pack(FRAME)},B:{"support":pack(other)}})
        with self.assertRaises(ValueError):
            edit(text,support=None)
        self.assertIn("support",process(dict(equipmentOwner=edit(text,backpack=None)),literal,encode)["Protected"])

    def test_unrelated_or_partial_records_survive(self):
        for original in ({A:{"support":pack(FRAME)}},{A:{"support":{1:"future"}}}):
            original[A]["other"] = {1:"preserve"}
            text = owner(original)
            with self.assertRaises(ValueError):
                edit(text,support=None)
            updated = edit(text,pistol=dict(Parent="native", Offsets={A:POSE}))
            self.assertIn("preserve",updated)
            self.assertIn("support",process(dict(equipmentOwner=updated),literal,encode)["Protected"])

    def test_unknown_or_unsafe_input(self):
        for text in [owner(second="head"), owner()+"\n"+owner(),owner().replace("schema","changed")]:
            with self.assertRaises(ValueError):
                edit(text,support=FRAME)
        for pose in [[-1]+POSE[1:], [float("nan")]+POSE[1:], POSE[:-1]]:
            with self.assertRaises(ValueError):
                pack(dict(FRAME,Pose=pose))
