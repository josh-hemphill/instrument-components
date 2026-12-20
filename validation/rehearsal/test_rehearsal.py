import tempfile
from pathlib import Path
import unittest

from composition import check_cases, COUNTS
from consume import consume, verify_proof
from produce import inventory, sha
from stable_inputs import SDK_PACKAGES, ROOT_PACKAGES, select, verify_shared


class Rehearsal(unittest.TestCase):
    def test_composition_markers(self):
        for native in (False, True):
            lines = [
                "PASS all-five static "
                + ("Native AOT app:" if native else "application:")
                + " ok"
            ]
            for name, count in COUNTS.items():
                if native:
                    label = (
                        "conformance"
                        if name in ("Keysight", "Tektronix")
                        else "packaged Native AOT"
                    )
                    lines.append(
                        f"PASS {name} {label}: {count} independent cases x 4 frontends; exact traffic, values, units, errors and lifetime"
                    )
                else:
                    lines.append(
                        f"PASS {name} package: {count} independent cases; exact traffic, values, units, errors and resource lifetime"
                    )
            text = "\r\n".join(lines)
            check_cases(text, native)
            for bad in (
                text.replace("1900", "1901"),
                text.split("\n", 1)[1],
                text + "\n" + lines[-1],
                text.rsplit("\n", 1)[0],
            ):
                with self.assertRaises(ValueError):
                    check_cases(bad, native)

    def test_shared_inputs(self):
        self.assertEqual((len(SDK_PACKAGES), len(ROOT_PACKAGES)), (16, 5))
        with tempfile.TemporaryDirectory() as d:
            folder = Path(d)
            rows = []
            for name in ROOT_PACKAGES:
                path = folder / inventory()[name]
                path.write_bytes(name.encode())
                rows.append(dict(package=name, file=path.name, sha256=sha(path)))
            self.assertEqual(set(select(folder, rows, ROOT_PACKAGES, "file")), ROOT_PACKAGES)
            for bad, error in [
                (rows[:-1], "Incomplete"),
                (rows + rows[:1], "repeated"),
                ([dict(rows[0], file="wrong")] + rows[1:], "archive mismatch"),
            ]:
                with self.assertRaisesRegex(ValueError, error):
                    select(folder, bad, ROOT_PACKAGES, "file")
            path.write_bytes(b"changed")
            with self.assertRaisesRegex(ValueError, "archive mismatch"):
                select(folder, rows, ROOT_PACKAGES, "file")

    def test_shared_receipt(self):
        hashes = {n: "hash-" + n for n in inventory()}
        shared = {n: hashes[n] for n in SDK_PACKAGES | ROOT_PACKAGES}
        receipt = dict(sourceCommit="rev", sdkInventorySha256="sdk",
                       rootIntegritySha256="root", shared=shared)
        verify_shared(receipt, hashes, "rev", "sdk", "root")
        for key in receipt:
            with self.assertRaisesRegex(ValueError, "receipt mismatch"):
                verify_shared({**receipt, key: None}, hashes, "rev", "sdk", "root")
        for name in shared:
            with self.assertRaisesRegex(ValueError, "receipt mismatch"):
                verify_shared(receipt, {**hashes, name: "changed"}, "rev", "sdk", "root")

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
