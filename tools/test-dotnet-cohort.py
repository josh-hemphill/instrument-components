"""Adversarial archive tests for cohort identity; managed execution is a separate gate."""
import json
from pathlib import Path
import runpy
import tempfile
import unittest
import xml.etree.ElementTree as ET
import zipfile

ROOT = Path(__file__).resolve().parents[1]
MODULE = runpy.run_path(str(ROOT / 'tools/validate-dotnet-cohort.py'))


class CohortTests(unittest.TestCase):
    def setUp(self):
        self.temporary = tempfile.TemporaryDirectory()
        self.addCleanup(self.temporary.cleanup)
        self.root = Path(self.temporary.name)
        self.packages = self.root / 'packages'; self.packages.mkdir()
        self.cache = self.root / 'cache'
        self.tap = self.root / 'candidate.TapPackage'
        self.sdk = json.loads((ROOT / 'spec/driver-sdk-release.json').read_text())['version']
        self.helper = json.loads((ROOT / 'spec/helpers-release.json').read_text())['version']
        pin = '[' + self.sdk + ']'
        self.dependencies = {
            'InstrumentComponents': {'InstrumentComponents.Runtime': pin},
            'InstrumentComponents.Visa': {'InstrumentComponents': pin, 'InstrumentComponents.Scpi': pin, 'IviFoundation.Visa': '8.0.2'},
            'InstrumentComponents.OpenTap': {'InstrumentComponents': pin, 'InstrumentComponents.Workflows': '[' + self.helper + ']', 'OpenTAP': '9.32.2'},
            'InstrumentComponents.OpenTap.Visa': {'InstrumentComponents.Scpi': pin, 'InstrumentComponents.OpenTap': pin, 'InstrumentComponents.Visa': pin},
        }
        self.payloads = {name: ('owned bytes ' + name).encode() for name in MODULE['TAP_MEMBERS']}
        for name in MODULE['ROOT_PACKAGES']:
            self.write_package(name, self.dependencies[name])
        for name in ['InstrumentComponents.Abstractions', 'InstrumentComponents.Runtime', 'InstrumentComponents.Workflows']:
            version = self.helper if name.endswith('Workflows') else self.sdk
            path = self.cache / name.lower() / version / (name.lower() + '.' + version + '.nupkg')
            path.parent.mkdir(parents=True)
            dependencies = {} if name.endswith('Abstractions') else {
                'InstrumentComponents.Abstractions' if name.endswith('Runtime') else 'InstrumentComponents.Runtime': pin}
            with zipfile.ZipFile(path, 'w') as output:
                output.writestr(name + '.nuspec', self.manifest(name, version, dependencies))
                output.writestr('lib/net8.0/' + name + '.dll', self.payloads[name + '.dll'])
        manifest = ET.Element('Package', Name='InstrumentComponents.OpenTap', Version=self.sdk)
        with zipfile.ZipFile(self.tap, 'w') as output:
            output.writestr('Packages/InstrumentComponents.OpenTap/package.xml', ET.tostring(manifest))
            for name, data in self.payloads.items(): output.writestr(name, data)

    def manifest(self, name, version, dependencies):
        root = ET.Element('package'); metadata = ET.SubElement(root, 'metadata')
        ET.SubElement(metadata, 'id').text = name
        ET.SubElement(metadata, 'version').text = version
        group = ET.SubElement(ET.SubElement(metadata, 'dependencies'), 'group', targetFramework='net8.0')
        for dependency, version in dependencies.items(): ET.SubElement(group, 'dependency', id=dependency, version=version)
        return ET.tostring(root)

    def write_package(self, name, dependencies, payload=None):
        with zipfile.ZipFile(self.packages / (name + '.' + self.sdk + '.nupkg'), 'w') as output:
            output.writestr(name + '.nuspec', self.manifest(name, self.sdk, dependencies))
            output.writestr('lib/net8.0/' + name + '.dll', payload or self.payloads.get(name + '.dll', name.encode()))

    def mutate(self, path, mutation):
        with zipfile.ZipFile(path) as archive:
            entries = {entry.filename: archive.read(entry) for entry in archive.infolist()}
        key = next(name for name in entries if name.endswith('.nuspec'))
        root = ET.fromstring(entries[key]); mutation(root); entries[key] = ET.tostring(root)
        with zipfile.ZipFile(path, 'w') as archive:
            for name, data in entries.items(): archive.writestr(name, data)

    def inspect(self): return MODULE['inspect'](self.tap, self.packages, self.cache)

    def test_exact_member_cohort_retains_independent_helper_version(self):
        proof = self.inspect()
        self.assertEqual(proof['helperVersion'], self.helper)
        self.assertEqual(set(proof['compiledMembers']), set(self.payloads))

    def test_global_version_override_cannot_change_workflows_dependency(self):
        name = 'InstrumentComponents.OpenTap'
        self.write_package(name, self.dependencies[name] | {'InstrumentComponents.Workflows': '[' + self.sdk + ']'})
        with self.assertRaisesRegex(ValueError, 'dependency graph'): self.inspect()

    def test_omitted_helper_dependency_does_not_pass_on_matching_dlls(self):
        self.write_package('InstrumentComponents.OpenTap', {'InstrumentComponents': '[' + self.sdk + ']', 'OpenTAP': '9.32.2'})
        with self.assertRaisesRegex(ValueError, 'dependency graph'): self.inspect()

    def test_rebuilt_root_dll_cannot_replace_the_tested_tap_member(self):
        name = 'InstrumentComponents.OpenTap'
        self.write_package(name, self.dependencies[name], b'rebuilt different assembly')
        with self.assertRaisesRegex(ValueError, 'compiled member mismatch'): self.inspect()

    def test_vendor_dependency_cannot_enter_the_neutral_root_graph(self):
        name = 'InstrumentComponents.OpenTap'
        self.write_package(name, self.dependencies[name] | {'InstrumentComponents.Drivers.Keysight': '[' + self.sdk + ']'})
        with self.assertRaisesRegex(ValueError, 'dependency graph'): self.inspect()

    def test_extra_tap_payload_cannot_enter_a_matching_cohort(self):
        with zipfile.ZipFile(self.tap, 'a') as output: output.writestr('Vendor.dll', b'external implementation')
        with self.assertRaisesRegex(ValueError, 'implementation closure'): self.inspect()

    def test_other_framework_dependency_group_is_not_a_net8_dependency(self):
        path = self.packages / ('InstrumentComponents.OpenTap.' + self.sdk + '.nupkg')
        self.mutate(path, lambda root: root.find('.//group').set('targetFramework', 'net9.0'))
        with self.assertRaisesRegex(ValueError, 'net8.0 dependency group'): self.inspect()

    def test_duplicate_dependency_is_not_flattened_into_an_accepted_graph(self):
        path = self.packages / ('InstrumentComponents.OpenTap.' + self.sdk + '.nupkg')
        self.mutate(path, lambda root: ET.SubElement(root.find('.//group'), 'dependency', id='InstrumentComponents.Workflows', version='[' + self.helper + ']'))
        with self.assertRaisesRegex(ValueError, 'Duplicate'): self.inspect()

    def test_sdk_cached_member_has_the_correct_framework_and_identity(self):
        path = self.cache / 'instrumentcomponents.workflows' / self.helper / ('instrumentcomponents.workflows.' + self.helper + '.nupkg')
        self.mutate(path, lambda root: root.find('.//group').set('targetFramework', 'net9.0'))
        with self.assertRaisesRegex(ValueError, 'net8.0 dependency group'): self.inspect()

    def test_dependency_cannot_exclude_required_runtime_assets(self):
        path = self.packages / ('InstrumentComponents.OpenTap.' + self.sdk + '.nupkg')
        self.mutate(path, lambda root: root.find('.//dependency').set('exclude', 'Runtime'))
        with self.assertRaisesRegex(ValueError, 'asset policy'): self.inspect()


if __name__ == '__main__': unittest.main()
