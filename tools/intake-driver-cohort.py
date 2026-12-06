"""Fetch one locked SDK producer for every external driver/platform consumer.

This is CI input verification. It never changes package contents or publishes.
The validation script revision and producer source revision are independent.
"""
import argparse
import hashlib
import json
from pathlib import Path, PurePosixPath
import re
import shutil
import stat
import subprocess
import tempfile
import time
import unicodedata
import zipfile


COMMON_JOB='Driver SDK and native package proofs / SDK ubuntu-latest / net8.0'
SDK_NAMES={'cargo-dependencies','instrument-driver-tools','instrument-api','instrument-runtime','instrument-scpi','instrument-testkit','instrument-components','instrument-io','instrument-analysis','instrument-workflows',
    'InstrumentComponents','InstrumentComponents.Abstractions','InstrumentComponents.Runtime','InstrumentComponents.Scpi','InstrumentComponents.TestKit','InstrumentComponents.IO','InstrumentComponents.Analysis','InstrumentComponents.Workflows'}
ROOT_NAMES={'instrument-core','instrument-visa','InstrumentComponents.Visa','InstrumentComponents.OpenTap','InstrumentComponents.OpenTap.Visa'}

def sha(path): return hashlib.sha256(path.read_bytes()).hexdigest()

def metadata_command(command, timeout):
    """Bound command lifetime and parse memory without waiting for pipe EOF.

    File-backed output avoids inherited descendant pipes holding a reader join.
    The limit bounds the bytes read into memory, not a filesystem quota.
    """
    with tempfile.TemporaryFile() as stdout, tempfile.TemporaryFile() as stderr:
        response = subprocess.run(command, stdout=stdout, stderr=stderr, timeout=timeout)
        stdout.seek(0)
        stderr.seek(0)
        body = stdout.read(16 * 1024**2 + 1)
        errors = stderr.read(1024**2 + 1)
        if len(body) > 16 * 1024**2 or len(errors) > 1024**2:
            raise ValueError('GitHub metadata command output exceeds its parse bound')
        return subprocess.CompletedProcess(command, response.returncode, body, errors)


def api(repository, route):
    """Read bounded metadata; retry only an explicit transient HTTP response."""
    deadline = time.monotonic() + 45
    command = ['gh', 'api', '--include', '--method', 'GET', f'repos/{repository}/{route}']
    for attempt in range(4):
        remaining = deadline - time.monotonic()
        if remaining <= 0:
            raise TimeoutError('GitHub metadata GET exhausted its 45 second budget')
        response = metadata_command(command, timeout=min(15, remaining))
        raw = response.stdout
        if len(raw) > 16 * 1024**2:
            raise ValueError('GitHub metadata response exceeds its bound')
        match = re.match(rb'HTTP/[0-9.]+ ([0-9]{3})(?: [^\r\n]*)?\r?\n', raw)
        if match is None:
            raise ValueError('GitHub metadata is missing an actual HTTP status')
        separator = re.search(rb'\r?\n\r?\n', raw)
        if separator is None:
            raise ValueError('GitHub metadata headers are incomplete')
        for header in raw[match.end():separator.start()].splitlines():
            if not re.fullmatch(rb"[!#$%&'*+.^_`|~0-9A-Za-z-]+:[\t\x20-\x7e\x80-\xff]*", header):
                raise ValueError('GitHub metadata has a malformed header field')
        status = int(match[1])
        if status in {429, 502, 503, 504} and attempt < 3:
            delay = min(2 ** attempt, max(0, deadline - time.monotonic()))
            if delay <= 0:
                raise TimeoutError('GitHub metadata GET exhausted its 45 second budget')
            time.sleep(delay)
            continue
        if response.returncode or not 200 <= status < 300:
            raise RuntimeError(f'GitHub metadata GET failed with HTTP {status}')
        # A JSON parse failure never authorizes a retry.
        return json.loads(raw[separator.end():])
    raise RuntimeError('GitHub metadata retry limit exhausted')


def observed_api():
    """One invocation's observations, keyed by exact repository and GET route."""
    observations = {}
    def get(repository, route):
        key = (repository, route)
        if key not in observations:
            observations[key] = api(repository, route)
        return observations[key]
    return get


def validate(lock, get):
    if lock['repository']!='josh-hemphill/instrument-components': raise ValueError('Unexpected SDK producer repository')
    for key in ['sourceCommit','sourceTree','checkoutCommit','checkoutTree']:
        if not re.fullmatch('[0-9a-f]{40}',lock[key]): raise ValueError('Full SDK source identity required: '+key)
    for key in ['artifactSha256','packagesSha256','rootPackagesSha256']:
        if not re.fullmatch('[0-9a-f]{64}',lock[key]): raise ValueError('Full SDK artifact digest required: '+key)
    for key in ['runId','runAttempt','jobId','artifactId','artifactSizeBytes']:
        if type(lock[key]) is not int or lock[key]<=0: raise ValueError('Positive SDK identity required: '+key)
    if lock['artifactSizeBytes']>128*1024**2: raise ValueError('SDK ZIP exceeds intake bound')
    run=get(f"actions/runs/{lock['runId']}")
    if (run['id'],run['head_sha'],run['run_attempt'],run['path'],run['status'],run['conclusion']) != (
        lock['runId'],lock['sourceCommit'],lock['runAttempt'],lock['workflowPath'],'completed','success'):
        raise ValueError('SDK producer run identity/status mismatch')
    if lock['jobName']!=COMMON_JOB:raise ValueError('The common Linux/net8 SDK producer is required')
    job=get(f"actions/jobs/{lock['jobId']}")
    if job['run_attempt']!=lock['runAttempt']:raise ValueError('SDK producer job attempt mismatch')
    if (job['id'],job['run_id'],job['name'],job['status'],job['conclusion']) != (
        lock['jobId'],lock['runId'],lock['jobName'],'completed','success'):
        raise ValueError('SDK producer job identity/status mismatch')
    source=get('commits/'+lock['sourceCommit']);checkout=get('commits/'+lock['checkoutCommit'])
    if source['sha']!=lock['sourceCommit'] or checkout['sha']!=lock['checkoutCommit'] or source['commit']['tree']['sha']!=lock['sourceTree'] or checkout['commit']['tree']['sha']!=lock['checkoutTree'] or lock['sourceTree']!=lock['checkoutTree']:
        raise ValueError('SDK checkout differs from locked source tree')
    if checkout['sha']!=source['sha'] and source['sha'] not in [parent['sha'] for parent in checkout['parents']]:
        raise ValueError('SDK checkout is not the locked commit or its PR merge')
    artifact=get(f"actions/artifacts/{lock['artifactId']}")
    if artifact['id']!=lock['artifactId'] or artifact['name']!=lock['artifactName'] or artifact['expired'] or artifact['workflow_run']['id']!=lock['runId'] or artifact['size_in_bytes']!=lock['artifactSizeBytes'] or artifact['digest']!='sha256:'+lock['artifactSha256']:
        raise ValueError('SDK artifact identity/status mismatch')
    if lock['artifactName']!='driver-sdk-ubuntu-latest-net8.0': raise ValueError('Every consumer requires the common SDK artifact')
    return {'run':run,'job':job,'artifact':artifact}


def portable_member(member):
    raw = member.orig_filename
    if raw != member.filename or not raw or raw.startswith('/') or '\\' in raw or member.flag_bits & 1:
        raise ValueError('Unsafe or normalized ZIP member')
    directory = member.is_dir()
    parts = raw.removesuffix('/').split('/') if directory else raw.split('/')
    if len(parts) > 64:
        raise ValueError('ZIP path exceeds portable depth')
    reserved = {'CON', 'PRN', 'AUX', 'NUL', 'CONIN$', 'CONOUT$'}
    reserved |= {prefix + str(index) for prefix in ['COM', 'LPT'] for index in range(1, 10)}
    reserved |= {prefix + index for prefix in ['COM', 'LPT'] for index in ['¹', '²', '³']}
    for part in parts:
        if not part or part in {'.', '..'} or part.endswith((' ', '.')) or len(part.encode('utf-16-le')) // 2 > 255:
            raise ValueError('ZIP member has a nonportable path segment')
        if any(ord(character) < 32 or ord(character) == 127 or character in '<>:"|?*~' for character in part):
            raise ValueError('ZIP member has a nonportable path character')
        if part.split('.')[0].rstrip(' ').upper() in reserved:
            raise ValueError('ZIP member names a reserved device')
    mode = member.external_attr >> 16
    kind = stat.S_IFMT(mode)
    if kind not in {0, stat.S_IFREG, stat.S_IFDIR} or (kind == stat.S_IFDIR and not directory or kind == stat.S_IFREG and directory):
        raise ValueError('ZIP member is not a regular file or directory')
    key = tuple(unicodedata.normalize('NFC', part).casefold() for part in parts)
    return tuple(parts), key, directory


def unpack(archive, output):
    """Publish only a fully read, canonical, privately extracted ZIP directory."""
    output = output.resolve()
    if output.exists():
        raise ValueError('ZIP intake requires a fresh output directory')
    with zipfile.ZipFile(archive) as packed:
        members = packed.infolist()
        if len(members) > 4096 or sum(member.file_size for member in members) > 1024**3:
            raise ValueError('SDK ZIP extraction bound exceeded')
        targets = {}
        spellings = {}
        parsed = []
        for member in members:
            parts, key, directory = portable_member(member)
            if key in targets:
                raise ValueError('ZIP members collide at one normalized target')
            for size in range(1, len(parts) + 1):
                prefix = key[:size]
                spelling = parts[:size]
                if prefix in spellings and spellings[prefix] != spelling:
                    raise ValueError('ZIP members alias an existing path component')
                spellings[prefix] = spelling
            targets[key] = directory
            parsed.append((member, parts, key, directory))
        for _, _, key, _ in parsed:
            if any(prefix in targets and not targets[prefix] for prefix in (key[:size] for size in range(1, len(key)))):
                raise ValueError('ZIP file conflicts with a descendant member')
        output.parent.mkdir(parents=True, exist_ok=True)
        with tempfile.TemporaryDirectory(prefix='.sdk-unpack-', dir=output.parent) as temporary:
            stage = Path(temporary) / 'approved'
            stage.mkdir()
            for member, parts, _, directory in parsed:
                target = stage.joinpath(*parts)
                if directory:
                    # Directory members also require local-header and CRC checks.
                    with packed.open(member) as source:
                        if source.read(1):
                            raise ValueError('ZIP directory contains payload data')
                    target.mkdir(parents=True, exist_ok=True)
                else:
                    target.parent.mkdir(parents=True, exist_ok=True)
                    # ZipFile checks local-header agreement and data CRC here.
                    with packed.open(member) as source, target.open('xb') as destination:
                        shutil.copyfileobj(source, destination)
            stage.rename(output)


def verify_packages(output,lock):
    top=None
    for name,key in [('packages.json','packagesSha256'),('root-packages/packages.json','rootPackagesSha256')]:
        manifest=output/name
        if sha(manifest)!=lock[key]:raise ValueError('SDK manifest digest mismatch: '+name)
        records=json.loads(manifest.read_text(encoding='utf-8'))
        if isinstance(records,dict):
            if records['sourceCommit']!=lock['checkoutCommit']:raise ValueError('Root package source differs from SDK checkout')
            if set(records['sdkPackages'])!=SDK_NAMES or records['sdkPackages']!={key:top[key] for key in SDK_NAMES}:
                raise ValueError('Root SDK packages differ from authenticated top inventory')
            records=records['packages']
        names=set()
        for row in records:
            package=row['package']
            if package in names:raise ValueError('Duplicate SDK package record')
            names.add(package)
            basename=Path((row.get('archive') or row['file']).replace('\\','/')).name
            matches=[path for path in manifest.parent.rglob(basename) if path.is_file()]
            if len(matches)!=1 or sha(matches[0])!=row['sha256']:raise ValueError('SDK package transfer mismatch: '+package)
        if name=='packages.json':
            if names!=SDK_NAMES|{'instrument-synthetic-driver','InstrumentComponents.SyntheticDriver'}:raise ValueError('Unexpected SDK package inventory')
            top={row['package']:row['sha256'] for row in records}
        elif names!=ROOT_NAMES:raise ValueError('Unexpected root package inventory')


def transfer(repository,route,path,maximum):
    with path.open('xb') as stream:
        # Raw logs are retained as bytes in a file and never rendered as terminal text.
        process=subprocess.Popen(['gh','api','--allow-escape-sequences',f"repos/{repository}/{route}"],stdout=subprocess.PIPE)
        try:
            remaining=maximum
            while True:
                chunk=process.stdout.read(min(65536,remaining+1))
                if not chunk:break
                remaining-=len(chunk)
                if remaining<0:raise ValueError('SDK transfer exceeds locked bound')
                stream.write(chunk)
            if process.wait()!=0:raise ValueError('SDK transfer failed')
        finally:
            if process.poll() is None:process.kill();process.wait()
            process.stdout.close()


def verify_uploader(log,lock):
    pending=None;matches=0
    for line in log.read_text(encoding='utf-8',errors='replace').splitlines():
        digest=re.search(r'SHA256 digest of uploaded artifact zip is ([0-9a-f]{64})\s*$',line)
        if digest:pending=digest[1]
        finalized=re.search(r'Artifact (.+)\.zip successfully finalized\. Artifact ID ([0-9]+)\s*$',line)
        if finalized:
            if (finalized[1],int(finalized[2]),pending)==(lock['artifactName'],lock['artifactId'],lock['artifactSha256']):matches+=1
            pending=None
    if matches!=1:raise ValueError('The named producer job did not uniquely upload the locked artifact')


def main():
    parser=argparse.ArgumentParser(description=__doc__);parser.add_argument('--lock',type=Path,required=True);parser.add_argument('--output',type=Path,required=True)
    args=parser.parse_args();lock=json.loads(args.lock.read_text(encoding='utf-8'));output=args.output.resolve()
    if output.exists():raise ValueError('SDK intake requires a new output directory')
    get = observed_api()
    metadata = validate(lock, lambda route: get(lock['repository'], route))
    output.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix='.sdk-intake-', dir=output.parent) as directory:
        directory = Path(directory)
        archive = directory / 'sdk.zip'
        transfer(lock['repository'], f"actions/artifacts/{lock['artifactId']}/zip", archive, lock['artifactSizeBytes'])
        uploader = directory / 'producer-job.log'
        transfer(lock['repository'], f"actions/jobs/{lock['jobId']}/logs", uploader, 32 * 1024**2)
        verify_uploader(uploader, lock)
        if archive.stat().st_size != lock['artifactSizeBytes'] or sha(archive) != lock['artifactSha256']:
            raise ValueError('SDK ZIP transfer mismatch')
        stage = directory / 'approved'
        unpack(archive, stage)
        verify_packages(stage, lock)
        shutil.copy2(uploader, stage / 'producer-job.log')
        shutil.copy2(args.lock, stage / 'sdk-cohort.json')
        (stage / 'intake-receipt.json').write_text(json.dumps({'lockSha256': sha(args.lock), 'producer': lock, 'verifiedMetadata': metadata}, indent=2) + '\n', encoding='utf-8')
        stage.rename(output)
    print('PASS one locked SDK producer; exact run, job, tree, ZIP and package archives')

if __name__=='__main__':main()
