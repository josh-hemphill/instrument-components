#!/usr/bin/env python3
"""Compose a managed OpenTAP host solely from exact bootstrap packages.

The SDK artifact contains this neutral host; the external repository chooses its
manufacturer-derived cases and supplies its actual factory adapter. No external
implementation becomes a dependency of a core build or package.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import platform
import shutil
import subprocess
import zipfile
from xml.sax.saxutils import quoteattr


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ['sdk-artifact', 'feeds', 'driver-proof', 'repository', 'output']:
        parser.add_argument('--' + name, required=True, type=Path)
    parser.add_argument('--framework', required=True, choices=['net8.0', 'net10.0'])
    args = parser.parse_args()
    repo, sdk, out = args.repository.resolve(), args.sdk_artifact.resolve(), args.output.resolve()
    if out.exists() and any(out.iterdir()):
        raise ValueError('Empty output required')
    if out == repo or repo in out.parents or out in repo.parents:
        raise ValueError('Consumer must be outside driver checkout')
    out.mkdir(parents=True, exist_ok=True)
    feed = out / 'feed'; feed.mkdir()
    records = []
    package = json.loads((repo / 'driver-package.json').read_text())
    metadata = json.loads((args.feeds / 'feeds.json').read_text())
    for name, expected in metadata['packages'].items():
        if not name.startswith('InstrumentComponents'):
            continue
        from instrument_driver_tools.feeds import package_version
        candidates = list(Path(metadata['nugetFeed']).glob(name + '.' + package_version(name) + '.nupkg'))
        if len(candidates) != 1 or sha(candidates[0]) != expected:
            raise ValueError('SDK package transfer mismatch: ' + name)
        shutil.copy2(candidates[0], feed / candidates[0].name)
        records.append(dict(package=name, file=candidates[0].name, sha256=expected))
    root = json.loads((sdk / 'root-packages/packages.json').read_text())
    vendor = json.loads((args.driver_proof / 'packages.json').read_text())
    for source, rows, wanted in [(sdk / 'root-packages/packages', root['packages'], 'InstrumentComponents.OpenTap'),
                                 (args.driver_proof / 'packages', vendor['driverPackages'], package['nugetPackage'])]:
        row = next(r for r in rows if r['package'] == wanted)
        archive = source / row['file']
        if sha(archive) != row['sha256']:
            raise ValueError('Composed package transfer mismatch: ' + wanted)
        shutil.copy2(archive, feed / archive.name)
        records.append(dict(package=wanted, file=archive.name, sha256=row['sha256']))
    consumer = out / 'consumer'; consumer.mkdir()
    inputs = {
        'Program.cs': Path(__file__).with_name('Program.cs'),
        'opentap-operations.json': Path(__file__).with_name('opentap-operations.json'),
        'ProcedureProof.cs': repo / 'validation/dotnet/ProcedureProof.cs',
        'GeneratedCases.cs': repo / 'generated/procedure/GeneratedCases.cs',
        'selected-cases.json': repo / 'validation/opentap/selected-cases.json',
        'intermediate-results.json': repo / 'validation/opentap/intermediate-results.json',
        'denied-capability.json': repo / 'validation/opentap/denied-capability.json',
    }
    extension = repo / 'validation/opentap/AdoptionExtensions.cs'
    if extension.is_file():
        inputs['AdoptionExtensions.cs'] = extension
    for name, source in inputs.items():
        shutil.copy2(source, consumer / name)
    version = package['version']
    references = ''.join('<PackageReference Include=' + quoteattr(n) + ' Version=' + quoteattr('[' + version + ']') + '/>' for n in [package['nugetPackage'], 'InstrumentComponents.OpenTap', 'InstrumentComponents.TestKit'])
    (consumer / 'Adoption.csproj').write_text('<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>' + args.framework + '</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable><TreatWarningsAsErrors>true</TreatWarningsAsErrors></PropertyGroup><ItemGroup>' + references + '</ItemGroup></Project>\n')
    config = out / 'NuGet.Config'
    config.write_text('<configuration><packageSources><clear/><add key="candidate" value=' + quoteattr(str(feed)) + '/><add key="nuget" value="https://api.nuget.org/v3/index.json"/></packageSources><packageSourceMapping><packageSource key="candidate"><package pattern="InstrumentComponents*"/></packageSource><packageSource key="nuget"><package pattern="*"/></packageSource></packageSourceMapping></configuration>\n')
    env = dict(os.environ, NUGET_PACKAGES=str(out / 'nuget-cache'), NUGET_HTTP_CACHE_PATH=str(out / 'nuget-http'), DOTNET_NOLOGO='1', DOTNET_CLI_TELEMETRY_OPTOUT='1', ADOPTION_EXPECT_RUNTIME_MAJOR=args.framework.removeprefix('net').split('.')[0], ADOPTION_RECEIPT=str(out / 'runtime.json'))
    command = ['dotnet', 'run', '--project', str(consumer / 'Adoption.csproj'), '-c', 'Release', '-p:RestoreConfigFile=' + str(config)]
    with (out / 'execution.log').open('w', encoding='utf-8') as log:
        result = subprocess.run(command, cwd=consumer, env=env, stdout=log, stderr=subprocess.STDOUT)
    assets = consumer / 'obj/project.assets.json'
    libraries = json.loads(assets.read_text())['libraries'] if assets.exists() else {}
    if result.returncode == 0 and (not libraries or any(v['type'] != 'package' for v in libraries.values())):
        raise ValueError('ProjectReference or empty package closure leaked into adoption host')
    runtime = json.loads((out / 'runtime.json').read_text()) if (out / 'runtime.json').exists() else None
    loaded = {a['identity'].split(',')[0]: a['sha256'] for a in runtime['loadedAssemblies']} if runtime else {}
    binaries = {}
    for row in records:
        with zipfile.ZipFile(feed / row['file']) as packed:
            for member in packed.namelist():
                if member.startswith('lib/') and member.endswith('.dll'):
                    name = Path(member).stem
                    if name in loaded:
                        digest = hashlib.sha256(packed.read(member)).hexdigest()
                        if loaded[name] != digest:
                            raise ValueError('Loaded candidate assembly differs from its package: ' + name)
                        binaries[name] = dict(package=row['package'], member=member, sha256=digest)
    required = {package['nugetPackage'], 'InstrumentComponents.OpenTap', 'InstrumentComponents.Abstractions', 'InstrumentComponents.Runtime', 'InstrumentComponents.Scpi', 'InstrumentComponents.TestKit'}
    if result.returncode == 0 and (not required <= binaries.keys() or any(n.startswith('InstrumentComponents') and n not in binaries for n in loaded)):
        raise ValueError('Actual candidate assembly closure incomplete')
    receipt = dict(mode='package-only-real-external-factory-managed-opentap', framework=args.framework,
                   os=platform.system(), architecture=platform.machine(), driverHead=subprocess.check_output(['git', 'rev-parse', 'HEAD'], cwd=repo, text=True).strip(),
                   sourceDirty=bool(subprocess.check_output(['git', 'status', '--porcelain'], cwd=repo, text=True).strip()),
                   command=command, exitCode=result.returncode, packages=records, packageClosure={n: v['type'] for n, v in libraries.items()},
                   inputs={name: sha(consumer / name) for name in inputs}, runnerSha256=sha(Path(__file__)), logSha256=sha(out / 'execution.log'),
                   sdkRootSourceCommit=root['sourceCommit'], sdkRootPackageMode=root['mode'], runtime=runtime, loadedCandidateAssemblies=binaries,
                   nativeAotClaim=False, physicalHardwareEvidence=False)
    (out / 'execution.json').write_text(json.dumps(receipt, indent=2) + '\n')
    if result.returncode:
        raise SystemExit('Adoption host failed; see ' + str(out / 'execution.log'))
    print('PASS ' + receipt['mode'] + ' ' + args.framework + ' ' + receipt['os'])


if __name__ == '__main__':
    main()
