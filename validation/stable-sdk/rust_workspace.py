"""Check and test the staged stable workspace against the SDK producer receipt."""
import argparse
import json
import os
from pathlib import Path
import re
import runpy
import subprocess
import tarfile
import tomllib

from rehearse import ROOT, sha, stage

execute = runpy.run_path(str(ROOT / "tools/qualification_logs.py"))["execute_logged"]
HELPERS = {"instrument-" + name for name in ("io", "analysis", "workflows")}
EXPECTED = {name: "0.1.0" if name in HELPERS else "0.4.0" for name in HELPERS | {
    "instrument-api", "instrument-components", "instrument-core", "instrument-runtime",
    "instrument-scpi", "instrument-testkit", "instrument-visa",
}}


def validate(source, candidate, revision):
    substitutions = stage(source)
    if candidate != dict(base=revision, substitutions=substitutions):
        raise ValueError("Producer candidate differs from staged source")
    lock = tomllib.loads((source / "Cargo.lock").read_text(encoding="utf-8"))
    rows = [p for p in lock["package"] if p["name"].startswith("instrument-")]
    if (len(rows) != len(EXPECTED) or any("source" in row for row in rows)
            or {p["name"]: p["version"] for p in rows} != EXPECTED):
        raise ValueError("Unexpected workspace lock inventory")


def passed(text):
    summaries = [line for line in text.splitlines() if line.startswith("test result:")]
    count = 0
    for line in summaries:
        match = re.fullmatch(
            r"test result: ok\. ([0-9]+) passed; 0 failed; 0 ignored; 0 measured; 0 filtered out; finished in [0-9]+[.][0-9]+s",
            line,
        )
        if not match:
            raise ValueError("Unexpected test summary: " + line)
        count += int(match[1])
    if not count:
        raise ValueError("No passing tests")
    return count


def run(candidate_file, out):
    if ROOT in out.parents or out.exists():
        raise ValueError("Use a fresh directory outside the checkout")
    out.mkdir(parents=True)
    revision = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=ROOT, text=True).strip()
    source = out / "source"
    archive = out / "source.tar"
    subprocess.run(["git", "archive", "--format=tar", "-o", archive, revision], cwd=ROOT, check=True)
    with tarfile.open(archive) as tar:
        tar.extractall(source, filter="data")
    archive.unlink()
    receipt = out / "candidate.json"
    receipt.write_bytes(candidate_file.read_bytes())
    validate(source, json.loads(receipt.read_bytes()), revision)
    lock = out / "Cargo.lock"
    lock.write_bytes((source / lock.name).read_bytes())
    env = dict(os.environ, CARGO_TARGET_DIR=str(out / "target"), CARGO_TERM_COLOR="never")
    records = []

    def phase(name, *command):
        row = execute(name, command, cwd=source, env=env, output=out)
        records.append(row)
        (out / "execution.json").write_text(json.dumps(records, indent=2) + "\n")
        if row["exitCode"]:
            raise RuntimeError("Failed " + name + ", see " + row["log"])
        return (out / row["log"]).read_text(encoding="utf-8")

    counts = {}
    for version in ("1.85.0", "1.93.0"):
        tool = "+" + version
        compiler = phase("rustc-" + version, "rustc", tool, "-vV")
        if "release: " + version not in compiler.splitlines():
            raise ValueError("Unexpected Rust compiler")
        if version == "1.93.0":
            phase("workspace", "cargo", tool, "check", "--locked", "--workspace",
                  "--all-targets", "--all-features")
        else:
            for mode in ("no-default-features", "all-features"):
                counts[mode] = passed(phase(mode, "cargo", tool, "test", "--locked",
                                            "--workspace", "--exclude", "instrument-visa", "--" + mode))
    if sha(source / lock.name) != sha(lock):
        raise ValueError("Workspace lock changed")
    proof = dict(sourceCommit=revision, candidateSha256=sha(receipt), lockSha256=sha(lock),
                 executionSha256=sha(out / "execution.json"), packages=EXPECTED, passed=counts,
                 hardwareValidated=False, linkedVisaTested=False)
    (out / "proof.json").write_text(json.dumps(proof, indent=2) + "\n")
    print(json.dumps(counts))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("candidate", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    run(args.candidate, args.output.resolve())
