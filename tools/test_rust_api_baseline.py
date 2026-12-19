"""Offline controls for the historical API audit."""
import io
import json
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch

import rust_api_baseline as audit


class BaselineTests(unittest.TestCase):
    def test_inventory(self):
        pins = json.loads(audit.MANIFEST.read_text())
        self.assertEqual(len(pins), 15)
        self.assertEqual(sum(map(len, pins.values())), 33)
        cases = list(audit.matrix(pins))
        self.assertEqual(len(set(cases)), 46)
        self.assertEqual(sum(old == "0.1.1" for _, old, _, _ in cases), 9)
        self.assertIn(("instrument-visa", *audit.PREVIEW, "cross-compile,driver-sdk,tokio"), cases)
        self.assertNotIn(("instrument-visa", "0.1.1", audit.PREVIEW[1], "driver-sdk"), cases)
        self.assertEqual(sum((name, old) in audit.EXPECTED for name, old, _, _ in cases), 7)

    def test_missing_or_substituted_release(self):
        pins = json.loads(audit.MANIFEST.read_text())
        del pins["instrument-visa"]["0.1.1"]
        with self.assertRaises(ValueError):
            list(audit.matrix(pins))
        del pins["instrument-visa"]
        with self.assertRaises(ValueError):
            list(audit.matrix(pins))

    def test_wrong_checksum_before_extraction(self):
        with patch("urllib.request.urlopen", return_value=io.BytesIO(b"wrong bytes")):
            with self.assertRaisesRegex(ValueError, "checksum mismatch"):
                audit.unpack(Path("."), "instrument-api", audit.PREVIEW[0], "0" * 64)

    def test_existing_output_is_never_reused(self):
        with tempfile.TemporaryDirectory() as directory:
            with self.assertRaises(FileExistsError):
                audit.audit(Path(directory))

    def test_tool_error_is_not_a_finding(self):
        with tempfile.TemporaryDirectory() as directory:
            with self.assertRaisesRegex(RuntimeError, "Unexpected exit 1 "):
                audit.run([sys.executable, "-c", "raise SystemExit(1)"], directory,
                          Path(directory) / "log", expected=100)

    def test_listing_requires_matching_root(self):
        for bad in ("", "Warning: toolchain fallback", "pub mod wrong_root", "pub mod example::child"):
            with self.subTest(text=bad), self.assertRaises(ValueError):
                audit.listing(bad, "example")
        self.assertEqual(audit.listing("pub mod example\n", "example"),
                         ["pub mod example\n"])

    def test_witness_requires_both_variants_and_only_e0004(self):
        error = "error[E0004]: patterns Unit::Dbv and Unit::SpectrumLogAmplitude not covered"
        audit.verify_witness(error)
        for bad in ("", error.replace("Dbv", "Dbm"), error.replace("E0004", "E0308"),
                    error + "\nerror[E0308]: mismatched types"):
            with self.subTest(log=bad), self.assertRaises(ValueError):
                audit.verify_witness(bad)

    def test_stale_doc_cannot_replace_missing_output(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            doc = root / "target/doc/example.json"
            doc.parent.mkdir(parents=True)
            doc.write_text("{}")
            (root / "Cargo.toml").write_text('[lib]\nname="example"')
            with patch.object(audit, "run"), self.assertRaises(FileNotFoundError):
                audit.extract(root, root, "default")
            self.assertFalse(doc.exists())

    def test_reports(self):
        clean = "Checked [0s] 208 checks: 208 pass, 71 skip\nFinished [0s] <unknown>"
        audit.verify_report(clean, set())
        expected = {"enum_variant_added"}
        found = """Checked [0s] 208 checks: 207 pass, 1 fail, 0 warn, 71 skip
--- failure enum_variant_added: enum variant added on exhaustive enum ---
  variant Unit:Dbv in src/catalog.rs:34
  variant Unit:SpectrumLogAmplitude in src/catalog.rs:36
Finished [0s] <unknown>"""
        audit.verify_report(found, expected)
        for bad in ("", clean, found.split("Finished")[0], found.removesuffix("0s] <unknown>"),
                    found.replace("208", "207"),
                    found.replace("Dbv", "Unknown"), found.replace("enum_variant_added", "enum_missing"),
                    found + "\n--- failure extra: unexpected ---"):
            with self.subTest(report=bad), self.assertRaises(ValueError):
                audit.verify_report(bad, expected)


if __name__ == "__main__":
    unittest.main()
