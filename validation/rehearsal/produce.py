"""Build one synthetic stable package set from six committed source trees."""

import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import tarfile
from xml.sax.saxutils import quoteattr

ROOT = Path(__file__).resolve().parents[2]
VENDORS = {
    "keithley": "a9575ac0521ccc72304767ed2ee4378a4de1ed63",
    "keysight": "4cd2ff00da6429113fb5eac8421f7695b02b2ee2",
    "rigol": "a672c0605dcd94b3aa028bac07d5ca40a43d7c2f",
    "siglent": "f680992a66a5d2b5b87a8b0c3e5d9b9fe5abe2ef",
    "tektronix": "b4b4269841febe26b9c0436847edfb0982f6fe9a",
}
CRATES = [
    "instrument-" + n
    for n in "api runtime scpi testkit io analysis workflows core visa components".split()
]
NUGETS = [
    "InstrumentComponents." + n
    for n in "Abstractions Runtime Scpi TestKit IO Analysis Workflows".split()
] + ["InstrumentComponents" + n for n in ("", ".Visa", ".OpenTap", ".OpenTap.Visa")]


def sha(p):
    return hashlib.sha256(p.read_bytes()).hexdigest()


def version(name):
    return (
        "0.1.0"
        if name.lower().endswith(("-io", ".io", "analysis", "workflows"))
        else "0.4.0"
    )


def inventory():
    return {
        **{
            n: f"{n}-{version(n)}.crate"
            for n in CRATES + ["instrument-driver-" + v for v in VENDORS]
        },
        **{
            n: f"{n}.{version(n)}.nupkg"
            for n in NUGETS
            + ["InstrumentComponents.Drivers." + v.title() for v in VENDORS]
        },
    }


def nuget_config(path, feed):
    path.write_text(
        f'<configuration><packageSources><clear/><add key="local" value={quoteattr(str(feed))}/><add key="external" value="https://api.nuget.org/v3/index.json"/></packageSources><packageSourceMapping><packageSource key="local"><package pattern="InstrumentComponents*"/></packageSource><packageSource key="external"><package pattern="*"/></packageSource></packageSourceMapping></configuration>',
        encoding="utf-8",
    )


def run(cwd, *cmd, **kwargs):
    print(cwd, *cmd, flush=True)
    subprocess.run(cmd, cwd=cwd, check=True, **kwargs)


def stage(repo, rev, dest):
    archive = dest.with_suffix(".tar")
    run(repo, "git", "archive", "--format=tar", "-o", archive, rev)
    with tarfile.open(archive) as t:
        t.extractall(dest, filter="data")
    archive.unlink()
    for pattern in [
        "Cargo.toml",
        "Cargo.lock",
        "crates/*/Cargo.toml",
        "dotnet/src/*/*.csproj",
        "dotnet/InstrumentComponents.Drivers.*/*.csproj",
        "spec/driver-sdk-release.json",
        "validation/public-preview/rust/Cargo.toml",
        "validation/public-preview/dotnet/Preview.csproj",
    ]:
        for f in dest.glob(pattern):
            f.write_bytes(
                f.read_bytes()
                .replace(b"0.4.0-alpha.5", b"0.4.0")
                # The pinned vendor sources still declare the previous preview.
                .replace(b"0.4.0-alpha.4", b"0.4.0")
                .replace(b"0.1.0-alpha.3", b"0.1.0")
                .replace(b"0.4.0a5", b"0.4.0")
            )


def produce(work, siblings, stable=None):
    work.mkdir()
    root = work / "sdk"
    revision = subprocess.check_output(
        ["git", "rev-parse", "HEAD"], cwd=ROOT, text=True
    ).strip()
    shared = {}
    if stable:
        from stable_inputs import stable_inputs

        shared = stable_inputs(*stable, revision)
    stage(ROOT, revision, root)
    for vendor, rev in VENDORS.items():
        name = "instrument-components-" + vendor
        if siblings:
            repo = siblings / name
        else:
            repo = work / name
            run(work, "git", "init", "-q", repo)
            run(
                repo,
                "git",
                "fetch",
                "--depth=1",
                "https://github.com/josh-hemphill/" + name + ".git",
                rev,
            )
        stage(repo, rev, work / vendor)
    payload = work / "payload"
    payload.mkdir()
    feed = payload / "packages"
    feed.mkdir()
    registry = payload / "cargo-registry"
    home = work / "cargo-home"
    home.mkdir()
    with (home / "config.toml").open("wb") as cfg:
        run(
            root,
            "cargo",
            "vendor",
            "--versioned-dirs",
            "--locked",
            registry,
            stdout=cfg,
        )
    target = work / "target"
    nuget_config(work / "NuGet.Config", feed)
    env = dict(
        os.environ,
        CARGO_HOME=str(home),
        CARGO_TARGET_DIR=str(target),
        NUGET_PACKAGES=str(work / "cache"),
        NUGET_HTTP_CACHE_PATH=str(work / "http"),
        DOTNET_CLI_HOME=str(work / "dotnet"),
    )
    env.pop("InstrumentComponentsSourceRoot", None)
    for name, filename in inventory().items():
        if name in shared:
            shutil.copy2(shared[name], feed)
        if filename.endswith(".crate"):
            src = (
                root
                / "crates"
                / ("instrument" if name == "instrument-components" else name)
                if name in CRATES
                else work / name.removeprefix("instrument-driver-")
            )
            if name not in shared:
                run(src, "cargo", "package", "--offline", "--no-verify", env=env)
                shutil.copy2(target / "package" / filename, feed)
            with tarfile.open(feed / filename) as t:
                t.extractall(registry, filter="data")
            folder = registry / Path(filename).stem
            files = {
                p.relative_to(folder).as_posix(): sha(p)
                for p in folder.rglob("*")
                if p.is_file()
            }
            (folder / ".cargo-checksum.json").write_text(
                json.dumps(dict(files=files, package=sha(feed / filename)))
            )
        elif name not in shared:
            project = (
                root / "dotnet/src" / name
                if name in NUGETS
                else work / name.split(".")[-1].lower() / "dotnet" / name
            )
            run(
                work,
                "dotnet",
                "pack",
                project,
                "-c",
                "Release",
                "-o",
                feed,
                "-p:UsePackagedDriverSdk=true",
                "-p:RestoreConfigFile=" + str(work / "NuGet.Config"),
                env=env,
            )
    if sorted(p.name for p in feed.iterdir()) != sorted(inventory().values()):
        raise ValueError("Unexpected package inventory")
    sample = payload / "sample"
    shutil.copytree(
        root / "validation/public-preview", sample / "validation/public-preview"
    )
    (sample / "spec").mkdir()
    shutil.copy2(root / "spec/driver-sdk-release.json", sample / "spec")
    from stage_app import stage as stage_composition

    stage_composition(work, payload / "composition")
    manifest = dict(
        synthetic=True,
        sdk=revision,
        vendors=VENDORS,
        packages={name: sha(feed / f) for name, f in inventory().items()},
    )
    (payload / "manifest.json").write_text(json.dumps(manifest, indent=2) + "\n")
    if stable:
        _, root_path, digest = stable
        for name, path in shared.items():
            if manifest["packages"][name] != sha(path):
                raise ValueError("Shared archive changed: " + name)
        receipt = dict(
            sourceCommit=revision,
            sdkInventorySha256=digest,
            rootIntegritySha256=sha(root_path / "integrity.json"),
            shared={name: sha(path) for name, path in shared.items()},
        )
        (payload / "shared.json").write_text(json.dumps(receipt, indent=2) + "\n")
    bundle = work / "candidate.tar.gz"
    with tarfile.open(bundle, "w:gz") as t:
        t.add(payload, arcname="payload")
    print(sha(bundle), flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("work", type=Path)
    parser.add_argument("--siblings", type=Path)
    parser.add_argument("--stable", nargs=3, metavar=("FEED", "ROOT", "DIGEST"))
    args = parser.parse_args()
    stable = None
    if args.stable:
        feed, root, digest = args.stable
        stable = (Path(feed).resolve(), Path(root).resolve(), digest)
    produce(args.work.resolve(), args.siblings.resolve() if args.siblings else None, stable)
