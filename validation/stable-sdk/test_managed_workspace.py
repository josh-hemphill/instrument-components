import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

import managed_workspace as gate

REPORT = """<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
<Results><UnitTestResult testId="a" executionId="b" testName="check" outcome="Passed"/></Results>
<TestDefinitions><UnitTest id="a" name="check" storage="test.dll">
<Execution id="b"/><TestMethod codeBase="Test.dll"/></UnitTest></TestDefinitions>
<ResultSummary outcome="Completed">
<Counters total="1" executed="1" passed="1" failed="0" notExecuted="0"/>
</ResultSummary></TestRun>"""


class ManagedTests(unittest.TestCase):
    def test_results(self):
        with tempfile.TemporaryDirectory() as folder:
            trx = Path(folder) / "sample.trx"
            dll = Path("Test.dll")
            trx.write_text(REPORT)
            self.assertEqual(gate.passed(trx, dll), 1)
            for text, replacement in [
                ('passed="1"', 'passed="0"'), ('notExecuted="0"', 'notExecuted="1"'),
                ('total="1"', 'total="2"'), ("Completed", "Failed"), ("Passed", "NotExecuted"),
                ('testId="a"', 'testId="x"'), ('executionId="b"', 'executionId="c"'),
                ('Test.dll', 'Wrong.dll'), ('test.dll', 'wrong.dll'), ('testName="check"', 'testName="other"'),
            ]:
                with self.subTest(text=text), self.assertRaises(ValueError):
                    trx.write_text(REPORT.replace(text, replacement))
                    gate.passed(trx, dll)

    def test_empty(self):
        with tempfile.TemporaryDirectory() as folder:
            trx = Path(folder) / "empty.trx"
            trx.write_text('<TestRun><ResultSummary outcome="Completed"><Counters total="0" '
                           'executed="0" passed="0" failed="0" notExecuted="0"/></ResultSummary></TestRun>')
            with self.assertRaisesRegex(ValueError, "Incomplete"):
                gate.passed(trx, Path("unused"))

    def test_output(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder).resolve()
            with patch.object(gate, "ROOT", root):
                for output in (root, root / "new"):
                    with self.assertRaisesRegex(ValueError, "fresh directory"):
                        gate.run(root / "unused", output)
                self.assertFalse((root / "new").exists())


if __name__ == "__main__":
    unittest.main()
