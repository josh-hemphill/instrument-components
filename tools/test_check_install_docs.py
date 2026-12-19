"""Offline regression tests for the checked-in installation instructions."""
import json
import shutil
import tempfile
import unittest
from pathlib import Path

from check_install_docs import GUIDE, ROOT, SITE, VENDORS, check


class InstallDocsTest(unittest.TestCase):
    def test_current_and_historical_references(self):
        self.assertEqual(check(), [])

    def test_mutations(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            pins = json.loads((ROOT / "spec/published-install.json").read_text())
            sdk, helpers = pins["sdk"], pins["helpers"]
            for path in ["README.md", GUIDE, SITE + "index.md", SITE + "initial-testing.md",
                         "spec/published-install.json", "docs/implementer-helpers.md",
                         f"docs/releases/{sdk}/INTEGRATION.md"]:
                (root / path).parent.mkdir(parents=True, exist_ok=True)
                shutil.copyfile(ROOT / path, root / path)
            self.assertEqual(check(root), [])
            guide = (root / GUIDE).read_text(encoding="utf8")
            swapped = (guide.replace("-keysight/tree", "-temporary/tree")
                       .replace("-tektronix/tree", "-keysight/tree")
                       .replace("-temporary/tree", "-tektronix/tree"))
            self.assertNotEqual(guide, swapped)
            for path, old, new in [
                (GUIDE, guide, swapped),
                (SITE + "index.md", "getting-started.md", "missing.md"),
                (SITE + "initial-testing.md", "#run-without-hardware", "#wrong"),
                ("README.md", f"**{sdk}**", "**0.4.0-alpha.3**"),
                (GUIDE, f"**{sdk}**", ""),
                (SITE + "index.md", f"**{sdk}**", ""),
                (SITE + "initial-testing.md", f"`{sdk}`", "`0.4.0-alpha.3`"),
                ("docs/implementer-helpers.md", f"**{helpers}**", ""),
                ("README.md", "made after this release", "included in this release"),
                ("README.md", "getting-started.md", "missing.md"),
                (GUIDE, "## Install the public preview",
                 f"## Install the public preview\n{sdk} includes the GPIB framing changes."),
                (GUIDE, "## Install the public preview",
                 f"## Install the public preview\n\n{sdk} includes the GPIB\nframing changes."),
                (GUIDE, "## Install the public preview",
                 f"## Install the public preview\n\n{sdk} includes VISA session framing."),
                (GUIDE, "## Install the public preview",
                 "## Install the public preview\n\n[Details](docs/visa-session-framing.md)"),
                (GUIDE, "[Keysight]", "[Tektronix]"),
                (SITE + "initial-testing.md", "## Choosing a real connection",
                 "## Choosing a real connection\nInstall 0.4.0-alpha.3"),
                ("README.md", "driver-sdk-v", "wrong-v"),
                ("README.md", "releases/tag/v", "releases/tag/broken-v"),
                (GUIDE, f"**{helpers}**", "**0.1.0-alpha.1**"),
                (GUIDE, "```sh", "```text"),
                (GUIDE, "cargo add instrument-components", "cargo add instrument-core"),
                (GUIDE, "dotnet add package InstrumentComponents ", ""),
                (GUIDE, "exact versions", "exact alpha.3 versions"),
                (GUIDE, "validation/public-preview", "validation/wrong"),
                (GUIDE, "INTEGRATION.md", "wrong.md"),
                *((GUIDE, f"{name}/tree/driver-v", f"{name}/tree/v") for name in VENDORS),
            ]:
                with self.subTest(path=path, token=old[:50], replacement=new[:100]):
                    target = root / path
                    text = target.read_text(encoding="utf8")
                    self.assertIn(old, text)
                    target.write_text(text.replace(old, new, 1), encoding="utf8")
                    try:
                        self.assertTrue(any(path in error for error in check(root)))
                    finally:
                        target.write_text(text, encoding="utf8")


if __name__ == "__main__":
    unittest.main()
