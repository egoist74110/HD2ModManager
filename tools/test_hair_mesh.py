import unittest

import numpy as np

from hair_mesh import prepare


def mesh_at(centers, extra=()):
    points, faces = [], []
    for x in centers:
        for width, bottom, top in [(1, 2, 8), (.5, 1.9, 2.1), (1, 0, 2), *extra]:
            i = len(points)
            points.extend([(x-width/2, 0, bottom), (x+width/2, 0, bottom),
                           (x+.25, 0, top), (x-.25, 0, top),
                           (x+.25, 0, bottom+.05)])
            faces.extend([(i, i+1, i+4), (i, i+4, i+3), (i+3, i+4, i+2)])
    return dict(pos=np.array(points, float), tri=np.array(faces), uv=np.zeros((len(points), 2)))


class HairTests(unittest.TestCase):
    def test_one_or_three(self):
        for centers in [[7], [-12, 0, 12]]:
            mesh = mesh_at(centers)
            out, matches = prepare(mesh)
            self.assertEqual(len(matches), len(centers))
            np.testing.assert_array_equal(out["tri"], mesh["tri"])

    def test_no_band_or_ambiguous_tip(self):
        mesh = mesh_at([0], [(1.1, -.1, 2.01)])
        for sample in [mesh, dict(mesh, tri=mesh["tri"][:3])]:
            out, matches = prepare(sample, braids_only=True)
            self.assertFalse(matches)
            np.testing.assert_array_equal(out["pos"], sample["pos"])

    def test_overlay_is_opt_in(self):
        mesh = mesh_at([0], [(3, -.1, 8.1)])
        self.assertEqual(len(prepare(mesh)[0]["tri"]), 12)
        self.assertEqual(len(prepare(mesh, braids_only=True)[0]["tri"]), 9)

    def test_reorder_scale_translate(self):
        mesh = mesh_at([-5, 5])
        ref, _ = prepare(mesh)
        order = np.random.default_rng(1).permutation(len(mesh["pos"]))
        shuffled = dict(mesh, pos=mesh["pos"][order]*100+57,
                        tri=np.argsort(order)[mesh["tri"][::-1]])
        out, matches = prepare(shuffled)
        self.assertEqual(len(matches), 2)
        np.testing.assert_allclose(out["pos"], ref["pos"][order]*100+57)


if __name__ == "__main__":
    unittest.main()
