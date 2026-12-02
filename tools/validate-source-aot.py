#!/usr/bin/env python3
"""Publish and execute the SDK source consumer on the current x64 host.

This complements validate-driver-sdk.py's package-only proof. No hardware or
vendor implementation is loaded. Outputs must be fresh and outside the checkout.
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
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parent.parent
IGNORE = shutil.ignore_patterns('bin', 'obj', 'target', '.git')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--artifacts', required=True, type=Path)
    parser.add_argument('--framework', choices=['net8.0', 'net10.0'], required=True)
    args = parser.parse_args()
    system = platform.system()
    if system not in ['Linux', 'Windows'] or platform.machine().lower() not in ['x86_64', 'amd64']:
        parser.error('Requires native Linux or Windows x64')
    work = args.artifacts.resolve()
    if work == ROOT or ROOT in work.parents or work.exists() and any(work.iterdir()):
        parser.error('Requires a fresh directory outside the checkout')
    work.mkdir(parents=True, exist_ok=True)
    consumer = work / 'consumer'
    shutil.copytree(ROOT/'validation/driver-sdk/dotnet-consumer', consumer, ignore=IGNORE)
    shutil.copy2(ROOT/'validation/scpi/EndpointProof.cs', consumer/'EndpointProof.cs')
    for directory, prefix in [('generated', ''), ('choice-generated', 'Choice')]:
        for name in ['GeneratedProfiles.cs', 'GeneratedCases.cs']:
            shutil.copy2(ROOT/'validation/scpi'/directory/name, consumer/(prefix+name))
    project = consumer/'AotConsumer.csproj'
    tree = ET.parse(project)
    tree.find('.//TargetFramework').text = args.framework
    expected = []
    for group in tree.getroot().findall('ItemGroup'):
        for reference in list(group.findall('PackageReference')):
            name = reference.attrib['Include']
            if not name.startswith('InstrumentComponents'):
                raise RuntimeError('Unexpected consumer package: '+name)
            source = ROOT/'validation/driver-sdk/dotnet-provider' if name.endswith('SyntheticDriver') else ROOT/'dotnet/src'/name
            files = list(source.glob('*.csproj'))
            if len(files) != 1:
                raise RuntimeError('Ambiguous source project: '+name)
            group.remove(reference)
            ET.SubElement(group, 'ProjectReference', Include=str(files[0]))
            expected.append(name)
    tree.write(project, encoding='unicode')
    rid = 'win-x64' if system == 'Windows' else 'linux-x64'
    env = dict(os.environ, DOTNET_CLI_HOME=str(work/'dotnet-home'), DOTNET_NOLOGO='1', DOTNET_CLI_TELEMETRY_OPTOUT='1')
    commands = []

    def run(label, command):
        command = [str(x) for x in command]
        result = subprocess.run(command, cwd=consumer, env=env, text=True, stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
        log = work/(label+'.log')
        log.write_text(result.stdout, encoding='utf-8')
        commands.append(dict(label=label, command=command, exit=result.returncode, logSha256=hashlib.sha256(log.read_bytes()).hexdigest()))
        if result.returncode or re.search(r'\bwarning (?:IL\d+|NETSDK\d+)', result.stdout, re.I):
            raise RuntimeError(label+' failed; see '+str(log))

    run('publish', ['dotnet', 'publish', project, '-c', 'Release', '-r', rid, '-f', args.framework, '--self-contained', 'true', '-p:UseArtifactsOutput=true', '-p:ArtifactsPath='+str(work/'build'), '-o', work/'native'])
    assets = json.loads((work/'build/obj/AotConsumer/project.assets.json').read_text())['libraries']
    actual = {name.split('/')[0]: entry['type'] for name, entry in assets.items() if name.startswith('InstrumentComponents')}
    if not set(expected) <= actual.keys() or set(actual.values()) != {'project'}:
        raise RuntimeError('SDK source closure is not entirely ProjectReference: '+str(actual))
    binary = work/'native'/('AotConsumer.exe' if system == 'Windows' else 'AotConsumer')
    data = binary.read_bytes()
    if system == 'Windows':
        offset = struct.unpack_from('<I', data, 0x3c)[0]
        if data[offset:offset+4] != b'PE\0\0' or struct.unpack_from('<H', data, offset+4)[0] != 0x8664 or struct.unpack_from('<II', data, offset+24+112+14*8) != (0, 0):
            raise RuntimeError('Expected native x64 PE without CLR header')
    elif data[:6] != b'\x7fELF\x02\x01' or struct.unpack_from('<H', data, 18)[0] != 62:
        raise RuntimeError('Expected native x64 ELF')
    run('execute', [binary])
    if system == 'Linux':
        run('dependencies', ['ldd', binary])
    record = dict(stage='source-sdk-native-aot', framework=args.framework, rid=rid, sourceProjects=actual, binarySha256=hashlib.sha256(data).hexdigest(), commands=commands)
    (work/'evidence.json').write_text(json.dumps(record, indent=2)+'\n')
    print('PASS source SDK Native AOT '+rid+' '+args.framework)


if __name__ == '__main__':
    main()
