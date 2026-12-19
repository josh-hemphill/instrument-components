import subprocess
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

import replay as r

AT = "2026-12-19T20:00:00Z"
END = "2027-01-01T00:00:00Z"
URL = "https://example.org/run/1"


class Replay(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.entries = r.inputs()
        cls.output = subprocess.check_output(["cargo", "+stable", "run", "--locked", "--offline", "--quiet"],
                                             cwd=r.HERE, text=True)

    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.folder = Path(tmp.name) / "evidence"

    def test_source(self):
        with self.assertRaisesRegex(ValueError, "source digest"):
            r.cases(b"{}", r.SOURCES["keysight"][1])

    def test_rule(self):
        rules, pins, operations = r.ledger.inventory()
        rules.remove("generated\tkeithley.2000\tscpi\tKeithley Instruments\t2000")
        with patch.object(r.ledger, "inventory", return_value=(rules, pins, operations)):
            with self.assertRaisesRegex(ValueError, "identity rule"):
                r.inputs()

    def test_observations(self):
        for old, new in [("Keithley Instruments", "Keithley"), ("query::MEAS:VOLT:DC?", "query:READ?"),
                         ("3.3 Volt Valid", "3.4 Volt Valid"), ("Transport", "3.3 Volt Valid"),
                         ("close:\t1", "close:\t0"), ("positive\t1", "positive\t2")]:
            with self.subTest(old=old), self.assertRaises(ValueError):
                r.publish(self.folder, self.entries, self.output.replace(old, new, 1), AT, END, URL)
            self.assertFalse(self.folder.exists())

    def test_roster(self):
        first, rest = self.output.split("\n", 1)
        for output in (rest, self.output + first + "\n"):
            with self.assertRaises(ValueError):
                r.observations(self.entries, output)

    def test_destination(self):
        with self.assertRaises(ValueError):
            r.publish(self.folder, self.entries, self.output, END, AT, URL)
        self.assertFalse(self.folder.exists())
        self.folder.mkdir()
        with self.assertRaisesRegex(ValueError, "destination exists"):
            r.publish(self.folder, self.entries, self.output, AT, END, URL)

    def test_review_and_expiry(self):
        r.publish(self.folder, self.entries, self.output, AT, END, URL)
        runs = r.ledger.read(self.folder / "ledger.json")["runs"]
        self.assertEqual(len(set(runs)), 6)
        self.assertEqual(len(runs), 6)
        for reviewed in runs:
            for instant, status in [(AT, "mock-verified"), (END, "stale")]:
                rows = r.ledger.evaluate(self.folder, {reviewed: "test-only"}, instant)["rows"]
                self.assertEqual({row["mock"]["sha256"] for row in rows}, set(runs))
                for row in rows:
                    mock = row["mock"]
                    self.assertEqual(row["hardware"]["status"], "unknown")
                    self.assertNotEqual(mock["expected"], mock["actual"])
                    self.assertEqual(mock["status"], status if mock["sha256"] == reviewed
                                     or instant == END else "unreviewed")


if __name__ == "__main__":
    unittest.main()
