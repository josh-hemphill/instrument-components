"""Process-level acceptance checks. Run from tools/instrument-mock."""
from concurrent.futures import ThreadPoolExecutor
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import time
import unittest

BIN = str(Path(sys.argv.pop(1)).resolve())
DEMO = ["mock", "fixtures/demo.json"]


class Cli(unittest.TestCase):
    def check(self, args, data=b"", code=0, output=b"", diagnostic=b""):
        p = subprocess.run([BIN, *args], input=data, capture_output=True, timeout=10)
        self.assertEqual((p.returncode, p.stdout), (code, output), (args, p.stderr))
        self.assertIn(diagnostic, p.stderr)
        self.assertNotIn(b"panicked", p.stderr)
        if not code:
            self.assertEqual(p.stderr, b"")

    def test_modes(self):
        for ending in (b"", b"\n", b"\r\n"):
            self.check(DEMO, b"READ?" + ending, output=b"1.25\n")
        for name, output in [("demo", b"1.25\n"), ("keithley", b"3.3\n"),
                             ("mixed", "Ω\n00FF0A0D\n64\n".encode())]:
            self.check(["replay", f"fixtures/{name}.json", f"fixtures/{name}.txt"], output=output)

    def test_failures(self):
        for data in [b"", b"READ? ", b"@write READ?", b"@bounded 4 READ?", b"\xff", b"x"*4111]:
            self.check(DEMO, data, 1, diagnostic=b"step 1:")
        self.check(DEMO, b"READ?\nextra", 1, b"1.25\n", b"step 2:")
        for line in [b"TEXT?", b"@bounded 3 TEXT?", b"@raw 2 TEXT?"]:
            self.check(["mock", "fixtures/mixed.json"], b"@write *CLS\n"+line, 1, diagnostic=b"step 2:")
        self.check(["mock", "fixtures/failure.json"], b"@write INIT", 1, diagnostic=b"step 1: Transport")
        for args in [[], ["mock", "absent"], ["replay", DEMO[1], "absent"]]:
            self.check(args, code=2)

    def test_invalid_timeout_before_open(self):
        for value in ("", "0", "61", "bad"):
            p = subprocess.run([BIN, "mock", "absent"], capture_output=True, timeout=5,
                               env=dict(os.environ, INSTRUMENT_MOCK_TIMEOUT=value))
            self.assertEqual((p.returncode, p.stdout), (2, b""))
            self.assertIn(b"INSTRUMENT_MOCK_TIMEOUT", p.stderr)

    def test_limits(self):
        with tempfile.TemporaryDirectory() as directory:
            path = Path(directory) / "case.json"
            args = ["mock", path]
            def fixture(steps):
                return json.dumps(dict(version=1, steps=steps)).encode()
            end = {"close": True}
            q = "x"*4096
            line = b"@bounded 4096 " + q.encode()
            self.assertEqual(len(line), 4110)
            valid = fixture([dict(query=q, max=4096, reply=q), end]).ljust(1 << 20)
            path.write_bytes(valid)
            self.check(args, line+b"\r\n", output=q.encode()+b"\n")
            self.check(args, line+b"x", 1, diagnostic=b"step 1:")
            path.write_bytes(fixture([dict(clear=True)]*4095+[end]))
            self.check(args, b"@clear\n"*4095)
            for invalid in [b' [1,[{"query":"Q?","reply":"x"},{"close":true}]]',
                            valid+b" ", b"\xff", b"{}", b'{"version":1,"version":1,"steps":[{"close":true}]}',
                            fixture([]), fixture([dict(clear=True)]*4096+[end]), fixture([dict(clear=True)])]:
                path.write_bytes(invalid)
                self.check(args, code=2)
            for step in [dict(query=q+"x", reply=""), dict(query="?", reply=q+"x"),
                         dict(raw="?", max=4096, hex="AA"*4097), dict(raw="?", max=1, hex="f"),
                         dict(clear=False), dict(status=256), dict(write=""), dict(write="a\nb"),
                         dict(query="?", reply="Ω", max=1), dict(query="?", reply="", max=0),
                         dict(query="?", reply="", max=4097), dict(write="x", error="unknown")]:
                path.write_bytes(fixture([step, end]))
                self.check(args, code=2)

    def test_flush_and_timeout(self):
        start = time.monotonic()
        with ThreadPoolExecutor(1) as reader, subprocess.Popen(
                [BIN, *DEMO], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                stderr=subprocess.PIPE, env=dict(os.environ, INSTRUMENT_MOCK_TIMEOUT="2")) as p:
            try:
                p.stdin.write(b"READ?\n")
                p.stdin.flush()
                self.assertEqual(reader.submit(p.stdout.readline).result(timeout=4), b"1.25\n")
                self.assertIsNone(p.poll())
                self.assertEqual(p.wait(timeout=5), 1)
                self.assertIn(b"timeout", p.stderr.read())
                self.assertTrue(1.8 <= time.monotonic()-start <= 5)
            finally:
                p.kill()

    def test_closed_diagnostics(self):
        for stalled in (False, True):
            with subprocess.Popen([BIN, *DEMO], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                  stderr=subprocess.PIPE, env=dict(os.environ, INSTRUMENT_MOCK_TIMEOUT="1")) as p:
                try:
                    p.stderr.close()
                    if not stalled:
                        p.stdout.close()
                    p.stdin.write(b"READ?\n")
                    p.stdin.flush()
                    self.assertEqual(p.wait(timeout=4), 1)
                    if stalled:
                        self.assertEqual(p.stdout.read(), b"1.25\n")
                finally:
                    p.kill()

    @unittest.skipUnless(os.name == "posix", "requires POSIX pipe flags")
    def test_full_diagnostics(self):
        read, write = os.pipe()
        try:
            os.set_blocking(write, False)
            with self.assertRaises(BlockingIOError):
                while True:
                    os.write(write, b"x"*4096)
            os.set_blocking(write, True)
            with subprocess.Popen([BIN, *DEMO], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                  stderr=write, env=dict(os.environ, INSTRUMENT_MOCK_TIMEOUT="1")) as p:
                try:
                    p.stdin.write(b"READ?\n")
                    p.stdin.flush()
                    self.assertEqual(p.wait(timeout=4), 1)
                    self.assertEqual(p.stdout.read(), b"1.25\n")
                finally:
                    p.kill()
        finally:
            os.close(read)
            os.close(write)

    def test_broken_output(self):
        with subprocess.Popen([BIN, *DEMO], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                              stderr=subprocess.PIPE) as p:
            p.stdout.close()
            p.stdin.write(b"READ?\n")
            p.stdin.close()
            try:
                self.assertEqual(p.wait(timeout=5), 1)
                self.assertIn(b"step 1: output failed", p.stderr.read())
            finally:
                p.kill()


if __name__ == "__main__":
    unittest.main(verbosity=2)
