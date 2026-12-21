#!/usr/bin/env python3
"""Requalify published root packages, then publish only the original TapPackage."""
import argparse
import hashlib
import json
import os
from pathlib import Path, PurePosixPath
import re
import stat
import subprocess
import sys
import tomllib
import zipfile

ROOT = Path(__file__).resolve().parents[1]
NUMBER = r'(?:0|[1-9][0-9]*)'
VERSION = rf'{NUMBER}\.{NUMBER}\.{NUMBER}'
REPO_RE = re.compile(r'[A-Za-z0-9][A-Za-z0-9_-]*/[A-Za-z0-9._-]+')
SHA256_RE = re.compile(r'[0-9a-f]{64}')
COMMIT_RE = re.compile(r'[0-9a-f]{40}')
REQUIRED_TAP_DLLS = frozenset({
    'InstrumentComponents.OpenTap.dll',
    'InstrumentComponents.dll',
    'InstrumentComponents.Abstractions.dll',
    'InstrumentComponents.Runtime.dll',
    'InstrumentComponents.Workflows.dll',
})


class Once(argparse.Action):
    def __call__(self, parser, namespace, values, option_string=None):
        if getattr(namespace, self.dest) is not None:
            parser.error('repeated option: ' + option_string)
        setattr(namespace, self.dest, values)


class FlagOnce(argparse.Action):
    def __init__(self, option_strings, dest, **kwargs):
        super().__init__(option_strings, dest, nargs=0, default=False, **kwargs)

    def __call__(self, parser, namespace, values, option_string=None):
        if getattr(namespace, self.dest):
            parser.error('repeated option: ' + option_string)
        setattr(namespace, self.dest, True)


def unique(pairs):
    obj = {}
    for key, value in pairs:
        if key in obj:
            raise ValueError('Duplicate JSON key: ' + key)
        obj[key] = value
    return obj


def reject_constant(value):
    raise ValueError('Invalid JSON constant: ' + value)


def loads_strict(text):
    return json.loads(text, object_pairs_hook=unique, parse_constant=reject_constant)


def sha(path):
    with path.open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()


def check_tag(tag, stable):
    match = re.fullmatch(rf'v({VERSION})(?:-([0-9A-Za-z.-]+))?', tag)
    if not match or stable != (match[2] is None):
        raise ValueError('Expected stable root tag vX.Y.Z' if stable else 'Expected root preview tag vX.Y.Z-<prerelease>')
    version, suffix = match.groups()
    if suffix and any(not part or (part.isdigit() and len(part) > 1 and part.startswith('0')) for part in suffix.split('.')):
        raise ValueError('Invalid root preview tag')
    return version if stable else f'{version}-{suffix}'


def check_manifest(path, *, tag, source, version):
    if path.is_symlink() or not path.is_file():
        raise ValueError('Expected regular stable manifest')
    approved = loads_strict(path.read_text(encoding='utf-8'))
    if not isinstance(approved, dict) or set(approved) != {'tag', 'sourceCommit', 'assets'}:
        raise ValueError('Stable manifest schema mismatch')
    expected = f'InstrumentComponents.OpenTap.{version}.TapPackage'
    assets = approved['assets']
    if (approved['tag'] != tag or approved['sourceCommit'] != source
            or not isinstance(assets, dict) or set(assets) != {expected}
            or not isinstance(assets[expected], str) or not SHA256_RE.fullmatch(assets[expected])):
        raise ValueError('Stable manifest differs from tag, source or expected root TapPackage')
    return approved


def check_repo(repo):
    if not isinstance(repo, str) or not REPO_RE.fullmatch(repo) or repo.split('/')[1] in {'.', '..'}:
        raise ValueError('Invalid or missing GITHUB_REPOSITORY')
    return repo


def check_branch(branch):
    if (not isinstance(branch, str) or not branch
            or not re.fullmatch(r'[A-Za-z0-9._/-]+', branch)
            or '..' in branch or branch.startswith('/') or branch.endswith('/')):
        raise ValueError('Invalid default branch name')
    return branch


def validate_producer(run, jobs, artifacts, *, repository, source, tag, run_id=None):
    repo_obj = run.get('repository') if isinstance(run, dict) else None
    if (not isinstance(repo_obj, dict)
            or repo_obj.get('full_name') != repository
            or run.get('event') != 'push'
            or run.get('path') != '.github/workflows/release.yml'
            or type(run.get('id')) is not int or run['id'] <= 0
            or (run_id is not None and run['id'] != run_id)
            or run.get('head_sha') != source
            or run.get('head_branch') != tag
            or run.get('status') != 'completed'):
        raise ValueError('Expected the exact completed root tag producer')
    ci = (
        {
            'Tokio feature check',
            'Cross-compile check',
            'Package instrument-core',
            'Procedure behavioral negative controls',
            'Rust 1.85 neutral SDK minimum',
            'Rust 1.93 minimum for standard VISA',
            'Driver SDK and native package proofs / Helper Rust MSRV 1.85',
        }
        | {'Test (' + os_name + ')' for os_name in ['ubuntu-latest', 'windows-latest', 'macos-latest']}
        | {'Driver SDK and native package proofs / SDK ' + os_name + ' / ' + tfm
           for os_name in ['ubuntu-latest', 'windows-latest']
           for tfm in ['net8.0', 'net10.0']}
        | {'Driver SDK and native package proofs / Canonical SDK ' + os_name + ' / ' + tfm
           for os_name in ['ubuntu-latest', 'windows-latest']
           for tfm in ['net8.0', 'net10.0']}
    )
    dotnet = (
        {'Shared data drift check', 'Build and test (mock)'}
        | {'.NET 10 compatibility (' + os_name + ')' for os_name in ['ubuntu-latest', 'windows-latest']}
        | {'Build VISA package (' + os_name + ')' for os_name in ['Linux', 'Windows']}
        | {'OpenTAP package (' + tfm + ')' for tfm in ['net9.0', 'net10.0']}
    )
    required = (
        {'Validate release versions', 'Publish to NuGet', 'Publish to crates.io', 'Build OpenTAP release artifact'}
        | {'CI gate / ' + n for n in ci}
        | {'.NET gate / ' + n for n in dotnet}
    )
    skipped = {
        'CI gate / Sibling source SDK ${{ matrix.os }} / ${{ matrix.framework }}',
        'recovery-inputs',
        'Recover immutable SDK release assets',
        'Recover public root (${{ matrix.os }}, ${{ matrix.framework }})',
        'Recover original OpenTAP release asset',
    }
    deferred = {'GitHub Release'} | {
        'Public root packages (' + os_name + ', ' + tfm + ')'
        for os_name in ['ubuntu-latest', 'windows-latest']
        for tfm in ['net8.0', 'net10.0']
    }
    expected_jobs = required | skipped | deferred
    if len(jobs) != len(expected_jobs) or {j.get('name') for j in jobs} != expected_jobs:
        raise ValueError('Incomplete or unexpected original root job coverage')
    for j in jobs:
        if j.get('status') != 'completed':
            raise ValueError('All original producer jobs must be completed')
        name = j['name']
        conclusion = j.get('conclusion')
        if name in required and conclusion != 'success':
            raise ValueError('All original qualification, registry and TapPackage jobs must pass')
        if name in skipped and conclusion != 'skipped':
            raise ValueError('Dispatch-only jobs must remain skipped on tag producer runs')
        if name in deferred and conclusion not in {'success', 'failure', 'cancelled', 'skipped', 'timed_out'}:
            raise ValueError('Unexpected deferred job conclusion: ' + name)
    selected = {}
    for name in ['opentap-package', 'opentap-release-proof'] + [
        'driver-sdk-' + os_name + '-' + tfm
        for os_name in ['ubuntu-latest', 'windows-latest']
        for tfm in ['net8.0', 'net10.0']
    ]:
        matches = [a for a in artifacts if a.get('name') == name]
        if len(matches) != 1:
            raise ValueError('Missing or ambiguous original artifact: ' + name)
        art = matches[0]
        wf = art.get('workflow_run')
        if (type(art.get('id')) is not int or art['id'] <= 0
                or art.get('expired') is not False
                or not isinstance(wf, dict)
                or type(wf.get('id')) is not int
                or wf['id'] != run['id']
                or wf.get('head_sha') != source
                or not isinstance(art.get('digest'), str)
                or not re.fullmatch(r'sha256:[0-9a-f]{64}', art['digest'])):
            raise ValueError('Original artifact identity mismatch')
        selected[name] = art
    return selected


def extract_checked(archive, target):
    base = target.resolve()
    with zipfile.ZipFile(archive) as z:
        infos = z.infolist()
        if len(infos) > 10000 or sum(i.file_size for i in infos) > 512 * 1024 * 1024:
            raise ValueError('Unexpected recovery archive size/member set')
        seen_raw = set()
        seen_norm = set()
        seen_case = set()
        plan = []
        for info in infos:
            file_type = stat.S_IFMT(info.external_attr >> 16)
            if file_type and file_type not in (stat.S_IFREG, stat.S_IFDIR):
                raise ValueError('Unsupported recovery archive member mode: ' + info.filename)
            p = PurePosixPath(info.filename)
            if p.is_absolute() or '..' in p.parts or ':' in info.filename or '\\' in info.filename or not p.parts:
                raise ValueError('Unsafe recovery archive path')
            norm = p.as_posix()
            folded = norm.casefold()
            if info.filename in seen_raw or norm in seen_norm or folded in seen_case:
                raise ValueError('Duplicate recovery archive member: ' + info.filename)
            seen_raw.add(info.filename)
            seen_norm.add(norm)
            seen_case.add(folded)
            path = (base / Path(*p.parts)).resolve()
            if path != base and not path.is_relative_to(base):
                raise ValueError('Unsafe recovery archive target')
            plan.append((info, path))
        for info, path in plan:
            if info.is_dir():
                path.mkdir(parents=True, exist_ok=True)
            else:
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_bytes(z.read(info))


def main():
    p = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    p.add_argument('--mode', action=Once, required=True, choices=['qualify', 'assets'])
    p.add_argument('--tag', action=Once, required=True)
    p.add_argument('--source', action=Once, required=True)
    p.add_argument('--producer-run-id', action=Once, required=True, type=int)
    p.add_argument('--output', action=Once, required=True, type=Path)
    p.add_argument('--framework', action=Once, choices=['net8.0', 'net10.0'])
    channel = p.add_mutually_exclusive_group()
    channel.add_argument('--stable-candidate', action=FlagOnce)
    channel.add_argument('--stable-manifest', action=Once, type=Path)
    a = p.parse_args()
    if a.mode == 'qualify':
        if not a.framework:
            raise ValueError('Qualification mode requires --framework')
        if a.stable_manifest is not None:
            raise ValueError('Qualification mode uses --stable-candidate instead of --stable-manifest')
    else:
        if a.framework is not None:
            raise ValueError('Assets mode does not accept --framework')
        if a.stable_candidate:
            raise ValueError('Stable asset recovery requires --stable-manifest')
    stable = bool(a.stable_candidate or a.stable_manifest is not None)
    version = check_tag(a.tag, stable)
    if not COMMIT_RE.fullmatch(a.source) or a.producer_run_id <= 0:
        raise ValueError('Explicit root tag, full source SHA and positive producer run required')
    approved = None
    manifest_resolved = None
    if a.stable_manifest is not None:
        approved = check_manifest(a.stable_manifest, tag=a.tag, source=a.source, version=version)
        manifest_resolved = a.stable_manifest.resolve()
    if a.output.is_symlink():
        raise ValueError('Separate regular empty recovery output required')
    out = a.output.resolve()
    if manifest_resolved is not None and (manifest_resolved == out or out in manifest_resolved.parents):
        raise ValueError('Keep the stable manifest outside the recovery output directory')
    if (out == ROOT or ROOT in out.parents or out in ROOT.parents
            or '#' in str(out)
            or (out.exists() and (not out.is_dir() or any(out.iterdir())))):
        raise ValueError('Separate empty recovery output required')
    repo = check_repo(os.environ.get('GITHUB_REPOSITORY'))
    out.mkdir(parents=True, exist_ok=True)
    env = dict(os.environ, GH_REPO=repo)

    def api(path):
        suffix = '/' + path if path else ''
        return loads_strict(subprocess.check_output(['gh', 'api', 'repos/' + repo + suffix], env=env, text=True))

    def api_list(path, key):
        items = []
        page_num = 1
        total = None
        while True:
            sep = '&' if '?' in path else '?'
            data = api(f'{path}{sep}per_page=100&page={page_num}')
            if (not isinstance(data, dict) or not isinstance(data.get(key), list)
                    or type(data.get('total_count')) is not int or data['total_count'] < 0):
                raise ValueError('Invalid paginated API response: ' + key)
            if total is None:
                total = data['total_count']
            elif data['total_count'] != total:
                raise ValueError('Paginated total_count changed: ' + key)
            batch = data[key]
            items.extend(batch)
            if len(items) >= total or not batch:
                break
            page_num += 1
        if len(items) != total:
            raise ValueError('Incomplete paginated API response: ' + key)
        return items

    run = api('actions/runs/' + str(a.producer_run_id))
    jobs = api_list('actions/runs/' + str(a.producer_run_id) + '/jobs', 'jobs')
    artifacts = api_list('actions/runs/' + str(a.producer_run_id) + '/artifacts', 'artifacts')
    selected = validate_producer(run, jobs, artifacts, repository=repo, source=a.source, tag=a.tag, run_id=a.producer_run_id)
    for name, value in [('producer', run), ('producer-jobs', jobs), ('producer-artifacts', selected)]:
        (out / (name + '.json')).write_text(json.dumps(value, indent=2) + '\n', encoding='utf-8')
    proof = dict(
        mode=a.mode,
        channel='stable' if stable else 'preview',
        stage='producer-verified',
        sourceCommit=a.source,
        tag=a.tag,
        producerRunId=a.producer_run_id,
        producerConclusion=run['conclusion'],
        helperCommit=subprocess.check_output(['git', 'rev-parse', 'HEAD'], cwd=ROOT, text=True).strip(),
        helperSha256=sha(ROOT / ('tools/validate-root-packages.py' if a.mode == 'qualify' else 'tools/release-assets.py')),
        recoveryRunId=os.environ.get('GITHUB_RUN_ID'),
        actor=os.environ.get('GITHUB_ACTOR'),
        hardwareValidated=False,
    )
    if manifest_resolved is not None:
        proof['stableManifestSha256'] = sha(manifest_resolved)

    def save():
        (out / 'root-recovery.json').write_text(json.dumps(proof, indent=2) + '\n', encoding='utf-8')

    save()
    subprocess.run(['git', 'fetch', '--no-tags', 'origin', a.source], cwd=ROOT, check=True)
    default_branch = check_branch(api('')['default_branch'])
    subprocess.run(['git', 'fetch', '--no-tags', 'origin', 'refs/heads/' + default_branch], cwd=ROOT, check=True)
    default_tip = subprocess.check_output(['git', 'rev-parse', 'FETCH_HEAD'], cwd=ROOT, text=True).strip()
    subprocess.run(['git', 'merge-base', '--is-ancestor', a.source, default_tip], cwd=ROOT, check=True)
    payload = out / 'payload'
    subprocess.run(['git', 'worktree', 'add', '--detach', str(payload), a.source], cwd=ROOT, check=True)

    def download(name):
        artifact = selected[name]
        archive = out / (name + '.zip')
        with archive.open('wb') as stream:
            subprocess.run(['gh', 'api', 'repos/' + repo + '/actions/artifacts/' + str(artifact['id']) + '/zip'], env=env, stdout=stream, check=True)
        if 'sha256:' + sha(archive) != artifact['digest']:
            raise ValueError('Original artifact transfer checksum mismatch')
        target = out / name
        target.mkdir()
        extract_checked(archive, target)
        return target

    try:
        if tomllib.loads((payload / 'Cargo.toml').read_text(encoding='utf-8'))['workspace']['package']['version'] != version:
            raise ValueError('Payload version differs from original root tag')
        if a.mode == 'qualify':
            os_name = 'windows-latest' if os.name == 'nt' else 'ubuntu-latest'
            sdk = download('driver-sdk-' + os_name + '-' + a.framework)
            subprocess.run([sys.executable, '-m', 'pip', 'install', str(payload / 'tools/driver-tools')], check=True)
            command = [
                sys.executable,
                str(ROOT / 'tools/validate-root-packages.py'),
                '--source-root', str(payload),
                '--sdk-proof', str(sdk),
                '--output', str(out / 'public-root'),
                '--framework', a.framework,
                '--public-registry',
            ]
            with (out / 'qualify.log').open('w', encoding='utf-8') as stream:
                result = subprocess.run(command, cwd=payload, env=env, stdout=stream, stderr=subprocess.STDOUT)
            proof.update(command=command, exitCode=result.returncode)
            save()
            if result.returncode:
                raise RuntimeError('Published root qualification failed; inspect retained log')
            public = loads_strict((out / 'public-root/proof.json').read_text(encoding='utf-8'))
            if (public.get('sourceCommit') != a.source
                    or public.get('helperSourceCommit') != proof['helperCommit']
                    or public.get('sourceDirty') is not False
                    or public.get('helperSourceDirty') is not False
                    or public.get('mode') != 'fresh-public-registry'
                    or public.get('framework') != a.framework
                    or public.get('hardwareValidated') is not False):
                raise ValueError('Public proof source/helper identity mismatch')
            proof.update(stage='published-root-consumers-qualified', framework=a.framework, publicProofSha256=sha(out / 'public-root/proof.json'))
            save()
        else:
            package = download('opentap-package')
            installed = download('opentap-release-proof')
            original = loads_strict((installed / 'proof.json').read_text(encoding='utf-8'))
            expected = 'InstrumentComponents.OpenTap.' + version + '.TapPackage'
            entries = list(package.iterdir())
            if (len(entries) != 1 or entries[0].name != expected
                    or entries[0].is_symlink() or not entries[0].is_file()
                    or sha(entries[0]) != original.get('packageSha256')
                    or original.get('hardwareValidated') is not False
                    or original.get('nativeAotClaim') is not False):
                raise ValueError('Original TapPackage/install identity mismatch')
            phases = loads_strict((installed / 'execution.json').read_text(encoding='utf-8'))
            if not isinstance(phases, list) or not phases:
                raise ValueError('Original TapPackage lifecycle proof missing')
            installed_root = installed.resolve()
            for phase in phases:
                if not isinstance(phase, dict) or type(phase.get('exitCode')) is not int or phase['exitCode'] != 0:
                    raise ValueError('Original TapPackage lifecycle proof mismatch')
                log_name = phase.get('log')
                if not isinstance(log_name, str) or not log_name or Path(log_name).is_absolute():
                    raise ValueError('Original TapPackage lifecycle log missing')
                log_path = (installed_root / log_name).resolve()
                if not log_path.is_relative_to(installed_root) or not log_path.is_file() or sha(log_path) != phase.get('sha256'):
                    raise ValueError('Original TapPackage lifecycle proof mismatch')
            dlls = original.get('installedDllSha256')
            if (not isinstance(dlls, dict)
                    or set(dlls) != REQUIRED_TAP_DLLS
                    or not all(isinstance(v, str) and SHA256_RE.fullmatch(v) for v in dlls.values())):
                raise ValueError('Original installed DLL inventory mismatch')
            with zipfile.ZipFile(entries[0]) as z:
                tap_infos = z.infolist()
                if len(tap_infos) > 10000 or sum(i.file_size for i in tap_infos) > 512 * 1024 * 1024:
                    raise ValueError('Unexpected TapPackage archive size/member count')
                seen_raw = set()
                seen_norm = set()
                seen_case = set()
                by_name = {}
                for info in tap_infos:
                    file_type = stat.S_IFMT(info.external_attr >> 16)
                    if file_type and file_type not in (stat.S_IFREG, stat.S_IFDIR):
                        raise ValueError('Unsupported TapPackage member mode: ' + info.filename)
                    member_path = PurePosixPath(info.filename)
                    if (member_path.is_absolute() or '..' in member_path.parts
                            or ':' in info.filename or '\\' in info.filename or not member_path.parts):
                        raise ValueError('Unsafe TapPackage member path: ' + info.filename)
                    norm = member_path.as_posix()
                    folded = norm.casefold()
                    if info.filename in seen_raw or norm in seen_norm or folded in seen_case:
                        raise ValueError('Duplicate TapPackage member: ' + info.filename)
                    seen_raw.add(info.filename)
                    seen_norm.add(norm)
                    seen_case.add(folded)
                    if 'visa' in norm.lower() or 'drivers.' in norm.lower():
                        raise ValueError('Unexpected TapPackage closure')
                    by_name[info.filename] = info
                for name, digest in dlls.items():
                    if name not in by_name or hashlib.sha256(z.read(by_name[name])).hexdigest() != digest:
                        raise ValueError('Original installed DLL differs from TapPackage')
            if approved is not None and approved['assets'] != {expected: original['packageSha256']}:
                raise ValueError('Recovered TapPackage differs from approved stable manifest')
            command = [sys.executable, str(ROOT / 'tools/release-assets.py'), '--tag', a.tag, '--assets', str(package)]
            if manifest_resolved is not None:
                command.extend(['--stable-manifest', str(manifest_resolved)])
            with (out / 'publish-assets.log').open('w', encoding='utf-8') as stream:
                result = subprocess.run(command, cwd=payload, env=env, stdout=stream, stderr=subprocess.STDOUT)
            proof.update(command=command, exitCode=result.returncode)
            save()
            if result.returncode:
                raise RuntimeError('Original TapPackage publication failed; inspect retained log')
            (out / 'release-assets-proof.json').write_bytes((payload / 'release-assets-proof.json').read_bytes())
    finally:
        subprocess.run(['git', 'worktree', 'remove', '--force', str(payload)], cwd=ROOT, check=False, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)

    if a.mode == 'assets':
        page = api('releases/tags/' + a.tag)
        if (not isinstance(page, dict)
                or page.get('draft') is not False
                or page.get('prerelease') is not (not stable)
                or page.get('tag_name') != a.tag
                or not isinstance(page.get('html_url'), str)
                or not page['html_url'].startswith('https://')):
            raise ValueError('Expected public root ' + ('release' if stable else 'prerelease'))
        if stable:
            remote_list = page.get('assets')
            if not isinstance(remote_list, list):
                raise ValueError('Invalid remote asset list')
            remote_names = [item.get('name') for item in remote_list if isinstance(item, dict)]
            if len(remote_names) != len(remote_list) or len(remote_names) != len(set(remote_names)) or set(remote_names) != {expected}:
                raise ValueError('Unexpected remote asset set on stable root release')
        (out / 'release-page.json').write_text(json.dumps(page, indent=2) + '\n', encoding='utf-8')
        remote = out / 'remote-assets'
        remote.mkdir()
        subprocess.run(['gh', 'release', 'download', a.tag, '--pattern', expected, '--dir', str(remote), '--repo', repo], env=env, check=True)
        if sha(remote / expected) != original['packageSha256']:
            raise ValueError('Published TapPackage differs from original')
        proof.update(
            stage='original-tap-published-and-identity-verified',
            releaseAssetsProofSha256=sha(out / 'release-assets-proof.json'),
            assetSha256=original['packageSha256'],
            releaseUrl=page['html_url'],
        )
        save()
    print('PASS root recovery ' + a.mode + '; original producer conclusion remains ' + str(run['conclusion']))


if __name__ == '__main__':
    main()
