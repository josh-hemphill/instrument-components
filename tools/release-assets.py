#!/usr/bin/env python3
"""Upload immutable preview assets or opt in with an approved stable manifest."""
import argparse
import hashlib
import json
from pathlib import Path
import re
import subprocess
import tempfile

RECEIPT = Path('release-assets-proof.json')
NUMBER = r'(?:0|[1-9][0-9]*)'
VERSION = rf'{NUMBER}\.{NUMBER}\.{NUMBER}'


def unique(pairs):
    obj = {}
    for key, value in pairs:
        if key in obj:
            raise ValueError('Duplicate key: ' + key)
        obj[key] = value
    return obj


def reject_constant(value):
    raise ValueError('Invalid JSON constant: ' + value)


def check_tag(tag, stable):
    match = re.fullmatch(rf'(driver-sdk-v|v)({VERSION})(?:-([0-9A-Za-z.-]+))?', tag)
    if not match or stable != (match[3] is None):
        raise ValueError('Invalid release tag or channel')
    prefix, version, suffix = match.groups()
    if suffix and prefix == 'driver-sdk-v':
        if not re.fullmatch(rf'(alpha|beta|rc)\.{NUMBER}', suffix):
            raise ValueError('Invalid SDK preview')
    elif suffix and any(not part or (part.isdigit() and len(part) > 1 and part.startswith('0'))
                        for part in suffix.split('.')):
        raise ValueError('Invalid root preview')
    return prefix, version


def sha(path):
    with path.open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()


def inventory(directory):
    if directory.is_symlink() or not directory.is_dir() or '#' in str(directory.resolve()):
        raise ValueError('Expected regular assets directory')
    if directory.samefile(Path.cwd()):
        raise ValueError('Separate the assets directory from the receipt directory')
    result = {}
    for path in sorted(directory.iterdir(), key=lambda entry: entry.name):
        if path.name.casefold() == RECEIPT.name.casefold():
            raise ValueError('Reserved receipt filename')
        if (path.is_symlink() or not path.is_file() or not path.stat().st_size
                or not re.fullmatch(r'[A-Za-z0-9][A-Za-z0-9._-]*', path.name)):
            raise ValueError('Invalid release asset: ' + path.name)
        result[path.name] = sha(path)
    if not result:
        raise ValueError('No release assets')
    return result


def check_manifest(args, current, hashes, prefix, version):
    if args.stable_manifest.is_symlink() or not args.stable_manifest.is_file():
        raise ValueError('Expected regular stable manifest')
    if not re.fullmatch(r'[0-9a-f]{40}', current):
        raise ValueError('Unexpected source commit')
    approved = json.loads(args.stable_manifest.read_text(encoding='utf-8'), object_pairs_hook=unique, parse_constant=reject_constant)
    if approved != dict(tag=args.tag, sourceCommit=current, assets=hashes):
        raise ValueError('Stable manifest differs from tag, source or assets')
    if prefix == 'v':
        if set(hashes) != {f'InstrumentComponents.OpenTap.{version}.TapPackage'}:
            raise ValueError('Unexpected stable root assets')
    else:
        wheel = f'instrument_driver_tools-{version}-py3-none-any.whl'
        if set(hashes) != {wheel, 'SHA256SUMS'}:
            raise ValueError('Unexpected stable SDK assets')
        if (args.assets/'SHA256SUMS').read_bytes() != f'{hashes[wheel]}  {wheel}\n'.encode():
            raise ValueError('Wheel checksum mismatch')


def release_assets(tag, stable):
    result = subprocess.run(['gh', 'release', 'view', tag, '--json', 'assets,tagName,isPrerelease,isDraft'],
                            capture_output=True, text=True)
    if result.returncode:
        repo = subprocess.check_output(['gh', 'repo', 'view', '--json', 'nameWithOwner', '--jq',
                                        '.nameWithOwner'], text=True).strip()
        if (not re.fullmatch(r'[A-Za-z0-9][A-Za-z0-9_-]*/[A-Za-z0-9._-]+', repo)
                or repo.split('/')[1] in {'.', '..'}):
            raise RuntimeError('Invalid repository identity')
        probe = subprocess.run(['gh', 'api', 'repos/' + repo + '/releases/tags/' + tag],
                               capture_output=True, text=True)
        if not probe.returncode or probe.stderr.strip() not in {'HTTP 404', 'gh: Not Found (HTTP 404)'}:
            raise RuntimeError('Cannot inspect release state')
        channel = [] if stable else ['--prerelease']
        label = 'release' if stable else 'preview'
        notes = (f'Hardware-unvalidated software {label}. Device implementations are independently '
                 'distributed. See qualification and commissioning limits in the source documentation.')
        subprocess.run(['gh', 'release', 'create', tag, '--verify-tag', *channel,
                        '--generate-notes', '--notes', notes], check=True)
        return set()
    release = json.loads(result.stdout, object_pairs_hook=unique, parse_constant=reject_constant)
    if not isinstance(release, dict) or release.get('isDraft') is not False:
        raise ValueError('Expected a published release')
    preview = not stable
    if release.get('tagName') != tag or release.get('isPrerelease') is not preview:
        raise ValueError('Release tag or channel mismatch')
    assets = release.get('assets')
    if not isinstance(assets, list):
        raise ValueError('Invalid remote asset list')
    names = []
    for asset in assets:
        if not isinstance(asset, dict) or not isinstance(asset.get('name'), str) or not asset['name']:
            raise ValueError('Invalid remote asset name')
        names.append(asset['name'])
    if len(names) != len(set(names)):
        raise ValueError('Duplicate remote asset')
    return set(names)


def main():
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument('--tag', required=True)
    parser.add_argument('--assets', required=True, type=Path)
    parser.add_argument('--stable-manifest', type=Path)
    try:
        args = parser.parse_args()
    except SystemExit as error:
        if error.code:
            RECEIPT.unlink(missing_ok=True)
        raise
    RECEIPT.unlink(missing_ok=True)
    stable = args.stable_manifest is not None
    prefix, version = check_tag(args.tag, stable)
    hashes = inventory(args.assets)
    current = subprocess.check_output(['git', 'rev-parse', 'HEAD'], text=True).strip()
    if stable:
        check_manifest(args, current, hashes, prefix, version)
    # Check the remote tag without replacing checkout's local lightweight tag.
    subprocess.run(['git', 'fetch', '--refmap=', '--no-prune', '--no-tags', '--depth=1', 'origin',
                    'refs/tags/' + args.tag], check=True)
    tagged = subprocess.check_output(['git', 'rev-parse', 'FETCH_HEAD^{commit}'], text=True).strip()
    if current != tagged:
        raise ValueError('Release source must equal immutable tag')
    existing = release_assets(args.tag, stable)
    if stable and existing - hashes.keys():
        raise ValueError('Unexpected remote asset')
    # Finish all immutable comparisons before resuming a partial upload.
    with tempfile.TemporaryDirectory() as directory:
        for name in sorted(existing.intersection(hashes)):
            subprocess.run(['gh', 'release', 'download', args.tag, '--pattern', name, '--dir', directory],
                           check=True)
            if sha(Path(directory) / name) != hashes[name]:
                raise ValueError('Immutable GitHub asset mismatch: ' + name)
    for name in hashes:
        if name not in existing:
            subprocess.run(['gh', 'release', 'upload', args.tag, str((args.assets/name).resolve())], check=True)
    records = [dict(name=name, sha256=digest, sourceCommit=current, tag=args.tag)
               for name, digest in hashes.items()]
    RECEIPT.write_text(json.dumps(records, indent=2) + '\n', encoding='utf-8')


if __name__ == '__main__':
    main()
