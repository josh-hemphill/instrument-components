"""Exercise managed tests on the stable producer's staged source, without hardware."""
import argparse
import json
import os
from pathlib import Path
import runpy
import subprocess
import tarfile
import xml.etree.ElementTree as ET

from rehearse import ROOT, sha, stage

execute = runpy.run_path(str(ROOT / "tools/qualification_logs.py"))["execute_logged"]
SUITES = [("InstrumentComponents" + suffix + ".Tests", "net8.0")
          for suffix in ("", ".Runtime", ".Visa", ".OpenTap", ".OpenTap.Visa")]
SUITES += [("InstrumentComponents.Helpers.Tests", tfm) for tfm in ("net8.0", "net10.0")]
MARKER = "PASS OpenTAP neutral fixture plan; no hardware accessed"


def passed(path, assembly):
    root = ET.parse(path).getroot()
    summary, = root.findall("{*}ResultSummary")
    counters, = summary.findall("{*}Counters")
    results = root.findall("{*}Results/{*}UnitTestResult")
    definitions = root.findall("{*}TestDefinitions/{*}UnitTest")
    if (summary.get("outcome") != "Completed" or not results or len(results) != len(definitions)
            or any(counters.get(k) != str(len(results)) for k in ("total", "passed", "executed"))
            or any(counters.get(k) != "0" for k in ("failed", "notExecuted"))
            or any(v != "0" for k, v in counters.items() if k not in ("total", "passed", "executed"))):
        raise ValueError("Incomplete test run")
    expected = {}
    for item in definitions:
        method, = item.findall("{*}TestMethod")
        execution, = item.findall("{*}Execution")
        key = item.get("id")
        if (not key or key in expected or not execution.get("id") or not item.get("name")
                or Path(method.attrib["codeBase"]) != assembly
                or Path(item.attrib["storage"].lower()) != Path(str(assembly).lower())):
            raise ValueError("Invalid test definition")
        expected[key] = (execution.get("id"), item.get("name"))
    for row in results:
        if (row.get("outcome") != "Passed"
                or expected.pop(row.get("testId"), None) != (row.get("executionId"), row.get("testName"))):
            raise ValueError("Unmatched or failed test")
    return len(results)


def run(candidate, out):
    out = out.resolve()
    if ROOT in out.parents or out.exists():
        raise ValueError("Use a fresh directory outside the checkout")
    out.mkdir(parents=True)
    revision = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=ROOT, text=True).strip()
    source = out / "source"
    archive = out / "source.tar"
    subprocess.run(["git", "archive", "--format=tar", "-o", archive, revision], cwd=ROOT, check=True)
    with tarfile.open(archive) as tar:
        tar.extractall(source, filter="data")
    archive.unlink()
    receipt = out / "candidate.json"
    receipt.write_bytes(candidate.read_bytes())
    if json.loads(receipt.read_bytes()) != dict(base=revision, substitutions=stage(source)):
        raise ValueError("Producer candidate differs from staged source")

    env = dict(os.environ, DOTNET_CLI_HOME=str(out / "home"), DOTNET_NOLOGO="1",
               DOTNET_ROLL_FORWARD="Minor", NUGET_PACKAGES=str(out / "packages"),
               NUGET_HTTP_CACHE_PATH=str(out / "http"))
    # Keep OpenTAP inputs and outputs inside the rehearsal and compare the committed goldens.
    for key in ("INSTRUMENT_RESOURCE", "INSTRUMENT_COMPONENTS_REPO_ROOT", "UPDATE_OPENTAP_GOLDEN",
                "INSTRUMENT_COMPONENTS_RUNTIME_RECEIPT", "INSTRUMENT_COMPONENTS_EXPECTED_RUNTIME_MAJOR"):
        env.pop(key, None)
    records = []

    def phase(name, *args):
        row = execute(name, ["dotnet", *args], cwd=source, env=env, output=out)
        records.append(row)
        (out / "execution.json").write_text(json.dumps(records, indent=2) + "\n")
        if row["exitCode"]:
            raise RuntimeError("Failed " + name + ", see " + row["log"])
        return (out / row["log"]).read_text(encoding="utf-8")

    phase("info", "--info")
    phase("solution", "build", "dotnet/InstrumentComponents.sln", "-c", "Release")
    suites = {}
    for project, tfm in SUITES:
        name = project + "-" + tfm
        directory = source / "dotnet/tests" / project
        trx = out / (name + ".trx")
        phase(name, "test", directory / (project + ".csproj"), "-c", "Release", "-f", tfm,
              "--filter", "Category!=Hardware", "--results-directory", out,
              "--logger", "trx;LogFileName=" + trx.name)
        assembly = directory / "bin/Release" / tfm / (project + ".dll")
        suites[name] = dict(passed=passed(trx, assembly), trxSha256=sha(trx), dllSha256=sha(assembly))
    text = phase("plan", "run", "--project", "dotnet/examples/OpenTapMockPlan", "-c", "Release")
    if text.splitlines().count(MARKER) != 1:
        raise ValueError("Missing or repeated OpenTAP marker")
    proof = dict(sourceCommit=revision, candidateSha256=sha(receipt), suites=suites,
                 executionSha256=sha(out / "execution.json"), hardwareValidated=False)
    (out / "proof.json").write_text(json.dumps(proof, indent=2) + "\n")
    print("Passed", sum(row["passed"] for row in suites.values()), "managed tests and mock plan")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("candidate", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    run(args.candidate, args.output)
