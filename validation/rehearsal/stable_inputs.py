"""Select the already-qualified shared inputs from one trusted stable SDK run."""

import json
from pathlib import Path

from produce import CRATES, NUGETS, inventory, sha, version

ROOT_PACKAGES = {
    "instrument-core", "instrument-visa", "InstrumentComponents.Visa",
    "InstrumentComponents.OpenTap", "InstrumentComponents.OpenTap.Visa",
}
SDK_PACKAGES = (set(CRATES) | set(NUGETS)) - ROOT_PACKAGES


def read(path):
    return json.loads(path.read_bytes())


def select(directory, rows, names, field):
    selected = {}
    for row in rows:
        name = row["package"]
        if name not in names or name in selected:
            raise ValueError("Unexpected or repeated package: " + name)
        path = directory / inventory()[name]
        if Path(row[field]).name != path.name or sha(path) != row["sha256"]:
            raise ValueError("Stable archive mismatch: " + name)
        selected[name] = path
    if set(selected) != names:
        raise ValueError("Incomplete stable inventory")
    return selected


def stable_inputs(feed, root, digest, revision):
    manifest = feed / "packages.json"
    if sha(manifest) != digest:
        raise ValueError("SDK digest mismatch")
    receipt = read(root / "integrity.json")
    candidate = read(feed / "candidate.json")
    proof = root / "proof.json"
    if (candidate["base"] != revision or receipt["candidate"] != candidate
            or receipt["framework"] != "net8.0" or receipt["hardwareValidated"] is not False
            or receipt["sdkInventorySha256"] != digest
            or receipt["rootProofSha256"] != sha(proof)):
        raise ValueError("Stable receipt mismatch")
    record = read(proof)
    if (record["sourceCommit"] != revision or record["helperSourceCommit"] != revision
            or record["framework"] != "net8.0" or record["hardwareValidated"] is not False):
        raise ValueError("Root source mismatch")
    rows = [r for r in read(manifest) if r["package"] in SDK_PACKAGES]
    if any(r["version"] != version(r["package"]) for r in rows if r["package"] in CRATES):
        raise ValueError("SDK package version mismatch")
    sdk = select(feed, rows, SDK_PACKAGES, "archive")
    packages = select(root / "packages", record["referenceCandidatePackages"], ROOT_PACKAGES, "file")
    return sdk | packages


def verify_shared(receipt, hashes, revision, digest, integrity):
    expected = {n: hashes[n] for n in SDK_PACKAGES | ROOT_PACKAGES}
    if receipt != dict(sourceCommit=revision, sdkInventorySha256=digest,
                       rootIntegritySha256=integrity, shared=expected):
        raise ValueError("Shared package receipt mismatch")
