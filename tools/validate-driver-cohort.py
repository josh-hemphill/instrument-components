"""Bind actual driver restores/extracted SDK source to the locked common feed.

Runs after the pinned producer's unmodified instrument-driver tool. Repeats Rust
execution with a locked graph and retains each feature phase's exact checksum.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import subprocess
import tomllib
import tarfile
import zipfile
import xml.etree.ElementTree as ET
from pathlib import PurePosixPath


def sha(path):return hashlib.sha256(path.read_bytes()).hexdigest()
def load(path):return json.loads(path.read_text(encoding='utf-8'))


def nuget_assets(path,cache,expected,driver,generated,required,generated_project=None):
    if not required:raise ValueError('Explicit phase dependency closure is required')
    assets_path=path;assets=load(assets_path);consumed={};seen=set()
    folders=[Path(folder) for folder in assets['packageFolders']]
    if cache.is_symlink() or len(folders)!=1 or not folders[0].is_absolute() or folders[0].resolve()!=cache.resolve():
        raise ValueError('Restore did not use the one designated package cache')
    for key,library in assets['libraries'].items():
        name,version=key.split('/')
        if library['type']=='project' and not(generated and name==driver):raise ValueError('Unexpected project reference: '+key)
        if not name.startswith('InstrumentComponents'):continue
        seen.add(name)
        if generated and name==driver:
            if library['type']!='project':raise ValueError('Generated phase must compile its own driver project')
            base=Path(assets['project']['restore']['projectPath']).parent
            if generated_project is None or not generated_project.is_file() or (base/library['msbuildProject']).resolve()!=generated_project.resolve():raise ValueError('Unexpected generated driver project source')
            continue
        if library['type']!='package' or name not in expected:raise ValueError('Unexpected source/dependency: '+key)
        if library.get('path')!=name.lower()+'/'+version:raise ValueError('Unexpected NuGet cache path: '+key)
        archive=cache/name.lower()/version/(name.lower()+'.'+version+'.nupkg')
        if archive.is_symlink() or not archive.resolve().is_relative_to(cache.resolve()) or any((cache/part).is_symlink() for part in [name.lower(),name.lower()+'/'+version]) or sha(archive)!=expected[name]:raise ValueError('Actual restored NuGet hash mismatch: '+key)
        selected=set()
        for target in assets['targets'].values():
            for group in ['compile','runtime','runtimeTargets','build','buildMultiTargeting','buildTransitive','native','contentFiles','analyzers']:
                selected.update(target.get(key,{}).get(group,{}))
        if not selected:raise ValueError('No actual NuGet build assets: '+key)
        with zipfile.ZipFile(archive) as package:
            specifications=[name for name in package.namelist() if name.endswith('.nuspec')]
            if len(specifications)!=1:raise ValueError('Package identity is missing or ambiguous')
            doc=ET.fromstring(package.read(specifications[0]))
            if doc.find('.//{*}metadata/{*}id').text!=name or doc.find('.//{*}metadata/{*}version').text!=version:
                raise ValueError('Restored package identity/version differs from original archive')
            for relative in selected:
                path=cache/library['path']/relative
                if path.is_symlink() or not path.resolve().is_relative_to((cache/library['path']).resolve()):raise ValueError('Escaped NuGet build asset')
                if sha(path)!=hashlib.sha256(package.read(relative)).hexdigest():raise ValueError('Compiled NuGet asset differs from original archive: '+key+'/'+relative)
        consumed[key]=expected[name]
    if not consumed or not set(required or [])<=seen:raise ValueError('Missing actual SDK/driver package restore')
    return {'assetsSha256':sha(assets_path),'packages':consumed,'generatedDriverProjectSha256':sha(generated_project) if generated else None}


def original_crate(archive):
    files={}
    with tarfile.open(archive) as packed:
        members=packed.getmembers()
        if len(members)>10000 or sum(member.size for member in members)>128*1024**2 or any(member.size>16*1024**2 for member in members):raise ValueError('Original crate exceeds source bounds')
        for member in members:
            path=PurePosixPath(member.name)
            if not path.parts or path.parts[0]!=archive.name.removesuffix('.crate') or '..' in path.parts or path.is_absolute() or not(member.isdir() or member.isfile()):raise ValueError('Unsafe original crate')
            if member.isfile():
                relative=PurePosixPath(*path.parts[1:]).as_posix()
                if relative in files:raise ValueError('Duplicate original crate member')
                files[relative]=hashlib.sha256(packed.extractfile(member).read()).hexdigest()
    return files


def cargo_sources(metadata,lock_path,registry,expected,driver,generated,origins,generated_manifest=None):
    lock=tomllib.loads(lock_path.read_text(encoding='utf-8'));consumed={};seen=set()
    for package in metadata['packages']:
        name=package['name'];version=package['version']
        if name not in expected:
            if name.startswith('instrument-'):raise ValueError('Unexpected SDK/driver crate: '+name)
            continue
        seen.add(name)
        if generated and name==driver:
            if package.get('source') is not None:raise ValueError('Generated Cargo phase must compile its own driver source')
            if generated_manifest is None or not generated_manifest.is_file() or Path(package['manifest_path']).resolve()!=generated_manifest.resolve():raise ValueError('Unexpected generated driver source root')
            continue
        entries=[row for row in lock['package'] if row['name']==name and row['version']==version and row.get('source')==package.get('source')]
        if len(entries)!=1 or not (package.get('source') or '').startswith('registry+') or entries[0].get('checksum')!=expected[name]:
            raise ValueError('Actual Cargo lock checksum/source mismatch: '+name)
        directory=registry/(name+'-'+version);manifest=Path(package['manifest_path'])
        if directory.is_symlink() or manifest.is_symlink() or manifest.resolve()!=directory.resolve()/'Cargo.toml':raise ValueError('Unexpected compiled Cargo source: '+name)
        checksums=load(directory/'.cargo-checksum.json')
        if checksums['package']!=expected[name]:raise ValueError('Extracted Cargo origin mismatch: '+name)
        original=origins[name]
        actual_files={path.relative_to(directory).as_posix() for path in directory.rglob('*') if path.is_file() and path.name!='.cargo-checksum.json'}
        if checksums['files']!=original or actual_files!=set(original):raise ValueError('Extracted Cargo roster differs from original archive: '+name)
        for relative,digest in original.items():
            path=directory/relative
            if path.is_symlink() or not path.resolve().is_relative_to(directory.resolve()) or sha(path)!=digest:
                raise ValueError('Extracted Cargo file mismatch: '+name+'/'+relative)
        consumed[name+'/'+version]=expected[name]
    required={'instrument-api','instrument-scpi',driver} if driver!='driver' else set(expected)
    if not consumed or not required<=seen:raise ValueError('Missing actual SDK/driver Cargo dependencies')
    return {'lockSha256':sha(lock_path),'packages':consumed}


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    for name in ['sdk-artifact','feeds','proof','repository']:parser.add_argument('--'+name,type=Path,required=True)
    args=parser.parse_args();proof=args.proof.resolve();prepared=load(args.feeds/'feeds.json');settings=load(args.repository/'driver-package.json');inventory=load(proof/'packages.json')
    if inventory['sdkPackages']!=prepared['packages']:raise ValueError('Driver receipt SDK map differs from selected producer')
    lock_path=args.sdk_artifact/'sdk-cohort.json';intake_path=args.sdk_artifact/'intake-receipt.json'
    cohort=load(lock_path);intake=load(intake_path)
    if intake['lockSha256']!=sha(lock_path) or intake['producer']!=cohort:raise ValueError('SDK intake receipt differs from selected descriptor')
    if sha(args.sdk_artifact/'packages.json')!=cohort['packagesSha256'] or sha(args.sdk_artifact/'root-packages/packages.json')!=cohort['rootPackagesSha256']:
        raise ValueError('SDK inventories differ from authenticated intake')
    root_inventory=load(args.sdk_artifact/'root-packages/packages.json');top_inventory=load(args.sdk_artifact/'packages.json')
    top={row['package']:row['sha256'] for row in top_inventory}
    if len(top)!=len(top_inventory) or root_inventory['sourceCommit']!=cohort['checkoutCommit'] or any(top.get(name)!=digest for name,digest in root_inventory['sdkPackages'].items()):
        raise ValueError('SDK inventories have inconsistent source/package identities')
    if prepared['packages']!=root_inventory['sdkPackages']:raise ValueError('Prepared feed does not match authenticated SDK inventory')
    driver_rows=inventory['driverPackages'];driver_names={settings['rustPackage'],settings['nugetPackage']}
    if len(driver_rows)!=2 or {row['package'] for row in driver_rows}!=driver_names or driver_names & set(prepared['packages']):
        raise ValueError('Require exactly the declared two disjoint driver archives')
    expected=dict(prepared['packages'])
    for row in driver_rows:
        name=row['package'];version=root_inventory['version'];filename=(name+'-'+version+'.crate') if name==settings['rustPackage'] else name+'.'+version+'.nupkg'
        if row['file']!=filename or sha(proof/'packages'/filename)!=row['sha256']:raise ValueError('Driver archive identity/hash mismatch')
        expected[name]=row['sha256']
    origins={}
    archives=[*args.sdk_artifact.rglob('*.crate'),*(proof/'packages').glob('*.crate')]
    for name,digest in expected.items():
        candidates=[path for path in archives if path.name.startswith(name+'-') and sha(path)==digest]
        if candidates:
            if len(candidates)!=1:raise ValueError('Ambiguous original crate: '+name)
            origins[name]=original_crate(candidates[0])
    phases={};cache=proof/'nuget-cache';nuget_driver=settings['nugetPackage'];rust_driver=settings['rustPackage']
    phases['production-nuget']=nuget_assets(proof/'source'/Path(settings['dotnetProject']).parent/'obj/project.assets.json',cache,expected,nuget_driver,False,{'InstrumentComponents.Scpi'})
    environment=dict(os.environ,CARGO_HOME=str(proof/'cargo-home'),CARGO_TARGET_DIR=str(proof/'cargo-target'),NUGET_PACKAGES=str(cache),DOTNET_CLI_HOME=str(proof/'dotnet-home'),CARGO_INCREMENTAL='0')
    for mode in ['generated','packed']:
        consumer=proof/('consumer-'+mode)
        phases[mode+'-nuget']=nuget_assets(consumer/'validation/dotnet/obj/project.assets.json',cache,expected,nuget_driver,mode=='generated',{'InstrumentComponents.Abstractions','InstrumentComponents.Scpi','InstrumentComponents.Runtime','InstrumentComponents.TestKit',nuget_driver},consumer/Path(settings['dotnetProject']) if mode=='generated' else None)
        for feature in ['default','async']:
            flags=[] if feature=='default' else ['--features','async'];cwd=consumer/'validation/rust';label=mode+'-rust-'+feature
            metadata=json.loads(subprocess.check_output(['cargo','metadata','--offline','--locked','--format-version','1',*flags],cwd=cwd,env=environment))
            receipt=cargo_sources(metadata,cwd/'Cargo.lock',proof/'cargo-registry',expected,rust_driver,mode=='generated',origins,consumer/'Cargo.toml' if mode=='generated' else None)
            with (proof/(label+'-locked-cohort.log')).open('w',encoding='utf-8') as log:
                subprocess.run(['cargo','run','--offline','--locked','--release',*flags],cwd=cwd,env=environment,stdout=log,stderr=subprocess.STDOUT,check=True)
            if receipt!=cargo_sources(metadata,cwd/'Cargo.lock',proof/'cargo-registry',expected,rust_driver,mode=='generated',origins,consumer/'Cargo.toml' if mode=='generated' else None):
                raise ValueError('Cargo inputs changed across locked execution')
            receipt['executionLogSha256']=sha(proof/(label+'-locked-cohort.log'));phases[label]=receipt
            (proof/(label+'.Cargo.lock')).write_bytes((cwd/'Cargo.lock').read_bytes())
    lock=args.sdk_artifact/'sdk-cohort.json';intake=args.sdk_artifact/'intake-receipt.json'
    result={'mode':'pinned-sdk-artifact-bootstrap','sdkCohort':load(lock),'sdkCohortSha256':sha(lock),'intakeReceiptSha256':sha(intake),
        'sdkPackages':prepared['packages'],'driverPackages':inventory['driverPackages'],'phases':phases,'hardwareValidated':False}
    (proof/'consumed-dependencies.json').write_text(json.dumps(result,indent=2)+'\n',encoding='utf-8')
    print('PASS actual production/generated/packed NuGet and locked Rust default/async source/archive joins')

if __name__=='__main__':main()
