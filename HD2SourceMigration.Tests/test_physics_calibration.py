"""转换后自动校准的判定、分组和回退。求解器用可控的替身，真实求解器由本机成品回归覆盖。"""
import math
import unittest
from unittest import mock

import physics_calibration as pc

DT = 1 / 60


def chain(slots, rate=2., drag=.35, bend=.5, gravity=-3.):
    joints = {1: {1: {1: slots[0]}, 2: 0., 3: 0., 4: -1., 5: 0., 6: 0., 7: {}}}
    for i, slot in enumerate(slots[1:], 2):
        joints[i] = {1: {1: slot}, 2: -math.expm1(-rate * DT), 3: drag, 4: -1., 5: 0., 6: .005, 7: {},
                     11: "SPHERICAL", 12: bend, 13: bend}
    return {"j": joints, "force": {1: 0., 2: 0., 3: gravity * DT * DT}}


def rig(paths, prefix="b"):
    """Hanging chains below one head slot. Each path is an x position and a segment count."""
    rest, bones, chains = [[0., 0., 1.7, 0., 0., 0., 1.]], {}, {}
    for x, count, options in paths:
        slots = []
        for i in range(count + 1):
            rest.append([x, 0., 1.7 - .1 * i, 0., 0., 0., 1.])
            slots.append(len(rest))
            bones[len(bones) + 1] = {1: len(rest), 2: slots[-2] if i else 1, 6: f"{prefix}{x:+.1f}_{i}"}
        chains[len(chains) + 1] = chain(slots, **options)
    return dict(chains=chains, localBones=bones, cols={}, count=len(rest)), rest


GOOD = dict(swing=.5, speed=1., restless=0., clip=0.)


class CalibrationTests(unittest.TestCase):
    def run_with(self, definitions, rests, respond):
        """respond(chain, strand) stands in for the solver."""
        def measure(strand, played, scene, joints, colliders):
            return {**GOOD, **respond(definitions[strand.unit]["chains"][strand.index], strand)}
        with mock.patch.object(pc, "play", lambda *a: {}), mock.patch.object(pc.Strand, "measure", measure):
            return pc.calibrate(definitions, rests, [None] * len(rests),
                                [set(range(1, len(r) + 1)) for r in rests], None, None)

    @staticmethod
    def rate(c):
        return -math.log(1 - c["j"][3][2]) / DT

    def test_good_chains_keep_every_authored_value(self):
        d, rest = rig([(.1, 12, {}), (-.1, 12, {})])
        before = pc._copy(d)
        result = self.run_with([d], [rest], lambda c, s: {})
        self.assertEqual([], result["Changes"])
        self.assertEqual(before, d)

    def test_a_stiff_braid_is_softened_until_it_swings(self):
        d, rest = rig([(.1, 12, {})])
        result = self.run_with([d], [rest], lambda c, s: dict(swing=.26 / self.rate(c)))
        row, = result["Changes"]
        self.assertEqual(("stiff", 2, True), (row["Kind"], row["Step"], row["Solved"]))
        self.assertAlmostEqual(.5, self.rate(d["chains"][1]))
        self.assertAlmostEqual(.15, d["chains"][1]["j"][3][3])
        self.assertLess(d["chains"][1]["force"][3], -3 * DT * DT)

    def test_pieces_meant_to_be_firm_are_left_alone(self):
        for options, count in ((dict(bend=.05), 12), ({}, 3)):
            d, rest = rig([(.1, count, options)])
            self.assertEqual([], self.run_with([d], [rest], lambda c, s: dict(swing=.01))["Changes"])
        d, rest = rig([(.1, 12, {})])
        for i, row in enumerate(rest[1:]):
            row[2] = 1.7 + .1 * i
        self.assertEqual([], self.run_with([d], [rest], lambda c, s: dict(swing=.01))["Changes"])

    def test_a_trunk_is_not_softened_below_its_strands(self):
        d, rest = rig([(.1, 12, {}), (.2, 12, {})])
        d["localBones"][14][2] = d["chains"][1]["j"][8][1][1]
        result = self.run_with([d], [rest], lambda c, s: dict(swing=.01) if s.index == 1 else {})
        self.assertEqual([], result["Changes"])

    def test_wild_sleeves_get_drag_first_and_then_less_room(self):
        d, rest = rig([(.4, 7, dict(drag=.05))])
        self.run_with([d], [rest], lambda c, s: dict(speed=9 - 25 * c["j"][3][3]))
        self.assertAlmostEqual(.3, d["chains"][1]["j"][3][3])
        d, rest = rig([(.4, 7, dict(drag=.05))])
        self.run_with([d], [rest], lambda c, s: dict(speed=10 * pc.bend_of(c["j"][3])))
        self.assertAlmostEqual(.25, pc.bend_of(d["chains"][1]["j"][3]))

    def test_mirrored_chains_and_copies_change_alike(self):
        left, a = rig([(.4, 7, dict(drag=.05))])
        right, b = rig([(-.4, 7, dict(drag=.1))])
        copy = pc._copy(left)
        self.run_with([left, right, copy], [a, b, a],
                      lambda c, s: dict(speed=9 - 25 * c["j"][3][3]) if s.unit == 0 else {})
        drags = [d["chains"][1]["j"][3][3] for d in (left, right, copy)]
        self.assertEqual([.3] * 3, [round(v, 6) for v in drags])

    def test_one_column_does_not_condemn_the_skirt(self):
        d, rest = rig([(.1 * i, 5, {}) for i in range(1, 9)])
        self.assertEqual([], self.run_with([d], [rest], lambda c, s: dict(speed=5.) if s.index == 3 else {})["Changes"])

    def test_nothing_changes_when_it_does_not_help_or_cuts_into_the_body(self):
        for answer in (lambda c, s: dict(speed=6.),
                       lambda c, s: dict(speed=6.) if c["j"][3][3] < .1 else dict(clip=.05)):
            d, rest = rig([(.4, 7, dict(drag=.05))])
            before = pc._copy(d)
            row, = self.run_with([d], [rest], answer)["Changes"]
            self.assertEqual((0, False), (row["Step"], row["Solved"]))
            self.assertEqual(before, d)

    def test_measure_judges_a_hanging_sleeve_by_what_is_seen(self):
        d, rest = rig([(.4, 7, {})])
        strand = pc.Strand(("x",), 0, 1, d, rest)
        root, tip = strand.slots[0], strand.slots[-1]
        poses, still, wild = [], [], []
        for f in range(200):
            rows = [list(r) for r in rest]
            swing = .5 * math.sin(f * .3)
            rows[tip-1][0] += swing
            poses.append((rows, 0., 0.))
            base = {root: tuple(rest[root-1][:3])}
            still.append({**base, tip: tuple(rest[tip-1][:3])})
            wild.append({**base, tip: (rest[tip-1][0] - swing, *rest[tip-1][1:3])})
        scene = {pc.WALK: poses}
        self.assertEqual(0., strand.measure({pc.WALK: still}, scene, [], {})["speed"])
        self.assertGreater(strand.measure({pc.WALK: wild}, scene, [], {})["speed"], pc.WILD)


if __name__ == "__main__":
    unittest.main()
