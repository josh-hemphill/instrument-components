"""Offline controls for public archive and consumer checks."""

import base64
import hashlib
import json
from pathlib import Path
import tempfile
import unittest
import public_registry_gate as gate


class Public(unittest.TestCase):
    def test_inventory(self):
        pins = gate.pins()
        self.assertEqual(len(pins), 31)
        self.assertEqual(sum(v["url"].endswith(".crate") for v in pins.values()), 15)
        self.assertEqual(sum(v["version"] == gate.HELPER for v in pins.values()), 6)
        self.assertEqual(len(gate.CARGO), 6)
        self.assertEqual(len(gate.NUGET), 6)

    def setUp(self):
        d = tempfile.TemporaryDirectory()
        self.addCleanup(d.cleanup)
        self.out = Path(d.name)
        self.expected = gate.pins()
        self.cache = self.out / "nuget-cache"
        self.assets = dict(packageFolders={str(self.cache): {}}, libraries={})
        self.lock = ""
        self.proof = dict(
            mode="fresh-public-registry",
            framework="net8.0",
            rid="linux-x64",
            payloadSourceCommit="commit",
            helperSourceCommit="commit",
            hardwareAccessed=False,
            nativeExecuted=True,
            packages=[],
        )

        def write(path, data):
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(data)
            return hashlib.sha256(data).hexdigest()

        self.proof["nativeSha256"] = write(self.out / "native/Preview", b"native")
        for n in sorted(gate.CARGO | gate.NUGET):
            v = gate.SDK
            data = n.encode()
            row = dict(name=n, version=v)
            if n in gate.CARGO:
                digest = write(
                    self.out / "cargo-home/registry/cache/test" / f"{n}-{v}.crate", data
                )
                self.lock += f'[[package]]\nname="{n}"\nversion="{v}"\nsource="registry+https://github.com/rust-lang/crates.io-index"\nchecksum="{digest}"\n'
                row.update(
                    ecosystem="Cargo", archiveSha256=digest, registryChecksum=digest
                )
            else:
                path = f"{n.lower()}/{v}"
                digest = write(self.cache / path / f"{n.lower()}.{v}.nupkg", data)
                content = base64.b64encode(
                    hashlib.sha512(data + b"content").digest()
                ).decode()
                (self.cache / path / f"{n.lower()}.{v}.nupkg.sha512").write_bytes(
                    base64.b64encode(hashlib.sha512(data).digest())
                )
                (self.cache / path / ".nupkg.metadata").write_text(
                    json.dumps(
                        dict(
                            source="https://api.nuget.org/v3/index.json",
                            contentHash=content,
                        )
                    )
                )
                self.assets["libraries"][n + "/" + v] = dict(
                    type="package",
                    path=path,
                    sha512=content,
                )
                row.update(ecosystem="NuGet", sha256=digest)
            self.expected[n]["sha256"] = digest
            self.proof["packages"].append(row)
        self.verify()

    def verify(self):
        for name, value in [
            ("proof.json", json.dumps(self.proof)),
            ("consumer/rust/Cargo.lock", self.lock),
            ("consumer/dotnet/obj/project.assets.json", json.dumps(self.assets)),
        ]:
            p = self.out / name
            p.parent.mkdir(parents=True, exist_ok=True)
            p.write_text(value)
        gate.verify(self.out, "net8.0", "linux-x64", "commit", self.expected)

    def test_cache_bytes(self):
        for archive in [
            next(self.out.rglob("*.crate")),
            next(self.out.rglob("*.nupkg")),
        ]:
            data = archive.read_bytes()
            archive.write_bytes(data + b"x")
            with self.assertRaisesRegex(ValueError, "Archive differs"):
                self.verify()
            archive.write_bytes(data)

    def test_sidecar(self):
        next(self.cache.rglob("*.sha512")).write_text("bad")
        with self.assertRaisesRegex(ValueError, "Wrong archive SHA512"):
            self.verify()

    def test_metadata(self):
        self.lock = self.lock.replace("registry+", "git+", 1)
        with self.assertRaisesRegex(ValueError, "Wrong Cargo lock"):
            self.verify()
        self.lock = self.lock.replace("git+", "registry+", 1)
        next(iter(self.assets["libraries"].values()))["sha512"] = "wrong"
        with self.assertRaisesRegex(ValueError, "Wrong NuGet SHA512"):
            self.verify()

    def test_proof(self):
        self.proof["mode"] = "candidate-development-feed"
        with self.assertRaisesRegex(ValueError, "Wrong proof field"):
            self.verify()
        self.proof["mode"] = "fresh-public-registry"
        self.proof["packages"][-1] = self.proof["packages"][0]
        with self.assertRaisesRegex(ValueError, "Wrong public proof packages"):
            self.verify()


if __name__ == "__main__":
    unittest.main()
