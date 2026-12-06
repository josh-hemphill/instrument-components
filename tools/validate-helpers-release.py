#!/usr/bin/env python3
"""Validate optional helper package identities and separation; no publication or hardware access."""
import argparse
import json
from pathlib import Path
import re
import tomllib
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]

def validate(root=ROOT, tag=None):
    release = json.loads((root/'spec/helpers-release.json').read_text())
    sdk = json.loads((root/'spec/driver-sdk-release.json').read_text())
    version = release['version']
    if not re.fullmatch(r'\d+\.\d+\.\d+-(alpha|beta|rc)\.\d+', version):
        raise ValueError('Helper distribution is prerelease-only')
    if tag is not None and tag != release['tagPrefix'] + version:
        raise ValueError('Helper tag differs from checked manifest')
    if release['sdkVersion'] != sdk['version'] or version == sdk['version']:
        raise ValueError('Helpers have an independent version and pin the checked SDK cohort')
    pairs = [('instrument-io', 'InstrumentComponents.IO', set()),
             ('instrument-analysis', 'InstrumentComponents.Analysis', {'InstrumentComponents.Abstractions'}),
             ('instrument-workflows', 'InstrumentComponents.Workflows', {'InstrumentComponents.Runtime'})]
    if set(release['rustPackages']) != {p[0] for p in pairs} or set(release['nugetPackages']) != {p[1] for p in pairs}:
        raise ValueError('Helper package inventory drift')
    for rust, dotnet, edges in pairs:
        crate = tomllib.loads((root/'crates'/rust/'Cargo.toml').read_text())
        if crate['package']['version'] != version or crate['package']['rust-version'] != '1.85':
            raise ValueError('Helper version/MSRV drift: ' + rust)
        for name, dependency in crate.get('dependencies', {}).items():
            if name.startswith('instrument-') and (name not in sdk['rustPackages'] or dependency.get('version') != '=' + sdk['version']):
                raise ValueError('Helper must pin a standard SDK dependency: ' + rust)
        project = ET.parse(root/'dotnet/src'/dotnet/(dotnet+'.csproj')).getroot()
        if project.findtext('.//Version') != version or project.findtext('.//TargetFramework') != 'net8.0' or project.findtext('.//IsAotCompatible') != 'true':
            raise ValueError('Neutral helper project metadata drift: ' + dotnet)
        actual = {Path(r.get('Include').replace('\\','/')).stem for r in project.findall('.//ProjectReference')}
        if actual != edges or project.findall('.//PackageReference'):
            raise ValueError('Unexpected helper dependency: ' + dotnet)
    # Optional helpers must not become base runtime/core implementation dependencies.
    for name in ['InstrumentComponents.Abstractions', 'InstrumentComponents.Runtime', 'InstrumentComponents.Scpi', 'InstrumentComponents']:
        project = ET.parse(root/'dotnet/src'/name/(name+'.csproj')).getroot()
        if any(Path(r.get('Include').replace('\\','/')).stem in release['nugetPackages'] for r in project.findall('.//ProjectReference')):
            raise ValueError('Optional helper leaked into base dependency graph: ' + name)
    if set(release['frameworks']) != {'net8.0','net10.0'} or set(release['runtimeIdentifiers']) != {'linux-x64','win-x64'} or not release['publicationRequiresNativePlatformJobs'] or release['hardwareValidated']:
        raise ValueError('Required native consumer qualification matrix drift')
    return version

if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--tag')
    args = parser.parse_args()
    try: print(validate(tag=args.tag))
    except (ValueError, KeyError, OSError) as error: parser.exit(1, str(error)+'\n')
