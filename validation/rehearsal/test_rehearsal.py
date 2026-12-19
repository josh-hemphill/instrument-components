import tempfile
from pathlib import Path
import unittest

from consume import consume, verify_proof
from produce import inventory


class Rehearsal(unittest.TestCase):
    def test_inventory(self):
        files = list(inventory().values())
        self.assertEqual(len(set(files)), 31)
        self.assertEqual(sum(f.endswith(".crate") for f in files), 15)
        self.assertEqual(sum("0.1.0" in f for f in files), 6)
        self.assertEqual(sum("0.4.0" in f for f in files), 25)

    def test_bad_transfer_before_extraction(self):
        with tempfile.TemporaryDirectory() as d:
            bundle = Path(d) / "bundle"
            bundle.write_bytes(b"changed")
            out = Path(d) / "unused"
            with self.assertRaisesRegex(ValueError, "Bundle digest"):
                consume(bundle, "0" * 64, out, "net8.0")
            self.assertFalse(out.exists())

    def test_consumer_contract(self):
        names = [
            "instrument-" + n
            for n in "components api runtime scpi testkit driver-keysight".split()
        ]
        names += [
            "InstrumentComponents" + n
            for n in (
                "",
                ".Abstractions",
                ".Runtime",
                ".Scpi",
                ".TestKit",
                ".Drivers.Keysight",
            )
        ]
        hashes = {n: f"{i:064x}" for i, n in enumerate(names)}
        rows = [
            dict(
                name=n,
                version="0.4.0",
                ecosystem="Cargo",
                candidateArchiveSha256=hashes[n],
            )
            if n.startswith("instrument-")
            else dict(name=n, version="0.4.0", ecosystem="NuGet", sha256=hashes[n])
            for n in names
        ]
        proof = dict(
            mode="candidate-development-feed",
            framework="net8.0",
            helperSourceCommit="abc",
            hardwareAccessed=False,
            nativeExecuted=True,
            packages=rows,
        )
        verify_proof(proof, hashes, "net8.0", "abc")
        for field, bad in [
            ("framework", "net10.0"),
            ("nativeExecuted", False),
            ("hardwareAccessed", True),
            ("helperSourceCommit", "other"),
            ("packages", rows[:-1]),
            ("packages", rows + rows[:1]),
            ("packages", [dict(rows[0], version="0.4.0-alpha.4")] + rows[1:]),
        ]:
            with self.subTest(field=field), self.assertRaises(ValueError):
                verify_proof({**proof, field: bad}, hashes, "net8.0", "abc")
        for name in names:
            with (
                self.subTest(name=name),
                self.assertRaisesRegex(ValueError, "package differs"),
            ):
                verify_proof(proof, {**hashes, name: "changed"}, "net8.0", "abc")


if __name__ == "__main__":
    unittest.main()
