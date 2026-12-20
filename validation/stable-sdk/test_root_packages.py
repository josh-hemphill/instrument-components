import hashlib
from pathlib import Path
import tempfile
import unittest
import zipfile

import root_packages as root


class Integrity(unittest.TestCase):
    def test_lock(self):
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp) / 'Cargo.lock'
            entry = ('[[package]]\nname="instrument-core"\nversion="0.4.0"\n'
                     'source="registry+https://github.com/rust-lang/crates.io-index"\nchecksum="abc"\n')

            def check(text):
                path.write_text(text)
                root.check_lock(path, {'instrument-core'}, {'instrument-core': 'abc'}, '0.4.0')

            check(entry)
            for text in ['', entry * 2, entry.replace('abc', 'bad'), entry.replace('registry+', 'git+'),
                         entry.replace('0.4.0', '0.3.0')]:
                with self.assertRaisesRegex(ValueError, 'Rust'):
                    check(text)

    def test_archive(self):
        with tempfile.TemporaryDirectory() as temp:
            directory = Path(temp)
            archives = {}
            for name in root.DLL_PACKAGES:
                archives[name] = directory / (name + '.nupkg')
                with zipfile.ZipFile(archives[name], 'w') as z:
                    z.writestr('lib/net8.0/' + name + '.dll', name)
            expected = root.extract_dlls(archives, directory)
            self.assertEqual(len(expected), 5)
            package = directory / 'candidate.TapPackage'

            def check(version='0.4.0', changed=None, extra=False):
                with zipfile.ZipFile(package, 'w') as z:
                    z.writestr(f'Packages/{root.PLUGIN}/package.xml',
                               f'<Package Name="{root.PLUGIN}" Version="{version}"/>')
                    for dll in expected:
                        z.writestr(dll, b'bad' if dll == changed else (directory / dll).read_bytes())
                    if extra:
                        z.writestr('extra.dll', b'')
                root.check_package(package, '0.4.0', expected)

            check()
            for dll in expected:
                with self.assertRaisesRegex(ValueError, 'DLL mismatch'):
                    check(changed=dll)
            with self.assertRaisesRegex(ValueError, 'identity'):
                check(version='0.4.0-alpha.4')
            with self.assertRaisesRegex(ValueError, 'members'):
                check(extra=True)

    def test_install(self):
        expected = {n + '.dll': hashlib.sha256(n.encode()).hexdigest() for n in root.DLL_PACKAGES}
        rows = [dict(identity=n + ', Version=1', sha256=expected[n + '.dll']) for n in root.DLL_PACKAGES]
        proof = dict(hardwareValidated=False, nativeAotClaim=False,
                     framework='net8.0', hostOpenTapPackageVersion='9.32.2',
                     packageSha256='digest', installedDllSha256=expected,
                     consumer=dict(loadedAssemblies=rows))

        def check(**changes):
            root.check_install(proof | changes, 'net8.0', '9.32.2', 'digest', expected)

        check()
        check(consumer=dict(loadedAssemblies=[r for r in rows if not r['identity'].startswith('InstrumentComponents,')]))
        for changes in [dict(hardwareValidated=True), dict(nativeAotClaim=True),
                        dict(packageSha256='bad'), dict(installedDllSha256={}), dict(framework='net10.0'),
                        dict(hostOpenTapPackageVersion='9.35.0')]:
            with self.assertRaisesRegex(ValueError, 'Installed'):
                check(**changes)
        for altered in [rows[1:], rows + rows[:1], [dict(rows[0], sha256='bad')] + rows[1:]]:
            with self.assertRaisesRegex(ValueError, 'assembly'):
                check(consumer=dict(loadedAssemblies=altered))


if __name__ == '__main__':
    unittest.main()
