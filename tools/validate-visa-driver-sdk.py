#!/usr/bin/env python3
"""Execute hardware-free Rust VISA ABI and static IVI Native AOT provider proofs.

Source and package modes use identical fixtures. The private C shim is statically
linked into the Rust test executable; it never replaces a system VISA provider.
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

ROOT = Path(__file__).resolve().parents[1]
VERSION = json.loads((ROOT/'spec/driver-sdk-release.json').read_text())['version']
IGNORE = shutil.ignore_patterns('bin', 'obj', 'target')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--output', required=True, type=Path)
    parser.add_argument('--framework', required=True, choices=['net8.0', 'net10.0'])
    parser.add_argument('--mode', required=True, choices=['source', 'packed'])
    parser.add_argument('--nuget-config', type=Path)
    args = parser.parse_args()
    windows = platform.system() == 'Windows'
    if platform.system() not in ['Windows', 'Linux'] or platform.machine().lower() not in ['amd64', 'x86_64']:
        parser.error('Native Windows/Linux x64 required')
    if args.mode == 'packed' and not args.nuget_config:
        parser.error('Packed mode requires explicit NuGet config and inherited prepared CARGO_HOME')
    out = args.output.resolve()
    if out == ROOT or ROOT in out.parents or out.exists() and any(out.iterdir()):
        parser.error('Fresh output outside source required')
    out.mkdir(parents=True, exist_ok=True)
    fixture = ROOT/'validation/root-packages/visa-driver-sdk'
    rust = out/'rust'
    dotnet = out/'dotnet'
    shutil.copytree(fixture/'rust', rust, ignore=IGNORE)
    shutil.copytree(fixture/'dotnet', dotnet, ignore=IGNORE)
    shutil.copy2(fixture/'visa_shim.c', out/'visa_shim.c')
    shutil.copy2(fixture/'visa_fixture.h', out/'visa_fixture.h')
    shim = out/'shim'
    shim.mkdir()
    env = dict(os.environ, LIB_VISA_NAME='static=instrument_visa_test', LIB_VISA_PATH=str(shim), CARGO_TARGET_DIR=str(out/'cargo-target'), DOTNET_CLI_HOME=str(out/'dotnet-home'), DOTNET_NOLOGO='1', DOTNET_CLI_TELEMETRY_OPTOUT='1')
    if windows:
        compiler = shutil.which('cl.exe')
        linker = Path(compiler).with_name('link.exe') if compiler else None
        if linker is None or not linker.is_file():
            raise RuntimeError('Run in an x64 MSVC developer environment with cl.exe and link.exe')
        # Git Bash prepends its unrelated /usr/bin/link.exe. Never let Cargo
        # select that executable for the MSVC target or build-script host.
        env['CARGO_TARGET_X86_64_PC_WINDOWS_MSVC_LINKER'] = str(linker)
    records = []

    def run(label, command, cwd=out):
        command = list(map(str, command))
        log = out/(label+'.log')
        with log.open('w') as stream:
            result = subprocess.run(command, cwd=cwd, env=env, stdout=stream, stderr=subprocess.STDOUT)
        records.append(dict(label=label, command=command, exit=result.returncode, logSha256=hashlib.sha256(log.read_bytes()).hexdigest()))
        (out/'execution.json').write_text(json.dumps(records, indent=2)+'\n')
        if result.returncode:
            raise RuntimeError(label+' failed; see '+str(log)+'\n'+log.read_text(errors='replace')[-7000:])
        return log

    if windows:
        run('shim-compile', ['cl', '/nologo', '/MD', '/c', out/'visa_shim.c', '/Fo'+str(shim/'visa_shim.obj')])
        run('shim-archive', ['lib', '/nologo', '/OUT:'+str(shim/'instrument_visa_test.lib'), shim/'visa_shim.obj'])
    else:
        run('shim-compile', ['cc', '-std=c11', '-fPIC', '-c', out/'visa_shim.c', '-o', shim/'visa_shim.o'])
        run('shim-archive', ['ar', 'rcs', shim/'libinstrument_visa_test.a', shim/'visa_shim.o'])
    cargo = ['cargo']
    if args.mode == 'source':
        config = out/'source-cargo.toml'
        config.write_text('[patch.crates-io]\n'+''.join(json.dumps(n)+'={path='+json.dumps(str(ROOT/'crates'/n).replace('\\','/'))+'}\n' for n in ['instrument-api', 'instrument-scpi', 'instrument-core', 'instrument-visa']))
        cargo += ['--config', config]
    run('rust-run', cargo+['run', '--release', '--manifest-path', rust/'Cargo.toml'])
    metadata = subprocess.check_output(list(map(str, cargo+['metadata', '--manifest-path', rust/'Cargo.toml', '--format-version', '1'])), env=env, cwd=rust, text=True)
    (out/'rust-metadata.json').write_text(metadata)
    native_bindings = {p['name']:p['version'] for p in json.loads(metadata)['packages'] if p['name'] in ['visa-rs','visa-sys']}
    if native_bindings != {'visa-rs':'0.7.1','visa-sys':'0.2.0'}:
        raise RuntimeError('Unexpected VISA ABI binding versions: '+str(native_bindings))
    for package in json.loads(metadata)['packages']:
        if package['name'].startswith('instrument-'):
            if args.mode == 'source':
                if package['source'] is not None or Path(package['manifest_path']).resolve() != ROOT/'crates'/package['name']/'Cargo.toml':
                    raise RuntimeError('Unexpected Rust source closure')
            elif not (package.get('source') or '').startswith('registry+') or package['version'] != VERSION:
                raise RuntimeError('Packed Rust proof has source or wrong-version dependency')
    project = dotnet/'VisaDriverProof.csproj'
    tree = ET.parse(project)
    tree.find('.//TargetFramework').text = args.framework
    reference = tree.find('.//ProjectReference')
    if args.mode == 'source':
        reference.set('Include', str(ROOT/'dotnet/src/InstrumentComponents.Visa/InstrumentComponents.Visa.csproj'))
    else:
        group = tree.find('.//ItemGroup')
        group.remove(reference)
        ET.SubElement(group, 'PackageReference', Include='InstrumentComponents.Visa', Version='['+VERSION+']')
        shutil.copy2(args.nuget_config, dotnet/'NuGet.Config')
    tree.write(project, encoding='unicode')
    rid = 'win-x64' if windows else 'linux-x64'
    log = run('native-publish', ['dotnet', 'publish', project, '-c', 'Release', '-r', rid, '-f', args.framework, '--self-contained', 'true', '-p:UseArtifactsOutput=true', '-p:ArtifactsPath='+str(out/'build'), '-o', out/'native'])
    if re.search(r'\bwarning (?:IL\d+|NETSDK\d+)', log.read_text(), re.I):
        raise RuntimeError('Native AOT diagnostics')
    assets = json.loads((out/'build/obj/VisaDriverProof/project.assets.json').read_text())['libraries']
    expected_type = 'project' if args.mode == 'source' else 'package'
    selected = {n: v['type'] for n,v in assets.items() if n.startswith('InstrumentComponents')}
    if not selected or set(selected.values()) != {expected_type}:
        raise RuntimeError('Unexpected .NET source/package closure')
    binary = out/'native'/('VisaDriverProof.exe' if windows else 'VisaDriverProof')
    data = binary.read_bytes()
    if windows:
        offset = struct.unpack_from('<I', data, 0x3c)[0]
        if data[offset:offset+4] != b'PE\0\0' or struct.unpack_from('<H', data, offset+4)[0] != 0x8664 or struct.unpack_from('<II', data, offset+24+112+14*8) != (0,0):
            raise RuntimeError('Expected native x64 PE without CLR header')
    elif data[:6] != b'\x7fELF\x02\x01' or struct.unpack_from('<H', data, 18)[0] != 62:
        raise RuntimeError('Expected native x64 ELF')
    run('native-execute', [binary])
    (out/'evidence.json').write_text(json.dumps(dict(mode=args.mode, framework=args.framework, rid=rid, nativeBindings=native_bindings, fixtureSha256={name:hashlib.sha256((out/name).read_bytes()).hexdigest() for name in ['visa_shim.c','visa_fixture.h']}, sdkClosure=selected, binarySha256=hashlib.sha256(data).hexdigest(), commands=records), indent=2)+'\n')
    print('PASS '+args.mode+' VISA SDK provider Rust ABI/static IVI Native AOT '+rid+' '+args.framework)


if __name__ == '__main__':
    main()
