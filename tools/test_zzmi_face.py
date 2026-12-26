import tempfile
import json
import unittest
from pathlib import Path

import numpy as np

from zzmi_face import extract
from zzmi_import import library_face


class CaptureTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.out = self.root/"faces"

    def capture(self, start, stride, offset):
        uv = np.zeros((3, stride//4), dtype="<f4")
        uv[:, offset//4:offset//4+2] = [.25, .125]
        for i in range(start, start+3):
            vb = self.root/f"{i}-vb1=feed-vs=0.buf"
            uv.tofile(vb)
            vb.with_suffix(".txt").write_text(
                f"stride: {stride}\nSemanticName: TEXCOORD\nSemanticIndex: 0\nFormat: R32G32_FLOAT\n"
                f"InputSlot: 1\nAlignedByteOffset: {offset}\n")
            if i == start:
                pos = self.root/f"{i}-vb0=1234-vs=0.buf"
                np.eye(3, 10, dtype="<f4").tofile(pos)
                pos.with_suffix(".txt").write_text("stride: 40\ntopology: pointlist\n")
                (self.root/f"{i}-vb2=4321-vs=0.buf").write_bytes(bytes(96))
            else:
                ib = self.root/f"{i}-ib=abcdef12-vs=0.buf"
                np.array([0, 1, 2], dtype="<u2").tofile(ib)
                ib.with_suffix(".txt").write_text("first index: 0\nindex count: 3\ntopology: trianglelist\nformat: DXGI_FORMAT_R16_UINT")
                (self.root/f"{i}-ps-t3=beef-vs=0.dds").touch()

    def test_deduplicate_and_decode_layouts(self):
        for start, stride, offset in [(9, 28, 4), (357, 48, 16)]:
            with self.subTest(start=start), tempfile.TemporaryDirectory() as temp:
                self.root = Path(temp)
                out = self.root/"out"
                self.capture(start, stride, offset)
                part = extract(self.root, "abcdef12", out)["parts"][0]
                self.assertEqual((part["source"], part["faces"]), (start, 1))
                with np.load(next(out.glob("*.npz"))) as mesh:
                    np.testing.assert_array_equal(mesh["uv"][0], [.25, .875])

    def test_no_match_or_ambiguous_source(self):
        self.capture(6, 48, 16)
        with self.assertRaises(ValueError):
            extract(self.root, "deadbeef", self.out)
        for path in self.root.glob("6-*.buf"):
            (self.root/("5"+path.name[1:])).write_bytes(path.read_bytes())
        with self.assertRaises(ValueError):
            extract(self.root, "abcdef12", self.out)
        self.assertFalse(self.out.exists())

    def test_stale_texture_binding_and_unique_lookup(self):
        self.capture(101, 48, 16)
        (self.root/"104-ib=abcdef12-vs=0.buf").touch()
        (self.root/"104-ib=abcdef12-vs=0.txt").write_text("topology: trianglelist\n")
        (self.root/"104-vb1=feed-vs=0.buf").touch()
        (self.root/"104-ps-t3=eeee-vs=0.dds").touch()
        entry = self.out/"abcdef12"/"FrameAnalysis-test"
        report = extract(self.root, "abcdef12", entry)
        self.assertEqual(report["diffuse"], "beef")
        report["capture"] = entry.name
        (entry/"capture.json").write_text(json.dumps(report))
        (entry/"base.dds").touch()
        selection = [(None, {"textureoverridefaceib": ["hash = ABCDEF12"]})]
        self.assertEqual(len(library_face(self.out, selection)), 1)
        other = entry.parent/"FrameAnalysis-second"
        other.mkdir()
        (other/"capture.json").touch()
        with self.assertRaises(ValueError):
            library_face(self.out, selection)


if __name__ == "__main__":
    unittest.main()
