"""Compare preview accounting with the installed AQ SDK, including its skips."""
import unittest
from types import SimpleNamespace as Obj
from unittest.mock import patch

import preview_capacity as capacity


def sample(count, choice=None):
    matrix = Obj(v=[1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1])
    section = Obj(MaterialIndex=0, NumIndices=24, NumVertices=2, IndexOffset=0, VertexOffset=0)
    unit = Obj(
        TransformInfo=Obj(TransformMatrices=[matrix], TransformEntries=[Obj(ParentBone=0)]),
        MeshInfoArray=[Obj(LodIndex=0, StreamIndex=0, Sections=[section] * count)],
        StreamInfoArray=[Obj(IndexBuffer_Type=0, VertexStride=16, IndexBufferOffset=0, VertexBufferOffset=0)],
        BoneInfoArray=[Obj(RealIndices=[0], Remaps=[[0]], Bones=[matrix])])
    return (dict(project_id="test", archive_name="0011223344556677"),
            dict(profiles=[dict(unit_id="a", target_bones=[dict(palette_slot=0)])]),
            {10: Obj(LoadedData=unit, GpuData=bytes(48))}, "test.rigbin", b"rig",
            {10: dict(nativeUnitIdHex="b", partSlot="Torso", visibilityChoice=choice)})


class PreviewCapacityTests(unittest.TestCase):
    def test_exact_record_limit_and_required_overflow(self):
        report = dict(domain="BODY")
        blob = capacity.compile_checked(*sample(1024), report)[1]
        self.assertEqual(report["status"], "verified")
        self.assertEqual(report["records"], 1024)
        self.assertEqual(report["bytes"], len(blob))
        self.assertEqual(len(blob), 240 + 1024 * (116 + 200))
        with self.assertRaisesRegex(ValueError, "1024"):
            capacity.compile_checked(*sample(1025), report)
        self.assertEqual(report["records"], 1025)
        self.assertIn("仅必选部件", report["error"])
        self.assertFalse(report["adjustable"])

    def test_byte_limit_includes_reference_and_header(self):
        args = sample(1, dict(id=0, name="背包"))
        report = capacity.measure(args[1], args[2], args[5])
        self.assertEqual(report["byteLimit"], 16 * 1024 * 1024)
        self.assertFalse(capacity.over_limit(dict(report, bytes=16 * 1024 * 1024)))
        self.assertTrue(capacity.over_limit(dict(report, bytes=16 * 1024 * 1024 + 1)))
        # Actual records are four-byte aligned. Move the SDK limit by one byte
        # on a real witness as well, to exercise the complete rejection path.
        size = report["bytes"]
        status = dict(domain="BODY")
        with patch.object(capacity.sdk, "MAX_BYTES", size):
            capacity.compile_checked(*args, status)
            self.assertEqual(status["status"], "verified")
        with patch.object(capacity.sdk, "MAX_BYTES", size - 1), self.assertRaises(ValueError):
            capacity.compile_checked(*args, status)
        self.assertTrue(status["adjustable"])
        self.assertIn("背包", status["error"])

    def test_unsupported_sections_and_partial_palette_do_not_count(self):
        args = sample(1)
        unit = args[2][10].LoadedData
        mesh = unit.MeshInfoArray[0]
        unit.MeshInfoArray.extend([Obj(LodIndex=-1, StreamIndex=0, Sections=mesh.Sections),
                                   Obj(LodIndex=0, StreamIndex=2, Sections=mesh.Sections)])
        info = unit.BoneInfoArray[0]
        info.Remaps.append([0, 1])
        info.RealIndices.append(1)
        info.Bones.append(info.Bones[0])
        for changes in (dict(NumIndices=23), dict(NumIndices=262145), dict(NumVertices=1), dict(MaterialIndex=1)):
            mesh.Sections.append(Obj(**{**vars(mesh.Sections[0]), **changes}))
        report = dict(domain="BODY")
        capacity.compile_checked(*args, report)
        self.assertEqual(report["status"], "verified")
        self.assertEqual(report["records"], 1)
        self.assertEqual(len(report["units"][0]["sections"]), 15)

    def test_changed_sdk_or_unrelated_failure_remains_authoritative(self):
        args = sample(1025)
        report = dict(domain="BODY")
        with patch.object(capacity.sdk, "compile_preview", return_value=("new", b"changed")):
            self.assertEqual(capacity.compile_checked(*args, report)[1], b"changed")
        self.assertEqual(report["status"], "unavailable")
        with patch.object(capacity.sdk, "compile_preview", side_effect=ValueError("invalid remap")):
            with self.assertRaisesRegex(ValueError, "invalid remap"):
                capacity.compile_checked(*args, report)
        self.assertNotIn("error", report)
