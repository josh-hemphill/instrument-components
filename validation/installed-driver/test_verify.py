"""Offline controls using synthetic local archives and receipts."""
import json
from pathlib import Path
import tempfile
import unittest
import warnings
import zipfile

import verify as v


class Controls(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)

    def archive(self, names, version=v.VERSION, paths=v.DLLS):
        path = self.root / "fixture.TapPackage"
        files = "".join(f'<File Path="{dll}"/>' for dll in paths)
        with zipfile.ZipFile(path, "w") as package:
            for name in names:
                package.writestr(name, name)
            package.writestr(v.META, f'<Package Name="{v.PLUGIN}" Version="{version}">'
                                      f'<Files>{files}</Files></Package>')
        return path

    def test_closure(self):
        with warnings.catch_warnings():
            warnings.filterwarnings("ignore", "Duplicate name:", UserWarning)
            for names in [v.DLLS[:-1], v.DLLS + [v.DLLS[0]], v.DLLS + ["Driver.dll"]]:
                with self.subTest(names=names), self.assertRaisesRegex(ValueError, "archive roster"):
                    v.inspect_package(self.archive(names))

    def test_manifest(self):
        with self.assertRaisesRegex(ValueError, "package identity"):
            v.inspect_package(self.archive(v.DLLS, version="0.1.1"))
        with self.assertRaisesRegex(ValueError, "manifest roster"):
            v.inspect_package(self.archive(v.DLLS, paths=v.DLLS[:-1]))

    def test_installed_bytes(self):
        expected = v.inspect_package(self.archive(v.DLLS))
        for name in v.DLLS:
            (self.root / name).write_bytes(name.encode())
        v.check_installed(self.root, expected)
        (self.root / v.DLLS[1]).write_bytes(b"changed")
        with self.assertRaisesRegex(ValueError, "installed bytes"):
            v.check_installed(self.root, expected)

    def test_installed_step_inventory(self):
        coverage = json.loads((v.ROOT / "spec/opentap-guidance-coverage.json").read_text())
        v.check_step_inventory(199, coverage)
        with self.assertRaisesRegex(ValueError, "installed step count"):
            v.check_step_inventory(198, coverage)
        with self.assertRaisesRegex(ValueError, "installed step count"):
            v.check_step_inventory(196, coverage)
        for name in ("OscilloscopePollSingleStep", "OscilloscopeAbortAcquisitionStep",
                     "OscilloscopeConfigurePulseWidthTriggerStep"):
            step = next(row for row in coverage["openTapSteps"] if row["stepTypeName"] == name)
            original = step["targetOperation"]
            step["targetOperation"] = "OscilloscopeWaitSingle"
            with self.assertRaisesRegex(ValueError, "installed scope step mapping"):
                v.check_step_inventory(199, coverage)
            step["targetOperation"] = original

    def test_execution(self):
        records = []
        for name in v.STAGES:
            log = self.root / (name + ".log")
            log.write_text(name)
            records.append(dict(name=name, log=log.name, exitCode=0, sha256=v.sha(log)))
        receipt = self.root / "execution.json"
        receipt.write_text(json.dumps(records))
        v.check_logs(self.root)
        (self.root / "install.log").write_text("changed")
        with self.assertRaisesRegex(ValueError, "install.log"):
            v.check_logs(self.root)
        receipt.write_text(json.dumps(records[1:]))
        with self.assertRaisesRegex(ValueError, "validation stages"):
            v.check_logs(self.root)


if __name__ == "__main__":
    unittest.main()
