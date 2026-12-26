from journal import sessions,summary
import unittest

class JournalTests(unittest.TestCase):
    def test_reused_object_id_and_distinct_landing_zones(self):
        lines = """HUDdle 0.9.3 on Chef Shared Loader
objects sorted: 3 of yours, 3 of them known types (0.8 s into this world)
NEW objective obj 10 (type a landing_zone, mine) at -1.5 3.0 0
NEW objective obj 11 (type b landing_zone_optional, mine) at 1.5 3.0 0
[60.0 s] compass: the extraction shown
t=61.00 obj 10 type a landing_zone active (b19ad128): false > true
mission end journal: link watch: other players
mission end journal: a guest in NAME's game, 2 other players; the shuttle boarded
objects sorted: 2 of yours, 2 of them known types (0.0 s into this world)
NEW objective obj 10 (type a landing_zone, mine) at 1.5 3.0 0
HUDdle 0.9.1 on Chef Shared Loader
objects sorted: 1 of yours, 1 of them known types (0.0 s into this world)
NEW objective obj 11 (type a landing_zone, mine) at -1.5 3.0 0
[64.0 s] compass: the extraction shown
t=67.00 obj 11 type a landing_zone active (b19ad128): false > true
mission end journal: the host or alone, 0 other players; the shuttle boarded""".splitlines()
        guest,unfinished,old = map(summary,sessions(lines))
        self.assertEqual((guest['zones'],guest['role'],guest['end_line']),(2,'guest',8))
        self.assertIsNone(guest['shown_minus_active_seconds'])
        self.assertNotIn('NAME',str(guest))
        self.assertIsNone(unfinished['end_line'])
        self.assertEqual(unfinished['active_transitions'],0)
        self.assertEqual((old['version'],old['shown_minus_active_seconds']),('0.9.1',-3))

if __name__ == '__main__':
    unittest.main()
