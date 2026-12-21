#!/usr/bin/env python3
"""Recover SDK assets from one qualified producer without rebuilding or republishing."""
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


class Once(argparse.Action):
    def __call__(self, parser, namespace, values, option_string=None):
        if getattr(namespace, self.dest) is not None:
            parser.error('repeated option: ' + option_string)
        setattr(namespace, self.dest, values)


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
    pattern = rf'driver-sdk-v({VERSION})' if stable else rf'driver-sdk-v({VERSION}-(?:alpha|beta|rc)\.{NUMBER})'
    match = re.fullmatch(pattern, tag)
    if not match:
        raise ValueError('Expected stable SDK tag driver-sdk-vX.Y.Z' if stable else 'Expected SDK preview tag driver-sdk-vX.Y.Z-alpha/beta/rc.N')
    return match[1]


def check_manifest(path, *, tag, source, version):
    if path.is_symlink() or not path.is_file():
        raise ValueError('Expected regular stable manifest')
    approved = loads_strict(path.read_text(encoding='utf-8'))
    if not isinstance(approved, dict) or set(approved) != {'tag', 'sourceCommit', 'assets'}:
        raise ValueError('Stable manifest schema mismatch')
    wheel = f'instrument_driver_tools-{version}-py3-none-any.whl'
    assets = approved['assets']
    if (approved['tag'] != tag or approved['sourceCommit'] != source
            or not isinstance(assets, dict) or set(assets) != {wheel, 'SHA256SUMS'}
            or not all(isinstance(v, str) and SHA256_RE.fullmatch(v) for v in assets.values())):
        raise ValueError('Stable manifest differs from tag, source or expected SDK assets')
    return approved


def check_zip_member(info):
    file_type = stat.S_IFMT(info.external_attr >> 16)
    if file_type and file_type not in (stat.S_IFREG, stat.S_IFDIR):
        raise ValueError('Unsupported ZIP member mode: ' + info.filename)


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
            or run.get('path') != '.github/workflows/driver-sdk-preview.yml'):
        raise ValueError('Expected the SDK tag producer in this repository')
    if (type(run.get('id')) is not int or run['id'] <= 0
            or (run_id is not None and run['id'] != run_id)
            or run.get('head_sha') != source or run.get('head_branch') != tag
            or run.get('status') != 'completed'):
        raise ValueError('Producer source/tag/state mismatch')
    required = (
        {'validate', 'crates', 'nuget', 'tool-assets', 'conformance / Helper Rust MSRV 1.85'}
        | {'conformance / SDK ' + os_name + ' / ' + tfm
           for os_name in ['ubuntu-latest', 'windows-latest']
           for tfm in ['net8.0', 'net10.0']}
        | {'conformance / Canonical SDK ' + os_name + ' / ' + tfm
           for os_name in ['ubuntu-latest', 'windows-latest']
           for tfm in ['net8.0', 'net10.0']}
    )
    if len(jobs) != len(required) + 1 or {j.get('name') for j in jobs} != required | {'release'}:
        raise ValueError('Incomplete or unexpected SDK producer jobs')
    if any(
        j.get('status') != 'completed'
        or (j.get('conclusion') != 'success' if j['name'] in required
            else j.get('conclusion') not in {'success', 'failure', 'cancelled', 'timed_out'})
        for j in jobs
    ):
        raise ValueError('Producer qualification/registry jobs must have succeeded')
    matches = [a for a in artifacts if a.get('name') == 'sdk-tool-assets']
    if len(matches) != 1:
        raise ValueError('Expected one original SDK asset artifact')
    artifact = matches[0]
    wf = artifact.get('workflow_run')
    if (type(artifact.get('id')) is not int or artifact['id'] <= 0
            or artifact.get('expired') is not False
            or not isinstance(wf, dict)
            or type(wf.get('id')) is not int
            or wf['id'] != run['id']
            or wf.get('head_sha') != source
            or not isinstance(artifact.get('digest'), str)
            or not re.fullmatch(r'sha256:[0-9a-f]{64}', artifact['digest'])):
        raise ValueError('Original artifact source/digest mismatch')
    return artifact


def main():
    p = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    p.add_argument('--tag', action=Once, required=True)
    p.add_argument('--producer-run-id', action=Once, required=True, type=int)
    p.add_argument('--source', action=Once, required=True)
    p.add_argument('--output', action=Once, required=True, type=Path)
    p.add_argument('--stable-manifest', action=Once, type=Path)
    a = p.parse_args()
    stable = a.stable_manifest is not None
    version = check_tag(a.tag, stable)
    if not COMMIT_RE.fullmatch(a.source) or a.producer_run_id <= 0:
        raise ValueError('Explicit SDK tag, full source SHA and positive producer run required')
    approved = None
    manifest_resolved = None
    if stable:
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
        return loads_strict(subprocess.check_output(['gh', 'api', path], env=env, text=True))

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

    prefix = 'repos/' + repo
    run = api(prefix + '/actions/runs/' + str(a.producer_run_id))
    jobs = api_list(prefix + '/actions/runs/' + str(a.producer_run_id) + '/jobs', 'jobs')
    artifacts = api_list(prefix + '/actions/runs/' + str(a.producer_run_id) + '/artifacts', 'artifacts')
    artifact = validate_producer(run, jobs, artifacts, repository=repo, source=a.source, tag=a.tag, run_id=a.producer_run_id)
    for name, record in [('producer', run), ('producer-jobs', jobs), ('producer-artifact', artifact)]:
        (out / (name + '.json')).write_text(json.dumps(record, indent=2) + '\n', encoding='utf-8')
    proof = dict(
        stage='producer-verified',
        channel='stable' if stable else 'preview',
        producerRunId=a.producer_run_id,
        producerConclusion=run['conclusion'],
        sourceCommit=a.source,
        tag=a.tag,
        artifactId=artifact['id'],
        artifactSha256=artifact['digest'],
        helperCommit=subprocess.check_output(['git', 'rev-parse', 'HEAD'], cwd=ROOT, text=True).strip(),
        helperSha256=sha(ROOT / 'tools/release-assets.py'),
        recoveryRunId=os.environ.get('GITHUB_RUN_ID'),
        actor=os.environ.get('GITHUB_ACTOR'),
        hardwareValidated=False,
    )
    if manifest_resolved is not None:
        proof['stableManifestSha256'] = sha(manifest_resolved)

    def save():
        (out / 'recovery.json').write_text(json.dumps(proof, indent=2) + '\n', encoding='utf-8')

    save()
    archive = out / 'original-sdk-tool-assets.zip'
    with archive.open('wb') as stream:
        subprocess.run(['gh', 'api', prefix + '/actions/artifacts/' + str(artifact['id']) + '/zip'], env=env, stdout=stream, check=True)
    if 'sha256:' + sha(archive) != artifact['digest']:
        raise ValueError('Original artifact transfer checksum mismatch')
    subprocess.run(['git', 'fetch', '--no-tags', 'origin', a.source], cwd=ROOT, check=True)
    default_branch = check_branch(api(prefix)['default_branch'])
    subprocess.run(['git', 'fetch', '--no-tags', 'origin', 'refs/heads/' + default_branch], cwd=ROOT, check=True)
    default_tip = subprocess.check_output(['git', 'rev-parse', 'FETCH_HEAD'], cwd=ROOT, text=True).strip()
    subprocess.run(['git', 'merge-base', '--is-ancestor', a.source, default_tip], cwd=ROOT, check=True)
    payload = out / 'payload'
    subprocess.run(['git', 'worktree', 'add', '--detach', str(payload), a.source], cwd=ROOT, check=True)
    try:
        sdk_flags = ['--tag', a.tag] + (['--stable-candidate'] if stable else [])
        sdk_out = subprocess.check_output([sys.executable, str(payload / 'tools/validate-sdk-release.py'), *sdk_flags], cwd=payload, text=True).strip()
        if sdk_out != version:
            raise ValueError('SDK release validator output differs from tag version')
        helper_flags = ['--stable-candidate'] if stable else []
        helper_out = subprocess.check_output([sys.executable, str(payload / 'tools/validate-helpers-release.py'), *helper_flags], cwd=payload, text=True).strip()
        if not helper_out:
            raise ValueError('Helper release validator returned empty version')
        py_version = tomllib.loads((payload / 'tools/driver-tools/pyproject.toml').read_text(encoding='utf-8'))['project']['version']
        wheel = 'instrument_driver_tools-' + py_version + '-py3-none-any.whl'
        assets = out / 'assets'
        assets.mkdir()
        with zipfile.ZipFile(archive) as z:
            infos = z.infolist()
            names = [info.filename for info in infos]
            if (len(names) != 2 or len(set(names)) != 2 or set(names) != {wheel, 'SHA256SUMS'}
                    or sum(info.file_size for info in infos) > 512 * 1024 * 1024):
                raise ValueError('Unexpected original SDK asset closure')
            for info in infos:
                check_zip_member(info)
                if info.is_dir():
                    raise ValueError('Unexpected directory in SDK asset archive')
                (assets / info.filename).write_bytes(z.read(info))
        wheel_sha = sha(assets / wheel)
        if (assets / 'SHA256SUMS').read_bytes() != f'{wheel_sha}  {wheel}\n'.encode('utf-8'):
            raise ValueError('Original wheel checksum mismatch')
        with zipfile.ZipFile(assets / wheel) as z:
            wheel_infos = z.infolist()
            if len(wheel_infos) > 10000 or sum(info.file_size for info in wheel_infos) > 512 * 1024 * 1024:
                raise ValueError('Unexpected wheel archive size/member count')
            dist_info = f'instrument_driver_tools-{py_version}.dist-info'
            allowed_roots = {'instrument_driver_tools', dist_info}
            seen_raw = set()
            seen_norm = set()
            seen_case = set()
            for info in wheel_infos:
                check_zip_member(info)
                member_path = PurePosixPath(info.filename)
                if (member_path.is_absolute() or '..' in member_path.parts
                        or ':' in info.filename or '\\' in info.filename or not member_path.parts):
                    raise ValueError('Unsafe wheel member path: ' + info.filename)
                if member_path.parts[0] not in allowed_roots:
                    raise ValueError('Unexpected top-level wheel member: ' + info.filename)
                norm = member_path.as_posix()
                folded = norm.casefold()
                if info.filename in seen_raw or norm in seen_norm or folded in seen_case:
                    raise ValueError('Duplicate wheel member: ' + info.filename)
                seen_raw.add(info.filename)
                seen_norm.add(norm)
                seen_case.add(folded)
            package = payload / 'tools/driver-tools/src'
            expected = {
                str(path.relative_to(package)).replace('\\', '/'): path
                for path in (package / 'instrument_driver_tools').rglob('*')
                if path.is_file() and '__pycache__' not in path.parts
            }
            if not expected:
                raise ValueError('Qualified source contains no driver-tools files')
            wheel_entries = [
                (PurePosixPath(info.filename).as_posix(), info)
                for info in z.infolist()
                if PurePosixPath(info.filename).as_posix().startswith('instrument_driver_tools/') and not info.is_dir()
            ]
            if {name for name, _ in wheel_entries} != set(expected):
                raise ValueError('Wheel source member set differs from qualified source')
            for name, info in wheel_entries:
                if z.read(info) != expected[name].read_bytes():
                    raise ValueError('Wheel source differs from qualified source: ' + name)
        asset_hashes = {path.name: sha(path) for path in sorted(assets.iterdir(), key=lambda entry: entry.name)}
        if approved is not None and asset_hashes != approved['assets']:
            raise ValueError('Recovered SDK assets differ from approved stable manifest')
        proof.update(stage='original-assets-source-verified', assets=asset_hashes)
        save()
        command = [sys.executable, str(ROOT / 'tools/release-assets.py'), '--tag', a.tag, '--assets', str(assets)]
        if manifest_resolved is not None:
            command.extend(['--stable-manifest', str(manifest_resolved)])
        with (out / 'publish-assets.log').open('w', encoding='utf-8') as stream:
            result = subprocess.run(command, cwd=payload, env=env, stdout=stream, stderr=subprocess.STDOUT)
        proof.update(command=command, exitCode=result.returncode)
        save()
        if result.returncode:
            raise RuntimeError('Recovery stopped; inspect retained asset publication log')
        receipt = payload / 'release-assets-proof.json'
        (out / 'release-assets-proof.json').write_bytes(receipt.read_bytes())
    finally:
        subprocess.run(['git', 'worktree', 'remove', '--force', str(payload)], cwd=ROOT, check=False, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    page = api(prefix + '/releases/tags/' + a.tag)
    if (not isinstance(page, dict)
            or page.get('draft') is not False
            or page.get('prerelease') is not (not stable)
            or page.get('tag_name') != a.tag
            or not isinstance(page.get('html_url'), str)
            or not page['html_url'].startswith('https://')):
        raise ValueError('Expected the public SDK ' + ('release' if stable else 'prerelease') + ' page')
    if stable:
        remote_list = page.get('assets')
        if not isinstance(remote_list, list):
            raise ValueError('Invalid remote asset list')
        remote_names = [item.get('name') for item in remote_list if isinstance(item, dict)]
        if len(remote_names) != len(remote_list) or len(remote_names) != len(set(remote_names)) or set(remote_names) != set(asset_hashes):
            raise ValueError('Unexpected remote asset set on stable SDK release')
    (out / 'release-page.json').write_text(json.dumps(page, indent=2) + '\n', encoding='utf-8')
    downloaded = out / 'remote-assets'
    downloaded.mkdir()
    for name in sorted(asset_hashes):
        subprocess.run(['gh', 'release', 'download', a.tag, '--pattern', name, '--dir', str(downloaded), '--repo', repo], env=env, check=True)
        if sha(downloaded / name) != asset_hashes[name]:
            raise ValueError('Downloaded release asset differs from original producer: ' + name)
    proof.update(
        stage='original-assets-published-and-identity-verified',
        releaseAssetsProofSha256=sha(out / 'release-assets-proof.json'),
        verifiedRemoteAssets={name: sha(downloaded / name) for name in sorted(asset_hashes)},
        releaseUrl=page['html_url'],
    )
    save()
    print('PASS original SDK assets recovered; original producer conclusion remains ' + str(run['conclusion']))


if __name__ == '__main__':
    main()
