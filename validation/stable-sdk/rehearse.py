"""Rehearse stable SDK packages in a detached, disposable copy of HEAD."""
import argparse
import hashlib
import json
from pathlib import Path
import platform
import runpy
import shutil
import subprocess
import sys
import tomllib

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def stage(source):
    changes = {}
    for name in (HERE / 'paths.txt').read_text().splitlines():
        path = source / name
        old = path.read_bytes()
        new = (old.replace(b'0.4.0-alpha.4', b'0.4.0')
               .replace(b'0.1.0-alpha.2', b'0.1.0').replace(b'0.4.0a4', b'0.4.0'))
        if new == old or name in changes:
            raise ValueError(f'Stale substitution list: {name}')
        changes[name] = new
    for name, data in changes.items():
        (source / name).write_bytes(data)
    return {name: sha(source / name) for name in changes}


def verify(feed, digest, candidate, sdk):
    manifest = feed / 'packages.json'
    if sha(manifest) != digest:
        raise ValueError('Inventory transfer mismatch')
    rows = json.loads(manifest.read_bytes())
    sdk['check_inventory'](rows)
    if json.loads((feed / 'candidate.json').read_bytes()) != candidate:
        raise ValueError('Candidate source mismatch')
    expected = {'packages.json', 'candidate.json'}
    for row in rows:
        name = Path(row['archive']).name
        expected.add(name)
        if sha(feed / name) != row['sha256']:
            raise ValueError(f'Archive transfer mismatch: {name}')
    if expected != {p.name for p in feed.iterdir()}:
        raise ValueError('Unexpected feed contents')
    return {r['package']: r['sha256'] for r in rows}


def check_consumer(output, framework, commit, digest, packages, versions):
    proof = json.loads((output / 'proof.json').read_bytes())
    windows = platform.system() == 'Windows'
    expected = dict(sourceCommit=commit, framework=framework,
                    rid='win-x64' if windows else 'linux-x64',
                    producerInventorySha256=digest, nativeExecuted=True,
                    isolationExecuted=not windows, rustDefaultAsyncExecuted=True,
                    hardwareValidated=False,
                    producerPackages={k: v for k, v in packages.items()
                                      if k != 'instrument-synthetic-driver'},
                    consumedNuGet={f'{k}/{versions[k]}': v for k, v in packages.items()
                                   if k.startswith('InstrumentComponents')})
    for key, value in expected.items():
        if proof[key] != value:
            raise ValueError(f'Canonical proof mismatch: {key}')
    lock = tomllib.loads((output / 'RustHelpers.Cargo.lock').read_text())
    required = {'instrument-' + n for n in ('api', 'runtime', 'analysis', 'io', 'workflows')}
    for row in lock['package']:
        name = row['name']
        if name.startswith('instrument-') and name != 'instrument-helper-package-proof':
            if (name not in required or not row.get('source', '').startswith('registry+')
                    or row['version'] != versions[name] or row['checksum'] != packages[name]):
                raise ValueError(f'Rust binding mismatch: {name}')
            required.remove(name)
    if required:
        raise ValueError('Missing Rust bindings')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('mode', choices=['produce', 'consume'])
    parser.add_argument('output', type=Path)
    parser.add_argument('--framework', choices=['net8.0', 'net10.0'])
    parser.add_argument('--feed', type=Path)
    parser.add_argument('--digest')
    parser.add_argument('--isolation-sudo', action='store_true')
    args = parser.parse_args()
    consume = args.mode == 'consume'
    if any(bool(arg) != consume for arg in (args.framework, args.feed, args.digest)):
        parser.error('Only consume requires --framework, --feed and --digest together')
    output = args.output.resolve()
    if ROOT in output.parents or output.exists():
        parser.error('Use a new output outside the repository')
    output.mkdir(parents=True)
    commit = subprocess.check_output(['git', 'rev-parse', 'HEAD'], cwd=ROOT, text=True).strip()
    source = output / 'src'
    subprocess.run(['git', 'worktree', 'add', '--detach', source, commit], cwd=ROOT, check=True)
    try:
        candidate = dict(base=commit, substitutions=stage(source))
        tools = source / 'tools'
        sdk = runpy.run_path(str(tools / 'validate-driver-sdk.py'))
        flags = ['--isolate-runtime'] if platform.system() == 'Linux' else []
        if args.isolation_sudo:
            flags.append('--isolation-sudo')
        proof = output / 'proof'
        if consume:
            from root_packages import qualify

            feed = args.feed.resolve()
            packages = verify(feed, args.digest, candidate, sdk)
            subprocess.run([sys.executable, tools / 'validate-canonical-sdk.py',
                            '--artifacts', feed, '--output', proof,
                            '--framework', args.framework, *flags], cwd=source, check=True)
            check_consumer(proof, args.framework, commit, args.digest, packages,
                           sdk['package_versions']())
            qualify(source, output / 'root', args.framework, feed, args.digest,
                    candidate, packages, sdk['package_versions']())
        else:
            subprocess.run([sys.executable, tools / 'validate-driver-sdk.py',
                            '--stable-candidate', '--artifacts', proof,
                            '--framework', 'net8.0', *flags], cwd=source, check=True)
            feed = output / 'feed'
            feed.mkdir()
            manifest = feed / 'packages.json'
            shutil.copyfile(proof / 'packages.json', manifest)
            for row in json.loads(manifest.read_bytes()):
                shutil.copy2(row['archive'], feed)
            (feed / 'candidate.json').write_text(json.dumps(candidate, indent=2))
            digest = sha(manifest)
            verify(feed, digest, candidate, sdk)
            (output / 'digest').write_text(digest + '\n', encoding='ascii')
        shutil.copy2(feed / 'candidate.json', proof)
    finally:
        subprocess.run(['git', 'worktree', 'remove', '--force', source], cwd=ROOT, check=True)


if __name__ == '__main__':
    main()
