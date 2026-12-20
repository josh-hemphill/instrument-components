import json
import tempfile
import unittest
from unittest.mock import patch
from pathlib import Path

import vendor_rust as gate
from vendor_rust import bindings, check_output


class VendorRust(unittest.TestCase):
    def test_bindings(self):
        hashes = {"instrument-" + name: str(i) * 64 for i, name in enumerate(
            ("api", "runtime", "scpi", "testkit", "driver-rigol"))}
        rows = [f'''[[package]]
name = "{name}"
version = "0.4.0"
source = "registry+https://github.com/rust-lang/crates.io-index"
checksum = "{digest}"
''' for name, digest in hashes.items()]
        with tempfile.TemporaryDirectory() as folder:
            lock = Path(folder) / "Cargo.lock"
            text = "".join(rows)
            lock.write_text(text)
            self.assertEqual(bindings(lock, "rigol", hashes), hashes)
            for bad in (text + rows[0], text.replace("driver-rigol", "driver-keysight"),
                        text.replace("0.4.0", "0.4.0-alpha.4"), text.replace("registry+", "git+"),
                        text.replace("0" * 64, "a" * 64)):
                lock.write_text(bad)
                with self.assertRaisesRegex(ValueError, "Unexpected vendor binding"):
                    bindings(lock, "rigol", hashes)
            lock.write_text("".join(rows[:-1]))
            with self.assertRaisesRegex(ValueError, "Missing vendor bindings"):
                bindings(lock, "rigol", hashes)

    def test_marker(self):
        line = ("PASS Rigol package: 203 independent cases; "
                "exact traffic, values, units, errors and resource lifetime")
        check_output(line, "rigol")
        for bad in ("", line + "\n" + line, line[:-1], line.replace("203", "204"),
                    line.replace("Rigol", "Siglent")):
            with self.assertRaisesRegex(ValueError, "Unexpected package result"):
                check_output(bad, "rigol")

    def test_run(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            work = root / "build"
            (work / "payload").mkdir(parents=True)
            (work / "payload/manifest.json").write_text("{}")
            source = work / "rigol/validation/rust"
            source.mkdir(parents=True)
            (work / "rigol/generated").mkdir()
            hashes = dict.fromkeys(gate.packages("rigol"), "a" * 64)
            manifest = "[dependencies]\n" + "".join(f'{n}="=0.4.0-alpha.4"\n' for n in hashes)
            (source / "Cargo.toml").write_text(manifest)
            marker = ("PASS Rigol package: 203 independent cases; "
                      "exact traffic, values, units, errors and resource lifetime")

            def execute(name, command, *, cwd, env, output):
                lock = cwd / "Cargo.lock"
                if name == "rigol-lock":
                    lock.write_text("".join(
                        f'[[package]]\nname="{n}"\nversion="0.4.0"\nchecksum="{h}"\n'
                        'source="registry+https://github.com/rust-lang/crates.io-index"\n'
                        for n, h in hashes.items()))
                elif fault == "changed":
                    lock.write_text("")
                log = output / (name + ".log")
                log.write_text("" if fault == "missing" else marker)
                return dict(name=name, exitCode=17 if fault == "failed" else 0, log=log.name)

            with patch.object(gate, "VENDORS", {"rigol": "commit"}), \
                    patch.object(gate, "ROOT", work.resolve()), \
                    patch.object(gate, "execute_logged", execute), \
                    patch.object(gate, "verify", return_value=hashes) as verify:
                fault = None
                gate.run(work, "revision", root / "good")
                self.assertTrue((root / "good/proof.json").exists())
                for fault, error, reason in [
                    ("failed", RuntimeError, "Failed rigol-lock"),
                    ("changed", ValueError, "Changed vendor lock"),
                    ("missing", ValueError, "Unexpected package result"),
                ]:
                    with self.assertRaisesRegex(error, reason):
                        gate.run(work, "revision", root / fault)
                    self.assertFalse((root / fault / "proof.json").exists())
                records = json.loads((root / "failed/execution.json").read_bytes())
                self.assertEqual([row["exitCode"] for row in records], [17])
                for path in (root / "good", gate.ROOT / "unused-vendor-output"):
                    with self.assertRaisesRegex(ValueError, "fresh directory"):
                        gate.run(work, "revision", path)
                (source / "Cargo.lock").touch()
                with self.assertRaisesRegex(ValueError, "Unexpected proof pins or existing lock"):
                    gate.run(work, "revision", root / "locked")
                (source / "Cargo.lock").unlink()
                (source / "Cargo.toml").write_text(manifest.replace("alpha.4", "alpha.3", 1))
                with self.assertRaisesRegex(ValueError, "Unexpected proof pins or existing lock"):
                    gate.run(work, "revision", root / "stale")
                for case in ("locked", "stale"):
                    self.assertFalse((root / case / "execution.json").exists())
                    self.assertFalse((root / case / "proof.json").exists())
                (source / "Cargo.toml").write_text(manifest)
                verify.side_effect = ValueError("bad inventory")
                with self.assertRaisesRegex(ValueError, "bad inventory"):
                    gate.run(work, "revision", root / "invalid")
                self.assertFalse((root / "invalid").exists())


if __name__ == "__main__":
    unittest.main()
