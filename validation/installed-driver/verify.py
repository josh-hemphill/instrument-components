"""Reinstall a trusted local TapPackage, then compose a published driver in a separate host."""
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import urllib.request
import xml.etree.ElementTree as ET
import zipfile

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
VERSION = "0.4.0-alpha.4"
PLUGIN = "InstrumentComponents.OpenTap"
META = f"Packages/{PLUGIN}/package.xml"
DLLS = [f"InstrumentComponents{s}.dll" for s in ("", ".OpenTap", ".Abstractions", ".Runtime", ".Workflows")]
EXTERNAL = ["InstrumentComponents." + s for s in ("Scpi", "TestKit", "Drivers.Keithley")]
STAGES = ["initial-installed-list", "uninstall", "install", "verify", "show", "installed-list",
          "managed-installed-mock-plan"]


def require(ok, reason):
    if not ok:
        raise ValueError(reason)


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def inspect_package(package, version=VERSION):
    with zipfile.ZipFile(package) as archive:
        require(sorted(archive.namelist()) == sorted(DLLS + [META]), "archive roster")
        root = ET.fromstring(archive.read(META))
        require(root.tag.split("}")[-1] == "Package" and
                root.get("Name") == PLUGIN and root.get("Version") == version, "package identity")
        paths = [item.attrib["Path"] for item in root.findall("{*}Files/{*}File")]
        require(sorted(paths) == sorted(DLLS), "manifest roster")
        return {name: hashlib.sha256(archive.read(name)).hexdigest() for name in DLLS}


def check_logs(out):
    records = json.loads((out / "execution.json").read_text())
    require([item["name"] for item in records] == STAGES, "validation stages")
    for item in records:
        log = item["name"] + ".log"
        require(item["exitCode"] == 0 and item["log"] == log and
                item["sha256"] == sha(out / log), log)


def check_installed(runtime, expected):
    for name in DLLS:
        require(sha(runtime / name) == expected[name], f"installed bytes: {name}")


def engine(cache):
    folder = cache / "opentap/9.32.2"
    archive = folder / "opentap.9.32.2.nupkg"
    require(sha(archive) == "7cf8ce5269a9bb2a4ed5457e94fe91670e8e6137b45bfbd78cdfaff0fc13c3b1",
            "OpenTAP NuGet archive")
    with zipfile.ZipFile(archive) as package:
        return hashlib.sha256(package.read("lib/netstandard2.0/OpenTap.dll")).hexdigest()


def check_step_inventory(count, coverage):
    steps = coverage["openTapSteps"]
    by_type = {row["stepTypeName"]: row["targetOperation"] for row in steps}
    require(len(steps) == len(by_type) and
            count == coverage["currentStepCount"] == coverage["baselineLegacyStepCount"] + len(steps) == 199,
            "installed step count")
    for operation in ("OscilloscopePollSingle", "OscilloscopeAbortAcquisition",
                      "OscilloscopeConfigurePulseWidthTrigger"):
        require(by_type.get(operation + "Step") == operation, "installed scope step mapping")


def receipt(out, package, digest, expected):
    check_logs(out)
    proof = json.loads((out / "proof.json").read_text())
    for key, ref in [("sourceCheckoutCommit", "HEAD"), ("sourceCheckoutTree", "HEAD^{tree}")]:
        require(proof[key] == subprocess.check_output(["git", "rev-parse", ref], cwd=ROOT, text=True).strip(), key)
    require(proof["packageSha256"] == sha(package) == sha(out / package.name) == digest and
            proof["installedDllSha256"] == expected, "package digest")
    check_installed(out / "runtime", expected)
    consumer = proof["consumer"]
    require(consumer == json.loads((out / "consumer-runtime.json").read_text()), "runtime receipt")
    loaded = {item["identity"].split(",")[0]: item["sha256"] for item in consumer["loadedAssemblies"]}
    require(loaded["OpenTap"] == engine(out / "nuget-cache"), "first host engine")
    for dll in DLLS:
        name = Path(dll).stem
        if name == "InstrumentComponents" and name not in loaded:
            print("Facade unused in first host")
            continue
        require(loaded[name] == expected[dll], name)
        print("First host", name, expected[dll])
    coverage = json.loads((ROOT / "spec/opentap-guidance-coverage.json").read_text())
    check_step_inventory(consumer["stepCount"], coverage)
    require(consumer["architecture"] == "X64" and consumer["actualRuntime"].startswith("8.") and
            consumer["openTapAssembly"] == "9.32.2.0" and
            proof["hardwareValidated"] is False and proof["nativeAotClaim"] is False, "managed scope")
    print("Verified installer stages and original managed mock", digest, flush=True)


def external(app, name):
    file = f"{name.lower()}.{VERSION}.nupkg"
    rows = (HERE.parent / "nuget-compatibility/archives.sha256").read_text().splitlines()
    expected, = [line.split()[0] for line in rows if line.split()[1] == file]
    url = f"https://api.nuget.org/v3-flatcontainer/{name.lower()}/{VERSION}/{file}"
    with urllib.request.urlopen(url, timeout=60) as response:
        (app / file).write_bytes(response.read())
    require(sha(app / file) == expected, file)
    dll = name + ".dll"
    with zipfile.ZipFile(app / file) as archive:
        (app / dll).write_bytes(archive.read("lib/net8.0/" + dll))
    return app / dll


def compose(out, env, *, supplied=None, app=None):
    app = app or out / "external"
    app.mkdir()
    inputs = {Path(name).stem: out / "runtime" / name for name in DLLS}
    if supplied is None:
        supplied = {name: external(app, name) for name in EXTERNAL}
    require(set(supplied) == set(EXTERNAL), "external roster")
    inputs.update(supplied)
    (app / "inputs.json").write_text(json.dumps(inputs, default=str))
    project = ET.fromstring("""<Project Sdk="Microsoft.NET.Sdk">
      <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net8.0</TargetFramework>
      <ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable>
      <TreatWarningsAsErrors>true</TreatWarningsAsErrors></PropertyGroup>
      <ItemGroup><PackageReference Include="OpenTAP" Version="[9.32.2]"/></ItemGroup>
    </Project>""")
    group = project.find("ItemGroup")
    for name, path in inputs.items():
        ref = ET.SubElement(group, "Reference", Include=name)
        ET.SubElement(ref, "HintPath").text = str(path)
    ET.ElementTree(project).write(app / "External.csproj")
    shutil.copyfile(HERE / "Program.cs", app / "Program.cs")
    host = subprocess.run(["dotnet", "run", "-c", "Release", "--", "inputs.json"], cwd=app,
                          check=True, timeout=180, env=dict(env, DOTNET_ROLL_FORWARD="Minor"),
                          stdout=subprocess.PIPE, text=True)
    print(host.stdout, end="")
    lines = host.stdout.splitlines()
    for reason in ("Traffic", "Value", "Unit"):
        require(lines.count("REJECT " + reason) == 1, reason)
    require(lines.count("PASS installed plugin + keithley.2000 synthetic 3.3 V, one open/query/close") == 1,
            "missing managed result")
    require(sha(app / "bin/Release/net8.0/OpenTap.dll") == engine(Path(env["NUGET_PACKAGES"])),
            "second host engine")
    return host.stdout


def main(runtime, work):
    package, = runtime.glob("*.TapPackage")
    digest = sha(package)
    expected = inspect_package(package)
    out = work / "installed"
    env = dict(os.environ, DOTNET_NOLOGO="1", DOTNET_GENERATE_ASPNET_CERTIFICATE="false",
               HOME=str(work), DOTNET_CLI_HOME=str(work), NUGET_PACKAGES=str(work / "packages"),
               XDG_DATA_HOME=str(work / "data"), XDG_CONFIG_HOME=str(work / "config"))
    subprocess.run([sys.executable, ROOT / "tools/validate-opentap-release.py", "--runtime", runtime,
                    "--package", package, "--output", out], cwd=ROOT, check=True, timeout=300, env=env)
    receipt(out, package, digest, expected)
    compose(out, env)


if __name__ == "__main__":
    with tempfile.TemporaryDirectory(dir=os.environ.get("TMPDIR") or Path.home()) as scratch:
        main((ROOT / "dotnet/src/InstrumentComponents.OpenTap/bin/Release/net8.0").resolve(),
             Path(scratch).resolve())
