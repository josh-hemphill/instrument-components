"""Exercise each vendor's standalone Rust proof against the stable producer registry."""
import argparse
import json
import os
from pathlib import Path
import shutil
import tomllib

from composition import COUNTS, execute_logged
from consume import verify
from produce import ROOT, VENDORS, sha


def packages(vendor):
    return {"instrument-" + n for n in ("api", "runtime", "scpi", "testkit", "driver-" + vendor)}


def bindings(lock, vendor, hashes):
    expected = packages(vendor)
    result = {}
    for row in tomllib.loads(lock.read_text())["package"]:
        name = row["name"]
        if not name.startswith("instrument-"):
            continue
        if (name not in expected or row["version"] != "0.4.0"
                or row.get("source") != "registry+https://github.com/rust-lang/crates.io-index"
                or row.get("checksum") != hashes[name]):
            raise ValueError("Unexpected vendor binding: " + name)
        expected.remove(name)
        result[name] = hashes[name]
    if expected:
        raise ValueError("Missing vendor bindings")
    return result


def check_output(text, vendor):
    name = vendor.title()
    marker = (f"PASS {name} package: {COUNTS[name]} independent cases; "
              "exact traffic, values, units, errors and resource lifetime")
    if [line for line in text.splitlines() if line.startswith("PASS ") and " independent cases" in line] != [marker]:
        raise ValueError("Unexpected package result for " + name)


def run(work, revision, out):
    work, out = work.resolve(), out.resolve()
    if out.exists() or ROOT in out.parents:
        raise ValueError("Use a fresh directory outside the checkout")
    payload = work / "payload"
    hashes = verify(payload, revision)
    home = out / "home"
    home.mkdir(parents=True)
    registry = json.dumps(str(payload / "cargo-registry"), ensure_ascii=False)
    (home / "config.toml").write_text(
        '[source.crates-io]\nreplace-with="local"\n[source.local]\ndirectory=' + registry + '\n')
    env = dict(os.environ, CARGO_HOME=str(home), CARGO_TARGET_DIR=str(out / "target"),
               CARGO_TERM_COLOR="never")
    logs = out / "logs"
    logs.mkdir()
    records = []
    results = {}
    for vendor, commit in VENDORS.items():
        source = work / vendor
        app = out / vendor / "validation/rust"
        shutil.copytree(source / "validation/rust", app)
        shutil.copytree(source / "generated", out / vendor / "generated")
        manifest = app / "Cargo.toml"
        lock = app / "Cargo.lock"
        data = manifest.read_bytes()
        deps = tomllib.loads(data.decode())["dependencies"]
        if (lock.exists() or data.count(b"=0.4.0-alpha.4") != 5
                or {k: v for k, v in deps.items() if k.startswith("instrument-")}
                != dict.fromkeys(packages(vendor), "=0.4.0-alpha.4")):
            raise ValueError("Unexpected proof pins or existing lock for " + vendor)
        manifest.write_bytes(data.replace(b"=0.4.0-alpha.4", b"=0.4.0"))

        def phase(mode, *args):
            row = execute_logged(vendor + "-" + mode, ["cargo", "+1.85.0", *args],
                                 cwd=app, env=env, output=logs)
            records.append(row)
            (out / "execution.json").write_text(json.dumps(records, indent=2) + "\n")
            if row["exitCode"]:
                raise RuntimeError("Failed " + row["name"])
            return (logs / row["log"]).read_text()

        phase("lock", "generate-lockfile", "--offline")
        bound = bindings(lock, vendor, hashes)
        digest = sha(lock)
        for mode, flags in (("default", []), ("async", ["--features", "async"])):
            check_output(phase(mode, "run", "--release", "--frozen", *flags), vendor)
            if sha(lock) != digest:
                raise ValueError("Changed vendor lock")
        results[vendor] = dict(commit=commit, bindings=bound, lockSha256=digest,
                               manifestSha256=sha(manifest), casesPerMode=COUNTS[vendor.title()])
    proof = dict(sourceCommit=revision, synthetic=True, hardwareValidated=False, vendors=results,
                 inventorySha256=sha(payload / "manifest.json"), executionSha256=sha(out / "execution.json"))
    (out / "proof.json").write_text(json.dumps(proof, indent=2) + "\n")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("work", type=Path)
    parser.add_argument("revision")
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    run(args.work, args.revision, args.output)
