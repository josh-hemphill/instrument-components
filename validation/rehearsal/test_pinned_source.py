import json
import os
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import patch

import pinned_source as gate
from composition import COUNTS


class SourceTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.out = self.root / "src-proof"
        self.enterContext(patch.dict(os.environ, RUNNER_TEMP=temp.name,
                                     GITHUB_SHA="a" * 40, FRAMEWORK="net8.0"))

    def simulate(self, command, **kwargs):
        self.assertTrue(kwargs["check"])
        if command[0] == "git":
            return
        self.assertEqual(command[3:7], ["--framework", "net8.0", "--output", self.out])
        self.assertEqual(command[8::2], [self.root / "siblings" / v for v in gate.VENDORS])
        self.out.mkdir()
        for name, count in COUNTS.items():
            prefix = "instrument-driver-" + name.lower() + "-"
            rust = (f"PASS {name} package: {count} independent cases; "
                    "exact traffic, values, units, errors and resource lifetime")
            for mode in ("default", "async"):
                (self.out / (prefix + mode + ".log")).write_text(rust)
            kind = "conformance" if name in ("Keysight", "Tektronix") else "packaged Native AOT"
            (self.out / (prefix + "aot-execute.log")).write_text(
                f"PASS {name} {kind}: {count} independent cases x 4 frontends; "
                "exact traffic, values, units, errors and lifetime")

    def test_results(self):
        with patch.object(gate, "head", side_effect=["a" * 40, *gate.VENDORS.values()]), \
                patch.object(subprocess, "run", self.simulate):
            gate.main()
        proof = json.loads((self.out / "passed.json").read_bytes())
        self.assertEqual(proof, dict(sdk="a" * 40, vendors=gate.VENDORS,
                                     framework="net8.0", hardwareValidated=False))
        for path in self.out.glob("*.log"):
            data = path.read_text()
            for bad in ("", data + "\n" + data, data.replace("cases", "other")):
                path.write_text(bad)
                with self.assertRaises(ValueError):
                    gate.verify_results(self.out)
            path.write_text(data)

    def test_pins(self):
        for heads in [["b" * 40], ["a" * 40, *["b" * 40 for _ in gate.VENDORS]]]:
            with patch.object(gate, "head", side_effect=heads), patch.object(subprocess, "run"), \
                    self.assertRaisesRegex(ValueError, "Unexpected"):
                gate.main()
            self.assertFalse((self.root / "pins.json").exists())

    def test_failure(self):
        with patch.object(gate, "head", side_effect=["a" * 40, *gate.VENDORS.values()]), \
                patch.object(subprocess, "run", side_effect=[None] * 15 + [
                    subprocess.CalledProcessError(17, "validator")]), \
                self.assertRaises(subprocess.CalledProcessError):
            gate.main()
        self.assertTrue((self.root / "pins.json").exists())
        self.assertFalse((self.out / "passed.json").exists())


if __name__ == "__main__":
    unittest.main()
