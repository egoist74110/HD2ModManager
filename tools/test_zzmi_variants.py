import tempfile
import unittest
from pathlib import Path

from zzmi_variants import analyze, compile_guard, matches


class Variants(unittest.TestCase):
    def build(self, body):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            (root/"geo.ib").write_bytes(bytes(24))
            path = root/"arbitrary.ini"
            path.write_text("""[Constants]
; Style
global persist $Mix = 1
global persist $Other = 0
[KeyNext]
key = ;
type = cycle
$Mix = 0,1,2
[KeyNext2]
type = cycle
key = ctrl K
$Other = 0,1
[ResourceIdx]
format = DXGI_FORMAT_R32_UINT
filename = geo.ib
[TextureOverrideAnything]
ib = ResourceIdx
""" + body, encoding="utf8")
            return analyze(path, root)

    def test_nested_call(self):
        doc = self.build("""if $Mix == 1
if $Other != 0
; Bow (3)
run = CustomShaderLayer
; drawindexed = 3,3,0
endif
elif $Mix == 1 || $Mix == 2
drawindexed = 3,0,0
else
handling = skip
endif
[CustomShaderLayer]
blend_factor[0] = 0.5
drawindexed = 3,3,0""")
        self.assertEqual(doc["drawLines"], 2)
        self.assertEqual(doc["warnings"], [])
        self.assertEqual(doc["controls"][0]["key"], ";")
        bow, plain, skip = doc["rules"]
        self.assertEqual(bow["when"], {"mix": [1], "other": [1]})
        self.assertEqual(bow["label"], "Bow")
        self.assertEqual(bow["ib"], "resourceidx")
        self.assertEqual(plain["when"], {"mix": [2]})
        self.assertEqual(skip["when"], {"mix": [0]})
        self.assertEqual(len(doc["pairs"]), 1)

    def test_or_is_not_cartesian(self):
        doc = self.build("if $Mix == 2 || $Other == 1\nhandling = skip\nendif")
        rule = doc["rules"][0]
        for m in range(3):
            for n in range(2):
                self.assertEqual(matches(rule, {"mix": m, "other": n}), m == 2 or n == 1)

    def test_invalid_and_unknown(self):
        doc = self.build("endif\nif $Runtime == 1\ndrawindexed=3,6,0\nendif")
        for message in ("多余 endif", "索引范围", "运行时变量", "无直接模型规则"):
            self.assertTrue(any(message in w for w in doc["warnings"]))
        self.assertFalse(matches(doc["rules"][0], {}))
        with self.assertRaises(ValueError):
            self.build("if $Mix == 1\nhandling = skip")
        with self.assertRaises(ValueError):
            self.build("run = CommandListAgain\n[CommandListAgain]\nrun = CommandListAgain")

    def test_dead_rule(self):
        self.assertEqual(compile_guard([("$A == 2", True)], {"a": {"values": [0,1], "default": 1}})[2], "不可达")


if __name__ == "__main__":
    unittest.main()
