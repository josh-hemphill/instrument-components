"""Reproduce the published NuGet API delta in a disposable Linux workspace."""
from concurrent.futures import ThreadPoolExecutor
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile
import urllib.request
import xml.etree.ElementTree as ET
import zipfile

ROOT = Path(__file__).resolve().parent
BASE = "InstrumentComponents"
SHARED = {"": 59, ".Visa": 1, ".OpenTap": 50, ".OpenTap.Visa": 3}
SDK = ["Abstractions", "Runtime", "Scpi", "TestKit"] + [
    "Drivers." + vendor for vendor in ("Keithley", "Keysight", "Rigol", "Siglent", "Tektronix")
]
LEGACY = {BASE + suffix: "0.1.1" for suffix in SHARED}
PREVIEW = dict.fromkeys([*LEGACY, *(BASE + "." + s for s in SDK)], "0.4.0-alpha.4")
PREVIEW.update({BASE + "." + s: "0.1.0-alpha.2" for s in ("IO", "Analysis", "Workflows")})
TOOL = "10.0.405"
FEED = "https://api.nuget.org/v3/index.json"


def require(ok, message):
    if not ok:
        raise ValueError(message)


def filename(name, version):
    return f"{name}.{version}.nupkg".lower()


def verify_hash(path, expected):
    require(hashlib.sha256(path.read_bytes()).hexdigest() == expected, f"archive drift: {path}")


def download(feed):
    rows = [line.split() for line in (ROOT / "archives.sha256").read_text().splitlines()]
    hashes = {file: digest for digest, file in rows}
    packages = list(LEGACY.items()) + list(PREVIEW.items())
    require(len(rows) == 20 and hashes.keys() == {filename(*p) for p in packages}, "archive roster")

    def fetch(pair):
        name, version = pair
        file = filename(*pair)
        url = f"https://api.nuget.org/v3-flatcontainer/{name.lower()}/{version}/{file}"
        with urllib.request.urlopen(url, timeout=60) as response:
            (feed / file).write_bytes(response.read())
        verify_hash(feed / file, hashes[file])

    with ThreadPoolExecutor(4) as pool:
        list(pool.map(fetch, packages))
    print("Verified 20 published archive hashes")


def check_ranges(metadata, expected):
    groups = metadata.findall("{*}dependencies/{*}group")
    require(len(groups) == 1 and groups[0].get("targetFramework") == "net8.0", "target framework")
    actual = [(node.attrib["id"], node.attrib["version"]) for node in groups[0]]
    require(sorted(actual) == sorted(expected.items()), f"dependency range drift: {actual}")


def source(revision, spec):
    return subprocess.check_output(["git", "show", f"{revision}:spec/{spec}-operations.json"], cwd=ROOT)


def coverage():
    old = source("37c104fc8b347aacace97b5a04f2c8561fe73f37", "opentap")
    current = source("c96befcc2d5f86ba68450aba18e4929cf06af390", "opentap")
    require(old == source("0f5cbd5faa7318001551e51f98e48ab7f7b97460", "opentap"), "legacy source drift")
    require(current == source("bab635813b40b88782fee1d9217f53ca39aa3398", "opentap"), "preview source drift")
    driver = source("c96befcc2d5f86ba68450aba18e4929cf06af390", "driver")
    require(driver == source("bab635813b40b88782fee1d9217f53ca39aa3398", "driver"), "driver source drift")
    previous = json.loads(old)["operations"]
    steps = json.loads(current)["operations"]
    operations = json.loads(driver)["operations"]
    names = {row["stepTypeName"] for row in previous}
    current_names = {row["stepTypeName"] for row in steps}
    ids = {row["id"] for row in operations}
    require(len(names) == len(previous) == 74 and len(current_names) == len(steps) == 196
            and names <= current_names, "step coverage")
    require(len(ids) == len(operations) == 186 and
            ids == {op for row in steps for op in row["requiredOperations"]}, "driver coverage")
    print("Source coverage: 74 retained step names, 196 steps, 186 driver operations")


def extract(work, stage, packages):
    folder = work / stage
    folder.mkdir()
    for file in ("Consumer.csproj", "Attach.cs", "packages.lock.json"):
        shutil.copyfile(ROOT / stage / file, folder / file)
    lock = json.loads((folder / "packages.lock.json").read_text())["dependencies"]["net8.0"]
    direct = {name: row["resolved"] for name, row in lock.items() if row["type"] == "Direct"}
    require(direct == packages, f"{stage} package roster")
    check_project(ET.parse(folder / "Consumer.csproj"), packages)
    for name, version in packages.items():
        extract_package(work, stage, name, version, lock[name].get("dependencies", {}))


def check_project(project, packages):
    refs = [(p.get("Include"), p.get("Version")) for p in project.findall(".//PackageReference")]
    require(sorted(refs) == sorted((n, f"[{v}]") for n, v in packages.items()), "direct pins")
    require(not project.findall(".//ProjectReference"), "source reference")


def extract_package(work, stage, name, version, dependencies):
    folder = work / stage
    with zipfile.ZipFile(work / "feed" / filename(name, version)) as package:
        metadata = ET.fromstring(package.read(name + ".nuspec")).find("{*}metadata")
        require(metadata.findtext("{*}id") == name and metadata.findtext("{*}version") == version, name)
        check_ranges(metadata, dependencies)
        if name == BASE + ".OpenTap":
            revision = metadata.find("{*}repository").attrib["commit"]
            expected = {"legacy": "0f5cbd5faa7318001551e51f98e48ab7f7b97460",
                        "preview": "bab635813b40b88782fee1d9217f53ca39aa3398"}
            require(revision == expected[stage], "OpenTAP source revision")
            print(stage, "OpenTAP source", revision)
        dll = name + ".dll"
        (folder / dll).write_bytes(package.read("lib/net8.0/" + dll))
def diagnostics(name, code, output, expected):
    lines = output.strip().splitlines()
    title = f"API compatibility errors between 'legacy/{name}.dll' (left) and 'preview/{name}.dll' (right):"
    end = ("API breaking changes found. If those are intentional, the APICompat suppression "
           "file can be updated by specifying the '--generate-suppression-file' parameter.")
    require(code == 1 and lines[:1] == [title] and lines[-1:] == [end], output)
    actual = lines[1:-1]
    require(len(set(actual)) == len(actual) and all(re.match(r"CP\d{4}: ", x) for x in actual), output)
    require(sorted(actual) == expected, f"{name} diagnostic drift\n{output}")


def rejected_legacy(code, output, source_path):
    # MSBuild repeats the two diagnostics in its summary. Match the complete
    # path before the coordinates, including when scratch paths contain spaces.
    errors = {line for line in output.splitlines() if ": error " in line}
    require(code == 1 and re.search(r"(?m)^ +2 Error\(s\)$", output)
            and re.search(r"(?m)^ +0 Warning\(s\)$", output), output)
    require(len(errors) == 2, output)
    expected = {
        "CS1061": ("'DmmInstrument'", "'AttachSession'"),
        "CS7036": ("'provider'", "'OpenTapVisa.Register(IOpenTapDeviceProvider)'"),
    }
    for line in errors:
        match = re.fullmatch(r"(.+)\(\d+,\d+\): error (CS\d+): (.+)", line)
        require(match and match[1] == str(source_path) and match[2] in expected, output)
        require(all(token in match[3] for token in expected.pop(match[2])), output)


def check_dll(restored, extracted):
    require(restored.read_bytes() == extracted.read_bytes(), f"restored DLL drift: {restored.name}")


def write_config(work):
    # Exact product prefix wins over the wildcard for external dependencies.
    config = work / "NuGet.Config"
    config.write_text(f"""<configuration>
  <packageSources>
    <clear />
    <add key="verified" value="feed" />
    <add key="nuget.org" value="{FEED}" />
  </packageSources>
  <fallbackPackageFolders><clear /></fallbackPackageFolders>
  <packageSourceMapping>
    <packageSource key="verified"><package pattern="InstrumentComponents*" /></packageSource>
    <packageSource key="nuget.org"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>""")
    return str(config)


def verify(work):
    cache = work / "packages"
    feed = work / "feed"
    feed.mkdir()
    env = dict(os.environ, NUGET_PACKAGES=str(cache), DOTNET_CLI_UI_LANGUAGE="en-US",
               DOTNET_NOLOGO="1", DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_CLI_HOME=str(work))

    def run(*args, validate=None):
        result = subprocess.run(args, cwd=work, env=env, text=True, stdout=subprocess.PIPE,
                                stderr=subprocess.STDOUT, timeout=300)
        if validate:
            validate(result.returncode, result.stdout)
        else:
            require(result.returncode == 0, result.stdout)
        return result.stdout

    coverage()
    download(feed)
    config = write_config(work)
    for stage, packages in (("legacy", LEGACY), ("preview", PREVIEW)):
        extract(work, stage, packages)
        run("dotnet", "restore", stage, "--locked-mode", "--configfile", config)
        output = run("dotnet", "build", stage, "--no-restore", "-c", "Release", "-warnaserror")
        require("0 Warning(s)" in output and "0 Error(s)" in output, output)
        for name, version in packages.items():
            folder = cache / name.lower() / version
            check_dll(folder / "lib/net8.0" / (name + ".dll"), work / stage / (name + ".dll"))
        print(stage, len(packages), "direct packages, compiled cleanly")

    shutil.copyfile(work / "legacy/Attach.cs", work / "preview/Attach.cs")
    require((work / "preview/Attach.cs").read_bytes() == (ROOT / "legacy/Attach.cs").read_bytes(), "legacy source mismatch")
    run("dotnet", "build", "preview", "--no-restore", "-c", "Release", "--no-incremental",
        validate=lambda code, output: rejected_legacy(code, output, work / "preview/Attach.cs"))
    print("Unchanged legacy consumer rejected with CS1061 and CS7036")
    run("dotnet", "tool", "install", "Microsoft.DotNet.ApiCompat.Tool", "--version", TOOL,
        "--tool-path", "tools", "--configfile", config)
    api = str(work / "tools/apicompat")
    require(run(api, "--version").strip().split("+")[0] == TOOL, "ApiCompat version")
    refs = [*cache.glob("microsoft.netcore.app.ref/8.*/ref/net8.0"),
            cache / "ivifoundation.visa/8.0.2/lib/net6.0", cache / "opentap/9.32.2/lib/netstandard2.0"]
    require(len(refs) == 3 and all(p.is_dir() for p in refs), "Need isolated .NET 8 targeting pack")
    print("ApiCompat", TOOL, "targeting pack", refs[0].parents[1].name)
    common = ",".join(map(str, refs))
    for suffix, count in SHARED.items():
        name = BASE + suffix
        expected = (ROOT / "diagnostics" / (name + ".txt")).read_text().splitlines()
        require(len(expected) == count, name)
        run(api, "-l", f"legacy/{name}.dll", "-r", f"preview/{name}.dll",
            "--lref", "legacy," + common, "--rref", "preview," + common,
            "--enable-rule-cannot-change-parameter-name",
            validate=lambda code, output: diagnostics(name, code, output, expected))
        print(name, count, "expected diagnostics matched")


if __name__ == "__main__":
    with tempfile.TemporaryDirectory(dir=os.environ.get("TMPDIR") or Path.home()) as scratch:
        verify(Path(scratch))
