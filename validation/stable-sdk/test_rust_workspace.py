import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

import rust_workspace as gate


class RustWorkspace(unittest.TestCase):
    def test_summaries(self):
        line = "test result: ok. 4 passed; 0 failed; 0 ignored; 0 measured; 0 filtered out; finished in 0.1s"
        self.assertEqual(gate.passed(line + "\n" + line), 8)
        for bad in ("", line.replace("4 passed", "0 passed"), line[:-1], line[:-6],
                    *(line.replace("0 " + k, "1 " + k) for k in ("ignored", "failed", "filtered", "measured"))):
            with self.assertRaises(ValueError):
                gate.passed(bad)

    @patch.object(gate, "stage", return_value={"Cargo.lock": "hash"})
    def test_candidate(self, stage):
        candidate = dict(base="commit", substitutions=stage.return_value)
        with tempfile.TemporaryDirectory() as tmp:
            source = Path(tmp)
            lock = source / "Cargo.lock"
            rows = [f'[[package]]\nname="{n}"\nversion="{v}"\n' for n, v in gate.EXPECTED.items()]
            lock.write_text("".join(rows))
            gate.validate(source, candidate, "commit")
            for bad in (dict(candidate, base="other"), dict(candidate, substitutions={})):
                with self.assertRaisesRegex(ValueError, "Producer candidate"):
                    gate.validate(source, bad, "commit")
            for bad in (rows[:-1], rows + rows[:1], [*rows, 'source="registry"'],
                        [row.replace("0.1.0", "0.4.0") for row in rows]):
                lock.write_text("".join(bad))
                with self.assertRaisesRegex(ValueError, "lock inventory"):
                    gate.validate(source, candidate, "commit")


if __name__ == "__main__":
    unittest.main()
