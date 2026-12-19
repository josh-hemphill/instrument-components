"""Exercise only locally generated, synthetic OpenTAP plans in disposable hosts."""
import importlib.util
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile

HERE = Path(__file__).resolve().parent
spec = importlib.util.spec_from_file_location("baseline", HERE.parent / "nuget-compatibility/verify.py")
baseline = importlib.util.module_from_spec(spec)
spec.loader.exec_module(baseline)


def main(work):
    work = work.resolve()
    (work / "feed").mkdir()
    baseline.download(work / "feed")
    config = baseline.write_config(work)
    cache = work / "packages"
    env = dict(os.environ, HOME=str(work), DOTNET_CLI_HOME=str(work), NUGET_PACKAGES=str(cache),
               DOTNET_ROLL_FORWARD="Minor", DOTNET_NOLOGO="1", DOTNET_CLI_TELEMETRY_OPTOUT="1",
               XDG_CONFIG_HOME=str(work / "config"), XDG_DATA_HOME=str(work / "data"))
    operations = json.loads(baseline.source("37c104fc8b347aacace97b5a04f2c8561fe73f37", "opentap"))["operations"]
    bindings = {r["stepTypeName"]: r["instrumentType"] if r["instrumentType"] != "ScpiInstrument"
                else "DmmInstrument" for r in operations}
    baseline.require(len(bindings) == len(operations) == 74, "legacy inventory drift")
    for stage, packages in (("legacy", baseline.LEGACY), ("preview", baseline.PREVIEW)):
        baseline.extract(work, stage, packages)
        folder = work / stage
        project = folder / "Consumer.csproj"
        props = "<ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable><OutputType>Exe</OutputType>"
        if stage == "legacy":
            props += "<DefineConstants>LEGACY</DefineConstants>"
        else:
            shutil.copyfile(HERE.parent / "neutral/OpaqueDevice.cs", folder / "OpaqueDevice.cs")
        project.write_text(project.read_text().replace("<PropertyGroup>", "<PropertyGroup>" + props))
        shutil.copyfile(HERE / "Program.cs", folder / "Program.cs")
        subprocess.run(["dotnet", "restore", stage, "--locked-mode", "--configfile", config],
                       cwd=work, env=env, check=True, timeout=240)
        subprocess.run(["dotnet", "build", stage, "-c", "Release", "--no-restore", "-warnaserror"],
                       cwd=work, env=env, check=True, timeout=180)
        output = folder / "bin/Release/net8.0"
        for name in packages:
            baseline.check_dll(output / (name + ".dll"), folder / (name + ".dll"))
        run = work / (stage + "-plans")
        run.mkdir()
        (run / "bindings.json").write_text(json.dumps(bindings))
        if stage == "preview":
            shutil.copytree(work / "legacy-plans/input", run / "input")
        host = subprocess.run(["dotnet", output / "Consumer.dll", folder / "InstrumentComponents.OpenTap.dll"],
                              cwd=run, env=env, check=True, timeout=120, text=True, stdout=subprocess.PIPE)
        print(host.stdout, end="")
        lines = host.stdout.splitlines()
        baseline.require(lines.count(f"PASS {stage} complete") == 1, "missing completion")
        for case in ("pass", "fail", "temperature"):
            baseline.require(sum(line.startswith(f"PASS {case} ") for line in lines)
                             == (2 if stage == "legacy" else 4), f"missing {case} executions")
        for reason in ("resource binding", "columns", "expected V, observed A", "verdict"):
            baseline.require(lines.count("REJECT " + reason) == 1, f"missing control: {reason}")
        if stage == "preview":
            baseline.require(lines.count("REJECT expected C, observed Unknown") == 4, "temperature compatibility")


if __name__ == "__main__":
    with tempfile.TemporaryDirectory(dir=os.environ.get("TMPDIR") or Path.home()) as scratch:
        main(Path(scratch))
