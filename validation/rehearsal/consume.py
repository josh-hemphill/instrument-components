"""Verify a trusted same-run bundle and run the package-only example."""

import argparse
import json
import os
from pathlib import Path
import shutil
import runpy
import subprocess
import sys
import tarfile

from produce import ROOT, VENDORS, inventory, nuget_config, run, sha


def verify(payload, revision):
    manifest = json.loads((payload / "manifest.json").read_text())
    feed = payload / "packages"
    expected = inventory()
    if sorted(p.name for p in feed.iterdir()) != sorted(expected.values()):
        raise ValueError("Unexpected package inventory")
    hashes = {name: sha(feed / f) for name, f in expected.items()}
    if (
        manifest != dict(synthetic=True, sdk=revision, vendors=VENDORS, packages=hashes)
        or manifest["synthetic"] is not True
    ):
        raise ValueError("Candidate sources or package hashes differ")
    original_crate = runpy.run_path(str(ROOT / "tools/validate-driver-cohort.py"))[
        "original_crate"
    ]
    for name, filename in expected.items():
        if not filename.endswith(".crate"):
            continue
        directory = payload / "cargo-registry" / Path(filename).stem
        files = original_crate(feed / filename)
        extracted = {
            p.relative_to(directory).as_posix(): sha(p)
            for p in directory.rglob("*")
            if p.is_file() and p.name != ".cargo-checksum.json"
        }
        if files != extracted or json.loads(
            (directory / ".cargo-checksum.json").read_text()
        ) != dict(files=files, package=hashes[name]):
            raise ValueError("Cargo source differs: " + name)
    return hashes


def verify_proof(proof, hashes, framework, revision):
    if (
        proof["mode"] != "candidate-development-feed"
        or proof["framework"] != framework
        or proof["helperSourceCommit"] != revision
        or proof["hardwareAccessed"] is not False
        or proof["nativeExecuted"] is not True
    ):
        raise ValueError("Wrong execution evidence")
    required = {
        "Cargo": {
            "instrument-" + n
            for n in (
                "components",
                "api",
                "runtime",
                "scpi",
                "testkit",
                "driver-keysight",
            )
        },
        "NuGet": {
            "InstrumentComponents" + n
            for n in (
                "",
                ".Abstractions",
                ".Runtime",
                ".Scpi",
                ".TestKit",
                ".Drivers.Keysight",
            )
        },
    }
    for row in proof["packages"]:
        eco = row["ecosystem"]
        name = row["name"]
        if eco not in required or name not in required[eco]:
            raise ValueError("Unexpected or duplicate consumer package")
        required[eco].remove(name)
        digest = row["sha256" if eco == "NuGet" else "candidateArchiveSha256"]
        if row["version"] != "0.4.0" or digest != hashes[name]:
            raise ValueError("Consumer package differs: " + name)
    if any(required.values()):
        raise ValueError("Missing consumer package")


def consume(bundle, digest, work, framework, stable=None):
    if sha(bundle) != digest:
        raise ValueError("Bundle digest mismatch")
    work.mkdir()
    with tarfile.open(bundle) as t:
        t.extractall(work, filter="data")
    payload = work / "payload"
    revision = subprocess.check_output(
        ["git", "rev-parse", "HEAD"], cwd=ROOT, text=True
    ).strip()
    hashes = verify(payload, revision)
    if stable:
        from stable_inputs import read, verify_shared

        verify_shared(read(payload / "shared.json"), hashes, revision, *stable)
    elif (payload / "shared.json").exists():
        raise ValueError("Stable bundle requires SDK and root digests")
    nuget_config(payload / "NuGet.Config", payload / "packages")
    # The existing proof helper requires clean Git inputs. Only the disposable
    # sample is committed locally, never a release branch or tag.
    sample = payload / "sample"
    run(sample, "git", "init", "-q")
    run(sample, "git", "-c", "core.autocrlf=false", "add", ".")
    run(
        sample,
        "git",
        "-c",
        "user.name=Rehearsal",
        "-c",
        "user.email=rehearsal@localhost",
        "-c",
        "commit.gpgsign=false",
        "commit",
        "-qm",
        "Synthetic consumer",
    )
    out = work / "proof"
    run(
        ROOT,
        sys.executable,
        ROOT / "tools/validate-public-preview.py",
        "--source-root",
        sample,
        "--feeds",
        payload,
        "--framework",
        framework,
        "--output",
        out,
    )
    proof = json.loads((out / "proof.json").read_text())
    verify_proof(proof, hashes, framework, revision)
    binary = out / "native" / ("Preview.exe" if os.name == "nt" else "Preview")
    for key, path in {
        "nativeSha256": binary,
        "helperSha256": ROOT / "tools/validate-public-preview.py",
        "loggerSha256": ROOT / "tools/qualification_logs.py",
    }.items():
        if proof[key] != sha(path):
            raise ValueError("Execution hash differs: " + key)
    shutil.copy2(payload / "manifest.json", out / "manifest.json")
    if stable:
        shutil.copy2(payload / "shared.json", out / "shared.json")
    (out / "bundle.sha256").write_bytes(digest.encode("ascii") + b"\n")
    from composition import compose

    compose(payload, work / "all", framework, hashes, digest, revision)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("bundle", type=Path)
    parser.add_argument("digest")
    parser.add_argument("work", type=Path)
    parser.add_argument("framework", choices=["net8.0", "net10.0"])
    parser.add_argument("--stable", nargs=2, metavar=("SDK_DIGEST", "ROOT_DIGEST"))
    args = parser.parse_args()
    consume(args.bundle, args.digest, args.work.resolve(), args.framework, args.stable)
