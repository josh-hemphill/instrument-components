"""Build private, unreviewed Rust sync evidence from two frozen vendor corpora."""
import argparse
import hashlib
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import tomllib

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
sys.path.insert(0, str(ROOT / "tools"))
import model_qualification as ledger
from model_qualification import require

SOURCES = {
    "keithley": ("aa7e475ec9e63a0ccad50d00f6d097aa914d3adf",
                 "fdf3b67406ce2ff0eff4369a62e11e943a67850ffff6773caa07ca9c762e3397",
                 "Keithley Instruments", ["2000", "2602B", "DMM6500"]),
    "keysight": ("7478da03e7427b1f1606bd53d6276e575dd4d719",
                 "c5e3decad5acdb6597cdc63f90707c11ee477cdfc3b8bb4f38efcc2d538dadba",
                 "Keysight Technologies", ["34410A", "34461A", "34465A"]),
}
OP = "DmmMeasureVoltageDc"


def digest(data):
    return hashlib.sha256(data).hexdigest()


def check_packages(pins):
    expected = {name: pins[name] for name in (
        "instrument-api", "instrument-driver-keithley", "instrument-driver-keysight",
        "instrument-scpi", "instrument-testkit")}
    expected["instrument-runtime"] = "e20843138da612ffb57e374754cc04276e0182b06c9ae4a40557dada00830aa9"
    packages = tomllib.loads((HERE / "Cargo.lock").read_text())["package"]
    actual = {p["name"]: p["checksum"] for p in packages if p["version"] == "0.4.0-alpha.4"
              and p.get("source") == "registry+https://github.com/rust-lang/crates.io-index"}
    require(len(packages) == 7 and actual == expected, "package pins")


def cases(raw, checksum):
    require(digest(raw) == checksum, "source digest")
    rows = json.loads(raw, object_pairs_hook=ledger.unique)["cases"]
    index = {c["id"]: c for c in rows}
    require(len(index) == len(rows), "duplicate case")
    return index


def transcript(index, driver, failure):
    key = f"{driver}|B|{OP}-0" + ("-transport-failure" if failure else "")
    case = index[key]
    query, close = case["script"]
    command = ':SENS:FUNC "VOLT:DC";:READ?' if driver == "keithley.dmm6500" else ":MEAS:VOLT:DC?"
    request = dict(kind="query", message=command, response="3.3")
    expected = dict(id=key, calls=[dict(operation=OP, arguments=dict(range=None))],
                    script=[request, dict(kind="close")])
    if failure:
        request["error"] = "Transport"
        expected["expectedError"] = "Transport"
        outcome = case["expectedError"]
    else:
        expected["expected"] = dict(kind="quantity", value=3.3, unit="Volt")
        outcome = "{value} {unit} Valid".format(**case["expected"])
    require(case == expected, key)
    return ["1", "query:" + query["message"], outcome, close["kind"] + ":", "1"]


def inputs():
    rules, pins, _ = ledger.inventory()
    check_packages(pins)
    entries = {}
    for vendor, (revision, checksum, manufacturer, models) in SOURCES.items():
        repo = ROOT.parent / ("instrument-components-" + vendor)
        index = cases(subprocess.check_output(["git", "-C", repo, "show", revision + ":cases.json"]), checksum)
        for model in models:
            driver = vendor + "." + model.lower()
            rule = ["generated", driver, "scpi", manufacturer, model]
            require("\t".join(rule) in rules, "identity rule")
            scope = dict(zip(ledger.RULE.split(), rule, strict=True), operation=OP, language="rust",
                         mode="sync", packageSha256=pins["instrument-driver-" + vendor],
                         revision=revision, options="default inventory, range=None", channel="none",
                         firmware="synthetic", transport="script", provider="instrument-testkit",
                         deviceId="redacted-" + digest(driver.encode())[:16])
            entries[driver] = (scope, dict(positive=transcript(index, driver, False),
                                           rejection=transcript(index, driver, True)))
    return entries


def observations(entries, output):
    seen = {driver: {} for driver in entries}
    for line in output.splitlines():
        driver, manufacturer, model, path, *events = line.split("\t")
        scope, expected = entries[driver]
        require((manufacturer, model) == (scope["manufacturer"], scope["model"]), "identity")
        require(path not in seen[driver] and events == expected[path], "duplicate or mismatched result")
        seen[driver][path] = events
    require(len(seen) == 6 and all(len(paths) == 2 for paths in seen.values()), "incomplete replay")
    return seen


def store(folder, obj):
    data = json.dumps(obj, sort_keys=True, indent=2).encode()
    key = digest(data)
    (folder / (key + ".json")).write_bytes(data)
    return key


def publish(destination, entries, output, at, expires, url):
    actual = observations(entries, output)
    with tempfile.TemporaryDirectory(dir=destination.parent) as scratch:
        folder = Path(scratch) / "ledger"
        folder.mkdir()
        runs = []
        for driver, (scope, expected) in entries.items():
            identity = dict(scope=scope, kind="mock", at=at, expires=expires, url=url)
            artifacts = {role: store(folder, dict(identity=identity, role=role, data=data))
                         for role, data in [("expected", expected), ("actual", actual[driver])]}
            runs.append(store(folder, dict(**identity, passed=True, **artifacts)))
        (folder / "ledger.json").write_text(json.dumps(dict(runs=runs)))
        rows = ledger.evaluate(folder, {}, at)["rows"]
        require(len(rows) == 6 and all(r["mock"]["status"] == "unreviewed" and
                r["hardware"]["status"] == "unknown" for r in rows), "unexpected status")
        require(not destination.exists() and not destination.is_symlink(), "destination exists")
        folder.rename(destination)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("destination", type=Path)
    for name in ("at", "expires", "url"):
        parser.add_argument("--" + name, required=True)
    args = parser.parse_args()
    entries = inputs()
    output = subprocess.check_output(["cargo", "+stable", "run", "--locked", "--offline", "--quiet"],
                                     cwd=HERE, text=True)
    publish(args.destination, entries, output, args.at, args.expires, args.url)
    print(output, end="")
    print("6 unreviewed mock runs, hardware unknown")
