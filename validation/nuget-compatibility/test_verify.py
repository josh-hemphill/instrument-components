"""Offline negative controls for the published compatibility baseline."""
import json
from pathlib import Path
from unittest.mock import patch
from tempfile import TemporaryDirectory
import unittest
import xml.etree.ElementTree as ET

import verify


class Controls(unittest.TestCase):
    def test_digest(self):
        with TemporaryDirectory() as folder:
            path = Path(folder) / "package"
            path.write_bytes(b"changed")
            with self.assertRaisesRegex(ValueError, "archive drift"):
                verify.verify_hash(path, "0" * 64)

    def test_dependency_range(self):
        metadata = ET.fromstring("""
            <metadata><dependencies><group targetFramework="net8.0">
              <dependency id="Example" version="[1.0.0]"/>
            </group></dependencies></metadata>""")
        verify.check_ranges(metadata, {"Example": "[1.0.0]"})
        with self.assertRaisesRegex(ValueError, "range drift"):
            verify.check_ranges(metadata, {"Example": "1.0.0"})

    def test_wrong_framework_and_project_reference(self):
        metadata = ET.fromstring('<metadata><dependencies><group targetFramework="net9.0"/></dependencies></metadata>')
        with self.assertRaisesRegex(ValueError, "target framework"):
            verify.check_ranges(metadata, {})
        project = ET.fromstring('<Project><ItemGroup><ProjectReference Include="x"/></ItemGroup></Project>')
        with self.assertRaisesRegex(ValueError, "source reference"):
            verify.check_project(project, {})

    def test_restored_bytes(self):
        with TemporaryDirectory() as folder:
            a, b = Path(folder) / "a.dll", Path(folder) / "b.dll"
            a.write_bytes(b"published")
            b.write_bytes(b"modified")
            with self.assertRaisesRegex(ValueError, "DLL drift"):
                verify.check_dll(b, a)

    def test_source_parity(self):
        with patch.object(verify, "source", side_effect=[b"old", b"current", b"changed"]):
            with self.assertRaisesRegex(ValueError, "legacy source drift"):
                verify.coverage()

    def test_step_name_drift_at_constant_count(self):
        def spec(size):
            return json.dumps({"operations": [{"stepTypeName": str(i)} for i in range(size)]})
        old = spec(74)
        current = spec(196).replace('"0"', '"renamed"')
        with patch.object(verify, "source", side_effect=[old, current, old, current, spec(0), spec(0)]):
            with self.assertRaisesRegex(ValueError, "step coverage"):
                verify.coverage()

    def test_diagnostics(self):
        name = "InstrumentComponents.Visa"
        expected = (verify.ROOT / "diagnostics" / (name + ".txt")).read_text().splitlines()
        title = f"API compatibility errors between 'legacy/{name}.dll' (left) and 'preview/{name}.dll' (right):"
        end = ("API breaking changes found. If those are intentional, the APICompat suppression "
               "file can be updated by specifying the '--generate-suppression-file' parameter.")
        output = "\n".join([title, *expected, end])
        verify.diagnostics(name, 1, output, expected)
        for code, changed in [
            (0, output), (2, output), (1, output.replace("Create()", "Create(int)")),
            (1, output.replace(expected[0], "")), (1, output.replace(end, expected[0] + "\n" + end)),
            (1, "warning unresolved dependency\n" + output),
            (1, output.replace(end, "CP1002: Assembly reference missing\n" + end)),
        ]:
            with self.subTest(code=code, changed=changed), self.assertRaises(ValueError):
                verify.diagnostics(name, code, changed, expected)

    def test_compile_failure(self):
        source = Path("/tmp/example (old)/preview/Attach.cs")
        output = f"""{source}(6,76): error CS1061: 'DmmInstrument' missing 'AttachSession'
{source}(7,50): error CS7036: missing 'provider' for 'OpenTapVisa.Register(IOpenTapDeviceProvider)'
    0 Warning(s)
    2 Error(s)
"""
        verify.rejected_legacy(1, output + output, source)
        for code, changed in [
            (0, output), (1, ""), (1, output.replace("AttachSession", "Other")),
            (1, output.replace("CS7036", "CS0001")),
            (1, output.replace("Attach.cs", "OtherAttach.cs")),
            (1, output.replace("preview/", "other/")),
            (1, output.replace("DmmInstrument", "object")),
            (1, output.replace("provider", "other")),
            (1, "bad.cs: error CS0001: unrelated\n" + output),
        ]:
            with self.subTest(code=code, changed=changed), self.assertRaises(ValueError):
                verify.rejected_legacy(code, changed, source)


if __name__ == "__main__":
    unittest.main()
