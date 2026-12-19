"""Evaluate an offline Rust sync evidence ledger. No transport or discovery."""
import argparse
import hashlib
import json
import re
import sys
import tomllib
from datetime import datetime
from fractions import Fraction
from ipaddress import IPv4Address
from pathlib import Path
from urllib.parse import urlsplit

from qualification_logs import sha

ROOT = Path(__file__).resolve().parents[1]
INVENTORY = ROOT / "validation/model-inventory"
PAGE = ROOT / "docs-site/docs/model-inventory.md"
HISTORY = ("device-execution-evidence.json", "managed-evidence-history.json")
RULE = "registration driver scheme manufacturer model"
SCOPE = RULE + " operation language mode packageSha256 revision options channel firmware transport provider deviceId"
RUN = "scope kind at expires url"
KINDS = ("mock", "hardware")


def require(condition, message):
    if not condition:
        raise ValueError(message)


def fields(obj, names):
    require(type(obj) is dict and set(obj) == set(names.split()), f"expected fields {names}")


def unique(pairs):
    result = {}
    for key, value in pairs:
        require(key not in result, "duplicate JSON key")
        result[key] = value
    return result


def read(path, digest=None):
    data = path.read_bytes()
    if digest is not None:
        require(hashlib.sha256(data).hexdigest() == digest, "artifact digest mismatch")
    return json.loads(data.decode("utf-8"), object_pairs_hook=unique)


def artifact(directory, digest):
    require(isinstance(digest, str) and re.fullmatch("[0-9a-f]{64}", digest), "invalid digest")
    path = directory / (digest + ".json")
    require(not path.is_symlink(), "linked artifact")
    return read(path, digest)


def text(value):
    require(isinstance(value, str) and value.isprintable() and value.strip() == value
            and value, "expected nonempty exact text")
    value.encode("utf-8")
    return value


def instant(value):
    require(re.fullmatch(r"[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}Z", text(value)),
            "expected UTC timestamp")
    return datetime.fromisoformat(value)


def validate_link(value):
    # Restrict evidence links to ASCII DNS names or canonical IPv4, no credentials.
    parts = urlsplit(text(value))
    host = parts.hostname or ""
    labels = host.split(".")
    require(parts.scheme == "https" and re.fullmatch(r"[A-Za-z0-9.-]+(?::[0-9]{1,5})?", parts.netloc)
            and len(host) <= 253 and all(re.fullmatch(r"[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?", label)
                                         for label in labels), "invalid HTTPS host")
    if labels[-1].isdigit():
        IPv4Address(host)
    require(parts.port != 0 and parts.path.strip("/") and value.isascii() and value.count("#") <= 1
            and re.fullmatch(r"[A-Za-z0-9._~:/?#@!$&'()+,;=%*-]+", value)
            and not re.search(r"%(?![0-9A-Fa-f]{2})", value), "invalid run URL")


def inventory():
    # The Docs job first compares the page with the locked descriptor consumer.
    rules = (INVENTORY / "rules.tsv").read_text().splitlines()
    require(len(set(rules)) == len(rules) == 92, "unexpected identity inventory")
    packages = tomllib.loads((INVENTORY / "Cargo.lock").read_text())["package"]
    pins = {p["name"]: p["checksum"] for p in packages
            if p["version"] == "0.4.0-alpha.4"
            and p.get("source") == "registry+https://github.com/rust-lang/crates.io-index"}
    declarations = {}
    group = None
    for line in PAGE.read_text(encoding="utf-8").splitlines():
        heading = re.fullmatch("## Operations declared by (generated|commissioned) factories", line)
        if heading:
            group = heading[1]
        elif group and line.startswith("- "):
            names = re.findall(r"`([^`]+)`", line)
            require(len(names) > 1 and (group, names[0]) not in declarations, "invalid declarations")
            declarations[group, names[0]] = set(names[1:])
    require(len(declarations) == 61, "incomplete inventory")
    return set(rules), pins, declarations


def check_scope(scope, catalog):
    fields(scope, SCOPE)
    for value in scope.values():
        require("*" not in text(value), "wildcard scope")
    rules, pins, declarations = catalog
    require("\t".join(scope[k] for k in RULE.split()) in rules, "unknown identity")
    require(scope["operation"] in declarations[scope["registration"], scope["driver"]],
            "operation outside registration")
    package = "instrument-driver-" + scope["driver"].split(".")[0]
    require(scope["packageSha256"] == pins[package], "wrong package")
    require((scope["language"], scope["mode"]) == ("rust", "sync"), "unsupported runtime")
    require(re.fullmatch("[0-9a-f]{40}", scope["revision"]), "invalid revision")
    require(re.fullmatch("redacted-[0-9a-f]{16}", scope["deviceId"]), "use a redacted identifier")
    return tuple(scope[k] for k in SCOPE.split())


def number(value):
    # Bounded decimal strings avoid binary rounding at the tolerance boundary.
    require(re.fullmatch(r"-?[0-9]{1,32}(?:\.[0-9]{1,32})?", text(value)), "invalid decimal")
    return Fraction(value)


def matches(kind, expected, actual):
    if kind == "mock":
        for transcript in (expected, actual):
            fields(transcript, "positive rejection")
            for events in transcript.values():
                require(type(events) is list and events, "missing transcript")
                for event in events:
                    text(event)
        require(expected["positive"] != expected["rejection"], "indistinguishable transcripts")
        return actual == expected
    fields(expected, "unit value tolerance")
    fields(actual, "unit value safeCleanup")
    tolerance = number(expected["tolerance"])
    require(tolerance >= 0 and type(actual["safeCleanup"]) is bool, "invalid physical observation")
    delta = abs(number(expected["value"]) - number(actual["value"]))
    return (text(expected["unit"]) == text(actual["unit"])
            and delta <= tolerance and actual["safeCleanup"])


def evaluate(directory, reviews, as_of):
    ledger = read(directory / "ledger.json")
    fields(ledger, "runs")
    require(type(ledger["runs"]) is list, "expected run list")
    require(type(reviews) is dict, "expected review index")
    for reviewer in reviews.values():
        text(reviewer)
    now = instant(as_of)
    catalog = inventory()
    rows = {}
    seen = set()
    for digest in ledger["runs"]:
        run = artifact(directory, digest)
        fields(run, RUN + " expected actual passed")
        scope = run["scope"]
        key = check_scope(scope, catalog)
        kind = run["kind"]
        require(kind in KINDS and type(run["passed"]) is bool, "invalid run")
        validate_link(run["url"])
        at, expiry = instant(run["at"]), instant(run["expires"])
        require(at <= now and at < expiry, "future or invalid run time")
        event = (key, kind, at)
        require(event not in seen, "ambiguous attempt")
        seen.add(event)
        identity = {k: run[k] for k in RUN.split()}
        proof = {}
        for role in ("expected", "actual"):
            record = artifact(directory, run[role])
            fields(record, "identity role data")
            require(record["identity"] == identity and record["role"] == role, "misbound artifact")
            proof[role] = record["data"]
        verified = matches(kind, **proof)
        if not run["passed"] or not verified:
            status = "failed"
        elif now >= expiry:
            status = "stale"
        elif digest not in reviews:
            status = "unreviewed"
        else:
            status = kind + "-verified"
        row = rows.setdefault(key, {"scope": scope, **{k: {"status": "unknown"} for k in KINDS}})
        if run["at"] > row[kind].get("at", ""):
            row[kind] = {**run, "sha256": digest, "reviewer": reviews.get(digest), "status": status}
            del row[kind]["scope"]
    require(set(reviews) <= set(ledger["runs"]), "review outside ledger")
    return {"asOf": as_of, "history": {p: sha(ROOT / "spec" / p) for p in HISTORY},
            "rows": [rows[k] for k in sorted(rows)]}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", type=Path)
    parser.add_argument("--reviews", required=True, type=Path)
    parser.add_argument("--as-of", required=True)
    args = parser.parse_args()
    try:
        result = evaluate(args.directory, read(args.reviews), args.as_of)
        print(json.dumps(result, sort_keys=True, indent=2))
    except (OSError, ValueError, KeyError, RecursionError) as error:
        print(f"Invalid evidence: {error}", file=sys.stderr)
        return 2
    return 0


if __name__ == "__main__":
    sys.exit(main())
