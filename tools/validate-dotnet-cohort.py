#!/usr/bin/env python3
"""Verify exact TAP/NuGet members and independent SDK/helper package versions.

This inspects existing producer archives; it does not build, install, or publish.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import xml.etree.ElementTree as ET
import zipfile

ROOT = Path(__file__).resolve().parents[1]
ROOT_PACKAGES = ('InstrumentComponents', 'InstrumentComponents.Visa', 'InstrumentComponents.OpenTap', 'InstrumentComponents.OpenTap.Visa')
TAP_MEMBERS = ('InstrumentComponents.dll', 'InstrumentComponents.OpenTap.dll', 'InstrumentComponents.Abstractions.dll', 'InstrumentComponents.Runtime.dll', 'InstrumentComponents.Workflows.dll')


def inspect(tap, packages, sdk_cache):
    sdk = json.loads((ROOT / 'spec/driver-sdk-release.json').read_text())
    helpers = json.loads((ROOT / 'spec/helpers-release.json').read_text())
    versions = {name: sdk['version'] for name in sdk['nugetPackages'] + list(ROOT_PACKAGES)}
    versions.update({name: helpers['version'] for name in helpers['nugetPackages']})
    pin = lambda name: '[' + versions[name] + ']'
    expected_dependencies = {
        'InstrumentComponents': {'InstrumentComponents.Runtime': pin('InstrumentComponents.Runtime')},
        'InstrumentComponents.Visa': {'InstrumentComponents': pin('InstrumentComponents'), 'InstrumentComponents.Scpi': pin('InstrumentComponents.Scpi'), 'IviFoundation.Visa': '8.0.2'},
        'InstrumentComponents.OpenTap': {'InstrumentComponents': pin('InstrumentComponents'), 'InstrumentComponents.Workflows': pin('InstrumentComponents.Workflows'), 'OpenTAP': '9.32.2'},
        'InstrumentComponents.OpenTap.Visa': {'InstrumentComponents.Scpi': pin('InstrumentComponents.Scpi'), 'InstrumentComponents.OpenTap': pin('InstrumentComponents.OpenTap'), 'InstrumentComponents.Visa': pin('InstrumentComponents.Visa')},
    }
    archives = {}
    for name in ROOT_PACKAGES:
        path = packages / (name + '.' + versions[name] + '.nupkg')
        with zipfile.ZipFile(path) as archive:
            names = archive.namelist()
            if len(names) != len(set(names)) or sum(entry.file_size for entry in archive.infolist()) > 64_000_000:
                raise ValueError('Invalid bounded NuGet archive: ' + name)
            manifests = [item for item in names if item.endswith('.nuspec')]
            if len(manifests) != 1:
                raise ValueError('Missing unique NuGet manifest: ' + name)
            manifest = ET.fromstring(archive.read(manifests[0]))
            if manifest.findtext('.//{*}id') != name or manifest.findtext('.//{*}version') != versions[name]:
                raise ValueError('NuGet identity differs from release metadata: ' + name)
            dependencies = {dependency.attrib['id']: dependency.attrib['version'] for dependency in manifest.findall('.//{*}dependency')}
            if dependencies != expected_dependencies[name]:
                raise ValueError('Unexpected root NuGet dependency graph: ' + name + ' ' + str(dependencies))
            for dependency in manifest.findall('.//{*}dependency'):
                dependency_name = dependency.attrib['id']
                if dependency_name.startswith('InstrumentComponents'):
                    if dependency_name not in versions or dependency.attrib['version'] != '[' + versions[dependency_name] + ']':
                        raise ValueError('Incorrect SDK/helper dependency version: ' + name + ' -> ' + str(dependency.attrib))
            dlls = [item for item in names if item.lower().endswith('.dll')]
            if dlls != ['lib/net8.0/' + name + '.dll']:
                raise ValueError('Unexpected NuGet implementation closure: ' + name)
        archives[name] = path
    for name in ('InstrumentComponents.Abstractions', 'InstrumentComponents.Runtime', 'InstrumentComponents.Workflows'):
        version = versions[name]
        archives[name] = sdk_cache / name.lower() / version / (name.lower() + '.' + version + '.nupkg')
    with zipfile.ZipFile(tap) as archive:
        names = archive.namelist()
        manifest_path = 'Packages/InstrumentComponents.OpenTap/package.xml'
        if len(names) != 6 or set(names) != set(TAP_MEMBERS) | {manifest_path}:
            raise ValueError('Unexpected TAP implementation closure')
        if sum(entry.file_size for entry in archive.infolist()) > 64_000_000:
            raise ValueError('Oversized TAP closure')
        manifest = ET.fromstring(archive.read(manifest_path))
        if manifest.attrib.get('Name') != 'InstrumentComponents.OpenTap' or manifest.attrib.get('Version') != sdk['version']:
            raise ValueError('TAP identity differs from the qualified cohort')
        members = {}
        for name in TAP_MEMBERS:
            package_name = name[:-4]
            with zipfile.ZipFile(archives[package_name]) as nuget:
                expected = nuget.read('lib/net8.0/' + name)
            actual = archive.read(name)
            if actual != expected:
                raise ValueError('TAP/NuGet compiled member mismatch: ' + name)
            members[name] = hashlib.sha256(actual).hexdigest()
    return {'version': sdk['version'], 'helperVersion': helpers['version'], 'tapSha256': hashlib.sha256(tap.read_bytes()).hexdigest(),
            'archives': {name: {'path': str(path), 'sha256': hashlib.sha256(path.read_bytes()).hexdigest()} for name, path in archives.items()},
            'compiledMembers': members, 'hardwareValidated': False}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--tap', type=Path, required=True)
    parser.add_argument('--packages', type=Path, required=True)
    parser.add_argument('--sdk-cache', type=Path, default=Path(os.environ.get('NUGET_PACKAGES', Path.home() / '.nuget/packages')))
    parser.add_argument('--output', type=Path, required=True)
    args = parser.parse_args()
    proof = inspect(args.tap, args.packages, args.sdk_cache)
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(json.dumps(proof, indent=2) + '\n')
    print('PASS exact TAP/NuGet compiled cohort and independent helper dependency versions')


if __name__ == '__main__':
    main()
