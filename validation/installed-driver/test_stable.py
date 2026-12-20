"""Offline checks for the stable external driver host."""
import json
from pathlib import Path
import tempfile
import unittest
import zipfile

import stable as s


class StableTests(unittest.TestCase):
    def setUp(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        self.root = Path(scratch.name)

    def test_driver(self):
        archive = self.root / 'driver.nupkg'

        def extract(version='0.4.0', dependency='[0.4.0]', extra=False):
            with zipfile.ZipFile(archive, 'w') as z:
                z.writestr('driver.nuspec', f'<package><metadata><id>{s.DRIVER}</id>'
                           f'<version>{version}</version><dependencies>'
                           f'<dependency id="{s.SCPI}" version="{dependency}"/>'
                           '</dependencies></metadata></package>')
                z.writestr(f'lib/net8.0/{s.DRIVER}.dll', b'driver')
                if extra:
                    z.writestr('lib/net8.0/Extra.dll', b'extra')
            return s.extract(archive, s.DRIVER, self.root)

        self.assertEqual(extract().read_bytes(), b'driver')
        with self.assertRaisesRegex(ValueError, 'identity'):
            extract(version='0.4.0-alpha.4')
        with self.assertRaisesRegex(ValueError, 'dependency'):
            extract(dependency='0.4.0')
        with self.assertRaisesRegex(ValueError, 'roster'):
            extract(extra=True)

    def test_sdk(self):
        rows = []
        for name in (*s.BUILD, s.TESTKIT):
            path = self.root / f'{name}.0.4.0.nupkg'
            path.write_bytes(name.encode())
            rows.append(dict(package=name, archive=str(path), sha256=s.host.sha(path)))
        index = self.root / 'packages.json'
        index.write_text(json.dumps(rows))
        feed = self.root / 'feed'
        feed.mkdir()
        digest = s.host.sha(index)
        self.assertEqual(len(s.sdk_inputs(self.root, digest, feed)), 3)
        with self.assertRaisesRegex(ValueError, 'digest'):
            s.sdk_inputs(self.root, 'wrong', feed)
        path.write_bytes(b'wrong')
        with self.assertRaisesRegex(ValueError, 'archive'):
            s.sdk_inputs(self.root, digest, feed)
        index.write_text(json.dumps(rows + rows[:1]))
        with self.assertRaisesRegex(ValueError, 'count'):
            s.sdk_inputs(self.root, s.host.sha(index), feed)

    def test_restore(self):
        packages = {}
        cache = self.root / 'cache'
        assets = self.root / 'assets.json'
        libs = {}
        for name in s.BUILD:
            key = name.lower()
            cached = cache / key / '0.4.0' / f'{key}.0.4.0.nupkg'
            cached.parent.mkdir(parents=True)
            cached.write_bytes(name.encode())
            packages[name] = self.root / name
            packages[name].write_bytes(name.encode())
            libs[name + '/0.4.0'] = {'type': 'package'}
        assets.write_text(json.dumps(dict(packageFolders={str(cache): {}}, libraries=libs)))
        s.check_restore(cache, assets, packages)
        cached.write_bytes(b'drift')
        with self.assertRaisesRegex(ValueError, 'binding'):
            s.check_restore(cache, assets, packages)
        with self.assertRaisesRegex(ValueError, 'cache'):
            s.check_restore(self.root, assets, packages)


if __name__ == '__main__':
    unittest.main()
