#!/usr/bin/env python3
"""Record actual runtime/test/source identities for one hosted OpenTAP proof cell."""
import argparse
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def git(*args):
    return subprocess.check_output(['git', *args], cwd=ROOT, text=True).strip()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--output', required=True, type=Path)
    parser.add_argument('--framework', required=True, choices=['net8.0', 'net10.0'])
    parser.add_argument('--opentap-sdk', required=True, choices=['9.32.2', '9.35.0'])
    parser.add_argument('--candidate', required=True)
    args = parser.parse_args()
    output = args.output.resolve()
    runtime = json.loads((output / 'runtime.json').read_text())
    assert runtime['actualRuntime'].split('.')[0] == args.framework[3:].split('.')[0]
    assert runtime['architecture'] == 'X64' and runtime['stepCount'] == json.loads((ROOT/'spec/opentap-guidance-coverage.json').read_text())['currentStepCount']
    assert runtime['openTapAssembly'].split('.')[:2] == args.opentap_sdk.split('.')[:2]
    assert not git('status', '--porcelain', '--untracked-files=no'), 'Tracked source changed during proof'
    checkout = git('rev-parse', 'HEAD')
    checkout_tree = git('rev-parse', 'HEAD^{tree}')
    candidate_tree = git('rev-parse', args.candidate + '^{tree}')
    assert checkout_tree == candidate_tree, 'PR checkout differs from candidate tree'
    tests = []
    for path in sorted((output / 'results').glob('*.trx')):
        doc = ET.parse(path).getroot()
        counters = doc.find('.//{*}Counters')
        assert counters is not None and int(counters.attrib['executed']) > 0
        assert counters.attrib['executed'] == counters.attrib['passed'] and int(counters.attrib['failed']) == 0
        tests.append(dict(file=str(path.relative_to(output)), sha256=sha(path), counters=counters.attrib))
    assert len(tests) == 2, 'Both plugin and companion execution receipts required'
    tracked = git('ls-files', 'dotnet/src', 'dotnet/tests', 'spec/opentap-operations.json',
                  'spec/opentap-operations.schema.json', 'spec/opentap-guidance-coverage.json', 'spec/driver-operations.json',
                  'tools/gen-opentap-steps.ts', 'tools/validate-opentap-operations.ts',
                  'tools/record-opentap-guidance-proof.py', 'validation/neutral',
                  'validation/root-packages/visa-driver-sdk/dotnet/FakeGpib.cs').splitlines()
    source_hashes = {name: hashlib.sha256((ROOT / name).read_bytes().replace(b'\r\n', b'\n')).hexdigest() for name in tracked}
    assemblies = []
    built = ROOT / 'target/opentap-guidance-build/bin'
    for project in ['InstrumentComponents.OpenTap', 'InstrumentComponents.OpenTap.Visa']:
        candidates = list((built / project).rglob(project + '.dll'))
        assert len(candidates) == 1, (project, candidates)
        dest = output / 'assemblies' / candidates[0].name
        dest.parent.mkdir(exist_ok=True)
        shutil.copy2(candidates[0], dest)
        assemblies.append(dict(file=str(dest.relative_to(output)), sha256=sha(dest)))
    dependencies = []
    for path in sorted((ROOT / 'target/opentap-guidance-build').rglob('*')):
        if not path.is_file(): continue
        relative = path.relative_to(ROOT / 'target/opentap-guidance-build')
        if path.name == 'project.assets.json' or path.name.endswith(('.deps.json', '.runtimeconfig.json')):
            dest = output / 'dependencies' / relative
            dest.parent.mkdir(parents=True, exist_ok=True); shutil.copy2(path, dest)
            item = dict(file=str(dest.relative_to(output)), sha256=sha(dest))
            if path.name == 'project.assets.json':
                assets = json.loads(path.read_text())
                item['resolvedLibraries'] = {key: value for key, value in assets['libraries'].items()}
            dependencies.append(item)
    assert any(p['file'].endswith('project.assets.json') for p in dependencies), 'Resolved assets required'
    dependency_assemblies = {str(p.relative_to(built)): sha(p) for p in sorted(built.rglob('*.dll'))}
    proof = dict(kind='OpenTAP-managed-guidance', candidateCommit=args.candidate,
                 actualCheckoutCommit=checkout, candidateTree=candidate_tree, actualCheckoutTree=checkout_tree,
                 framework=args.framework, openTapSdk=args.opentap_sdk, runtime=runtime, tests=tests,
                 resolvedDependencies=dependencies, dependencyAssemblySha256=dependency_assemblies,
                 sourceFileSha256=source_hashes, assemblies=assemblies,
                 logs=[dict(file=p.name, sha256=sha(p)) for p in sorted(output.glob('*.log'))],
                 hardwareValidated=False, installedCommercialVisaValidated=False, nativeAotClaim=False)
    (output / 'proof.json').write_text(json.dumps(proof, indent=2) + '\n')
    print('PASS actual OpenTAP runtime/architecture, both test suites, candidate tree and assembly/source identities')


if __name__ == '__main__':
    main()
