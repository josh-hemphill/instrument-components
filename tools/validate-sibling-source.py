#!/usr/bin/env python3
"""Run independent device consumers against SDK source, Rust and Native AOT.

Supply each sibling checkout explicitly. Production source is never copied into
SDK packages. This gate complements, and cannot replace, package-only proofs.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import platform
import re
import shutil
import struct
import subprocess
import tomllib
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
IGNORE = shutil.ignore_patterns('.git', 'target', 'bin', 'obj', '__pycache__', '.venv')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--repository', action='append', required=True, type=Path)
    parser.add_argument('--output', required=True, type=Path)
    parser.add_argument('--framework', required=True, choices=['net8.0', 'net10.0'])
    args = parser.parse_args()
    rid = {'Linux': 'linux-x64', 'Windows': 'win-x64'}.get(platform.system())
    if not rid or platform.machine().lower() not in ['amd64', 'x86_64']:
        parser.error('Native Windows or Linux x64 required')
    output = args.output.resolve()
    roots = [ROOT]+[p.resolve() for p in args.repository]
    if any(output == p or p in output.parents or output in p.parents for p in roots) or output.exists() and any(output.iterdir()):
        parser.error('Fresh output outside all source checkouts required')
    output.mkdir(parents=True, exist_ok=True)
    projects = {}
    crates = {}
    for manifest in (ROOT/'crates').glob('*/Cargo.toml'):
        name = tomllib.loads(manifest.read_text())['package']['name']
        if name in ['instrument-api', 'instrument-runtime', 'instrument-scpi', 'instrument-testkit']:
            crates[name] = manifest.parent.resolve()
    for p in (ROOT/'dotnet/src').glob('*/*.csproj'):
        projects[p.stem] = p.resolve()
    staged = []
    for index, source in enumerate(roots[1:]):
        config = json.loads((source/'driver-package.json').read_text())
        stage = output/('sibling-'+str(index))
        shutil.copytree(source, stage, ignore=IGNORE)
        crates[config['rustPackage']] = stage
        projects[config['nugetPackage']] = stage/config['dotnetProject']
        staged.append((config, stage))
    cargo = output/'source-cargo.toml'
    cargo.write_text('[patch.crates-io]\n'+''.join(json.dumps(n)+ '={path='+json.dumps(str(p).replace('\\','/'))+'}\n' for n,p in crates.items()))
    targets = output/'source-dotnet.targets'
    xml = ET.Element('Project')
    for name, project in projects.items():
        group = ET.SubElement(xml, 'ItemGroup', Condition="'$(MSBuildProjectName)' != '"+name+"'")
        ET.SubElement(group, '_SourcePackage', Include="@(PackageReference->WithMetadataValue('Identity','"+name+"'))")
        ET.SubElement(group, 'ProjectReference', Include=str(project), Condition="'@(_SourcePackage)' != ''")
        ET.SubElement(group, 'PackageReference', Remove=name)
        ET.SubElement(group, '_SourcePackage', Remove='@(_SourcePackage)')
    ET.ElementTree(xml).write(targets, encoding='unicode')
    env = dict(os.environ, DOTNET_CLI_HOME=str(output/'dotnet-home'), DOTNET_NOLOGO='1', DOTNET_CLI_TELEMETRY_OPTOUT='1')
    evidence = []

    def run(label, command, cwd):
        command = list(map(str, command))
        log = output/(label+'.log')
        with log.open('w') as stream:
            result = subprocess.run(command, cwd=cwd, env=env, stdout=stream, stderr=subprocess.STDOUT)
        evidence.append(dict(label=label, command=command, exit=result.returncode, logSha256=hashlib.sha256(log.read_bytes()).hexdigest()))
        (output/'execution.json').write_text(json.dumps(evidence, indent=2)+'\n')
        if result.returncode:
            raise RuntimeError(label+' failed; see '+str(log))
        return log

    for config, stage in staged:
        label = config['rustPackage']
        manifest = stage/'validation/rust/Cargo.toml'
        for flags, suffix in [([], 'default'), (['--features', 'async'], 'async')]:
            run(label+'-'+suffix, ['cargo', '--config', cargo, 'run', '--manifest-path', manifest, '--release']+flags, stage)
            # Keep JSON stdout separate from Cargo's stderr diagnostics.
            metadata = subprocess.check_output(list(map(str, ['cargo', '--config', cargo, 'metadata', '--manifest-path', manifest, '--format-version', '1']+flags)), cwd=stage, env=env, text=True)
            (output/(label+'-'+suffix+'-metadata.json')).write_text(metadata)
            for package in json.loads(metadata)['packages']:
                if package['name'].startswith('instrument-'):
                    expected = crates.get(package['name'])
                    if expected is None or package['source'] is not None or Path(package['manifest_path']).resolve() != expected/'Cargo.toml':
                        raise RuntimeError('Unexpected SDK/vendor source resolution: '+package['name'])
        project = stage/'validation/dotnet/DriverProof.csproj'
        tree = ET.parse(project)
        tree.find('.//TargetFramework').text = args.framework
        tree.write(project, encoding='unicode')
        native = output/(label+'-native')
        log = run(label+'-aot-publish', ['dotnet', 'publish', project, '-c', 'Release', '-r', rid, '-f', args.framework, '--self-contained', 'true', '-p:UseArtifactsOutput=true', '-p:ArtifactsPath='+str(output/(label+'-build')), '-o', native, '-p:CustomAfterMicrosoftCommonTargets='+str(targets)], stage)
        if re.search(r'\bwarning (?:IL\d+|NETSDK\d+)', log.read_text(), re.I):
            raise RuntimeError('Native AOT diagnostics in '+str(log))
        assets = json.loads((output/(label+'-build')/'obj/DriverProof/project.assets.json').read_text())['libraries']
        selected = {n.split('/')[0]: v['type'] for n,v in assets.items() if n.startswith('InstrumentComponents')}
        if config['nugetPackage'] not in selected or set(selected.values()) != {'project'}:
            raise RuntimeError('Unexpected SDK/vendor package resolution: '+str(selected))
        binary = native/('DriverProof.exe' if rid == 'win-x64' else 'DriverProof')
        data = binary.read_bytes()
        if rid == 'linux-x64':
            if data[:6] != b'\x7fELF\x02\x01' or struct.unpack_from('<H', data, 18)[0] != 62:
                raise RuntimeError('Expected native x64 ELF')
        else:
            offset = struct.unpack_from('<I', data, 0x3c)[0]
            if data[offset:offset+4] != b'PE\0\0' or struct.unpack_from('<H', data, offset+4)[0] != 0x8664 or struct.unpack_from('<II', data, offset+24+112+14*8) != (0, 0):
                raise RuntimeError('Expected native x64 PE without CLR header')
        run(label+'-aot-execute', [binary], stage)
        (output/(label+'-native-identity.json')).write_text(json.dumps(dict(rid=rid, framework=args.framework, sourceProjects=selected, binarySha256=hashlib.sha256(data).hexdigest()), indent=2)+'\n')
    print('PASS sibling source Rust/default+async and Native AOT '+rid+' '+args.framework)


if __name__ == '__main__':
    main()
