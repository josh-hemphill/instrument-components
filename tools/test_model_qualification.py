"""Synthetic fixtures only. No hardware or public verification claims."""
import hashlib
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

import model_qualification as q

START = "2026-01-01T00:00:00Z"
NOW = "2026-01-02T00:00:00Z"
END = "2026-01-03T00:00:00Z"
MOCK = {"positive": ["*CLS", "READ?", "1.25"], "rejection": ["invalid range", "InvalidArgument"]}
TARGET = {"unit": "V", "value": "1.25", "tolerance": "0.01"}
OBSERVED = {"unit": "V", "value": "1.25", "safeCleanup": True}


class Fixture(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.path = Path(tmp.name)
        self.scope = dict(registration="generated", driver="keysight.34410a", scheme="scpi",
                          manufacturer="Keysight Technologies", model="34410A",
                          operation="DmmMeasureVoltageDc", language="rust", mode="sync",
                          packageSha256=q.inventory()[1]["instrument-driver-keysight"],
                          revision="a"*40, options="fixed-range", channel="1", firmware="rev1",
                          transport="GPIB", provider="example", deviceId="redacted-"+"1"*16)
        self.runs = []
        self.reviews = {}

    def store(self, obj):
        data = json.dumps(obj).encode()
        digest = hashlib.sha256(data).hexdigest()
        (self.path / (digest + ".json")).write_bytes(data)
        return digest

    def add(self, kind="mock", *, expected=None, actual=None, passed=True,
            reviewed=True, at=START, expires=END, url="https://example.org/runs/1", **scope):
        identity = dict(scope=self.scope | scope, kind=kind, at=at, expires=expires,
                        url=url)
        run = dict(identity, passed=passed)
        for role, data in [("expected", expected), ("actual", actual)]:
            if data is None:
                data = MOCK if kind == "mock" else (TARGET if role == "expected" else OBSERVED)
            run[role] = self.store(dict(identity=identity, role=role, data=data))
        digest = self.store(run)
        self.runs.append(digest)
        if reviewed:
            self.reviews[digest] = "fixture reviewer"
        return run

    def report(self, when=NOW):
        (self.path / "ledger.json").write_text(json.dumps(dict(runs=self.runs)))
        return q.evaluate(self.path, self.reviews, when)

    def status(self, kind="mock", when=NOW):
        return self.report(when)["rows"][0][kind]["status"]


class ScopeTests(Fixture):
    def test_history_and_identity(self):
        self.add()
        report = self.report()
        self.assertEqual(report["rows"][0]["scope"], self.scope)
        for file in ["device-execution-evidence.json", "managed-evidence-history.json"]:
            data = (q.ROOT / "spec" / file).read_bytes()
            self.assertEqual(report["history"][file], hashlib.sha256(data).hexdigest())

    def test_exact_registration_operations(self):
        self.scope.update(driver="keysight.33210a", model="33210A", manufacturer="Agilent",
                          operation="QueryIdentity")
        self.add()
        self.add(registration="commissioned", operation="FunctionGeneratorSetFrequency")
        self.add(manufacturer="Agilent Technologies", reviewed=False)
        self.assertEqual(len(self.report()["rows"]), 3)
        self.add(operation="FunctionGeneratorSetFrequency")
        with self.assertRaisesRegex(ValueError, "outside registration"):
            self.report()

    def test_invalid_scopes(self):
        for field, value in dict(packageSha256="0"*64, model="34401A", scheme="hpib",
                                driver="unknown", registration="other", operation="Shutdown!",
                                manufacturer="*", channel="", options=" ", revision="main",
                                language="dotnet", mode="async", deviceId="serial").items():
            with self.subTest(field=field), self.assertRaises(ValueError):
                q.check_scope(self.scope | {field: value}, q.inventory())


class IntegrityTests(Fixture):
    def test_no_inheritance(self):
        self.add()
        for key in ["channel", "firmware", "provider", "options", "transport", "operation",
                    "revision", "deviceId"]:
            value = {"operation": "DmmMeasureCurrentDc", "revision": "b"*40,
                     "deviceId": "redacted-"+"2"*16}.get(key, "alternative")
            self.add("hardware", **{key: value})
        rows = self.report()["rows"]
        self.assertEqual(len(rows), 9)
        for row in rows:
            unknown = "hardware" if row["scope"] == self.scope else "mock"
            self.assertEqual(row[unknown], {"status": "unknown"})

    def test_swapped_role_and_cross_scope(self):
        first = self.add()
        second = self.add(channel="2")
        for bad in [first["actual"], second["expected"]]:
            with self.subTest(bad=bad), self.assertRaisesRegex(ValueError, "misbound"):
                self.runs = [self.store(first | {"expected": bad})]
                self.report()

    def test_digest_and_missing(self):
        run = self.add()
        path = self.path / (run["actual"] + ".json")
        path.write_text("{}")
        with self.assertRaisesRegex(ValueError, "digest mismatch"):
            self.report()
        path.unlink()
        with self.assertRaises(FileNotFoundError):
            self.report()

    def test_later_corruption_blocks_older_credit(self):
        self.add()
        self.assertEqual(self.status(), "mock-verified")
        later = self.add(at=NOW)
        (self.path / (later["actual"] + ".json")).write_text("{}")
        with self.assertRaisesRegex(ValueError, "digest mismatch"):
            self.report()

    def test_tie_and_unexpected_field(self):
        run = self.add()
        self.add(passed=False)
        with self.assertRaisesRegex(ValueError, "ambiguous"):
            self.report()
        self.runs = [self.store(run | {"status": "mock-verified"})]
        with self.assertRaisesRegex(ValueError, "expected fields"):
            self.report()

    def test_duplicate_keys(self):
        path = self.path / "ledger.json"
        path.write_text('{"runs":[],"runs":[]}')
        with self.assertRaisesRegex(ValueError, "duplicate"):
            q.read(path)


class DecisionTests(Fixture):
    def test_independent_channels(self):
        self.add()
        self.assertEqual(self.status(), "mock-verified")
        self.assertEqual(self.status("hardware"), "unknown")
        self.add("hardware")
        self.assertEqual(self.status("hardware"), "hardware-verified")
        self.assertEqual(self.status(), "mock-verified")

    def test_no_fallback(self):
        for kind in q.KINDS:
            for result, change in [("failed", dict(passed=False)),
                                   ("unreviewed", dict(reviewed=False)),
                                   ("stale", dict(expires=NOW))]:
                with self.subTest(kind=kind, result=result):
                    self.runs.clear()
                    self.reviews.clear()
                    self.add(kind)
                    self.add(kind, at="2026-01-01T01:00:00Z", **change)
                    self.assertEqual(self.status(kind), result)
                    report = self.report()
                    self.runs.reverse()
                    self.assertEqual(self.report(), report)


class RejectionTests(Fixture):
    def test_expiry(self):
        self.add()
        self.assertEqual(self.status(when=START), "mock-verified")
        self.assertEqual(self.status(when="2026-01-02T23:59:59Z"), "mock-verified")
        self.assertEqual(self.status(when=END), "stale")
        self.assertEqual(self.status(when="2026-01-03T00:00:01Z"), "stale")
        with self.assertRaises(ValueError):
            self.report("2025-12-31T23:59:59Z")
        self.add(at=NOW, expires=NOW)
        with self.assertRaises(ValueError):
            self.report()

    def test_tolerance_and_cleanup(self):
        for value, valid in [("1.241", True), ("1.24", True), ("1.26", True),
                             ("1.2600000000000000001", False), ("1.239", False)]:
            self.assertEqual(q.matches("hardware", TARGET, OBSERVED | dict(value=value)), valid)
        self.add("hardware", actual=OBSERVED | dict(safeCleanup=False))
        self.assertEqual(self.status("hardware"), "failed")
        self.assertFalse(q.matches("hardware", TARGET, OBSERVED | dict(unit="mV")))

    def test_invalid_numeric(self):
        for value in [True, False, "NaN", "Inf", "-Inf", "1e999", "-1", ""]:
            with self.subTest(value=value), self.assertRaises(ValueError):
                q.matches("hardware", TARGET | dict(tolerance=value), OBSERVED)
        with self.assertRaises(ValueError):
            q.matches("hardware", TARGET, OBSERVED | dict(safeCleanup=1))

    def test_mock_requires_both(self):
        self.add(actual=MOCK | dict(rejection=["unexpected success"]))
        self.assertEqual(self.status(), "failed")
        for bad in [{}, dict(positive=[]), MOCK | dict(rejection=[]),
                    MOCK | dict(rejection=MOCK["positive"])]:
            with self.assertRaises(ValueError):
                q.matches("mock", bad, bad)

    def test_no_self_approval(self):
        self.add("hardware", reviewed=False)
        self.assertEqual(self.status("hardware"), "unreviewed")
        self.reviews["0"*64] = "other"
        with self.assertRaises(ValueError):
            self.report()


class CliTests(Fixture):
    def invoke(self):
        reviews = self.path / "reviews.json"
        reviews.write_text(json.dumps(self.reviews))
        return subprocess.run([sys.executable, q.__file__, self.path, "--reviews", reviews,
                               "--as-of", NOW], text=True, capture_output=True)

    def test_run_links(self):
        for url in ["https://example.org:65535/run", "https://example.org:443/run?id=42",
                    "https://127.0.0.1/a%20b"]:
            with self.subTest(url=url):
                self.runs.clear()
                self.reviews.clear()
                self.add(url=url)
                self.report()
                result = self.invoke()
                self.assertEqual(result.returncode, 0, result.stderr)
                self.assertIn("mock-verified", result.stdout)
        for authority in ["example.org:65536", "example.org:99999", "example.org:0",
                          "example..org", "x.-bad", "bad-.org", "a"*64, "256.0.0.1",
                          "user@example.org", "example.org:", "example.org?query=x"]:
            with self.subTest(authority=authority):
                self.runs.clear()
                self.reviews.clear()
                self.add(url=f"https://{authority}/run")
                (self.path / "ledger.json").write_text(json.dumps(dict(runs=self.runs)))
                result = self.invoke()
                self.assertEqual(result.returncode, 2)
                self.assertEqual(result.stdout, "")

    def test_empty(self):
        expected = self.report()
        result = self.invoke()
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(json.loads(result.stdout), expected)
        self.assertEqual(expected["rows"], [])

    def test_no_partial_output(self):
        self.add()
        self.report()
        ledger = self.path / "ledger.json"
        ledger.write_text(json.dumps(dict(runs=self.runs + ["../outside"])))
        result = self.invoke()
        self.assertEqual(result.returncode, 2)
        self.assertEqual(result.stdout, "")
        self.assertIn("invalid digest", result.stderr)


if __name__ == "__main__":
    unittest.main()
