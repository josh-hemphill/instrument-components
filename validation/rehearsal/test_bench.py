import tempfile
import unittest
from pathlib import Path

from bench import CONFIG, SELF, check_modes, run


class BenchTests(unittest.TestCase):
    def test_listing(self):
        ids = Path(__file__).with_name("bench-factories.txt").read_text().splitlines()
        self.assertEqual(len(set(ids)), 45)
        listing = "".join(name + ": op\r\n" for name in reversed(ids))
        self.assertEqual(check_modes(listing, CONFIG, SELF), ids[::-1])
        for bad in (listing.split("\n", 1)[1], listing + ids[0] + ": op",
                    listing.replace(ids[0], "other"), listing.replace(": op", ": ")):
            with self.assertRaisesRegex(ValueError, "factory listing"):
                check_modes(bad, CONFIG, SELF)

    def test_markers(self):
        listing = "".join(name + ": op\n" for name in
                          Path(__file__).with_name("bench-factories.txt").read_text().splitlines())
        check_modes(listing, CONFIG, SELF)
        for config, result in [("", SELF), (CONFIG, ""), (CONFIG, SELF + "\n" + SELF),
                               (SELF, CONFIG), (CONFIG + " extra", SELF)]:
            with self.assertRaisesRegex(ValueError, "execution marker"):
                check_modes(listing, config, result)

    def test_transfer(self):
        with tempfile.TemporaryDirectory() as folder:
            bundle = Path(folder) / "bundle"
            bundle.write_bytes(b"changed")
            work = Path(folder) / "out"
            with self.assertRaisesRegex(ValueError, "Bundle digest"):
                run(bundle, "wrong", "", "", "", Path(folder), "net8.0", work)
            self.assertFalse(work.exists())


if __name__ == "__main__":
    unittest.main()
