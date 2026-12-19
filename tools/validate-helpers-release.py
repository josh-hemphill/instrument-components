#!/usr/bin/env python3
"""Validate optional helper package identities and separation; no publication or hardware access."""
import argparse
import json
from pathlib import Path
import runpy
import tomllib
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]

def validate(root=ROOT, tag=None, *, stable_candidate=False):
    release = json.loads((root/'spec/helpers-release.json').read_text(encoding='utf-8'))
    sdk = json.loads((root/'spec/driver-sdk-release.json').read_text(encoding='utf-8'))
    version = release['version']
    checks = runpy.run_path(str(ROOT/'tools/validate-sdk-release.py'))
    checks['check_identity'](release, 'helpers-v', tag, stable_candidate)
    checks['check_identity'](sdk, 'driver-sdk-v', None, stable_candidate)
    if release['sdkVersion'] != sdk['version'] or version == sdk['version']:
        raise ValueError('Helpers have an independent version and pin the checked SDK cohort')
    pairs = [('instrument-io', 'InstrumentComponents.IO', set()),
             ('instrument-analysis', 'InstrumentComponents.Analysis', {'InstrumentComponents.Abstractions'}),
             ('instrument-workflows', 'InstrumentComponents.Workflows', {'InstrumentComponents.Runtime'})]
    checks['check_graph'](root, release, sdk['version'], {
        'instrument-io': {'instrument-api'},
        'instrument-analysis': {'instrument-api'},
        'instrument-workflows': {'instrument-api', 'instrument-runtime'},
    }, {name: edges for _, name, edges in pairs})
    for rust, dotnet, _ in pairs:
        crate = tomllib.loads((root/'crates'/rust/'Cargo.toml').read_text(encoding='utf-8'))
        if crate['package']['version'] != version or crate['package']['rust-version'] != '1.85':
            raise ValueError('Helper version/MSRV drift: ' + rust)
        project = ET.parse(root/'dotnet/src'/dotnet/(dotnet+'.csproj')).getroot()
        if project.findtext('.//Version') != version or project.findtext('.//TargetFramework') != 'net8.0' or project.findtext('.//IsAotCompatible') != 'true':
            raise ValueError('Neutral helper project metadata drift: ' + dotnet)
    # Optional helpers must not become base runtime/core implementation dependencies.
    for name in ['InstrumentComponents.Abstractions', 'InstrumentComponents.Runtime', 'InstrumentComponents.Scpi', 'InstrumentComponents']:
        project = ET.parse(root/'dotnet/src'/name/(name+'.csproj')).getroot()
        if any(Path(r.get('Include').replace('\\','/')).stem in release['nugetPackages'] for r in project.findall('.//ProjectReference')):
            raise ValueError('Optional helper leaked into base dependency graph: ' + name)
    if set(release['frameworks']) != {'net8.0','net10.0'} or set(release['runtimeIdentifiers']) != {'linux-x64','win-x64'} or release['publicationRequiresNativePlatformJobs'] is not True or release['hardwareValidated'] is not False:
        raise ValueError('Required native consumer qualification matrix drift')
    return version

if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument('--tag')
    parser.add_argument('--repository', type=Path, default=ROOT)
    parser.add_argument('--stable-candidate', action='store_true')
    args = parser.parse_args()
    try: print(validate(args.repository, args.tag, stable_candidate=args.stable_candidate))
    except (ValueError, KeyError, OSError) as error: parser.exit(1, str(error)+'\n')
