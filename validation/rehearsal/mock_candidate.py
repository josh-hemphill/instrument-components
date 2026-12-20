"""Exercise a staged mock CLI and its .NET adapter against one stable bundle."""
import argparse
import json
import os
import re
from pathlib import Path
import shutil
import subprocess
import sys
import tarfile
import tomllib

from bench import bindings
from composition import execute_logged
from consume import verify
from produce import ROOT, nuget_config, sha
from stable_inputs import read, verify_shared


def stage(out, revision):
    archive = out / "mock.tar"
    subprocess.run(["git", "archive", "--format=tar", "-o", archive, revision,
                    "tools/instrument-mock"], cwd=ROOT, check=True)
    with tarfile.open(archive) as tar:
        tar.extractall(out, filter="data")
    app = out / "tools/instrument-mock"
    manifest = app / "Cargo.toml"
    project = app / "parity/Parity.csproj"
    old = b'<ProjectReference Include="../../../dotnet/src/InstrumentComponents.TestKit/InstrumentComponents.TestKit.csproj" />'
    new = b'<PackageReference Include="InstrumentComponents.TestKit" Version="[0.4.0]" />'
    if manifest.read_bytes().count(b"=0.4.0-alpha.4") != 5 or project.read_bytes().count(old) != 1:
        raise ValueError("Unexpected mock consumer pins")
    manifest.write_bytes(manifest.read_bytes().replace(b"=0.4.0-alpha.4", b"=0.4.0"))
    project.write_bytes(project.read_bytes().replace(old, new))
    (app / "Cargo.lock").rename(out / "preview.lock")
    return app


def rust_bindings(lock, hashes):
    expected = {"instrument-" + n for n in ("api", "scpi", "testkit", "driver-keithley", "runtime")}
    rows = {}
    for row in tomllib.loads(lock.read_text())["package"]:
        name = row["name"]
        if name == "instrument-mock" and "source" not in row and row["version"] == "0.0.0":
            continue
        if row.get("source") != "registry+https://github.com/rust-lang/crates.io-index":
            raise ValueError("Unexpected Cargo source")
        if name.startswith("instrument-"):
            if name not in expected or row["version"] != "0.4.0" or row.get("checksum") != hashes[name]:
                raise ValueError("Unexpected mock binding: " + name)
            expected.remove(name)
            rows[name] = hashes[name]
    if expected:
        raise ValueError("Missing mock bindings")
    return rows


def check_cli(lines, windows):
    names = ("broken_output", "closed_diagnostics", "failures", "flush_and_timeout",
             "full_diagnostics", "invalid_timeout_before_open", "limits", "modes")
    expected = []
    for name in names:
        outcome = ("skipped 'requires POSIX pipe flags'"
                   if windows and name == "full_diagnostics" else "ok")
        expected.append(f"test_{name} (__main__.Cli.test_{name}) ... {outcome}")
    summary = "OK (skipped=1)" if windows else "OK"
    report = [line for line in lines if line]
    if (len(report) != 11 or report[:8] != expected or report[8] != "-" * 70
            or not re.fullmatch(r"Ran 8 tests in [0-9]+(?:\.[0-9]+)?s", report[9])
            or report[10] != summary):
        raise ValueError("Unexpected CLI test result")


def run(bundle, digest, sdk, root, revision, out):
    out = out.resolve()
    if out.exists() or ROOT in out.parents:
        raise ValueError("Use a fresh directory outside the checkout")
    if sha(bundle) != digest:
        raise ValueError("Bundle digest mismatch")
    out.mkdir()
    with tarfile.open(bundle) as tar:
        tar.extractall(out, filter="data")
    payload = out / "payload"
    hashes = verify(payload, revision)
    verify_shared(read(payload / "shared.json"), hashes, revision, sdk, root)
    app = stage(out, revision)
    home = out / "cargo"
    home.mkdir()
    registry = json.dumps(str(payload / "cargo-registry"), ensure_ascii=False)
    (home / "config.toml").write_text('[source.crates-io]\nreplace-with="local"\n[source.local]\ndirectory=' + registry + '\n')
    feed = payload / "packages"
    cache = out / "cache"
    config = out / "NuGet.Config"
    nuget_config(config, feed)
    target = out / "target"
    env = dict(os.environ, CARGO_HOME=str(home), CARGO_TARGET_DIR=str(target), CARGO_TERM_COLOR="never",
               NUGET_PACKAGES=str(cache), NUGET_HTTP_CACHE_PATH=str(out / "http"),
               DOTNET_CLI_HOME=str(out / "home"), DOTNET_NOLOGO="1")
    for key in ("InstrumentComponentsSourceRoot", "INSTRUMENT_MOCK_TIMEOUT"):
        env.pop(key, None)
    records = []

    def phase(name, *command, cwd=app):
        item = execute_logged(name, command, cwd=cwd, env=env, output=out)
        records.append(item)
        (out / "execution.json").write_text(json.dumps(records, indent=2))
        if item["exitCode"]:
            raise RuntimeError("Failed " + name)
        return (out / item["log"]).read_text(encoding="utf-8", errors="replace").splitlines()

    cargo = ["cargo", "+1.85.0"]
    phase("lock", *cargo, "generate-lockfile", "--offline")
    lock = sha(app / "Cargo.lock")
    rust = rust_bindings(app / "Cargo.lock", hashes)
    lines = phase("tests", *cargo, "test", "--release", "--frozen")
    summaries = [line.split(";")[0] for line in lines if line.startswith("test result:")]
    if (summaries != [f"test result: ok. {n} passed" for n in (0, 3, 1, 2, 0)]
            or any("0 failed; 0 ignored; 0 measured; 0 filtered out;" not in line
                   for line in lines if line.startswith("test result:"))):
        raise ValueError("Unexpected Rust test counts")
    phase("build", *cargo, "build", "--release", "--frozen")
    if lock != sha(app / "Cargo.lock"):
        raise ValueError("Cargo lock changed")
    name = "instrument-mock.exe" if os.name == "nt" else "instrument-mock"
    binary = target / "release" / name
    artifact = out / "artifact"
    artifact.mkdir()
    shutil.copy2(binary, artifact / name)
    shutil.copytree(app / "fixtures", artifact / "fixtures")
    notice = (
        b"> Synthetic Stable SDK rehearsal artifact built with local candidate packages.\n"
        b"> Use the demo commands below in this extracted directory. The original download\n"
        b"> and checkout build instructions apply only to the preview workflow.\n\n"
    )
    (artifact / "README.md").write_bytes(notice + (app / "README.md").read_bytes())
    (artifact / "SHA256SUMS").write_bytes((sha(binary) + "  " + name + "\n").encode())
    checks = phase("cli", sys.executable, "-B", app / "verify.py", artifact / name, cwd=artifact)
    check_cli(checks, os.name == "nt")
    restore = ["dotnet", "restore", "parity", "--configfile", config]
    phase("restore", *restore, "--use-lock-file")
    parity = app / "parity"
    nuget_lock = sha(parity / "packages.lock.json")
    phase("locked", *restore, "--locked-mode")
    result = phase("parity", "dotnet", "run", "--project", "parity", "-c", "Release", "--no-restore")
    if result != ["PASS " + n for n in ("demo", "keithley", "mixed", "failure", "byte boundary")]:
        raise ValueError("Unexpected parity results")
    expected = {"InstrumentComponents." + n for n in ("Abstractions", "Scpi", "TestKit")}
    net = bindings(parity, cache, feed, hashes, "net10.0", expected=expected)
    if sha(parity / "packages.lock.json") != nuget_lock or sha(binary) != sha(artifact / name):
        raise ValueError("Changed lock or CLI")
    proof = dict(sourceCommit=revision, synthetic=True, hardwareValidated=False, rust=rust, nuget=net,
                 bundleSha256=digest, sdkInventorySha256=sdk, rootIntegritySha256=root,
                 cargoLockSha256=lock, nugetLockSha256=nuget_lock, binarySha256=sha(binary),
                 executionSha256=sha(out / "execution.json"))
    (out / "proof.json").write_text(json.dumps(proof, indent=2))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("bundle", type=Path)
    for field in ("digest", "sdk", "root", "revision"):
        parser.add_argument(field)
    parser.add_argument("out", type=Path)
    run(**vars(parser.parse_args()))
