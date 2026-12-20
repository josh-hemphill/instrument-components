from pathlib import Path
import tempfile
import unittest

from mock_candidate import check_cli, rust_bindings, run


class MockCandidate(unittest.TestCase):
    def test_transfer(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            bundle = root / "bad.tar.gz"
            bundle.write_bytes(b"broken")
            out = root / "out"
            with self.assertRaisesRegex(ValueError, "Bundle digest"):
                run(bundle, "0" * 64, "", "", "", out)
            self.assertFalse(out.exists())

    def test_reports(self):
        names = ["broken_output", "closed_diagnostics", "failures", "flush_and_timeout",
                 "full_diagnostics", "invalid_timeout_before_open", "limits", "modes"]
        linux = [f"test_{n} (__main__.Cli.test_{n}) ... ok" for n in names]
        linux += ["-" * 70, "Ran 8 tests in 3.5s", "OK"]
        windows = linux.copy()
        windows[4] = windows[4][:-2] + "skipped 'requires POSIX pipe flags'"
        windows[-1] = "OK (skipped=1)"
        check_cli(linux, False)
        check_cli(windows, True)
        for lines, win in [(linux, True), (windows, False), (linux[1:], False),
                           (windows[:-1], True), (linux[:-1] + ["FAILED", "OK"], False),
                           (linux[:-1] + ["FAILED"], False), (linux[:-1] + linux[-2:], False),
                           (linux[:-2] + ["Ran 7 tests in 1s", "OK"], False), ([s.replace("full_diagnostics", "other")
                                                   for s in windows], True)]:
            with self.assertRaisesRegex(ValueError, "Unexpected CLI"):
                check_cli(lines, win)

    def test_rust(self):
        hashes = {"instrument-" + n: "a" * 64 for n in
                  ("api", "runtime", "scpi", "testkit", "driver-keithley")}
        rows = [f'''[[package]]
name="{name}"
version="0.4.0"
source="registry+https://github.com/rust-lang/crates.io-index"
checksum="{digest}"
''' for name, digest in hashes.items()]
        with tempfile.TemporaryDirectory() as temp:
            lock = Path(temp) / "Cargo.lock"
            data = "".join(rows)
            lock.write_text(data)
            self.assertEqual(rust_bindings(lock, hashes), hashes)
            for mutation in (data + rows[0], data.replace("0.4.0", "0.4.1"),
                             data.replace("a" * 64, "b" * 64), data.replace("registry+", "git+"),
                             data.replace("driver-keithley", "driver-rigol"), "".join(rows[1:])):
                lock.write_text(mutation)
                with self.assertRaises(ValueError):
                    rust_bindings(lock, hashes)


if __name__ == "__main__":
    unittest.main()
