#!/usr/bin/env python3
"""Publish one immutable package, or verify an identical partial-release retry.

NuGet repository signatures and ZIP container timestamps are excluded from the
canonical payload identity. All other names and bytes (including PDB/source
metadata) must match. Rust uses the complete registry archive SHA256. Mismatches
stop: this tool never overwrites, unlists, yanks, or changes a release tag.
"""
import argparse
import hashlib
import io
import json
import os
from pathlib import Path
import subprocess
import tarfile
import time
import urllib.error
import urllib.request
import xml.etree.ElementTree as ET
import zipfile


def digest(data):
    return hashlib.sha256(data).hexdigest()


def nuget_payload(data):
    with zipfile.ZipFile(io.BytesIO(data)) as archive:
        names = archive.namelist()
        if len(names) != len(set(names)):
            raise ValueError('Duplicate NuGet ZIP member')
        result = hashlib.sha256()
        for name in sorted(names):
            if name == '.signature.p7s' or name.endswith('/'):
                continue
            content = archive.read(name)
            key = name.encode('utf-8')
            result.update(len(key).to_bytes(8, 'big'))
            result.update(key)
            result.update(len(content).to_bytes(8, 'big'))
            result.update(content)
        return result.hexdigest()


def crate_payload(data, name, version):
    """Match qualified production source across checkout and vendor-feed packaging."""
    prefix = f'{name}-{version}/'
    metadata = {'Cargo.lock', '.cargo_vcs_info.json'}
    contents = {}
    seen = set()
    with tarfile.open(fileobj=io.BytesIO(data), mode='r:gz') as archive:
        for member in archive:
            if member.isdir() and member.name == prefix.rstrip('/'):
                continue
            if not member.name.startswith(prefix):
                raise ValueError('Unqualified crate package identity')
            relative = member.name.removeprefix(prefix)
            if any(part in ('', '.', '..') for part in relative.split('/')) or '\\' in relative or relative in seen:
                raise ValueError('Invalid or duplicate crate archive member')
            seen.add(relative)
            if member.isdir():
                continue
            if not member.isfile():
                raise ValueError('Expected regular files in the crate archive')
            if relative not in metadata:
                contents[relative] = digest(archive.extractfile(member).read())
    if not {'Cargo.toml', 'Cargo.toml.orig'} <= contents.keys():
        raise ValueError('Missing normalized or original Cargo manifest')
    return contents


def fetch(url):
    try:
        with urllib.request.urlopen(urllib.request.Request(url, headers={'User-Agent': 'instrument-components-release/1'}), timeout=60) as response:
            data = response.read(512 * 1024 * 1024 + 1)
            if len(data) > 512 * 1024 * 1024:
                raise ValueError('Excessive package archive')
            return data
    except urllib.error.HTTPError as error:
        if error.code == 404:
            return None
        raise


def index_available(name, version, crate, archive_sha256=None):
    if crate:
        key = name.lower()
        prefix = ('1/' if len(key) == 1 else '2/' if len(key) == 2 else '3/' + key[0] + '/' if len(key) == 3 else key[:2] + '/' + key[2:4] + '/')
        data = fetch('https://index.crates.io/' + prefix + key)
        rows=[] if data is None else [row for row in map(json.loads,data.decode().splitlines()) if row.get('vers')==version and not row.get('yanked')]
        if rows and archive_sha256 is not None and any(row.get('cksum')!=archive_sha256 for row in rows):
            raise ValueError('Registry index checksum differs from verified archive')
        return bool(rows)
    data = fetch('https://api.nuget.org/v3-flatcontainer/' + name.lower() + '/index.json')
    return data is not None and version.lower() in json.loads(data)['versions']


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    group = parser.add_mutually_exclusive_group(required=True)
    group.add_argument('--crate', help='Workspace package ID')
    group.add_argument('--nuget', type=Path, help='Already packed NuGet archive')
    parser.add_argument('--output', type=Path, default=Path('publication-proof'))
    parser.add_argument('--replay-record', type=Path, help='Retained original identity record; source/package/archive must all match')
    identity_checks = parser.add_mutually_exclusive_group()
    identity_checks.add_argument('--expected-archive', type=Path, help='Qualified producer archive; a source rebuild or supplied package must match every byte before publication')
    identity_checks.add_argument('--qualified-crate-archive', type=Path, help='Qualified Cargo archive from a vendored SDK proof; match all source and manifest bytes while allowing generated lock and VCS metadata')
    parser.add_argument('--timeout', type=int, default=900)
    args = parser.parse_args()
    if args.qualified_crate_archive and not args.crate:
        parser.error('--qualified-crate-archive requires --crate')
    source = subprocess.check_output(['git', 'rev-parse', 'HEAD'], text=True).strip()
    if subprocess.check_output(['git', 'status', '--porcelain', '--untracked-files=no'], text=True).strip():
        raise ValueError('Publishing requires an unchanged reviewed source tree')
    if args.crate:
        metadata = json.loads(subprocess.check_output(['cargo', 'metadata', '--no-deps', '--format-version', '1'], text=True))
        package = next(p for p in metadata['packages'] if p['name'] == args.crate)
        name, version = package['name'], package['version']
        if args.replay_record:
            retained = json.loads(args.replay_record.read_text())
            if retained['sourceCommit'] != source or retained['package'] != name or retained['version'] != version:
                raise ValueError('Retained record source/package mismatch')
        if not Path('Cargo.lock').exists():
            subprocess.run(['cargo', 'generate-lockfile'], check=True)
        subprocess.run(['cargo', 'package', '--locked', '-p', name], check=True)
        archive = Path(metadata['target_directory']) / 'package' / (name + '-' + version + '.crate')
        url = 'https://static.crates.io/crates/' + name + '/' + name + '-' + version + '.crate'
    else:
        archive = args.nuget.resolve()
        with zipfile.ZipFile(archive) as packed:
            manifest = ET.fromstring(packed.read(next(n for n in packed.namelist() if n.endswith('.nuspec'))))
            name = manifest.findtext('.//{*}id')
            version = manifest.findtext('.//{*}version')
        url = 'https://api.nuget.org/v3-flatcontainer/' + name.lower() + '/' + version.lower() + '/' + name.lower() + '.' + version.lower() + '.nupkg'
    replay = None
    if args.replay_record:
        replay = json.loads(args.replay_record.read_text())
        if replay['sourceCommit'] != source or replay['package'] != name or replay['version'] != version:
            raise ValueError('Retained record source/package mismatch')
        original = args.replay_record.parent / replay['archive']
        retained_bytes = original.read_bytes()
        if digest(retained_bytes) != replay['archiveSha256']:
            raise ValueError('Retained archive checksum mismatch')
        if args.crate and archive.read_bytes() != retained_bytes:
            raise ValueError('Rust source rebuild differs from retained original; do not republish or retag')
        archive = original
    local = archive.read_bytes()
    if args.expected_archive and local != args.expected_archive.read_bytes():
        raise ValueError('Publication archive differs from the qualified producer archive; stop before contacting the registry')
    qualified_source = None
    if args.qualified_crate_archive:
        qualified = args.qualified_crate_archive.read_bytes()
        local_source = crate_payload(local, name, version)
        if local_source != crate_payload(qualified, name, version):
            raise ValueError('Publication crate source or manifest differs from the qualified producer archive')
        qualified_source = dict(archiveSha256=digest(qualified),
                                sourceMembers=local_source,
                                excludedGeneratedMetadata=['Cargo.lock', '.cargo_vcs_info.json'])
    identity = digest(local) if args.crate else nuget_payload(local)
    args.output.mkdir(parents=True, exist_ok=True)
    # Retain the original local archive and preflight before attempting publication.
    original = args.output / archive.name
    if original.exists() and original.read_bytes() != local:
        raise ValueError('Original publication archive changed')
    original.write_bytes(local)
    proof = dict(package=name, version=version, sourceCommit=source, archive=archive.name,
                 archiveSha256=digest(local), canonicalPayloadSha256=identity,
                 identityRule='archive-sha256' if args.crate else 'zip-member-names-and-bytes-excluding-root-nuget-signature',
                 registryUrl=url, stage='preflight', hardwareValidated=False)
    if args.expected_archive:
        proof['qualifiedArchiveSha256'] = digest(local)
    if qualified_source is not None:
        proof['qualifiedCrateSource'] = qualified_source
    record = args.output / (name + '.json')
    def save():
        record.write_text(json.dumps(proof, indent=2) + '\n')
    save()
    remote = fetch(url)
    if remote is None:
        proof['stage'] = 'publishing'
        save()
        if args.crate:
            subprocess.run(['cargo', 'publish', '--locked', '-p', name], check=True)
        else:
            # Do not expose the API key in logs or persist it in the proof.
            key = os.environ['NUGET_API_KEY']
            result = subprocess.run(['dotnet', 'nuget', 'push', str(archive), '--source', 'https://api.nuget.org/v3/index.json', '--api-key', key])
            if result.returncode:
                raise RuntimeError('NuGet publication failed; inspect package state before retrying')
        proof['stage'] = 'waiting-for-registry'
        save()
        deadline = time.monotonic() + args.timeout
        while time.monotonic() < deadline:
            remote = fetch(url)
            if remote is not None:
                break
            time.sleep(5)
        if remote is None:
            raise RuntimeError('Registry availability timeout; version may already exist; retry identity check')
    remote_identity = digest(remote) if args.crate else nuget_payload(remote)
    proof.update(remoteArchiveSha256=digest(remote), remoteCanonicalPayloadSha256=remote_identity)
    if remote_identity != identity:
        proof['stage'] = 'identity-mismatch'
        save()
        raise ValueError('Immutable version payload mismatch; stop and select a new version after investigation')
    proof['stage'] = 'waiting-for-package-index'
    save()
    deadline = time.monotonic() + args.timeout
    while not index_available(name, version, bool(args.crate), digest(remote)):
        if time.monotonic() >= deadline:
            raise RuntimeError('Exact non-yanked package version not yet visible to dependency resolution')
        time.sleep(5)
    proof['indexVersionVerified'] = True
    proof['stage'] = 'available-and-identity-verified'
    save()
    print('PASS immutable registry identity and dependency availability: ' + name + '@' + version)


if __name__ == '__main__':
    main()
