"""Check public install instructions offline, independently of candidate versions.

After verifying both registries and release tags, update spec/published-install.json
and the current guides together. Keep earlier release guides and migration inputs.
"""
import json
import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
SITE = "docs-site/docs/"
GUIDE = SITE + "getting-started.md"
REPO = "https://github.com/josh-hemphill/instrument-components"
VENDORS = ("keysight", "keithley", "rigol", "siglent", "tektronix")
VERSION = r"\d+\.\d+\.\d+(?:-(?:alpha|beta|rc)\.\d+)?"


def check(root=ROOT):
    pins = json.loads((root / "spec/published-install.json").read_text(encoding="utf8"))
    sdk, helpers = pins["sdk"], pins["helpers"]
    if not all(re.fullmatch(VERSION, pin) for pin in (sdk, helpers)):
        raise ValueError("Invalid release version in spec/published-install.json")
    handoff = f"releases/{sdk}/INTEGRATION.md"
    commands = [
        f"cargo add instrument-components@={sdk} --no-default-features",
        f"cargo add instrument-driver-keysight@={sdk}",
        f'dotnet add package InstrumentComponents --version "[{sdk}]"',
        f'dotnet add package InstrumentComponents.Drivers.Keysight --version "[{sdk}]"',
    ]
    required = {
        "README.md": [
            f"**{sdk}** is the published", f"published at **{helpers}**", f"](docs/{handoff})",
            "[GPIB framing changes](docs/visa-session-framing.md) made after this release",
            f"]({REPO}/releases/tag/v{sdk})",
            f"]({REPO}/releases/tag/driver-sdk-v{sdk})",
        ],
        GUIDE: [
            f"published **{sdk}** facade", f"published at **{helpers}**",
            "exact versions in the installation commands above",
            f"]({REPO}/blob/v{sdk}/docs/{handoff})",
            f"]({REPO}/tree/v{sdk}/validation/public-preview)",
            *(f"]({REPO}-{vendor}/tree/driver-v{sdk})" for vendor in VENDORS),
        ],
        SITE + "index.md": [f"**{sdk}**"],
        SITE + "initial-testing.md": [f"targets the published `{sdk}` release"],
        "docs/implementer-helpers.md": [f"**{sdk}**", f"**{helpers}**", f"]({handoff})"],
        "docs/" + handoff: [f"`{sdk}`", f"`{helpers}`"],
    }
    errors = []
    for path, tokens in required.items():
        text = (root / path).read_text(encoding="utf8")
        for token in tokens:
            if token not in text:
                errors.append(f"{path}: missing {token}")
        if path == GUIDE:
            actual = [line.strip() for line in text.splitlines()
                      if line.strip().startswith(("cargo add ", "dotnet add "))]
            if actual != commands:
                errors.append(f"{path}: expected install commands {commands}")
        if path.startswith("docs/releases/"):
            continue  # Immutable handoff links back to earlier releases.
        for number, line in enumerate(text.splitlines(), 1):
            if path == GUIDE:
                line = line.replace("--upgrade-from 0.2.0-alpha.1", "")
            if path == SITE + "initial-testing.md":
                if "targets the published" not in line:
                    continue  # Retain historical observations about the original preview.
                line = line.replace("**0.2.0-alpha.1**", "").replace("`0.2.0-alpha.1`", "")
            if path == "README.md" and line.startswith("- [Historical stable "):
                continue
            for version in re.findall(VERSION, line):
                if version not in (sdk, helpers):
                    errors.append(f"{path}:{number}: unexpected version {version}")
            if re.search(r"(?<!-)\b(?:alpha|beta|rc)\.\d+\b", line, re.I):
                errors.append(f"{path}:{number}: use the full release version")
    return errors


if __name__ == "__main__":
    problems = check()
    if problems:
        raise SystemExit("\n".join(problems))
