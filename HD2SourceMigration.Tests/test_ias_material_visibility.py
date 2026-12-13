"""PMX material choices routed to the IAS runtime."""
import unittest
from unittest.mock import patch

from package_model import authored_objects, build_fitted_domain, fit_material_preview


class IasMaterialChoicesTests(unittest.TestCase):
    @staticmethod
    def bodygroup_domain():
        rows = [dict(partSlot="LeftLeg", bodygroupLabel="袜子", nativeUnitIdDecimal="1", previewNodes=100)]
        for key, priority in [(1, 3), (2, 2), (3, 1)]:
            rows.append(dict(rows[0], visibilityChoice=dict(id=key, name=f"款式 {key}", exclusive=False,
                                                           bodygroupPriority=priority)))
        return dict(authoredUnits=rows, previewStockNodes=10)

    def test_style_survives_node_limit_before_accessories_and_pairings(self):
        domain = self.bodygroup_domain()
        domain["previewStockNodes"] = 230
        warnings = []
        kept = fit_material_preview(domain, "BODY", warnings)
        self.assertEqual([domain["authoredUnits"][0], domain["authoredUnits"][3]], kept)
        objects = dict(authored_objects(dict(domain, authoredUnits=kept), "BODY"))
        self.assertEqual("袜子", objects["IAS_LeftLeg"]["HD2BT_DifferenceGroup"])
        self.assertEqual("款式 3", objects["IAS_LeftLeg_material_3"]["HD2BT_DifferenceName"])
        self.assertIn("款式 1", warnings[0])

    def test_measured_rejection_rebuilds_with_only_optional_pair_removed(self):
        capacity = dict(domain="BODY", archive="abc")
        warnings = []
        def compile_domain(domain_meta, capacity, **kwargs):
            rows = domain_meta["authoredUnits"]
            if len(rows) == 4:
                capacity.update(status="exceeded", adjustable=True, records=1100, recordLimit=1024,
                                bytes=150, byteLimit=140, choices=[
                                    dict(id=f"material-{i}", records=100, bytes=20) for i in range(1, 4)])
                raise ValueError("preview")
            return [r["visibilityChoice"]["id"] for r in rows[1:]]
        with patch("package_model.build_domain_package", side_effect=compile_domain):
            kept = build_fitted_domain(domain_meta=self.bodygroup_domain(), domain_kind="BODY",
                                       warnings=warnings, capacity=capacity)
        self.assertEqual([2, 3], kept)
        self.assertIn("款式 1", warnings[0])
        self.assertNotIn("款式 2", warnings[0])

    def test_unrelated_failure_does_not_remove_styles(self):
        with patch("package_model.build_domain_package", side_effect=ValueError("rig")) as build:
            with self.assertRaisesRegex(ValueError, "rig"):
                build_fitted_domain(domain_meta=self.bodygroup_domain(), domain_kind="BODY", warnings=[], capacity={})
            build.assert_called_once()

    def test_explicit_styles_are_not_silently_reduced_on_measured_overflow(self):
        capacity = dict(domain="BODY", archive="abc", status="exceeded", adjustable=True, records=1025,
                        recordLimit=1024, bytes=100, byteLimit=200,
                        choices=[dict(id="material-1", records=10, bytes=10)])
        with patch("package_model.build_domain_package", side_effect=ValueError("preview")) as build:
            with self.assertRaisesRegex(ValueError, "preview"):
                build_fitted_domain(domain_meta=dict(self.bodygroup_domain(), explicitVisibilitySelection=True),
                                    domain_kind="BODY", warnings=[], capacity=capacity)
            build.assert_called_once()

    def test_patch_options_keep_author_order_and_side_specific_menus(self):
        rows = []
        for slot in ("LeftArm", "RightArm"):
            base = dict(partSlot=slot, patchGroup="Sleeves", patchName="Long", nativeUnitIdDecimal="1")
            rows.extend([base, dict(base, patchName="Short", visibilityChoice=dict(id=1, name="Short", exclusive=False))])
        objects = dict(authored_objects({"authoredUnits": rows}, "BODY"))
        for slot, side in (("LeftArm", "左臂"), ("RightArm", "右臂")):
            pair = [objects[f"IAS_{slot}{suffix}"] for suffix in ("", "_material_1")]
            self.assertEqual(["Long", "Short"], [row["HD2BT_DifferenceName"] for row in pair])
            self.assertTrue(all(row["HD2BT_DifferenceGroup"] == side + " · Sleeves" for row in pair))

    def test_inferred_menu_uses_actual_slot_even_with_unrelated_labels(self):
        base = dict(partSlot="Torso", patchGroup="Wrong", inferredPart=True, patchName="123", nativeUnitIdDecimal="1")
        other = dict(base, patchName="123", visibilityChoice=dict(id=1, name="123", exclusive=False))
        objects = dict(authored_objects({"authoredUnits": [base, other]}, "BODY"))
        self.assertEqual({"上身"}, {row["HD2BT_DifferenceGroup"] for row in objects.values()})
        self.assertEqual({"123", "123 (2)"}, {row["HD2BT_DifferenceName"] for row in objects.values()})

    def test_inferred_style_preserves_model_names_in_each_slot(self):
        rows = []
        for index, slot in enumerate(("LeftArm", "RightArm")):
            base = dict(partSlot=slot, nativeUnitIdDecimal=str(index + 1))
            rows.extend([base, dict(base, visibilityChoice=dict(id=1, name="B", baseStyle="A", exclusive=False))])
        objects = dict(authored_objects({"authoredUnits": rows}, "BODY"))
        for slot in ("LeftArm", "RightArm"):
            pair = [objects[f"IAS_{slot}{suffix}"] for suffix in ("", "_material_1")]
            self.assertEqual(["A", "B"], [row["HD2BT_DifferenceName"] for row in pair])
            self.assertTrue(all(row["HD2BT_VariantKind"] == "FREE_PART" for row in pair))

    def test_body_slots_have_separate_free_defaults_and_switches(self):
        rows = []
        for slot, state in (("LeftArm", "关"), ("RightArm", "开"), ("Hips", "切换")):
            for native in ("1", "2"):
                rows.append(dict(partSlot=slot, nativeUnitIdDecimal=native))
                rows.append(dict(partSlot=slot, nativeUnitIdDecimal=native,
                                 visibilityChoice=dict(id=3, name="配件", state=state, exclusive=False)))
        rows.append(dict(partSlot="Torso", nativeUnitIdDecimal="3"))
        objects = dict(authored_objects({"authoredUnits": rows}, "BODY"))
        self.assertEqual(7, len(objects))
        self.assertEqual("BASE", objects["IAS_Torso"]["HD2BT_VariantKind"])
        self.assertTrue(all(data["HD2BT_DifferenceLogic"] == "FREE" for data in objects.values()))
        for slot, group, names in (("LeftArm", "左臂", ["开", "关"]), ("RightArm", "右臂", ["关", "开"]),
                                   ("Hips", "腰胯", ["默认", "切换"])):
            pair = [objects[f"IAS_{slot}{suffix}"] for suffix in ("", "_material_3")]
            self.assertTrue(all(row["HD2BT_DifferenceGroup"] == group for row in pair))
            self.assertEqual([0, 1], [row["HD2BT_DifferenceOrder"] for row in pair])
            self.assertEqual(names, [row["HD2BT_DifferenceName"] for row in pair])
        self.assertEqual(6, len({row["HD2BT_DifferenceId"] for row in objects.values()
                                 if row["HD2BT_VariantKind"] == "FREE_PART"}))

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
