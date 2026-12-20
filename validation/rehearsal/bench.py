"""Run only the pinned managed bench's non-hardware modes against a stable bundle."""

import argparse
import base64
import hashlib
import json
import os
from pathlib import Path
import runpy
import subprocess
import tarfile
import zipfile

from consume import verify
from produce import ROOT, VENDORS, inventory, nuget_config, sha
from stable_inputs import read, verify_shared

EXPECTED = {"InstrumentComponents" + suffix for suffix in
            ("", ".Abstractions", ".Scpi", ".Runtime", ".Visa")} | {
    "InstrumentComponents.Drivers." + name.title() for name in VENDORS
}
SELF = "PASS bench executable self-test; no VISA session opened"
CONFIG = "PASS configuration and static driver selection; no IO"
execute_logged = runpy.run_path(str(ROOT / "tools/qualification_logs.py"))["execute_logged"]


def bindings(app, cache, feed, hashes, framework, *, expected=EXPECTED, rid=""):
    assets = read(app / "obj/project.assets.json")
    if [Path(p).resolve() for p in assets["packageFolders"]] != [cache.resolve()]:
        raise ValueError("Unexpected restore cache")
    groups = read(app / "packages.lock.json")["dependencies"]
    if framework not in groups:
        raise ValueError("Missing lock framework")
    lock = groups[framework]
    if {n for n in lock if n.lower().startswith("instrumentcomponents")} != expected:
        raise ValueError("Consumer lock inventory")
    found = {}
    for key, lib in assets["libraries"].items():
        if lib["type"] != "package":
            raise ValueError("Non-package reference")
        name, version = key.split("/")
        if not name.lower().startswith("instrumentcomponents"):
            continue
        if name not in expected or version != "0.4.0":
            raise ValueError("Consumer package identity: " + key)
        archive = feed / inventory()[name]
        data = archive.read_bytes()
        content = base64.b64encode(hashlib.sha512(data).digest()).decode()
        path = name.lower() + "/" + version
        if (lib["path"] != path or lib["sha512"] != content
                or lock[name]["resolved"] != version or lock[name]["contentHash"] != content
                or (cache / path / archive.name.lower()).read_bytes() != data
                or sha(archive) != hashes[name]):
            raise ValueError("Consumer package binding: " + key)
        dll = name + ".dll"
        output = app / "bin/Release" / framework / rid / dll
        with zipfile.ZipFile(archive) as z:
            if output.read_bytes() != z.read("lib/net8.0/" + dll):
                raise ValueError("Consumer DLL mismatch: " + name)
        found[name] = dict(archive=hashes[name], dll=sha(output))
    if set(found) != expected:
        raise ValueError("Consumer restore inventory")
    return found


def check_modes(listing, config, self_test):
    rows = [line.partition(": ") for line in listing.splitlines()]
    ids = [name for name, _, _ in rows]
    expected = Path(__file__).with_name("bench-factories.txt").read_text().splitlines()
    if sorted(ids) != expected or any(not ops.strip() for _, _, ops in rows):
        raise ValueError("Bench factory listing")
    if config.splitlines() != [CONFIG] or self_test.splitlines() != [SELF]:
        raise ValueError("Bench execution marker")
    return ids


def run(bundle, digest, sdk, root, revision, vendor, framework, work):
    if sha(bundle) != digest:
        raise ValueError("Bundle digest mismatch")
    work.mkdir()
    with tarfile.open(bundle) as archive:
        archive.extractall(work, filter="data")
    payload = work / "payload"
    hashes = verify(payload, revision)
    verify_shared(read(payload / "shared.json"), hashes, revision, sdk, root)
    feed = payload / "packages"
    app = work / "bench"
    app.mkdir()
    sources = {}
    for file in ("Bench.csproj", "Program.cs", "configs/example.json"):
        data = subprocess.check_output(["git", "show", VENDORS["keysight"] +
                                        ":validation/bench/" + file], cwd=vendor)
        if file == "Bench.csproj":
            data = data.replace(b"0.4.0-alpha.4", b"0.4.0").replace(b"net8.0", framework.encode())
        path = app / Path(file).name
        path.write_bytes(data)
        sources[path.name] = sha(path)
    if read(app / "example.json")["ApprovedForHardware"] is not False:
        raise ValueError("Expected unapproved sample")
    cache = work / "cache"
    config = app / "NuGet.Config"
    nuget_config(config, feed)
    env = dict(os.environ, NUGET_PACKAGES=str(cache), NUGET_HTTP_CACHE_PATH=str(work / "http"),
               DOTNET_CLI_HOME=str(work / "home"), DOTNET_NOLOGO="1", DOTNET_ROLL_FORWARD="Minor")
    env.pop("InstrumentComponentsSourceRoot", None)
    phases = []

    def invoke(name, *args):
        phase = execute_logged(name, ["dotnet", *args], cwd=app, env=env, output=work)
        phases.append(phase)
        (work / "execution.json").write_text(json.dumps(phases, indent=2))
        if phase["exitCode"]:
            raise RuntimeError(name + " failed")
        return (work / phase["log"]).read_text(encoding="utf-8")

    invoke("restore", "restore", "--configfile", config)
    lock = sha(app / "packages.lock.json")
    invoke("locked", "restore", "--locked-mode", "--configfile", config)
    invoke("build", "build", "-c", "Release", "--no-restore")
    if lock != sha(app / "packages.lock.json"):
        raise ValueError("Bench lock changed")
    packages = bindings(app, cache, feed, hashes, framework)
    binary = app / "bin/Release" / framework / "Bench.dll"
    ids = check_modes(invoke("list", binary, "--list"),
                      invoke("config", binary, "--validate-config", "--config", "example.json"),
                      invoke("self-test", binary, "--self-test"))
    proof = dict(bundleSha256=digest, sdkInventorySha256=sdk, rootIntegritySha256=root,
                 bundleCommit=revision, keysightCommit=VENDORS["keysight"], framework=framework,
                 sources=sources, packages=packages, factories=ids, lockSha256=lock,
                 binarySha256=sha(binary), hardwareValidated=False, nativeAotClaim=False)
    (work / "proof.json").write_text(json.dumps(proof, indent=2) + "\n")
    print(SELF)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("bundle", type=Path)
    parser.add_argument("digest")
    parser.add_argument("sdk")
    parser.add_argument("root")
    parser.add_argument("revision")
    parser.add_argument("vendor", type=Path)
    parser.add_argument("framework", choices=["net8.0", "net10.0"])
    parser.add_argument("work", type=Path)
    args = parser.parse_args()
    run(args.bundle, args.digest, args.sdk, args.root, args.revision, args.vendor,
        args.framework, args.work.resolve())
