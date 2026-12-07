"""Intake independently qualified device archives without rebuilding implementations.

The descriptor selects one canonical archive per device package for every downstream
platform. GitHub status, upload provenance, SDK receipts and original bytes are
verified before a reusable feed is emitted. No hardware is accessed.
"""
import argparse
import hashlib
import importlib.util
import json
from pathlib import Path, PurePosixPath
import re
import shutil
import tempfile
import tomllib


def module(path):
    spec = importlib.util.spec_from_file_location('sdk_intake', path)
    result = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(result)
    return result


SDK = module(Path(__file__).with_name('intake-driver-cohort.py'))
sha = SDK.sha


def read(path):
    return json.loads(path.read_text(encoding='utf-8'))


def verify_descriptor(lock, sdk):
    if lock['schemaVersion'] != 1 or lock['mode'] != 'pinned-sdk-artifact-bootstrap':
        raise ValueError('Unsupported device cohort descriptor')
    if lock['sdkCohort'] != sdk or not re.fullmatch(r'[0-9a-f]{64}', lock['sdkCohortSha256']):
        raise ValueError('Device cohort SDK identity differs')
    rows = lock['drivers']
    vendors = [row['vendor'] for row in rows]
    if not 1 <= len(rows) <= 32 or len(set(vendors)) != len(rows):
        raise ValueError('Device roster must be bounded and unique')
    for row in rows:
        if len({c['jobId'] for c in row['cells']}) != 4 or len({c['artifactId'] for c in row['cells']}) != 4:
            raise ValueError('Qualification job and artifact identities must be distinct')
        vendor = row['vendor']
        if not re.fullmatch(r'[a-z][a-z0-9-]{0,40}', vendor) or row['repository'] != 'josh-hemphill/instrument-components-' + vendor:
            raise ValueError('Unexpected device repository')
        if row['runConclusion'] != 'success' or row['workflowPath'] != '.github/workflows/ci.yml':
            raise ValueError('Device producer was not qualified')
        for key in ['sourceCommit', 'sourceTree']:
            if not re.fullmatch(r'[0-9a-f]{40}', row[key]):
                raise ValueError('Full device source identity required')
        cell = row['canonical']
        if cell not in row['cells'] or (cell['os'], cell['framework']) != ('ubuntu-latest', 'net8.0'):
            raise ValueError('Canonical common device artifact required')
        if len(row['cells']) != 4 or {(c['os'], c['framework']) for c in row['cells']} != {(os, fx) for os in ['ubuntu-latest', 'windows-latest'] for fx in ['net8.0', 'net10.0']}:
            raise ValueError('Require the complete four-platform device qualification')
        for cell in row['cells']:
            if cell['jobName'] != f"package / Driver {cell['os']} / {cell['framework']}" or cell['artifactName'] != f"driver-proof-{cell['os']}-{cell['framework']}":
                raise ValueError('Device platform labels differ from named producer')
            if cell['jobConclusion'] != 'success' or cell['runAttempt'] != row['runAttempt']:
                raise ValueError('Device qualification includes an unsuccessful attempt')
            for key in ['artifactId', 'artifactSizeBytes', 'jobId']:
                if type(cell[key]) is not int or cell[key] <= 0:
                    raise ValueError('Positive device artifact/job identity required')
            if cell['artifactSizeBytes'] > 128 * 1024**2 or not re.fullmatch(r'[0-9a-f]{64}', cell['artifactSha256']):
                raise ValueError('Invalid bounded device archive')


def verify_vendor_metadata(row, get, cell=None, validator=None):
    cell = row['canonical'] if cell is None else cell
    run = get('actions/runs/' + str(row['runId']))
    if (run['head_sha'], run['run_attempt'], run['path'], run['status'], run['conclusion']) != (row['sourceCommit'], row['runAttempt'], row['workflowPath'], 'completed', 'success'):
        raise ValueError('Device producer run identity/status mismatch')
    if run['id'] != row['runId'] or run['repository']['full_name'] != row['repository'] or run['head_commit']['id'] != row['sourceCommit'] or run['head_commit']['tree_id'] != row['sourceTree']:
        raise ValueError('Device run repository/head differs')
    if validator is not None and not any(r['path'] == 'josh-hemphill/instrument-components/.github/workflows/driver-package-bootstrap.yml@' + validator and r['sha'] == validator for r in run['referenced_workflows']):
        raise ValueError('Device used a different qualification workflow')
    source = get('commits/' + row['sourceCommit'])
    checkout = get('commits/' + cell['checkoutCommit'])
    if source['sha'] != row['sourceCommit'] or source['commit']['tree']['sha'] != row['sourceTree'] or checkout['sha'] != cell['checkoutCommit'] or checkout['commit']['tree']['sha'] != cell['checkoutTree'] or cell['checkoutTree'] != row['sourceTree']:
        raise ValueError('Device checkout differs from qualified source')
    if checkout['sha'] != source['sha'] and source['sha'] not in [p['sha'] for p in checkout['parents']]:
        raise ValueError('Device checkout is not source or its PR merge')
    job = get('actions/jobs/' + str(cell['jobId']))
    if (job['run_id'], job['run_attempt'], job['name'], job['status'], job['conclusion']) != (row['runId'], row['runAttempt'], cell['jobName'], 'completed', 'success'):
        raise ValueError('Device job identity/status mismatch')
    if job['id'] != cell['jobId'] or job['head_sha'] != row['sourceCommit'] or not job['steps'] or any(step['conclusion'] not in ['success', 'skipped'] for step in job['steps']):
        raise ValueError('Device qualification steps/head failed')
    mandatory = {'Verify and fetch the one locked SDK producer', 'Verify the tool transfer, install and prepare fresh bootstrap feeds',
        'Generated and packed consumers, native execution and negative warning gate', 'Join actual restored and compiled packages to the common producer',
        'Package-only real-factory OpenTAP direct and saved-plan adoption', 'Run actions/upload-artifact@v4'}
    for name in mandatory:
        matches = [step for step in job['steps'] if step['name'] == name]
        if len(matches) != 1 or matches[0]['conclusion'] != 'success':
            raise ValueError('Required device qualification step did not succeed: ' + name)
    artifact = get('actions/artifacts/' + str(cell['artifactId']))
    if artifact['id'] != cell['artifactId'] or artifact['name'] != cell['artifactName'] or artifact['expired'] or artifact['workflow_run']['id'] != row['runId'] or artifact['size_in_bytes'] != cell['artifactSizeBytes'] or artifact['digest'] != 'sha256:' + cell['artifactSha256']:
        raise ValueError('Device artifact identity/status mismatch')
    if artifact['workflow_run']['head_sha'] != row['sourceCommit'] or artifact['workflow_run']['repository_id'] != run['repository']['id'] or artifact['workflow_run']['head_repository_id'] != run['head_repository']['id']:
        raise ValueError('Device artifact source differs')
    return dict(run=run, job=job, artifact=artifact, source=source, checkout=checkout)


def verify_vendor_files(directory, row, lock):
    cell = row['canonical']
    required_receipts = {'driver-proof/packages.json', 'driver-proof/consumed-dependencies.json', 'driver-proof/validator-revision.json',
        'driver-proof/generated-native.json', 'driver-proof/packed-native.json', 'driver-proof/execution.json',
        'driver-feeds/feeds.json', 'sdk-artifact/sdk-cohort.json', 'sdk-artifact/intake-receipt.json', 'sdk-artifact/producer-job.log'}
    required_receipts |= {'driver-proof/' + phase + suffix for phase in ['generated-rust-default', 'generated-rust-async', 'packed-rust-default', 'packed-rust-async'] for suffix in ['.Cargo.lock', '-locked-cohort.log']}
    if not required_receipts <= cell['retainedReceiptSha256'].keys():
        raise ValueError('Required device receipt roster is missing')
    for relative, digest in cell['retainedReceiptSha256'].items():
        path = PurePosixPath(relative)
        if not path.parts or path.is_absolute() or '..' in path.parts or '\\' in relative or ':' in relative:
            raise ValueError('Unsafe retained receipt path')
        if sha(directory.joinpath(*path.parts)) != digest:
            raise ValueError('Device retained receipt mismatch: ' + relative)
    for relative, key in [('driver-proof/packages.json', 'packagesSha256'), ('driver-proof/consumed-dependencies.json', 'consumedDependenciesSha256'), ('driver-proof/validator-revision.json', 'validatorRevisionSha256'), ('sdk-artifact/intake-receipt.json', 'intakeReceiptSha256')]:
        if sha(directory / relative) != cell[key]:
            raise ValueError('Device manifest digest differs: ' + relative)
    raw_sdk = directory / 'sdk-artifact/sdk-cohort.json'
    if sha(raw_sdk) != cell['sdkCohortRawSha256'] or hashlib.sha256(raw_sdk.read_bytes().replace(b'\r\n', b'\n')).hexdigest() != lock['sdkCohortSha256']:
        raise ValueError('Device SDK descriptor bytes differ')
    intake = read(directory / 'sdk-artifact/intake-receipt.json')
    if intake['lockSha256'] != sha(raw_sdk) or intake['producer'] != lock['sdkCohort']:
        raise ValueError('Device SDK intake identity differs')
    inventory = read(directory / 'driver-proof/packages.json')
    consumed = read(directory / 'driver-proof/consumed-dependencies.json')
    if consumed['intakeReceiptSha256'] != sha(directory / 'sdk-artifact/intake-receipt.json') or consumed['hardwareValidated'] is not False:
        raise ValueError('Device consumption intake/claim differs')
    feeds = read(directory / 'driver-feeds/feeds.json')
    if inventory['mode'] != lock['mode'] or feeds['mode'] != lock['mode'] or feeds['packages'] != lock['sdkPackages']:
        raise ValueError('Device prepared feed differs')
    if inventory['sdkPackages'] != lock['sdkPackages'] or consumed['sdkPackages'] != lock['sdkPackages']:
        raise ValueError('Device consumed a different SDK package cohort')
    if inventory['driverPackages'] != cell['driverPackages'] or consumed['driverPackages'] != cell['driverPackages']:
        raise ValueError('Device archive inventory differs from qualification')
    if consumed['mode'] != lock['mode'] or consumed['sdkCohort'] != lock['sdkCohort'] or consumed['sdkCohortSha256'] != sha(raw_sdk):
        raise ValueError('Device SDK intake provenance differs')
    if read(directory / 'sdk-artifact/sdk-cohort.json') != lock['sdkCohort'] or read(directory / 'sdk-artifact/intake-receipt.json')['producer'] != lock['sdkCohort']:
        raise ValueError('Device SDK producer receipt differs')
    if read(directory / 'driver-proof/validator-revision.json') != lock['validator']:
        raise ValueError('Device qualification validator differs')
    phases = consumed['phases']
    if set(phases) != {'production-nuget', 'generated-nuget', 'packed-nuget', 'generated-rust-default', 'generated-rust-async', 'packed-rust-default', 'packed-rust-async'}:
        raise ValueError('Missing actual device consumption phases')
    vendor = row['vendor']
    expected_names = {'instrument-driver-' + vendor, 'InstrumentComponents.Drivers.' + vendor.title()}
    archives = cell['driverPackages']
    if len(archives) != 2 or {r['package'] for r in archives} != expected_names or expected_names & lock['sdkPackages'].keys():
        raise ValueError('Require two disjoint declared device archives')
    expected = lock['sdkPackages'] | {r['package']: r['sha256'] for r in archives}
    for phase, receipt in phases.items():
        actual = {}
        for qualified, digest in receipt['packages'].items():
            name, version = qualified.rsplit('/', 1)
            if name in actual or version != lock['version'] or expected.get(name) != digest:
                raise ValueError('Unexpected phase identity/version/digest: ' + phase)
            actual[name] = digest
        if phase.endswith('nuget'):
            required = {'InstrumentComponents.Abstractions', 'InstrumentComponents.Scpi'}
            if phase != 'production-nuget':
                required |= {'InstrumentComponents.Runtime', 'InstrumentComponents.TestKit'}
            driver_name = 'InstrumentComponents.Drivers.' + vendor.title()
            if not re.fullmatch('[0-9a-f]{64}', receipt['assetsSha256']):
                raise ValueError('Missing NuGet assets digest')
            if phase == 'generated-nuget':
                if not re.fullmatch('[0-9a-f]{64}', receipt['generatedDriverProjectSha256']):
                    raise ValueError('Missing generated driver project identity')
            elif receipt['generatedDriverProjectSha256'] is not None:
                raise ValueError('Unexpected generated project in packed phase')
        else:
            required = {'instrument-api', 'instrument-runtime', 'instrument-scpi', 'instrument-testkit'}
            driver_name = 'instrument-driver-' + vendor
            path = directory / 'driver-proof' / (phase + '.Cargo.lock')
            if sha(path) != receipt['lockSha256'] or sha(directory / 'driver-proof' / (phase + '-locked-cohort.log')) != receipt['executionLogSha256']:
                raise ValueError('Rust phase lock/execution differs')
            cargo = tomllib.loads(path.read_text(encoding='utf-8'))
            for name, digest in actual.items():
                rows = [r for r in cargo['package'] if r['name'] == name and r['version'] == lock['version']]
                if len(rows) != 1 or not rows[0].get('source', '').startswith('registry+') or rows[0].get('checksum') != digest:
                    raise ValueError('Rust phase receipt differs from its lock')
        if not required <= actual.keys() or (driver_name in actual) != phase.startswith('packed'):
            raise ValueError('Missing required device phase closure: ' + phase)
    rid = 'linux-x64'
    for mode in ['generated', 'packed']:
        native = read(directory / 'driver-proof' / (mode + '-native.json'))
        binary = directory / 'driver-proof' / (mode + '-native/DriverProof')
        if native != dict(rid=rid, framework='net8.0', sha256=sha(binary), executed=True):
            raise ValueError('Canonical device native execution identity differs')
    execution = read(directory / 'driver-proof/execution.json')
    phases_by_name = {r['name']: r for r in execution}
    required_steps = {mode + '-native-' + step for mode in ['generated', 'packed'] for step in ['publish', 'execute']}
    required_steps |= {mode + '-rust-' + feature + suffix for mode in ['generated', 'packed'] for feature in ['default', 'async'] for suffix in ['', '-clippy']}
    if len(phases_by_name) != len(execution) or not required_steps | {'negative-native-warning-gate'} <= phases_by_name.keys():
        raise ValueError('Device execution phases missing or duplicate')
    for result in execution:
        relative = PurePosixPath(result['log'])
        if relative.is_absolute() or '..' in relative.parts or '\\' in result['log'] or ':' in result['log']:
            raise ValueError('Unsafe execution log path')
        log = directory / 'driver-proof' / relative
        if sha(log) != result['sha256']:
            raise ValueError('Device execution log differs')
        if result['name'] == 'negative-native-warning-gate':
            if not result['expectedFailure'] or result['exitCode'] == 0 or not all(re.search(rb'error ' + code + rb'\b', log.read_bytes()) for code in [b'IL2026', b'IL3050']):
                raise ValueError('Device warning gate did not execute')
        elif result['expectedFailure'] or result['exitCode'] != 0:
            raise ValueError('Device positive execution failed')
    for record in archives:
        name = record['package']
        filename = name + ('-' if name.startswith('instrument-') else '.') + lock['version'] + ('.crate' if name.startswith('instrument-') else '.nupkg')
        if record['file'] != filename or sha(directory / 'driver-proof/packages' / filename) != record['sha256']:
            raise ValueError('Qualified device archive bytes differ')
    return inventory


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ['lock', 'sdk-artifact', 'output']:
        parser.add_argument('--' + name, type=Path, required=True)
    parser.add_argument('--artifact-cache', type=Path, help='Optional already downloaded ZIPs; all digests and current GitHub metadata remain mandatory')
    args = parser.parse_args()
    lock = read(args.lock)
    sdk = args.sdk_artifact.resolve()
    if hashlib.sha256((sdk / 'sdk-cohort.json').read_bytes().replace(b'\r\n', b'\n')).hexdigest() != lock['sdkCohortSha256']:
        raise ValueError('SDK descriptor bytes differ')
    verify_descriptor(lock, read(sdk / 'sdk-cohort.json'))
    SDK.verify_packages(sdk, lock['sdkCohort'])
    if read(sdk / 'root-packages/packages.json')['sdkPackages'] != lock['sdkPackages']:
        raise ValueError('SDK authenticated inventory differs')
    intake = read(sdk / 'intake-receipt.json')
    if intake['producer'] != lock['sdkCohort'] or intake['lockSha256'] != sha(sdk / 'sdk-cohort.json'):
        raise ValueError('SDK was not authenticated by intake')
    get = SDK.observed_api()
    SDK.validate(lock['sdkCohort'], lambda route: get(lock['sdkCohort']['repository'], route))
    output = args.output.resolve()
    if output.exists():
        raise ValueError('Device intake requires a fresh output directory')
    output.parent.mkdir(parents=True, exist_ok=True)
    staging = tempfile.TemporaryDirectory(prefix='device-cohort-', dir=output.parent)
    destination_root = output
    output = Path(staging.name)
    records = []
    for row in lock['drivers']:
        cell = row['canonical']
        vendor = row['vendor']
        metadata = [verify_vendor_metadata(row, lambda route: get(row['repository'], route), cell=c, validator=lock['validator']['commit']) for c in row['cells']]
        destination = output / vendor
        destination.mkdir()
        with tempfile.TemporaryDirectory(prefix='device-cohort-') as temporary:
            temporary = Path(temporary)
            archive = temporary / 'proof.zip'
            cached = [] if args.artifact_cache is None else list(args.artifact_cache.rglob('github-actions-artifact-' + str(cell['artifactId']) + '.zip'))
            if cached:
                if len(cached) != 1:
                    raise ValueError('Ambiguous cached artifact')
                if not cached[0].is_file() or cached[0].is_symlink() or cached[0].stat().st_size != cell['artifactSizeBytes']:
                    raise ValueError('Cached archive type/size differs')
                shutil.copyfile(cached[0], archive)
            else:
                SDK.transfer(row['repository'], 'actions/artifacts/' + str(cell['artifactId']) + '/zip', archive, cell['artifactSizeBytes'])
            if archive.stat().st_size != cell['artifactSizeBytes'] or sha(archive) != cell['artifactSha256']:
                raise ValueError('Device ZIP transfer mismatch')
            log = destination / 'producer-job.log'
            SDK.transfer(row['repository'], 'actions/jobs/' + str(cell['jobId']) + '/logs', log, 32 * 1024**2)
            SDK.verify_uploader(log, cell)
            log_text = log.read_text(encoding='utf-8-sig', errors='replace')
            checkouts = re.findall(r'git log -1 --format=%H[^\n]*\n[^\n]*? ([0-9a-f]{40})\s*(?:\n|$)', log_text)
            if checkouts[:2] != [cell['checkoutCommit'], lock['validator']['commit']]:
                raise ValueError('Producer log actual driver/validator checkout differs')
            if 'PASS actual production/generated/packed NuGet and locked Rust default/async source/archive joins' not in log_text:
                raise ValueError('Named producer did not finish dependency validation')
            SDK.unpack(archive, temporary / 'unpacked')
            inventory = verify_vendor_files(temporary / 'unpacked', row, lock)
            for relative in cell['retainedReceiptSha256']:
                target = destination / relative
                target.parent.mkdir(parents=True, exist_ok=True)
                shutil.copyfile(temporary / 'unpacked' / relative, target)
            packages = destination / 'packages'
            packages.mkdir()
            for package in inventory['driverPackages']:
                shutil.copyfile(temporary / 'unpacked/driver-proof/packages' / package['file'], packages / package['file'])
            (destination / 'packages.json').write_text(json.dumps(inventory, indent=2) + '\n', encoding='utf-8')
        records.append(dict(vendor=vendor, sourceCommit=row['sourceCommit'], canonical=cell, verifiedMetadata=metadata, producerLogSha256=sha(log)))
        print('PASS canonical device cohort: ' + vendor, flush=True)
    shutil.copyfile(args.lock, output / 'device-cohort.json')
    (output / 'intake-receipt.json').write_text(json.dumps(dict(cohortSha256=sha(args.lock), drivers=records, hardwareValidated=False), indent=2) + '\n', encoding='utf-8')
    output.rename(destination_root)
    staging.cleanup()


if __name__ == '__main__':
    main()
