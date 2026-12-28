"""Run the existing sibling source proof at the package rehearsal pins."""
import json
import os
import re
import subprocess
import sys
from pathlib import Path

from produce import ROOT, VENDORS
from vendor_rust import check_output as rust_result
from vendor_aot import check_output as native_result


def head(repo):
    return subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=repo, text=True).strip()


def align(repo, version):
    """Point a disposable checkout's exact SDK pins at the SDK under test.

    Drivers pin one exact SDK version, so sources pinned before the SDK advanced
    would otherwise resolve the published SDK instead of this checkout. Only
    declarations change. Returns the version the pinned driver declared.
    """
    declared = json.loads((repo / "driver-package.json").read_text(encoding="utf-8"))["version"]
    if declared == version:
        return declared
    old, new = declared.encode(), version.encode()
    # One Rust driver/SDK pin set per manifest, and one managed pin per project.
    files = [repo / "driver-package.json", repo / "Cargo.toml", repo / "validation/rust/Cargo.toml",
             *sorted((repo / "dotnet").glob("*/*.csproj")), repo / "validation/dotnet/DriverProof.csproj"]
    for path in files:
        data = path.read_bytes()
        found = data.count(old)
        if not found or path.name == "Cargo.toml" and found != 5:
            raise ValueError("Unexpected version pins: " + str(path))
        path.write_bytes(data.replace(old, new))
    return declared


def verify_results(out):
    for name in VENDORS:
        prefix = f"instrument-driver-{name}-"
        for mode in ("default", "async", "aot-execute"):
            path = out / (prefix + mode + ".log")
            text = path.read_text(encoding="utf-8", errors="replace")
            if mode == "aot-execute":
                native_result(text, name.title())
            else:
                rust_result(text, name)


def main():
    temp = Path(os.environ["RUNNER_TEMP"])
    sdk = head(ROOT)
    if sdk != os.environ["GITHUB_SHA"] or set(VENDORS) != {"keithley", "keysight", "rigol", "siglent", "tektronix"}:
        raise ValueError("Unexpected SDK or vendor set")
    if not all(re.fullmatch("[0-9a-f]{40}", sha) for sha in [sdk, *VENDORS.values()]):
        raise ValueError("Expected exact commits")
    if (temp / "pins.json").exists() or (temp / "src-proof").exists():
        raise ValueError("Existing source evidence")
    (temp / "siblings").mkdir()
    args = []
    actual = {}
    for name, revision in VENDORS.items():
        repo = temp / "siblings" / name
        url = f"https://github.com/josh-hemphill/instrument-components-{name}.git"
        subprocess.run(["git", "init", "-q", repo], check=True)
        subprocess.run(["git", "fetch", "--depth=1", url, revision], cwd=repo, check=True)
        subprocess.run(["git", "checkout", "--detach", revision], cwd=repo, check=True)
        actual[name] = head(repo)
        args.extend(["--repository", repo])
    if actual != VENDORS:
        raise ValueError("Unexpected driver revision")
    framework = os.environ["FRAMEWORK"]
    version = json.loads((ROOT / "spec/driver-sdk-release.json").read_text(encoding="utf-8"))["version"]
    declared = {name: align(temp / "siblings" / name, version) for name in VENDORS}
    record = dict(sdk=sdk, sdkVersion=version, vendors=actual, vendorDeclaredVersions=declared,
                  framework=framework, hardwareValidated=False)
    (temp / "pins.json").write_text(json.dumps(record, indent=2))
    out = temp / "src-proof"
    subprocess.run([sys.executable, "-B", ROOT / "tools/validate-sibling-source.py",
                    "--framework", framework, "--output", out, *args], check=True)
    verify_results(out)
    (out / "passed.json").write_text(json.dumps(record, indent=2))


if __name__ == "__main__":
    main()
