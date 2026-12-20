"""Run each driver's standalone Native AOT proof against a trusted stable bundle."""
import argparse
import json
import os
from pathlib import Path
import re
import subprocess
import tarfile
import xml.etree.ElementTree as ET

from bench import bindings
from composition import COUNTS, execute_logged
from consume import verify
from produce import ROOT, VENDORS, nuget_config, sha
from stable_inputs import read, verify_shared


def stage(vendor, revision, framework, folder, siblings):
    if siblings:
        repo = siblings / ("instrument-components-" + vendor)
    else:
        repo = folder / "repo"
        subprocess.run(["git", "init", "-q", repo], check=True)
        url = "https://github.com/josh-hemphill/instrument-components-" + vendor + ".git"
        subprocess.run(["git", "fetch", "--depth=1", url, revision], cwd=repo, check=True)
    archive = folder / "source.tar"
    subprocess.run(["git", "archive", "--format=tar", "-o", archive, revision,
                    "validation/dotnet", "generated"], cwd=repo, check=True)
    with tarfile.open(archive) as tar:
        tar.extractall(folder, filter="data")
    app = folder / "validation/dotnet"
    project = app / "DriverProof.csproj"
    prepare_project(project, framework)
    return app


def prepare_project(project, framework):
    settings = ET.parse(project).findall("./PropertyGroup/PublishAot")
    if [node.text for node in settings] != ["true"]:
        raise ValueError("Expected PublishAot=true")
    raw = project.read_bytes()
    if raw.count(b"[0.4.0-alpha.4]") != 3 or raw.count(b"net8.0") != 1:
        raise ValueError("Unexpected proof project pins")
    project.write_bytes(raw.replace(b"[0.4.0-alpha.4]", b"[0.4.0]").replace(b"net8.0", framework.encode()))


def check_native(publish, binary, rid):
    if "Generating native code" not in {line.strip() for line in publish.splitlines()}:
        raise ValueError("Missing Native AOT compilation marker")
    if binary.with_suffix(".dll").exists():
        raise ValueError("Managed output")
    with binary.open("rb") as stream:
        header = stream.read(64)
        if rid == "win-x64":
            stream.seek(int.from_bytes(header[60:64], "little"))
            valid = header.startswith(b"MZ") and stream.read(6) == b"PE\0\0\x64\x86"
        else:
            valid = header.startswith(b"\x7fELF\x02\x01") and header[18:20] == b"\x3e\x00"
    if not valid:
        raise ValueError("Wrong native architecture")


def check_output(text, name):
    label = "conformance" if name in ("Keysight", "Tektronix") else "packaged Native AOT"
    marker = (f"PASS {name} {label}: {COUNTS[name]} independent cases x 4 frontends; "
              "exact traffic, values, units, errors and lifetime")
    if [line for line in text.splitlines() if line.startswith("PASS ") and " independent cases" in line] != [marker]:
        raise ValueError("Unexpected native result for " + name)


def run(bundle, digest, sdk, root, revision, framework, work, siblings=None):
    work = work.resolve()
    if work.exists() or ROOT in work.parents:
        raise ValueError("Use a fresh directory outside the checkout")
    if sha(bundle) != digest:
        raise ValueError("Bundle digest mismatch")
    work.mkdir()
    with tarfile.open(bundle) as archive:
        archive.extractall(work, filter="data")
    payload = work / "payload"
    hashes = verify(payload, revision)
    verify_shared(read(payload / "shared.json"), hashes, revision, sdk, root)
    feed = payload / "packages"
    config = work / "NuGet.Config"
    nuget_config(config, feed)
    rid = "win-x64" if os.name == "nt" else "linux-x64"
    cache = work / "cache"
    env = dict(os.environ, NUGET_PACKAGES=str(cache), NUGET_HTTP_CACHE_PATH=str(work / "http"),
               DOTNET_CLI_HOME=str(work / "home"), DOTNET_NOLOGO="1", DOTNET_CLI_UI_LANGUAGE="en-US")
    env.pop("InstrumentComponentsSourceRoot", None)
    records = []
    results = {}
    for vendor, commit in VENDORS.items():
        folder = work / vendor
        folder.mkdir()
        app = stage(vendor, commit, framework, folder, siblings)
        native = folder / "native"

        def phase(mode, command, cwd):
            row = execute_logged(vendor + "-" + mode, command, cwd=cwd, env=env, output=work)
            records.append(row)
            (work / "execution.json").write_text(json.dumps(records, indent=2))
            text = (work / row["log"]).read_text(encoding="utf-8", errors="replace")
            if row["exitCode"] or re.search(r"\bwarning IL\d+\b", text, re.I):
                raise RuntimeError("Failed " + row["name"])
            return text

        restore = ["dotnet", "restore", "DriverProof.csproj", "-r", rid, "--configfile", config,
                   "-p:Configuration=Release", "-p:SelfContained=true"]
        phase("restore", restore + ["--use-lock-file"], app)
        lock = sha(app / "packages.lock.json")
        phase("locked", restore + ["--locked-mode"], app)
        publish = phase("publish", ["dotnet", "publish", "DriverProof.csproj", "-r", rid, "-c", "Release",
                          "--self-contained", "true", "--no-restore", "-o", native], app)
        if lock != sha(app / "packages.lock.json"):
            raise ValueError("Changed lock")
        name = vendor.title()
        expected = {"InstrumentComponents." + n for n in
                    ("Abstractions", "Runtime", "Scpi", "TestKit", "Drivers." + name)}
        packages = bindings(app, cache, feed, hashes, framework, expected=expected, rid=rid)
        binary = native / ("DriverProof.exe" if os.name == "nt" else "DriverProof")
        check_native(publish, binary, rid)
        for mode in ("execute", "repeat"):
            check_output(phase(mode, [binary], native), name)
        results[vendor] = dict(commit=commit, cases=COUNTS[name], packages=packages,
                               projectSha256=sha(app / "DriverProof.csproj"), lockSha256=lock,
                               sourceSha256=sha(folder / "source.tar"), nativeSha256=sha(binary))
    proof = dict(sourceCommit=revision, bundleSha256=digest, framework=framework, rid=rid,
                 sdkInventorySha256=sdk, rootIntegritySha256=root,
                 executionSha256=sha(work / "execution.json"), synthetic=True,
                 hardwareValidated=False, vendors=results)
    (work / "proof.json").write_text(json.dumps(proof, indent=2))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("bundle", type=Path)
    for field in ("digest", "sdk", "root", "revision"):
        parser.add_argument(field)
    parser.add_argument("framework", choices=["net8.0", "net10.0"])
    parser.add_argument("work", type=Path)
    parser.add_argument("--siblings", type=Path)
    run(**vars(parser.parse_args()))
