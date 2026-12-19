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
    history = f"[Historical stable v0.1.1 source README]({REPO}/blob/v0.1.1/README.md)"
    framing = ("The default branch also includes [GPIB framing changes]"
               "(docs/visa-session-framing.md) made after this release.")
    required = {
        "README.md": [
            f"**{sdk}** is the published", f"published at **{helpers}**", f"[integration guide](docs/{handoff})",
            history, framing,
            "[Install and run the public preview](docs-site/docs/getting-started.md)",
            f"[Main prerelease]({REPO}/releases/tag/v{sdk})",
            f"[SDK and helpers prerelease]({REPO}/releases/tag/driver-sdk-v{sdk})",
        ],
        GUIDE: [
            f"published **{sdk}** facade", f"published at **{helpers}**",
            "exact versions in the installation commands above",
            f"[integration guide]({REPO}/blob/v{sdk}/docs/{handoff})",
            f"[public-package example]({REPO}/tree/v{sdk}/validation/public-preview)",
            *(f"[{vendor.title()}]({REPO}-{vendor}/tree/driver-v{sdk})" for vendor in VENDORS),
        ],
        SITE + "index.md": [f"published **{sdk}** preview", "[Getting started](getting-started.md)"],
        SITE + "initial-testing.md": [
            "[current hardware-free example](getting-started.md#run-without-hardware)",
            f"targets the published `{sdk}` release",
        ],
        "docs/implementer-helpers.md": [f"**{sdk}** SDK", f"published as **{helpers}**", f"[integration guide]({handoff})"],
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
            blocks = re.findall(r"^```sh\n(.*?)^```$", text, re.M | re.S)
            if (actual != commands or len(blocks) < 2
                    or blocks[0].splitlines() != commands[:2]
                    or blocks[1].splitlines() != commands[2:]):
                errors.append(f"{path}: expected install commands {commands}")
        if path.startswith("docs/releases/"):
            continue  # Immutable handoff links back to earlier releases.
        # A Markdown soft break renders as whitespace within the same paragraph.
        prose = text.replace(framing, "") if path == "README.md" else text
        for paragraph in re.split(r"\n[ \t]*\n", prose):
            words = " ".join(paragraph.lower().split())
            gpib = "gpib" in words and re.search(r"\bfram(?:e[ds]?|ing)\b", words)
            visa = re.search(r"\bvisa[ -](?:session[ -])?framing\b", words)
            if gpib or visa:
                errors.append(f"{path}: keep GPIB/VISA framing notes in the source-only guide")
        for number, line in enumerate(text.splitlines(), 1):
            if path == GUIDE:
                line = line.replace("--upgrade-from 0.2.0-alpha.1", "")
            if path == SITE + "initial-testing.md":
                line = line.replace("Published alpha.1 byte-stream helpers", "")
                line = line.replace("historical findings in **0.2.0-alpha.1**", "")
                line = line.replace("edge cases in `0.2.0-alpha.1`:", "")
                line = line.replace("Published `0.2.0-alpha.1` archives", "")
            if path == "README.md":
                line = line.replace(history, "")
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
