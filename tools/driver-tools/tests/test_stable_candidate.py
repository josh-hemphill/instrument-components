"""Replay candidate declarations in an isolated directory. No feeds or package writes."""
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

from instrument_driver_tools import python_version

ROOT = Path(__file__).resolve().parents[3]
SDK = 'spec/driver-sdk-release.json'
HELPERS = 'spec/helpers-release.json'
TOOL = 'tools/driver-tools/src/instrument_driver_tools/__init__.py'
FEED = 'tools/driver-tools/src/instrument_driver_tools/feeds.py'
FLAG = '--stable-candidate'


class CandidateTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.fixture()

    def fixture(self, sdk='0.4.0', helpers='0.1.0', pep='0.4.0'):
        current = json.loads((ROOT / SDK).read_text(encoding='utf-8'))
        optional = json.loads((ROOT / HELPERS).read_text(encoding='utf-8'))
        paths = [SDK, HELPERS, TOOL, FEED, 'tools/driver-tools/pyproject.toml',
                 'crates/instrument-api/src/lib.rs', 'dotnet/src/InstrumentComponents.Abstractions/Drivers.cs',
                 'dotnet/src/InstrumentComponents/InstrumentComponents.csproj']
        for manifest in (current, optional):
            paths.extend(f'crates/{name}/Cargo.toml' for name in manifest['rustPackages'])
            paths.extend(f'dotnet/src/{name}/{name}.csproj' for name in manifest['nugetPackages'])
        for path in paths:
            dest = self.root / path
            dest.parent.mkdir(parents=True, exist_ok=True)
            text = (ROOT / path).read_text(encoding='utf-8')
            dest.write_text(text.replace(current['version'], sdk).replace(current['pythonVersion'], pep)
                            .replace(optional['version'], helpers), encoding='utf-8')

    def cli(self, kind, *args, ok=None, error=None):
        result = subprocess.run([sys.executable, ROOT / f'tools/validate-{kind}-release.py',
                                 '--repository', self.root, *args], text=True, capture_output=True)
        if error:
            self.assertEqual(result.returncode, 2 if error == 'unrecognized arguments' else 1)
            self.assertEqual(result.stdout, '')
            self.assertNotIn('Traceback', result.stderr)
            self.assertIn(error, result.stderr)
        else:
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertEqual(result.stdout, ok + '\n')

    def test_channels(self):
        for kind, prefix, version in [('sdk', 'driver-sdk-v', '0.4.0'), ('helpers', 'helpers-v', '0.1.0')]:
            self.cli(kind, FLAG, '--tag', prefix + version, ok=version)
            self.cli(kind, '--tag', prefix + version, error='Expected preview')
            self.cli(kind, FLAG, '--tag', prefix + version + '-alpha.4', error='Tag does not match')
            for short in ('--stable', '--stable-cand'):
                self.cli(kind, short, error='unrecognized arguments')
        self.fixture('0.4.0-alpha.4', '0.1.0-alpha.2', '0.4.0a4')
        for kind, prefix, version in [('sdk', 'driver-sdk-v', '0.4.0-alpha.4'),
                                      ('helpers', 'helpers-v', '0.1.0-alpha.2')]:
            self.cli(kind, ok=version)
            self.cli(kind, '--tag', prefix + version, ok=version)
            self.cli(kind, FLAG, '--tag', prefix + version, error='Expected stable')
        self.fixture('0.9.0-beta.2', '0.2.0-rc.3', '0.9.0b2')
        for kind, version in [('sdk', '0.9.0-beta.2'), ('helpers', '0.2.0-rc.3')]:
            self.cli(kind, ok=version)
            self.cli(kind, FLAG, error='Expected stable')
        self.fixture('0.4.0-alpha.4', '0.1.0', '0.4.0a4')
        self.cli('helpers', FLAG, error='Expected stable')

        self.fixture(helpers='0.1.0-alpha.2')
        self.cli('helpers', error='Expected preview')

    def test_feed_selectors(self):
        for flags, sdk, helpers, pep in [
            ([FLAG], '0.4.0', '0.1.0', '0.4.0'),
            ([], '0.4.0-alpha.4', '0.1.0-alpha.2', '0.4.0a4'),
        ]:
            self.fixture(sdk, helpers, pep)
            self.cli('helpers', *flags, ok=helpers)
            feed = self.root / FEED
            original = feed.read_text(encoding='utf-8')
            for suffix in [
                "HELPERS_VERSION = '0.1.0-alpha.2'" if flags else "HELPERS_VERSION = '0.1.0'",
                "HELPERS_RUST.remove('instrument-io')",
                "DOTNET.remove('InstrumentComponents.Analysis')",
                "RUST.add('instrument-extra')",
                "VERSION = '0.0.1'",
                "def package_version(name): return VERSION",
            ]:
                with self.subTest(flags=flags, suffix=suffix):
                    feed.write_text(original + '\n' + suffix + '\n', encoding='utf-8')
                    self.cli('helpers', *flags, error='Candidate feed package inventory or version drift')
            feed.write_text('invalid syntax!', encoding='utf-8')
            self.cli('helpers', *flags, error='Cannot load candidate feed selectors')

    def test_normalization(self):
        for suffix, pep in [('', ''), ('-alpha.0', 'a0'), ('-beta.7', 'b7'), ('-rc.12', 'rc12')]:
            self.assertEqual(python_version('1.2.3' + suffix), '1.2.3' + pep)
        for invalid in ['01.2.3', '1.02.3', '1.2.03', '1.2.3+build', '1.2.3-rc.01', '1.2.٣']:
            with self.assertRaises(ValueError):
                python_version(invalid)
            self.fixture(invalid)
            self.cli('sdk', FLAG, error='Expected stable')
            self.cli('sdk', error='Expected preview')

    def test_msbuild_names_ignore_case(self):
        for args, versions in [([FLAG], ()), ([], ('0.4.0-alpha.4', '0.1.0-alpha.2', '0.4.0a4'))]:
            for kind, suffix, field, value, diagnostic in [
                ('sdk', 'Runtime', 'PackageID', 'Another', 'NuGet package identity drift'),
                ('helpers', 'IO', 'packageVersion', '0.0.9', 'NuGet version drift'),
                ('sdk', 'Scpi', 'assemblyName', 'Wrong', 'NuGet package identity drift'),
                ('helpers', 'Analysis', 'VERSION', '0.0.9', 'NuGet version drift'),
            ]:
                with self.subTest(mode=args, field=field):
                    self.fixture(*versions)
                    name = 'InstrumentComponents.' + suffix
                    target = self.root / 'dotnet/src' / name / (name + '.csproj')
                    text = target.read_text(encoding='utf-8')
                    extra = f'<{field}>{value}</{field}>'
                    target.write_text(text.replace('</Version>', '</Version>' + extra), encoding='utf-8')
                    self.cli(kind, *args, error=diagnostic)

    def test_drift(self):
        runtime = 'crates/instrument-runtime/Cargo.toml'
        workflows = 'crates/instrument-workflows/Cargo.toml'
        project = 'dotnet/src/InstrumentComponents.Runtime/InstrumentComponents.Runtime.csproj'
        helper = 'dotnet/src/InstrumentComponents.Analysis/InstrumentComponents.Analysis.csproj'
        for kind, path, old, new, error in [
            ('sdk', SDK, 'driver-sdk-v', 'wrong-v', 'Tag does not match'),
            ('helpers', HELPERS, 'helpers-v', 'other-v', 'Tag does not match'),
            ('sdk', SDK, '"instrument-api"', '"instrument-api","instrument-api"', 'inventory drift'),
            ('helpers', HELPERS, '"InstrumentComponents.IO"', '"InstrumentComponents.IO","InstrumentComponents.IO"', 'inventory drift'),
            ('sdk', runtime, 'name = "instrument-runtime"', 'name = "changed"', 'Crate identity'),
            ('helpers', workflows, 'version = "0.1.0"', 'version = "0.0.9"', 'version/MSRV'),
            ('sdk', project, '<Version>0.4.0', '<Version>0.3.0', 'NuGet version'),
            ('helpers', helper, '<Version>', '<PackageId>Other</PackageId><Version>', 'NuGet package identity'),
            ('sdk', 'tools/driver-tools/pyproject.toml', 'name = "instrument-driver-tools"', 'name = "other"', 'wheel name'),
            ('sdk', runtime, '[dependencies]', '[build-dependencies]\ninstrument-api = { path = "../instrument-api", version = "=0.4.0" }\n[dependencies]', 'Internal build-dependencies'),
            ('sdk', TOOL, 'VERSION = "0.4.0"', 'VERSION = "0.3.0"', 'runtime/wheel'),
            ('sdk', 'tools/driver-tools/pyproject.toml', 'version = "0.4.0"', 'version = "0.3.0"', 'wheel version'),
            ('helpers', HELPERS, '"sdkVersion": "0.4.0"', '"sdkVersion": "0.3.0"', 'checked SDK cohort'),
            ('sdk', runtime, '=0.4.0', '^0.4.0', 'exact SDK pin'),
            ('sdk', 'crates/instrument-scpi/Cargo.toml', 'version="=0.4.0"', 'version="=0.4.0-rc.1"', 'exact SDK pin'),
            ('helpers', workflows, '=0.4.0', '=0.4.0-alpha.4', 'exact SDK pin'),
            ('helpers', workflows, 'instrument-runtime =', '# instrument-runtime =', 'Internal dependencies'),
            ('helpers', helper, 'DriverSdk.Package.targets', 'Other.targets', 'policy missing'),
            ('sdk', project, 'ProjectReference', 'PackageReference', 'Project dependency'),
            ('helpers', helper, '<IsAotCompatible>true', '<IsAotCompatible>false', 'metadata drift'),
            ('helpers', HELPERS, '"publicationRequiresNativePlatformJobs": true', '"publicationRequiresNativePlatformJobs": "false"', 'matrix drift'),
            ('sdk', SDK, '"hardwareValidated": false', '"hardwareValidated": true', 'policy mismatch'),
        ]:
            with self.subTest(path=path, old=old):
                self.fixture()
                target = self.root / path
                text = target.read_text(encoding='utf-8')
                self.assertIn(old, text)
                target.write_text(text.replace(old, new), encoding='utf-8')
                self.cli(kind, FLAG, error=error)
