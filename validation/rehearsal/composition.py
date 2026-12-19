"""Run the five-vendor static application against the verified synthetic feed."""

import base64
import hashlib
import json
import os
from pathlib import Path
import re
import runpy
import shutil
import tomllib

from produce import ROOT, inventory, sha, version

COUNTS = {
    "Keysight": 1900,
    "Keithley": 297,
    "Rigol": 203,
    "Siglent": 134,
    "Tektronix": 702,
}
execute_logged = runpy.run_path(str(ROOT / "tools/qualification_logs.py"))[
    "execute_logged"
]


def check_cases(text, native):
    lines = text.splitlines()
    for vendor, count in COUNTS.items():
        if native:
            label = (
                "conformance"
                if vendor in ("Keysight", "Tektronix")
                else "packaged Native AOT"
            )
            marker = f"PASS {vendor} {label}: {count} independent cases x 4 frontends; exact traffic, values, units, errors and lifetime"
        else:
            marker = f"PASS {vendor} package: {count} independent cases; exact traffic, values, units, errors and resource lifetime"
        if [
            line
            for line in lines
            if line.startswith(f"PASS {vendor} ") and " independent cases" in line
        ] != [marker]:
            raise ValueError("Wrong case evidence for " + vendor)
    prefix = "PASS all-five static " + ("Native AOT app:" if native else "application:")
    if sum(line.startswith(prefix) for line in lines) != 1:
        raise ValueError("Missing or repeated composition marker")


def bindings(app, cache, feed, hashes):
    lock = tomllib.loads((app / "rust/Cargo.lock").read_text())
    expected = {
        n
        for n in hashes
        if n.startswith("instrument-")
        and n not in ("instrument-core", "instrument-visa")
    }
    found = {}
    for row in lock["package"]:
        name = row["name"]
        if not name.startswith("instrument-"):
            continue
        if (
            name not in expected
            or row["version"] != version(name)
            or not row.get("source", "").startswith("registry+")
            or row["checksum"] != hashes[name]
        ):
            raise ValueError("Wrong Cargo binding: " + name)
        expected.remove(name)
        found[name] = row["checksum"]
    if expected or len(found) != 13:
        raise ValueError("Missing composition crate")
    assets = json.loads(
        (app / "dotnet/obj/project.assets.json").read_text(encoding="utf-8-sig")
    )
    if [Path(p).resolve() for p in assets["packageFolders"]] != [cache.resolve()]:
        raise ValueError("Unexpected restore cache")
    expected = {
        n
        for n in hashes
        if n.startswith("InstrumentComponents")
        and not n.endswith((".Visa", ".OpenTap"))
    }
    for key, lib in assets["libraries"].items():
        if lib["type"] != "package":
            raise ValueError("Non-package reference")
        name, v = key.split("/")
        if not name.lower().startswith("instrumentcomponents"):
            continue
        if name not in expected or v != version(name):
            raise ValueError("Wrong NuGet binding: " + key)
        expected.remove(name)
        archive = feed / inventory()[name]
        data = archive.read_bytes()
        if (
            lib["sha512"] != base64.b64encode(hashlib.sha512(data).digest()).decode()
            or (cache / lib["path"] / archive.name.lower()).read_bytes() != data
            or sha(archive) != hashes[name]
        ):
            raise ValueError("Wrong restored bytes: " + key)
        found[name] = hashes[name]
    if expected or len(found) != 26:
        raise ValueError("Missing composition NuGet")
    return found


def compose(payload, out, framework, hashes, digest, revision):
    out.mkdir()
    app = out / "app"
    shutil.copytree(payload / "composition", app)
    rust = app / "rust"
    dotnet = app / "dotnet"
    project = dotnet / "Composition.csproj"
    template = project.read_text()
    if template.count("<TargetFramework>net8.0</TargetFramework>") != 1:
        raise ValueError("Unexpected composition project")
    project.write_text(template.replace("net8.0", framework))
    shutil.copy2(payload / "NuGet.Config", dotnet)
    home = out / "cargo-home"
    home.mkdir()
    registry = json.dumps(str(payload / "cargo-registry"))
    (home / "config.toml").write_text(
        '[source.crates-io]\nreplace-with="local"\n[source.local]\ndirectory='
        + registry
        + "\n"
    )
    cache = out / "cache"
    env = dict(
        os.environ,
        CARGO_HOME=str(home),
        CARGO_TARGET_DIR=str(out / "target"),
        NUGET_PACKAGES=str(cache),
        NUGET_HTTP_CACHE_PATH=str(out / "http"),
        DOTNET_CLI_HOME=str(out / "home"),
        DOTNET_NOLOGO="1",
        DOTNET_CLI_TELEMETRY_OPTOUT="1",
    )
    phases = []

    def run(name, cmd, cwd):
        phase = execute_logged(name, cmd, cwd=cwd, env=env, output=out)
        phases.append(phase)
        (out / "execution.json").write_text(json.dumps(phases, indent=2))
        text = (out / phase["log"]).read_text(encoding="utf-8", errors="replace")
        if phase["exitCode"] or re.search(r"\bwarning IL\d+\b", text, re.I):
            raise RuntimeError(name + " failed\n" + text[-2500:])
        print("Completed", name, flush=True)
        return text

    run("lock", ["cargo", "generate-lockfile", "--offline"], rust)
    for mode in ("default", "async"):
        args = ["--offline", "--locked", "--release", "--features", mode]
        check_cases(run(mode, ["cargo", "run", *args], rust), False)
        run(mode + "-clippy", ["cargo", "clippy", *args, "--", "-D", "warnings"], rust)
    windows = os.name == "nt"
    rid = "win-x64" if windows else "linux-x64"
    native = out / "native"
    run(
        "publish",
        [
            "dotnet",
            "publish",
            project.name,
            "-c",
            "Release",
            "-r",
            rid,
            "--self-contained",
            "true",
            "--configfile",
            dotnet / "NuGet.Config",
            "-o",
            native,
        ],
        dotnet,
    )
    packages = bindings(app, cache, payload / "packages", hashes)
    binary = native / ("Composition.exe" if windows else "Composition")
    if (native / "Composition.dll").exists():
        raise ValueError("Managed output")
    for name in ("execute", "repeat"):
        check_cases(run(name, [binary], native), True)
    proof = dict(
        synthetic=True,
        hardwareAccessed=False,
        sdk=revision,
        bundleSha256=digest,
        framework=framework,
        rid=rid,
        packages=packages,
        cases=COUNTS,
        nativeSha256=sha(binary),
    )
    (out / "proof.json").write_text(json.dumps(proof, indent=2) + "\n")
