import base64
import hashlib
import json
from pathlib import Path
import tempfile
import unittest
import zipfile

import vendor_aot as gate
from produce import inventory, sha


class VendorAot(unittest.TestCase):
    def test_marker(self):
        line = ("PASS Rigol packaged Native AOT: 203 independent cases x 4 frontends; "
                "exact traffic, values, units, errors and lifetime")
        gate.check_output(line, "Rigol")
        for bad in ("", line[:-1], line + "\n" + line, line.replace("203", "204"),
                    line.replace("4 frontends", "3 frontends"), line.replace("Rigol", "Siglent")):
            with self.assertRaisesRegex(ValueError, "Unexpected native result"):
                gate.check_output(bad, "Rigol")

    def test_native(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            project = root / "DriverProof.csproj"
            xml = ('<Project><PropertyGroup><PublishAot>true</PublishAot>'
                   '<TargetFramework>net8.0</TargetFramework></PropertyGroup>'
                   + '<ItemGroup><PackageReference Version="[0.4.0-alpha.4]"/></ItemGroup>' * 3
                   + '</Project>')
            project.write_text(xml)
            gate.prepare_project(project, "net10.0")
            self.assertIn("net10.0", project.read_text())
            project.write_text(xml.replace("true", "false"))
            with self.assertRaisesRegex(ValueError, "PublishAot"):
                gate.prepare_project(project, "net10.0")
            marker = "  Generating native code"
            for rid, name, data in [
                ("linux-x64", "DriverProof", b"\x7fELF\x02\x01" + bytes(12) + b"\x3e\x00"),
                ("win-x64", "DriverProof.exe", b"MZ" + bytes(58) + (64).to_bytes(4, "little")
                 + b"PE\0\0\x64\x86"),
            ]:
                binary = root / name
                binary.write_bytes(data)
                gate.check_native(marker, binary, rid)
                with self.assertRaisesRegex(ValueError, "compilation marker"):
                    gate.check_native("", binary, rid)
                dll = root / "DriverProof.dll"
                dll.touch()
                with self.assertRaisesRegex(ValueError, "Managed output"):
                    gate.check_native(marker, binary, rid)
                dll.unlink()
                binary.write_bytes(data[:-2] + bytes(2))
                with self.assertRaisesRegex(ValueError, "architecture"):
                    gate.check_native(marker, binary, rid)

    def test_transfer(self):
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp)
            bundle = root / "bad.tar.gz"
            bundle.write_bytes(b"not an archive")
            out = root / "result"
            with self.assertRaisesRegex(ValueError, "Bundle digest"):
                gate.run(bundle, "0" * 64, "", "", "", "net8.0", out)
            self.assertFalse(out.exists())
            with self.assertRaisesRegex(ValueError, "fresh directory"):
                gate.run(bundle, sha(bundle), "", "", "", "net8.0", root)

    def test_bindings(self):
        with tempfile.TemporaryDirectory() as temp:
            app = Path(temp)
            name = "InstrumentComponents.Drivers.Rigol"
            dll = name + ".dll"
            archive = app / inventory()[name]
            with zipfile.ZipFile(archive, "w") as z:
                z.writestr("lib/net8.0/" + dll, b"driver")
            content = base64.b64encode(hashlib.sha512(archive.read_bytes()).digest()).decode()
            path = name.lower() + "/0.4.0"
            cache = app / "cache"
            restored = cache / path / archive.name.lower()
            restored.parent.mkdir(parents=True)
            restored.write_bytes(archive.read_bytes())
            output = app / "bin/Release/net8.0/linux-x64" / dll
            output.parent.mkdir(parents=True)
            output.write_bytes(b"driver")
            assets = app / "obj/project.assets.json"
            assets.parent.mkdir()
            row = dict(type="package", path=path, sha512=content)
            assets.write_text(json.dumps(dict(packageFolders={str(cache): {}},
                                              libraries={name + "/0.4.0": row})))
            lock = app / "packages.lock.json"
            lock.write_text(json.dumps(dict(dependencies={"net8.0": {
                name: dict(resolved="0.4.0", contentHash=content)}})))

            def check():
                return gate.bindings(app, cache, app, {name: sha(archive)}, "net8.0",
                                     expected={name}, rid="linux-x64")

            self.assertEqual(check()[name]["dll"], sha(output))
            original = lock.read_text()
            for old, new, reason in [("net8.0", "net10.0", "Missing lock framework"),
                                     ("0.4.0", "0.4.1", "package binding")]:
                lock.write_text(original.replace(old, new))
                with self.assertRaisesRegex(ValueError, reason):
                    check()
                lock.write_text(original)
            for target, reason in ((restored, "package binding"), (output, "DLL mismatch"),
                                   (lock, "package binding"), (assets, "package binding")):
                data = target.read_bytes()
                if target in (lock, assets):
                    target.write_bytes(data.replace(content.encode(), b"wrong"))
                else:
                    target.write_bytes(b"wrong")
                with self.assertRaisesRegex(ValueError, reason):
                    check()
                target.write_bytes(data)


if __name__ == "__main__":
    unittest.main()
