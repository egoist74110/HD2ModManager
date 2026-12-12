"""PMX material choices routed to the IAS runtime."""
import unittest

from package_model import authored_objects, fit_material_preview


class IasMaterialChoicesTests(unittest.TestCase):
    def test_outfit_takes_priority_and_an_over_budget_choice_is_omitted_as_a_group(self):
        def row(slot, native, nodes, choice=None):
            return {
                "partSlot": slot, "nativeUnitIdDecimal": native, "previewNodes": nodes,
                "visibilityChoice": choice,
            }

        toggle = {"id": 1, "name": "披帛（关）", "exclusive": False}
        outfit = {"id": 2, "name": "白丝蓝金", "exclusive": True}
        domain = {
            "previewStockNodes": 100, "visibilityBaseName": "黑丝红金",
            "authoredUnits": [
                row("Torso", "1", 100), row("LeftArm", "2", 160),
                row("Torso", "1", 90, toggle), row("LeftArm", "2", 100, toggle),
                row("Torso", "1", 100, outfit), row("LeftArm", "2", 180, outfit),
            ],
        }
        warnings = []
        retained = fit_material_preview(domain, "BODY", warnings)
        self.assertEqual([None, None, outfit, outfit], [r["visibilityChoice"] for r in retained])
        self.assertIn("披帛（关）", warnings[0])
        with self.assertRaisesRegex(ValueError, "无法保留已选差分：披帛"):
            fit_material_preview(dict(domain, explicitVisibilitySelection=True), "BODY", [])

        objects = dict(authored_objects({**domain, "authoredUnits": retained}, "BODY"))
        for slot in ("Torso", "LeftArm"):
            self.assertEqual("黑丝红金", objects[f"IAS_{slot}"]["HD2BT_BaseGroup"])
            self.assertEqual("白丝蓝金", objects[f"IAS_{slot}_material_2"]["HD2BT_DifferenceGroup"])
            self.assertEqual("BODY_GROUP", objects[f"IAS_{slot}_material_2"]["HD2BT_VariantKind"])

    def test_an_external_accessory_on_its_own_uses_the_existing_free_slots(self):
        rows = [
            {"partSlot": "Torso", "nativeUnitIdDecimal": "1", "accessory": "背包", "accessoryEnabled": False},
            {"partSlot": "Torso", "nativeUnitIdDecimal": "1", "accessory": "背包", "accessoryEnabled": True},
        ]
        domain = {"authoredUnits": rows}
        self.assertIs(fit_material_preview(domain, "BODY", []), rows)
        objects = dict(authored_objects(domain, "BODY"))
        self.assertEqual("FREE", objects["IAS_Torso_off"]["HD2BT_DifferenceLogic"])
        self.assertEqual("关", objects["IAS_Torso_off"]["HD2BT_DifferenceName"])
        self.assertEqual("开", objects["IAS_Torso_on"]["HD2BT_DifferenceName"])


if __name__ == "__main__":
    unittest.main()
