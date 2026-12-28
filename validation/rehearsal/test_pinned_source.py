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

        self.version = json.loads((gate.ROOT / "spec/driver-sdk-release.json").read_bytes())["version"]
        self.declared = "0.0.9-old"

    def pins(self, repo):
        return [repo / p for p in ("driver-package.json", "Cargo.toml", "validation/rust/Cargo.toml",
                                   "dotnet/Driver/Driver.csproj", "validation/dotnet/DriverProof.csproj")]

    def checkout(self, repo, version):
        for path in self.pins(repo):
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text(json.dumps(dict(version=version)) if path.suffix == ".json"
                            else f'pin="={version}"\n' * 5)

    def simulate(self, command, **kwargs):
        self.assertTrue(kwargs["check"])
        if command[0] == "git":
            if command[1] == "checkout":
                self.checkout(kwargs["cwd"], self.declared)
            return
        for name in gate.VENDORS:
            for path in self.pins(self.root / "siblings" / name):
                self.assertIn(self.version, path.read_text())
                self.assertNotIn("0.0.9-old", path.read_text())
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
        self.check_results()

    def test_matching_version(self):
        self.declared = self.version
        self.check_results()

    def test_alignment_requires_pins(self):
        for index in range(1, 5):
            repo = self.root / str(index)
            self.checkout(repo, self.declared)
            self.pins(repo)[index].write_text("no pin")
            with self.assertRaisesRegex(ValueError, "Unexpected version pins"):
                gate.align(repo, self.version)

    def check_results(self):
        with patch.object(gate, "head", side_effect=["a" * 40, *gate.VENDORS.values()]), \
                patch.object(subprocess, "run", self.simulate):
            gate.main()
        proof = json.loads((self.out / "passed.json").read_bytes())
        self.assertEqual(proof, dict(sdk="a" * 40, sdkVersion=self.version, vendors=gate.VENDORS,
                                     vendorDeclaredVersions=dict.fromkeys(gate.VENDORS, self.declared),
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
        for name in gate.VENDORS:
            self.checkout(self.root / "siblings" / name, self.declared)
        with patch.object(gate, "head", side_effect=["a" * 40, *gate.VENDORS.values()]), \
                patch.object(Path, "mkdir"), \
                patch.object(subprocess, "run", side_effect=[None] * 15 + [
                    subprocess.CalledProcessError(17, "validator")]), \
                self.assertRaises(subprocess.CalledProcessError):
            gate.main()
        self.assertTrue((self.root / "pins.json").exists())
        self.assertFalse((self.out / "passed.json").exists())


if __name__ == "__main__":
    unittest.main()
