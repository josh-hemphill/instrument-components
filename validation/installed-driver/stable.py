"""Run the installed Linux stable plugin with an independently packed Keithley driver."""
import argparse
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import xml.etree.ElementTree as ET
import zipfile

import verify as host

sys.path.insert(0, str(host.ROOT / 'validation/rehearsal'))
from produce import VENDORS, nuget_config, stage

VERSION = '0.4.0'
DRIVER = 'InstrumentComponents.Drivers.Keithley'
SCPI, TESTKIT, _ = host.EXTERNAL
BUILD = (SCPI, 'InstrumentComponents.Abstractions')


def read(path):
    return json.loads(path.read_bytes())


def extract(package, name, output):
    dll = name + '.dll'
    member = 'lib/net8.0/' + dll
    with zipfile.ZipFile(package) as archive:
        spec, = [n for n in archive.namelist() if n.endswith('.nuspec')]
        meta = ET.fromstring(archive.read(spec)).find('{*}metadata')
        host.require(meta.findtext('{*}id') == name and meta.findtext('{*}version') == VERSION,
                     'external package identity')
        if name == DRIVER:
            deps = [(d.get('id'), d.get('version')) for d in meta.findall('.//{*}dependency')]
            host.require(deps == [(SCPI, '[0.4.0]')], 'Keithley dependency')
        host.require([n for n in archive.namelist() if n.lower().endswith('.dll')] == [member],
                     'external DLL roster')
        (output / dll).write_bytes(archive.read(member))
    return output / dll


def sdk_inputs(feed, digest, directory):
    inventory = feed / 'packages.json'
    host.require(host.sha(inventory) == digest, 'SDK inventory digest')
    records = read(inventory)
    inputs = {}
    for name in (*BUILD, TESTKIT):
        rows = [r for r in records if r['package'] == name]
        host.require(len(rows) == 1, 'SDK input count: ' + name)
        package = feed / f'{name}.{VERSION}.nupkg'
        host.require(Path(rows[0]['archive']).name == package.name and
                     host.sha(package) == rows[0]['sha256'], 'SDK archive: ' + name)
        inputs[name] = package
        shutil.copy2(package, directory)
    return inputs


def check_restore(cache, assets, packages):
    restore = read(assets)
    host.require([Path(p).resolve() for p in restore['packageFolders']] == [cache.resolve()],
                 'driver package cache')
    libs = restore['libraries']
    names = {k for k in libs if k.startswith('InstrumentComponents')}
    host.require(names == {n + '/' + VERSION for n in BUILD}, 'driver restore closure')
    for name in BUILD:
        key = name.lower()
        cached = cache / key / VERSION / (key + '.' + VERSION + '.nupkg')
        host.require(libs[name + '/' + VERSION]['type'] == 'package' and
                     host.sha(cached) == host.sha(packages[name]), 'driver binding: ' + name)


def run(root, feed, digest, work, vendor):
    head = subprocess.check_output(['git', 'rev-parse', 'HEAD'], cwd=host.ROOT, text=True).strip()
    integrity = read(root / 'integrity.json')
    host.require(integrity['candidate'] == read(feed / 'candidate.json') and
                 integrity['candidate']['base'] == head and integrity['framework'] == 'net8.0' and
                 integrity['sdkInventorySha256'] == digest and integrity['hardwareValidated'] is False,
                 'stable candidate')
    installed = root / 'installed-net8.0-9.32.2'
    package, = (root / 'tap').glob('*.TapPackage')
    expected = host.inspect_package(package, VERSION)
    host.require(integrity['tap']['dlls'] == expected and
                 host.sha(package) == integrity['tap']['sha256'], 'stable TapPackage')
    original = read(installed / 'proof.json')
    host.require(original['version'] == VERSION and original['framework'] == 'net8.0' and
                 original['hostOpenTapPackageVersion'] == '9.32.2', 'installed host identity')
    host.receipt(installed, package, integrity['tap']['sha256'], expected)
    work.mkdir()
    local = work / 'feed'
    local.mkdir()
    packages = sdk_inputs(feed, digest, local)
    source = work / 'driver'
    stage(vendor, VENDORS['keithley'], source)
    project = source / 'dotnet' / DRIVER
    config = work / 'NuGet.Config'
    nuget_config(config, local)
    cache = work / 'packages'
    env = dict(os.environ, HOME=str(work), DOTNET_CLI_HOME=str(work), DOTNET_NOLOGO='1',
               NUGET_PACKAGES=str(cache), NUGET_HTTP_CACHE_PATH=str(work / 'http'),
               XDG_DATA_HOME=str(work / 'data'), XDG_CONFIG_HOME=str(work / 'config'))
    with (work / 'pack.log').open('w') as log:
        subprocess.run(['dotnet', 'pack', project, '-c', 'Release', '-o', work,
                        '-p:RestoreConfigFile=' + str(config)], cwd=source, env=env,
                       stdout=log, stderr=subprocess.STDOUT, check=True)
    assets = work / 'driver.assets.json'
    shutil.copy2(project / 'obj/project.assets.json', assets)
    check_restore(cache, assets, packages)
    packages[DRIVER] = work / f'{DRIVER}.{VERSION}.nupkg'
    supplied = {n: extract(packages[n], n, work) for n in host.EXTERNAL}
    stdout = host.compose(installed, env, supplied=supplied, app=work / 'external')
    (work / 'host.log').write_text(stdout)
    inputs = {name: host.sha(Path(path)) for name, path in read(work / 'external/inputs.json').items()}
    host.require(set(inputs) == {Path(dll).stem for dll in host.DLLS} | set(host.EXTERNAL),
                 'host assembly roster')
    for name, sha in inputs.items():
        matches = [line for line in stdout.splitlines() if line.startswith(f'Verified {name} ')]
        host.require(len(matches) == 1 and matches[0].startswith(f'Verified {name} {sha.upper()} from '),
                     'host assembly: ' + name)
    receipt = dict(sourceCommit=head, driverCommit=VENDORS['keithley'], sdkInventorySha256=digest,
                   tapPackageSha256=host.sha(package), loaded=inputs, hostLogSha256=host.sha(work/'host.log'),
                   archives={n: host.sha(p) for n, p in packages.items()},
                   driverAssetsSha256=host.sha(assets), hardwareValidated=False, nativeAotClaim=False)
    (work / 'proof.json').write_text(json.dumps(receipt, indent=2) + '\n')


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    for key in ('root', 'feed', 'work', 'vendor'):
        parser.add_argument('--' + key, type=Path, required=True)
    parser.add_argument('--digest', required=True)
    args = parser.parse_args()
    work = args.work.resolve()
    if work.exists() or any(p in work.parents for p in (
            host.ROOT, args.root.resolve(), args.feed.resolve(), args.vendor.resolve())):
        parser.error('Use a fresh external work directory')
    run(args.root.resolve(), args.feed.resolve(), args.digest, work, args.vendor.resolve())
