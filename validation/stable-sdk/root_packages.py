"""Check package-only root consumers and assemble one exact Linux TapPackage."""
import hashlib
import json
import os
from pathlib import Path
import platform
import subprocess
import sys
import tomllib
import xml.etree.ElementTree as ET
import zipfile

PLUGIN = 'InstrumentComponents.OpenTap'
DLL_PACKAGES = (PLUGIN, 'InstrumentComponents', 'InstrumentComponents.Abstractions',
                'InstrumentComponents.Runtime', 'InstrumentComponents.Workflows')
NUGETS = {*DLL_PACKAGES, PLUGIN + '.Visa', 'InstrumentComponents.Visa', 'InstrumentComponents.Scpi'}
CRATES = {'instrument-core', 'instrument-visa'}
HOSTS = [('net8.0', '9.32.2'), ('net10.0', '9.32.2'), ('net10.0', '9.35.0')]


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def read(path):
    return json.loads(path.read_bytes())


def check_lock(path, expected, hashes, version):
    remaining = set(expected)
    for row in tomllib.loads(path.read_text(encoding='utf-8')).get('package', []):
        name = row['name']
        if not name.startswith('instrument-'):
            continue
        if (name not in remaining or row['version'] != version
                or row.get('source') != 'registry+https://github.com/rust-lang/crates.io-index'
                or row.get('checksum') != hashes[name]):
            raise ValueError('Rust archive binding mismatch: ' + name)
        remaining.remove(name)
    if remaining:
        raise ValueError('Missing Rust packages: ' + str(sorted(remaining)))


def check_root(out, framework, sdk, versions, commit):
    version = versions['InstrumentComponents']
    proof = read(out / 'proof.json')
    expected = dict(mode='local-development-sdk-artifact-bootstrap', framework=framework,
                    sourceCommit=commit, helperSourceCommit=commit, managedPlanExecuted=True,
                    rustCoreDefaultAsyncExecuted=True, visaDefaultTokioCompileChecked=True,
                    actualVisaProviderActivated=False, hardwareValidated=False, openTapNativeAotClaim=False)
    for key, value in expected.items():
        if proof[key] != value:
            raise ValueError('Root proof mismatch: ' + key)
    rows = proof['referenceCandidatePackages']
    if len(rows) != 5 or {r['package'] for r in rows} != CRATES | {PLUGIN, PLUGIN+'.Visa', 'InstrumentComponents.Visa'}:
        raise ValueError('Unexpected root inventory')
    hashes = dict(sdk)
    for row in rows:
        name = row['package']
        filename = f'{name}-{version}.crate' if name in CRATES else f'{name}.{version}.nupkg'
        if row['file'] != filename or sha(out / 'packages' / filename) != row['sha256']:
            raise ValueError('Root archive mismatch: ' + name)
        hashes[name] = row['sha256']
    check_lock(out / 'core-consumer/Cargo.lock', {'instrument-core'}, hashes, version)
    check_lock(out / 'visa-consumer/Cargo.lock', CRATES, hashes, version)
    provider = out / 'visa-sdk-provider'
    check_lock(provider / 'rust/Cargo.lock', CRATES | {'instrument-api', 'instrument-scpi'}, hashes, version)
    bindings = {n: (versions.get(n, version), hashes[n]) for n in NUGETS}
    consumed = proof['consumedNuGet']
    if len(consumed) != len(bindings) or {r['package']: (r['version'], r['sha256']) for r in consumed} != bindings:
        raise ValueError('Managed package binding mismatch')
    visa = read(provider / 'evidence.json')
    closure = {f'{n}/{version}': 'package' for n in NUGETS - {PLUGIN, PLUGIN+'.Visa', 'InstrumentComponents.Workflows'}}
    if visa['mode'] != 'packed' or visa['framework'] != framework or visa['sdkClosure'] != closure:
        raise ValueError('VISA provider closure mismatch')
    binary = provider / 'native' / ('VisaDriverProof.exe' if os.name == 'nt' else 'VisaDriverProof')
    if sha(binary) != visa['binarySha256']:
        raise ValueError('VISA provider binary mismatch')
    archives = {}
    for name, (v, digest) in bindings.items():
        key = name.lower()
        path = out / 'nuget-cache' / key / v / f'{key}.{v}.nupkg'
        if sha(path) != digest:
            raise ValueError('Cached package mismatch: ' + name)
        archives[name] = path
    return archives


def extract_dlls(archives, directory):
    expected = {}
    for name in DLL_PACKAGES:
        dll = name + '.dll'
        member = 'lib/net8.0/' + dll
        with zipfile.ZipFile(archives[name]) as package:
            if package.namelist().count(member) != 1:
                raise ValueError('Missing or duplicate DLL: ' + dll)
            data = package.read(member)
        (directory / dll).write_bytes(data)
        expected[dll] = hashlib.sha256(data).hexdigest()
    return expected


def check_package(path, version, expected):
    xml = 'Packages/' + PLUGIN + '/package.xml'
    with zipfile.ZipFile(path) as package:
        if sorted(package.namelist()) != sorted([*expected, xml]):
            raise ValueError('Unexpected TapPackage members')
        meta = ET.fromstring(package.read(xml))
        if meta.get('Name') != PLUGIN or meta.get('Version') != version:
            raise ValueError('TapPackage identity mismatch')
        for dll, digest in expected.items():
            if hashlib.sha256(package.read(dll)).hexdigest() != digest:
                raise ValueError('TapPackage DLL mismatch: ' + dll)


def check_install(proof, framework, host, digest, expected):
    if proof.get('hardwareValidated') is not False or proof.get('nativeAotClaim') is not False:
        raise ValueError('Installed proof must exclude hardware and Native AOT claims')
    if (proof['framework'], proof['hostOpenTapPackageVersion'], proof['packageSha256'],
            proof['installedDllSha256']) != (framework, host, digest, expected):
        raise ValueError('Installed package binding mismatch')
    loaded = {}
    for row in proof['consumer']['loadedAssemblies']:
        name = row['identity'].split(',')[0]
        if name == 'InstrumentComponents' or name.startswith('InstrumentComponents.'):
            if name in loaded or row['sha256'] != expected.get(name + '.dll'):
                raise ValueError('Loaded assembly mismatch: ' + name)
            loaded[name] = row['sha256']
    # The facade can be optimized out of the managed mock plan.
    required = set(DLL_PACKAGES) - {'InstrumentComponents'}
    if not required <= loaded.keys():
        raise ValueError('Missing loaded assembly')


def install(source, out, archives, version, env):
    directory = out / 'tap'
    directory.mkdir()
    expected = extract_dlls(archives, directory)
    runtime = out / 'source-dotnet/src' / PLUGIN / 'bin/Release/net8.0'
    package = directory / f'{PLUGIN}.{version}.TapPackage'
    xml = directory / 'package.xml'
    xml.write_bytes((source / 'dotnet/src' / PLUGIN / 'package.xml').read_bytes())
    env = dict(env, DOTNET_ROLL_FORWARD='LatestMajor', XDG_DATA_HOME=str(out / 'data'),
               XDG_RUNTIME_DIR=str(out / 'private'))
    (out / 'private').mkdir(mode=0o700)
    subprocess.run([runtime / 'tap', 'package', 'create', xml, '-o', package],
                   cwd=directory, env=env, check=True)
    check_package(package, version, expected)
    digest = sha(package)
    subprocess.run([runtime / 'tap', 'package', 'install', package, '-f'],
                   cwd=runtime, env=env, check=True)
    for framework, host in HOSTS:
        destination = out / f'installed-{framework}-{host}'
        subprocess.run([sys.executable, source / 'tools/validate-opentap-release.py',
                        '--package', package, '--runtime', runtime, '--output', destination,
                        '--framework', framework, '--host-opentap-version', host],
                       cwd=source, env=env, check=True)
        check_install(read(destination / 'proof.json'), framework, host, digest, expected)
    return dict(sha256=digest, dlls=expected, hosts=HOSTS)


def qualify(source, out, framework, feed, digest, candidate, sdk, versions):
    env = dict(os.environ, PYTHONPATH=str(source / 'tools/driver-tools/src'))
    subprocess.run([sys.executable, source / 'tools/validate-root-packages.py',
                    '--development-inputs', '--sdk-proof', feed, '--output', out,
                    '--framework', framework], cwd=source, env=env, check=True)
    archives = check_root(out, framework, sdk, versions, candidate['base'])
    tap = None
    if platform.system() == 'Linux' and framework == 'net8.0':
        tap = install(source, out, archives, versions['InstrumentComponents'], env)
    receipt = dict(candidate=candidate, sdkInventorySha256=digest, framework=framework,
                   rootProofSha256=sha(out / 'proof.json'), tap=tap, hardwareValidated=False)
    (out / 'integrity.json').write_text(json.dumps(receipt, indent=2) + '\n', encoding='utf-8')
