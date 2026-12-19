"""Reproduce the published Linux Rust API comparisons in docs/rust-api-baseline.md."""
import argparse
import difflib
import hashlib
import io
import itertools
import json
import os
import platform
from pathlib import Path
import re
import subprocess
import tarfile
import tomllib
import urllib.request

MANIFEST = Path(__file__).resolve().parents[1] / "spec/rust-api-baseline.json"
HELPERS = {"instrument-io", "instrument-analysis", "instrument-workflows"}
LEGACY = {"instrument-components", "instrument-core", "instrument-visa"}
DRIVERS = {"instrument-driver-" + v for v in ("keithley", "keysight", "rigol", "siglent", "tektronix")}
PACKAGES = HELPERS | LEGACY | DRIVERS | {"instrument-api", "instrument-runtime",
                                        "instrument-testkit", "instrument-scpi"}
PREVIEW = ("0.4.0-alpha.3", "0.4.0-alpha.4")
EXPECTED = {
    ("instrument-api", PREVIEW[0]): {"enum_variant_added"},
    ("instrument-components", "0.1.1"): {
        "enum_missing", "inherent_method_missing", "module_missing", "struct_missing"},
    ("instrument-core", "0.1.1"): {
        "constructible_struct_adds_field", "function_missing", "inherent_method_missing",
        "module_missing", "pub_module_level_const_missing", "pub_static_missing", "struct_missing"},
}


def versions(name):
    if name in HELPERS:
        return ("0.1.0-alpha.1", "0.1.0-alpha.2")
    return ("0.1.1", *PREVIEW) if name in LEGACY else PREVIEW


def matrix(pins):
    if set(pins) != PACKAGES:
        raise ValueError("Expected exactly the 15 published crates")
    for name in sorted(pins):
        if set(pins[name]) != set(versions(name)):
            raise ValueError(f"Unexpected version inventory for {name}")
        for old in versions(name)[:-1]:
            features = ["async"]
            if name == "instrument-visa":
                features = ["cross-compile", "tokio"]
                if old != "0.1.1":
                    features.append("driver-sdk")
            elif name == "instrument-core":
                features.append("record")
            elif name == "instrument-analysis" or (name == "instrument-components" and old == "0.1.1"):
                features = []
            for count in range(len(features) + 1):
                for subset in itertools.combinations(features, count):
                    yield name, old, versions(name)[-1], ",".join(sorted(subset)) or "default"


def unpack(output, name, version, digest):
    stem = f"{name}-{version}"
    with urllib.request.urlopen(f"https://static.crates.io/crates/{name}/{stem}.crate", timeout=60) as response:
        data = response.read()
    if hashlib.sha256(data).hexdigest() != digest:
        raise ValueError(f"Archive checksum mismatch for {stem}")
    with tarfile.open(fileobj=io.BytesIO(data)) as archive:
        archive.extractall(output, filter="data")
    path = output / stem
    package = tomllib.loads((path / "Cargo.toml").read_text())["package"]
    if (package["name"], package["version"]) != (name, version):
        raise ValueError(f"Wrong archive identity for {stem}")
    return path


def run(cmd, cwd, log, expected=0):
    with log.open("w") as stream:
        result = subprocess.run(cmd, cwd=cwd, stdout=stream, stderr=subprocess.STDOUT)
    if result.returncode != expected:
        raise RuntimeError(f"Unexpected exit {result.returncode} for {cmd}, see {log}")
    return log.read_text()


def extract(output, source, feature):
    prefix = f"{source.name}_{feature}"
    manifest = tomllib.loads((source / "Cargo.toml").read_text())
    lib = manifest["lib"]["name"]
    target = output / "target"
    cmd = ["cargo", "rustdoc", "--locked", "--lib", "--target-dir", target]
    if feature != "default":
        cmd.extend(["--features", feature])
    doc = target / "doc" / f"{lib}.json"
    doc.unlink(missing_ok=True)
    run([*cmd, "--", "-Z", "unstable-options", "--output-format", "json"],
        source, output / f"{prefix}.build")
    info = json.loads(doc.read_bytes())
    if info["crate_version"] != manifest["package"]["version"] or info["index"][str(info["root"])]["name"] != lib:
        raise ValueError(f"Wrong rustdoc identity for {prefix}")
    saved = output / f"{prefix}.json"
    saved.write_bytes(doc.read_bytes())
    with (output / f"{prefix}.stderr").open("w") as diagnostics:
        result = subprocess.run(["cargo", "public-api", "--rustdoc-json", saved],
                                cwd=output, check=True, stdout=subprocess.PIPE,
                                stderr=diagnostics, text=True)
    lines = listing(result.stdout, lib)
    (output / f"{prefix}.txt").write_text(result.stdout)
    return saved, lines


def listing(text, lib):
    lines = text.splitlines(keepends=True)
    if not lines or lines[0].rstrip() != f"pub mod {lib}":
        raise ValueError(f"Missing public API root for {lib}")
    return lines


def verify_report(report, expected):
    failures = re.findall(r"^--- failure (\w+):", report, re.M)
    summary = re.search(r"Checked .*? (\d+) checks: (\d+) pass(?:, (\d+) fail)?", report)
    finished = re.search(r"^ *Finished \[ *\d+(?:\.\d+)?s\] <unknown>\n?\Z", report, re.M)
    if (not finished or not summary or int(summary[1]) != 208 or int(summary[2]) != 208 - len(expected)
            or int(summary[3] or 0) != len(expected)
            or sorted(failures) != sorted(expected)):
        raise ValueError(f"Incomplete or unexpected diagnostics: {failures}, expected {sorted(expected)}")
    if "enum_variant_added" in expected:
        if set(re.findall(r"^  variant (\S+)", report, re.M)) != {"Unit:Dbv", "Unit:SpectrumLogAmplitude"}:
            raise ValueError("Unexpected Unit variant findings")


def witness(output, sources):
    consumer = output / "consumer"
    consumer.mkdir()
    (consumer / "lib.rs").write_text("""use instrument_api::catalog::Unit;
pub fn check_unit(unit: Unit) {
    use Unit::*;
    match unit {
        Volt | Ampere | Ohm | Celsius | Kelvin | Temperature | Hertz | Second |
        Watt | Dbm | Count | Unknown | ConfiguredDmm | ConfiguredPower |
        Percent | PowerLineCycle | Division => (),
    }
}
""")
    for version in PREVIEW:
        source = sources["instrument-api", version]
        (consumer / "Cargo.toml").write_text(f"""[package]
name = "unit-consumer"
version = "0.0.0"
edition = "2021"
[lib]
path = "lib.rs"
[dependencies]
instrument-api = {{path = "../{source.name}"}}
""")
        log = run(["cargo", "check", "--offline"], consumer, consumer / f"{version}.log",
                  expected=0 if version == PREVIEW[0] else 101)
    verify_witness(log)


def verify_witness(log):
    if (re.findall(r"^error\[(E\d+)\]", log, re.M) != ["E0004"]
            or not all(token in log for token in ("Unit::Dbv", "Unit::SpectrumLogAmplitude"))):
        raise ValueError("Exhaustive consumer did not fail for both expected variants")


def audit(output):
    output.mkdir(parents=True, exist_ok=False)
    for tool in ("rustc", "rustdoc"):
        os.environ[tool.upper()] = subprocess.check_output(
            ["rustup", "which", "--toolchain", "nightly", tool], text=True).strip()
    os.environ["RUSTUP_TOOLCHAIN"] = "stable"
    os.environ["CARGO_TERM_COLOR"] = "never"
    if (platform.system(), platform.machine()) != ("Linux", "x86_64") or os.getenv("CARGO_BUILD_TARGET"):
        raise ValueError("Run on native Linux x86_64 without a Cargo target override")
    tools = {}
    for tool in ("cargo", os.environ["RUSTC"], os.environ["RUSTDOC"]):
        tools[Path(tool).name] = subprocess.check_output([tool, "-Vv"], text=True).strip()
    for cmd, version in [(["cargo", "public-api"], "0.53.0"), (["cargo", "semver-checks"], "0.52.0")]:
        actual = subprocess.check_output([*cmd, "--version"], text=True).strip()
        tools[cmd[1]] = actual
        if actual.split()[-1] != version:
            raise ValueError(f"Expected {cmd} {version}, got {actual}")
    (output / "tools.json").write_text(json.dumps(tools, indent=2) + "\n")
    pins = json.loads(MANIFEST.read_text())
    cases = list(matrix(pins))
    if len(cases) != 46 or len(set(cases)) != 46:
        raise ValueError("Incomplete comparison matrix")
    sources = {(name, v): unpack(output, name, v, digest)
               for name, releases in pins.items() for v, digest in releases.items()}
    witness(output, sources)
    apis = {}
    rows = []
    for name, old, new, features in cases:
        for v in (old, new):
            key = name, v, features
            if key not in apis:
                apis[key] = extract(output, sources[name, v], features)
        before, after = apis[name, old, features], apis[name, new, features]
        stem = f"{name}-{old}_{features}"
        delta = "".join(difflib.unified_diff(before[1], after[1], fromfile=old, tofile=new))
        (output / f"{stem}.diff").write_text(delta)
        expected = EXPECTED.get((name, old), set())
        report = run(["cargo", "semver-checks", "--baseline-rustdoc", before[0],
                      "--current-rustdoc", after[0], "--release-type", "minor"],
                     output, output / f"{stem}.semver", expected=100 if expected else 0)
        verify_report(report, expected)
        rows.append(dict(crate=name, baseline=old, current=new, features=features,
                         findings=sorted(expected), changed=bool(delta)))
        print(stem, sorted(expected) or "clean", flush=True)
    (output / "report.json").write_text(json.dumps(rows, indent=2) + "\n")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path, help="new directory outside any Cargo workspace")
    audit(parser.parse_args().output.resolve())
