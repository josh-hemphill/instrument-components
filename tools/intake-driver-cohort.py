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
import zipfile


COMMON_JOB='Driver SDK and native package proofs / SDK ubuntu-latest / net8.0'
SDK_NAMES={'cargo-dependencies','instrument-driver-tools','instrument-api','instrument-runtime','instrument-scpi','instrument-testkit','instrument-components','instrument-io','instrument-analysis','instrument-workflows',
    'InstrumentComponents','InstrumentComponents.Abstractions','InstrumentComponents.Runtime','InstrumentComponents.Scpi','InstrumentComponents.TestKit','InstrumentComponents.IO','InstrumentComponents.Analysis','InstrumentComponents.Workflows'}
ROOT_NAMES={'instrument-core','instrument-visa','InstrumentComponents.Visa','InstrumentComponents.OpenTap','InstrumentComponents.OpenTap.Visa'}

def sha(path): return hashlib.sha256(path.read_bytes()).hexdigest()

def api(repository, route):
    return json.loads(subprocess.check_output(['gh','api',f'repos/{repository}/{route}']))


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


def unpack(archive, output):
    with zipfile.ZipFile(archive) as packed:
        members=packed.infolist()
        if len(members)>4096 or sum(member.file_size for member in members)>1024**3:
            raise ValueError('SDK ZIP extraction bound exceeded')
        seen=set()
        for member in members:
            path=PurePosixPath(member.filename);mode=member.external_attr>>16
            if not path.parts or path.is_absolute() or '..' in path.parts or '\\' in member.filename or ':' in member.filename or stat.S_ISLNK(mode) or member.flag_bits&1 or member.filename.casefold() in seen:
                raise ValueError('Unsafe or ambiguous SDK ZIP member')
            seen.add(member.filename.casefold())
        output.mkdir(parents=True,exist_ok=False)
        for member in members:
            path=output.joinpath(*PurePosixPath(member.filename).parts)
            if member.is_dir():path.mkdir(parents=True,exist_ok=True)
            else:
                path.parent.mkdir(parents=True,exist_ok=True)
                with packed.open(member) as source,path.open('xb') as destination:shutil.copyfileobj(source,destination)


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
    metadata=validate(lock,lambda route:api(lock['repository'],route))
    with tempfile.TemporaryDirectory(prefix='sdk-cohort-') as directory:
        archive=Path(directory)/'sdk.zip'
        transfer(lock['repository'],f"actions/artifacts/{lock['artifactId']}/zip",archive,lock['artifactSizeBytes'])
        uploader=Path(directory)/'producer-job.log'
        transfer(lock['repository'],f"actions/jobs/{lock['jobId']}/logs",uploader,32*1024**2)
        verify_uploader(uploader,lock)
        if archive.stat().st_size!=lock['artifactSizeBytes'] or sha(archive)!=lock['artifactSha256']:raise ValueError('SDK ZIP transfer mismatch')
        unpack(archive,output)
        shutil.copy2(uploader,output/'producer-job.log')
    verify_packages(output,lock)
    shutil.copy2(args.lock,output/'sdk-cohort.json')
    (output/'intake-receipt.json').write_text(json.dumps({'lockSha256':sha(args.lock),'producer':lock,'verifiedMetadata':metadata},indent=2)+'\n',encoding='utf-8')
    print('PASS one locked SDK producer; exact run, job, tree, ZIP and package archives')

if __name__=='__main__':main()
