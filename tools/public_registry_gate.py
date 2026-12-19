"""Compare published archives and fresh example restores to reviewed release pins."""

import argparse
import base64
from concurrent.futures import ThreadPoolExecutor
import hashlib
import json
from pathlib import Path
import re
import subprocess
import tomllib
import urllib.request

ROOT = Path(__file__).resolve().parents[1]
SDK = "0.4.0-alpha.4"
HELPER = "0.1.0-alpha.2"
VENDORS = ("Keithley", "Keysight", "Rigol", "Siglent", "Tektronix")
CARGO = {
    "instrument-" + s
    for s in ("api", "runtime", "scpi", "testkit", "components", "driver-keysight")
}
NUGET = {
    "InstrumentComponents" + s
    for s in ("", ".Abstractions", ".Runtime", ".Scpi", ".TestKit", ".Drivers.Keysight")
}


def pins():
    rust = json.loads((ROOT / "spec/rust-api-baseline.json").read_text())
    net = {}
    for line in (
        (ROOT / "validation/nuget-compatibility/archives.sha256")
        .read_text()
        .splitlines()
    ):
        digest, name = line.split()
        if name in net:
            raise ValueError("Duplicate pin: " + name)
        net[name] = digest
    crates = (
        CARGO
        | {"instrument-core", "instrument-visa"}
        | {"instrument-driver-" + v.lower() for v in VENDORS}
    )
    packages = (
        NUGET
        | {"InstrumentComponents" + s for s in (".Visa", ".OpenTap", ".OpenTap.Visa")}
        | {"InstrumentComponents.Drivers." + v for v in VENDORS}
    )
    result = {}
    for name in sorted(crates | packages):
        result[name] = SDK
    for n in ("IO", "Analysis", "Workflows"):
        result["instrument-" + n.lower()] = HELPER
        result["InstrumentComponents." + n] = HELPER
    for name, v in result.items():
        if name.startswith("instrument-"):
            filename = f"{name}-{v}.crate"
            digest = rust[name][v]
            url = f"https://static.crates.io/crates/{name}/{filename}"
        else:
            filename = f"{name.lower()}.{v}.nupkg"
            digest = net[filename]
            url = (
                f"https://api.nuget.org/v3-flatcontainer/{name.lower()}/{v}/{filename}"
            )
        if not re.fullmatch("[0-9a-f]{64}", digest):
            raise ValueError("Invalid pin: " + name)
        result[name] = dict(version=v, sha256=digest, url=url)
    return result


def check(data, expected, name):
    if hashlib.sha256(data).hexdigest() != expected:
        raise ValueError("Archive differs: " + name)


def download(item):
    name, row = item
    with urllib.request.urlopen(row["url"], timeout=60) as response:
        check(response.read(), row["sha256"], name)


def verify(out, framework, rid, revision, expected):
    proof = json.loads((out / "proof.json").read_text())
    for key, value in dict(
        mode="fresh-public-registry",
        framework=framework,
        rid=rid,
        payloadSourceCommit=revision,
        helperSourceCommit=revision,
    ).items():
        if proof[key] != value:
            raise ValueError("Wrong proof field: " + key)
    if proof["hardwareAccessed"] is not False or proof["nativeExecuted"] is not True:
        raise ValueError("Wrong execution flags")
    check(
        (
            out / "native" / ("Preview.exe" if rid == "win-x64" else "Preview")
        ).read_bytes(),
        proof["nativeSha256"],
        "native",
    )
    lock = tomllib.loads((out / "consumer/rust/Cargo.lock").read_text(encoding="utf-8"))
    rows = [
        p
        for p in lock["package"]
        if p["name"].startswith("instrument-")
        and p["name"] != "instrument-public-preview"
    ]
    if len(rows) != len(CARGO) or {p["name"] for p in rows} != CARGO:
        raise ValueError("Wrong Cargo roster")
    wanted = []
    for p in rows:
        name = p["name"]
        digest = expected[name]["sha256"]
        if (
            p["source"] != "registry+https://github.com/rust-lang/crates.io-index"
            or p["version"] != SDK
            or p["checksum"] != digest
        ):
            raise ValueError("Wrong Cargo lock: " + name)
        archives = list(
            (out / "cargo-home/registry/cache").glob(f"*/{name}-{SDK}.crate")
        )
        if len(archives) != 1:
            raise ValueError("Wrong Cargo cache: " + name)
        check(archives[0].read_bytes(), digest, name)
        wanted.append(
            dict(
                ecosystem="Cargo",
                name=name,
                version=SDK,
                archiveSha256=digest,
                registryChecksum=digest,
            )
        )
    assets = json.loads(
        (out / "consumer/dotnet/obj/project.assets.json").read_text(
            encoding="utf-8-sig"
        )
    )
    cache = out / "nuget-cache"
    if [Path(p).resolve() for p in assets["packageFolders"]] != [cache.resolve()]:
        raise ValueError("Wrong NuGet cache")
    libs = {
        k: v
        for k, v in assets["libraries"].items()
        if k.lower().startswith("instrumentcomponents")
    }
    if set(libs) != {n + "/" + SDK for n in NUGET}:
        raise ValueError("Wrong NuGet roster")
    for name in NUGET:
        lib = libs[name + "/" + SDK]
        path = Path(name.lower()) / SDK
        if lib["type"] != "package" or Path(lib["path"]) != path:
            raise ValueError("Wrong NuGet source: " + name)
        data = (cache / path / f"{name.lower()}.{SDK}.nupkg").read_bytes()
        digest = expected[name]["sha256"]
        check(data, digest, name)
        # A signed public archive and the restore content can have different hashes.
        sidecar = cache / path / f"{name.lower()}.{SDK}.nupkg.sha512"
        if (
            sidecar.read_text(encoding="utf-8-sig").strip()
            != base64.b64encode(hashlib.sha512(data).digest()).decode()
        ):
            raise ValueError("Wrong archive SHA512: " + name)
        metadata = json.loads(
            (cache / path / ".nupkg.metadata").read_text(encoding="utf-8-sig")
        )
        if metadata["source"] != "https://api.nuget.org/v3/index.json":
            raise ValueError("Wrong NuGet feed: " + name)
        if metadata["contentHash"] != lib["sha512"] or not re.fullmatch(
            r"[A-Za-z0-9+/]{86}==", lib["sha512"]
        ):
            raise ValueError("Wrong NuGet SHA512: " + name)
        wanted.append(dict(ecosystem="NuGet", name=name, version=SDK, sha256=digest))
    if sorted(proof["packages"], key=lambda p: p["name"]) != sorted(
        wanted, key=lambda p: p["name"]
    ):
        raise ValueError("Wrong public proof packages")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path)
    parser.add_argument("--framework", choices=["net8.0", "net10.0"])
    args = parser.parse_args()
    expected = pins()
    if args.framework:
        import platform

        revision = subprocess.check_output(
            ["git", "rev-parse", "HEAD"], cwd=ROOT, text=True
        ).strip()
        verify(
            args.output,
            args.framework,
            "win-x64" if platform.system() == "Windows" else "linux-x64",
            revision,
            expected,
        )
        print("PASS six Cargo and six NuGet public bindings")
    else:
        with ThreadPoolExecutor(max_workers=4) as pool:
            list(pool.map(download, expected.items()))
        with args.output.open("x", encoding="utf-8") as stream:
            json.dump(expected, stream, indent=2, sort_keys=True)
        print("PASS 15 published crates and 16 published NuGets")
