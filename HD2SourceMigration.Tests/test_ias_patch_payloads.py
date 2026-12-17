import unittest
from unittest.mock import patch

import ias_patch_payloads as payloads


class WorkerDiagnosticsTests(unittest.TestCase):
    def test_import_failure_preserves_module_name(self):
        error = ModuleNotFoundError("No module named 'numpy._core._multiarray_umath'")
        with patch.object(payloads, "encode", side_effect=error):
            with self.assertRaisesRegex(ValueError, "Python 模块加载失败.*_multiarray_umath") as result:
                payloads.check_worker()
        self.assertNotIn("接口不兼容", str(result.exception))

    def test_bad_signature_still_reports_interface_mismatch(self):
        with patch.object(payloads, "encode", side_effect=TypeError("bad signature")):
            with self.assertRaisesRegex(ValueError, "patch 接口不兼容.*bad signature"):
                payloads.check_worker()
