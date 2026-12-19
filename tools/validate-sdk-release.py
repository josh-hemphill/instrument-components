#!/usr/bin/env python3
"""Validate independently versioned SDK previews and opt-in stable candidates. No publication or hardware I/O."""
import argparse
import json
from pathlib import Path
import re
import runpy
import tomllib
import xml.etree.ElementTree as ET

ROOT=Path(__file__).resolve().parent.parent


def check_identity(manifest, prefix, tag, stable):
    version = manifest['version']
    number = r'(?:0|[1-9][0-9]*)'
    base = rf'{number}\.{number}\.{number}'
    pattern = base if stable else base + rf'-(alpha|beta|rc)\.({number})'
    match = re.fullmatch(pattern, version) if isinstance(version, str) else None
    if not match:
        raise ValueError('Expected stable X.Y.Z' if stable else 'Expected preview X.Y.Z-alpha/beta/rc.N')
    if manifest['tagPrefix'] != prefix or (tag is not None and tag != prefix + version):
        raise ValueError('Tag does not match ' + prefix + version)
    if stable:
        return version
    return version.split('-')[0] + {'alpha': 'a', 'beta': 'b', 'rc': 'rc'}[match[1]] + match[2]


def read_project(root, name):
    project = ET.parse(root/'dotnet/src'/name/(name+'.csproj')).getroot()
    # MSBuild property and item names ignore case. Keep values and paths exact.
    for node in project.iter():
        node.tag = node.tag.casefold()
    return project


def check_graph(root, manifest, sdk_version, rust, dotnet):
    """Check the literal internal dependency declarations used by this cohort."""
    for key, expected in [('rustPackages', rust), ('nugetPackages', dotnet)]:
        if not isinstance(manifest[key], list) or sorted(manifest[key]) != sorted(expected):
            raise ValueError('Package inventory drift: ' + key)
    for name, edges in rust.items():
        cargo = tomllib.loads((root/'crates'/name/'Cargo.toml').read_text(encoding='utf-8'))
        if cargo['package']['name'] != name:
            raise ValueError('Crate identity drift: ' + name)
        dev = {'instrument-runtime'} if name == 'instrument-scpi' else set()
        for table, required in [('dependencies', edges), ('dev-dependencies', dev), ('build-dependencies', set())]:
            internal = set()
            for dep, spec in cargo.get(table, {}).items():
                package = spec.get('package', dep) if isinstance(spec, dict) else dep
                if not (package.startswith('instrument-') or dep.startswith('instrument-')):
                    continue
                if (dep != package or not isinstance(spec, dict) or spec.get('version') != '=' + sdk_version
                        or spec.get('path') != '../' + dep):
                    raise ValueError(f'Expected exact SDK pin: {name} -> {dep}')
                internal.add(dep)
            if internal != required:
                raise ValueError(f'Internal {table} drift: {name}')
    for name, edges in dotnet.items():
        project = read_project(root, name)
        expected = sorted(f'../{dep}/{dep}.csproj' for dep in edges)
        actual = sorted(r.attrib['Include'].replace('\\', '/') for r in project.iter('projectreference'))
        if actual != expected or project.findall('.//packagereference'):
            raise ValueError('Project dependency drift: ' + name)
        if edges and not any(i.get('Project') == '../../DriverSdk.Package.targets' for i in project.findall('import')):
            raise ValueError('NuGet exact SDK dependency policy missing: ' + name)
        if any(node.text != name for key in ('packageid', 'assemblyname') for node in project.iter(key)):
            raise ValueError('NuGet package identity drift: ' + name)
        if ([v.text for v in project.iter('version')] != [manifest['version']]
                or any(v.text != manifest['version'] for v in project.iter('packageversion'))):
            raise ValueError('NuGet version drift: ' + name)


def validate(root, tag=None, *, stable_candidate=False):
    manifest = json.loads((root/'spec/driver-sdk-release.json').read_text(encoding='utf-8'))
    version = manifest['version']
    pep = check_identity(manifest, 'driver-sdk-v', tag, stable_candidate)
    if manifest['pythonVersion'] != pep:
        raise ValueError('Python and SDK versions disagree')
    if set(manifest['frameworks'])!={'net8.0','net10.0'} or set(manifest['runtimeIdentifiers'])!={'linux-x64','win-x64'}:raise ValueError('Both native platforms/frameworks are required')
    major=manifest['contractMajor']
    for file,pattern in [('crates/instrument-api/src/lib.rs',r'CONTRACT_MAJOR: u32 = (\d+)'),('dotnet/src/InstrumentComponents.Abstractions/Drivers.cs',r'const uint Major = (\d+)'),('tools/driver-tools/src/instrument_driver_tools/__init__.py',r'CONTRACT_MAJOR = (\d+)')]:
        actual=re.search(pattern,(root/file).read_text(encoding='utf-8'))
        if actual is None or int(actual[1])!=major:raise ValueError('SDK contract major drift: '+file)
    check_graph(root, manifest, version, {
        'instrument-api': set(),
        'instrument-runtime': {'instrument-api'},
        'instrument-scpi': {'instrument-api'},
        'instrument-testkit': {'instrument-api', 'instrument-scpi'},
    }, {
        'InstrumentComponents.Abstractions': set(),
        'InstrumentComponents.Runtime': {'InstrumentComponents.Abstractions'},
        'InstrumentComponents.Scpi': {'InstrumentComponents.Abstractions'},
        'InstrumentComponents.TestKit': {'InstrumentComponents.Scpi'},
    })
    for name in manifest['rustPackages']:
        cargo = tomllib.loads((root/'crates'/name/'Cargo.toml').read_text(encoding='utf-8'))
        if cargo['package'].get('version') != version:
            raise ValueError('SDK package version drift: ' + name)
    package=tomllib.loads((root/'tools/driver-tools/pyproject.toml').read_text(encoding='utf-8'))
    if package['project']['name'] != 'instrument-driver-tools':
        raise ValueError('Tool wheel name drift')
    if package['project']['version']!=pep:raise ValueError('Tool wheel version drift')
    tool=runpy.run_path(str(root/'tools/driver-tools/src/instrument_driver_tools/__init__.py'))
    if tool['VERSION']!=version or tool['python_version'](version)!=pep:raise ValueError('Tool runtime/wheel identity drift')
    init=(root/'tools/driver-tools/src/instrument_driver_tools/__init__.py').read_text(encoding='utf-8')
    if f'VERSION = "{version}"' not in init:raise ValueError('Tool CLI version drift')
    if manifest['publicationRequiresNativePlatformJobs'] is not True or manifest['publicationRequiresHardwareEvidence'] is not False or manifest['hardwareValidated'] is not False:raise ValueError('SDK evidence/publication policy mismatch')
    return version


if __name__=='__main__':
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument('--tag')
    parser.add_argument('--repository', type=Path, default=ROOT)
    parser.add_argument('--stable-candidate', action='store_true')
    args = parser.parse_args()
    try:print(validate(args.repository, args.tag, stable_candidate=args.stable_candidate))
    except (ValueError,KeyError,OSError) as error:parser.exit(1,str(error)+'\n')
