#!/usr/bin/env python3
"""Execute the same immutable SDK package feed on every native platform/framework.

The source checkout supplies only consumer fixtures and generated test inputs.
Every InstrumentComponents implementation is restored from the checked producer
archives. No registry publication or physical hardware access is performed.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import platform
import shutil
import struct
import subprocess
import sys
import venv

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / 'tools/driver-tools/src'))
from instrument_driver_tools.feeds import prepare


def sha(path): return hashlib.sha256(path.read_bytes()).hexdigest()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--artifacts', type=Path, required=True)
    parser.add_argument('--output', type=Path, required=True)
    parser.add_argument('--framework', choices=['net8.0', 'net10.0'], required=True)
    parser.add_argument('--isolate-runtime', action='store_true')
    parser.add_argument('--isolation-sudo', action='store_true')
    args = parser.parse_args()
    source = args.artifacts.resolve(); output = args.output.resolve()
    if source == output or source in output.parents or output in source.parents or output == ROOT or ROOT in output.parents:
        parser.error('Use a separate empty output outside the checkout and producer archives.')
    if output.exists() and any(output.iterdir()): parser.error('An empty output is required.')
    if platform.system() not in ['Windows', 'Linux'] or platform.machine().lower() not in ['amd64', 'x86_64']:
        parser.error('Requires an actual Linux/Windows x64 native runner.')
    if args.isolate_runtime and platform.system() != 'Linux': parser.error('Runtime isolation is Linux-only.')
    output.mkdir(parents=True, exist_ok=True)
    phases = []
    environment = os.environ.copy()

    def run(label, command, cwd, extra=None):
        command = [str(value) for value in command]
        log = output / (label + '.log')
        with log.open('w') as stream:
            result = subprocess.run(command, cwd=cwd, env=environment | (extra or {}), stdout=stream, stderr=subprocess.STDOUT)
        phases.append({'label': label, 'command': command, 'cwd': str(cwd), 'exitCode': result.returncode, 'log': log.name, 'logSha256': sha(log)})
        (output / 'phases.json').write_text(json.dumps(phases, indent=2) + '\n')
        print(label, result.returncode, flush=True)
        if result.returncode: raise RuntimeError('Failed canonical consumer phase: ' + label)

    feed = prepare(source, output / 'feeds')
    records = json.loads((source / 'packages.json').read_text())
    # The full SDK executable also exercises the synthetic SDK provider. It is a
    # fixture package, and is never selected by the publication workflow.
    synthetic = [row for row in records if row['package'] == 'InstrumentComponents.SyntheticDriver']
    if len(synthetic) != 1: raise ValueError('Missing unique synthetic fixture package.')
    row = synthetic[0]; name = Path(row['archive'].replace('\\', '/')).name
    matches = [path for path in source.rglob(name) if path.is_file() and not path.is_symlink()]
    if len(matches) != 1 or sha(matches[0]) != row['sha256']: raise ValueError('Synthetic fixture checksum mismatch.')
    shutil.copy2(matches[0], Path(feed['nugetFeed']) / name)
    expected_packages = feed['packages'] | {row['package']: row['sha256']}

    # Each platform job has a fresh Python environment. Install the checked
    # producer wheel and its declared runtime dependencies before generation.
    tool_home = output / 'tool-venv'
    venv.EnvBuilder(with_pip=True).create(tool_home)
    tool_python = tool_home / ('Scripts/python.exe' if os.name == 'nt' else 'bin/python')
    run('tool-install', [tool_python, '-m', 'pip', 'install', '--report', output / 'tool-install-report.json', feed['wheel']], output, {'PYTHONPATH': ''})

    # Generate only fixture C# from this exact checked source. No producer code
    # is compiled into the consumer through a project or file reference.
    generated = output / 'generated'; choices = output / 'choice-generated'
    tool_environment = {'PYTHONPATH': ''}
    for label, command in [
        ('profiles', ['generate', '--input', ROOT / 'validation/scpi/profiles.json', '--output-dir', generated, '--contract-major', '1']),
        ('cases', ['generate-tests', '--input', ROOT / 'spec/driver-scpi-cases.json', '--output-dir', generated]),
        ('choice-profiles', ['generate', '--input', ROOT / 'validation/scpi/choice-profiles.json', '--output-dir', choices, '--contract-major', '1', '--module', 'choice_profiles', '--namespace', 'GeneratedChoice']),
        ('choice-cases', ['generate-tests', '--input', ROOT / 'spec/driver-choice-cases.json', '--output-dir', choices, '--module', 'choice_cases', '--namespace', 'GeneratedChoice']),
    ]:
        run('generate-' + label, [tool_python, '-m', 'instrument_driver_tools.cli', *command], output, tool_environment)
    consumer = output / 'dotnet-consumer'
    shutil.copytree(ROOT / 'validation/driver-sdk/dotnet-consumer', consumer, ignore=shutil.ignore_patterns('bin', 'obj'))
    shutil.copy2(ROOT / 'validation/scpi/EndpointProof.cs', consumer / 'EndpointProof.cs')
    for filename in ['GeneratedProfiles.cs', 'GeneratedCases.cs']:
        shutil.copy2(generated / filename, consumer / filename)
        shutil.copy2(choices / filename, consumer / ('Choice' + filename))
    project = consumer / 'AotConsumer.csproj'
    project.write_text(project.read_text().replace('<TargetFramework>net8.0</TargetFramework>', '<TargetFramework>' + args.framework + '</TargetFramework>'))
    shutil.copy2(feed['nugetConfig'], consumer / 'NuGet.Config')
    windows = platform.system() == 'Windows'; rid = 'win-x64' if windows else 'linux-x64'
    environment.update({'NUGET_PACKAGES': feed['NUGET_PACKAGES'], 'CARGO_HOME': feed['CARGO_HOME'], 'CARGO_TARGET_DIR': str(output / 'cargo-target'), 'CARGO_INCREMENTAL': '0'})
    run('native-publish', ['dotnet', 'publish', project, '-c', 'Release', '-r', rid, '--configfile', consumer / 'NuGet.Config', '-o', output / 'native'], consumer)
    shutil.copy2(consumer / 'obj/project.assets.json', output / 'dotnet-project.assets.json')
    assets = json.loads((output / 'dotnet-project.assets.json').read_text())
    if any(value['type'] != 'package' for value in assets['libraries'].values()): raise ValueError('Source project leaked into canonical consumer.')
    consumed = {}
    for key in assets['libraries']:
        name, version = key.split('/')
        if not name.startswith('InstrumentComponents'): continue
        archive = Path(environment['NUGET_PACKAGES']) / name.lower() / version / (name.lower() + '.' + version + '.nupkg')
        actual = sha(archive)
        if actual != expected_packages.get(name): raise ValueError('Canonical consumed package mismatch: ' + key)
        consumed[key] = actual
    binary = output / 'native' / ('AotConsumer.exe' if windows else 'AotConsumer')
    data = binary.read_bytes()
    if windows:
        offset = struct.unpack_from('<I', data, 0x3c)[0]; optional = offset + 24
        if data[offset:offset+4] != b'PE\0\0' or struct.unpack_from('<H', data, offset+4)[0] != 0x8664 or struct.unpack_from('<H', data, optional)[0] != 0x20b or struct.unpack_from('<II', data, optional+112+14*8) != (0, 0):
            raise ValueError('Expected actual native x64 PE without a CLR header.')
    elif data[:4] != b'\x7fELF' or struct.unpack_from('<H', data, 18)[0] != 62:
        raise ValueError('Expected actual native x64 ELF.')
    run('native-execution', [binary], output)
    if args.isolate_runtime:
        sandbox = ['bwrap', '--die-with-parent', '--unshare-net', '--ro-bind', '/usr', '/usr', '--ro-bind', '/lib', '/lib', '--ro-bind', '/lib64', '/lib64', '--proc', '/proc', '--dev', '/dev']
        for path in ['/usr/share/dotnet', '/usr/lib/dotnet', '/usr/local/share/dotnet', '/usr/local/dotnet']:
            if Path(path).is_dir(): sandbox += ['--tmpfs', path]
        sandbox += ['--ro-bind', str(output / 'native'), '/app', '--clearenv', '--setenv', 'PATH', '/usr/bin:/bin', '--', '/app/AotConsumer']
        if args.isolation_sudo: sandbox = ['sudo', '--', *sandbox]
        run('native-runtime-isolation', sandbox, output)
    rust = output / 'rust-consumer'
    shutil.copytree(ROOT / 'validation/helpers/rust-consumer', rust, ignore=shutil.ignore_patterns('target'))
    rust_binaries = {}
    for flags, label in [([], 'default'), (['--features', 'async'], 'async')]:
        run('rust-' + label, ['cargo', 'run', '--offline', '--release', *flags], rust)
        executable = output / 'cargo-target/release' / ('instrument-helper-package-proof.exe' if windows else 'instrument-helper-package-proof')
        retained = output / 'native' / ('RustHelpers-' + label + ('.exe' if windows else ''))
        shutil.copy2(executable, retained)
        rust_binaries[label] = {'file': str(retained.relative_to(output)), 'sha256': sha(retained)}
    shutil.copy2(rust / 'Cargo.lock', output / 'RustHelpers.Cargo.lock')
    inputs = {str(path.relative_to(output)): sha(path) for folder in [consumer, rust] for path in folder.rglob('*')
              if path.is_file() and not {'bin', 'obj', 'target'} & set(path.relative_to(folder).parts)}
    proof = {'sourceCommit': subprocess.check_output(['git', 'rev-parse', 'HEAD'], cwd=ROOT, text=True).strip(),
             'producerInventorySha256': sha(source / 'packages.json'), 'framework': args.framework, 'rid': rid,
             'nativeExecuted': True, 'isolationExecuted': args.isolate_runtime, 'nativeBinarySha256': sha(binary),
             'consumedNuGet': consumed, 'producerPackages': expected_packages, 'consumerInputs': inputs,
             'rustDefaultAsyncExecuted': True, 'rustBinaries': rust_binaries, 'hardwareValidated': False, 'phases': phases}
    (output / 'proof.json').write_text(json.dumps(proof, indent=2) + '\n')
    print('PASS same canonical SDK archives: native package-only and Rust default/async execution')


if __name__ == '__main__': main()
