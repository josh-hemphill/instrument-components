import json
from pathlib import Path
import runpy
import tempfile
import unittest

import rehearse as r


class Rehearsal(unittest.TestCase):
    def test_transfer(self):
        with tempfile.TemporaryDirectory() as root:
            feed = Path(root)
            sdk = runpy.run_path(str(r.ROOT / 'tools/validate-driver-sdk.py'))
            names = {n: (f'{n}-{v}.crate' if n.startswith('instrument-') else f'{n}.{v}.nupkg')
                     for n, v in sdk['package_versions']().items()}
            names['cargo-dependencies'] = 'cargo-dependencies.tar.gz'
            names['instrument-driver-tools'] = f"instrument_driver_tools-{sdk['PYTHON_VERSION']}-py3-none-any.whl"
            rows = []
            for name, filename in names.items():
                path = feed / filename
                path.write_bytes(name.encode())
                rows.append(dict(package=name, archive=filename, sha256=r.sha(path)))
            manifest = feed / 'packages.json'
            manifest.write_text(json.dumps(rows))
            digest = r.sha(manifest)
            candidate = {'base': 'test'}
            (feed / 'candidate.json').write_text(json.dumps(candidate))
            self.assertEqual(len(r.verify(feed, digest, candidate, sdk)), 20)
            with self.assertRaisesRegex(ValueError, 'Inventory transfer'):
                r.verify(feed, '0' * 64, candidate, sdk)
            with self.assertRaisesRegex(ValueError, 'Candidate source'):
                r.verify(feed, digest, {}, sdk)
            extra = feed / 'extra'
            extra.touch()
            with self.assertRaisesRegex(ValueError, 'Unexpected feed'):
                r.verify(feed, digest, candidate, sdk)
            extra.unlink()
            path.write_bytes(b'changed')
            with self.assertRaisesRegex(ValueError, 'Archive transfer'):
                r.verify(feed, digest, candidate, sdk)

    def test_bindings(self):
        with tempfile.TemporaryDirectory() as root:
            output = Path(root)
            names = ['instrument-' + n for n in ('api', 'runtime', 'analysis', 'io', 'workflows')]
            packages = {name: 'hash' for name in names + ['InstrumentComponents']}
            versions = dict.fromkeys(packages, '1.0.0')
            lock = output / 'RustHelpers.Cargo.lock'
            lock.write_text(''.join(f'[[package]]\nname="{n}"\nversion="1.0.0"\n'
                                    'source="registry+test"\nchecksum="hash"\n' for n in names))
            windows = r.platform.system() == 'Windows'
            proof = dict(sourceCommit='head', framework='net8.0', producerInventorySha256='digest',
                         rid='win-x64' if windows else 'linux-x64', nativeExecuted=True,
                         isolationExecuted=not windows, rustDefaultAsyncExecuted=True,
                         hardwareValidated=False, producerPackages=packages,
                         consumedNuGet={'InstrumentComponents/1.0.0': 'hash'})

            def check(**changes):
                (output / 'proof.json').write_text(json.dumps(proof | changes))
                r.check_consumer(output, 'net8.0', 'head', 'digest', packages, versions)

            check()
            for key, change in [('framework', 'net10.0'), ('consumedNuGet', {}),
                                ('isolationExecuted', windows), ('hardwareValidated', True)]:
                with self.assertRaisesRegex(ValueError, key):
                    check(**{key: change})
            lock.write_text(lock.read_text().replace('hash', 'other'))
            with self.assertRaisesRegex(ValueError, 'Rust binding'):
                check()


if __name__ == '__main__':
    unittest.main()
