"""Local negative controls for CI intake and consumed package evidence (synthetic)."""
import copy
import hashlib
import importlib.util
import io
import json
from pathlib import Path
import stat
import tarfile
import tempfile
import unittest
import zipfile


def module(name):
    spec=importlib.util.spec_from_file_location(name,Path(__file__).with_name(name+'.py'));value=importlib.util.module_from_spec(spec);spec.loader.exec_module(value);return value

intake=module('intake-driver-cohort');consumer=module('validate-driver-cohort')

class Intake(unittest.TestCase):
    def setUp(self):
        self.lock={'repository':'josh-hemphill/instrument-components','sourceCommit':'a'*40,'sourceTree':'b'*40,'checkoutCommit':'c'*40,'checkoutTree':'b'*40,
            'artifactSha256':'d'*64,'packagesSha256':'e'*64,'rootPackagesSha256':'f'*64,'runId':1,'runAttempt':1,'jobId':2,'artifactId':3,'artifactSizeBytes':10,
            'workflowPath':'.github/workflows/ci.yml','jobName':'Driver SDK and native package proofs / SDK ubuntu-latest / net8.0','artifactName':'driver-sdk-ubuntu-latest-net8.0'}
        self.rows={'actions/runs/1':{'id':1,'head_sha':'a'*40,'run_attempt':1,'path':'.github/workflows/ci.yml','status':'completed','conclusion':'success'},
            'actions/jobs/2':{'id':2,'run_id':1,'run_attempt':1,'name':self.lock['jobName'],'status':'completed','conclusion':'success'},
            'commits/'+('a'*40):{'sha':'a'*40,'commit':{'tree':{'sha':'b'*40}}},
            'commits/'+('c'*40):{'sha':'c'*40,'commit':{'tree':{'sha':'b'*40}},'parents':[{'sha':'a'*40}]},
            'actions/artifacts/3':{'id':3,'name':self.lock['artifactName'],'expired':False,'workflow_run':{'id':1},'size_in_bytes':10,'digest':'sha256:'+'d'*64}}
    def test_complete_synthetic_identity(self):intake.validate(self.lock,self.rows.__getitem__)
    def test_failed_wrong_head_tree_attempt_job_and_archive_are_refused(self):
        for route,key,bad in [('actions/runs/1','conclusion','failure'),('actions/runs/1','head_sha','x'*40),('actions/runs/1','run_attempt',2),
            ('actions/jobs/2','run_id',9),('actions/jobs/2','run_attempt',2),('actions/jobs/2','name','other successful job'),('actions/artifacts/3','expired',True),('actions/artifacts/3','digest','sha256:'+'0'*64)]:
            with self.subTest(route=route,key=key):
                rows=copy.deepcopy(self.rows);rows[route][key]=bad
                with self.assertRaises(ValueError):intake.validate(self.lock,rows.__getitem__)
        rows=copy.deepcopy(self.rows);rows['commits/'+('c'*40)]['commit']['tree']['sha']='0'*40
        with self.assertRaises(ValueError):intake.validate(self.lock,rows.__getitem__)
    def test_other_producer_job_cannot_become_valid_by_changing_lock(self):
        self.lock['jobName']='Test (ubuntu-latest)';self.rows['actions/jobs/2']['name']=self.lock['jobName']
        with self.assertRaises(ValueError):intake.validate(self.lock,self.rows.__getitem__)
    def test_producer_upload_log_must_bind_the_same_artifact_and_zip(self):
        with tempfile.TemporaryDirectory() as temp:
            path=Path(temp)/'job.log';text='SHA256 digest of uploaded artifact zip is '+self.lock['artifactSha256']+'\nArtifact '+self.lock['artifactName']+'.zip successfully finalized. Artifact ID 3\n'
            path.write_text(text);intake.verify_uploader(path,self.lock)
            for wrong in [text.replace('Artifact ID 3','Artifact ID 9'),text.replace('Artifact ID 3','Artifact ID 31'),text+text]:
                path.write_text(wrong)
                with self.assertRaises(ValueError):intake.verify_uploader(path,self.lock)
    def test_root_source_and_sdk_map_cannot_change_even_with_correct_manifest_hash(self):
        with tempfile.TemporaryDirectory() as temp:
            root=Path(temp);(root/'root-packages').mkdir();rows=[];sdk={}
            for name in sorted(intake.SDK_NAMES|{'instrument-synthetic-driver','InstrumentComponents.SyntheticDriver'}):
                path=root/(name+'.bin');path.write_text(name);digest=intake.sha(path);rows.append({'package':name,'archive':path.name,'sha256':digest});sdk[name]=digest
            (root/'packages.json').write_text(json.dumps(rows));self.lock['packagesSha256']=intake.sha(root/'packages.json');packages=[]
            for name in sorted(intake.ROOT_NAMES):
                path=root/'root-packages'/(name+'.bin');path.write_text(name);packages.append({'package':name,'file':path.name,'sha256':intake.sha(path)})
            metadata={'sourceCommit':self.lock['checkoutCommit'],'sdkPackages':{name:sdk[name] for name in intake.SDK_NAMES},'packages':packages}
            path=root/'root-packages/packages.json';path.write_text(json.dumps(metadata));self.lock['rootPackagesSha256']=intake.sha(path);intake.verify_packages(root,self.lock)
            for bad in [metadata|{'sourceCommit':'0'*40},metadata|{'sdkPackages':metadata['sdkPackages']|{'instrument-api':'0'*64}}]:
                path.write_text(json.dumps(bad));self.lock['rootPackagesSha256']=intake.sha(path)
                with self.assertRaises(ValueError):intake.verify_packages(root,self.lock)
    def test_zip_traversal_symbolic_link_and_case_collision_refused(self):
        for names,link in [(['../outside'],False),(['a\\b'],False),(['A','a'],False),(['link'],True)]:
            with self.subTest(names=names),tempfile.TemporaryDirectory() as temp:
                root=Path(temp);archive=root/'in.zip'
                with zipfile.ZipFile(archive,'w') as packed:
                    for name in names:
                        row=zipfile.ZipInfo(name)
                        if link:row.external_attr=(stat.S_IFLNK|0o777)<<16
                        packed.writestr(row,'target')
                # ZipInfo normalizes native separators on Windows. Put the unsafe
                # separator into both ZIP headers after writing a valid archive so
                # every platform actually exercises the same malformed input.
                if names==['a\\b']:archive.write_bytes(archive.read_bytes().replace(b'a/b',b'a\\b'))
                with self.assertRaises(ValueError):intake.unpack(archive,root/'output')
                self.assertFalse((root/'output').exists())

class RestoredInputs(unittest.TestCase):
    def test_modified_build_asset_cannot_hide_behind_original_nupkg(self):
        with tempfile.TemporaryDirectory() as temp:
            root=Path(temp);cache=root/'cache';package=cache/'instrumentcomponents.scpi/0.4.0-alpha.3';asset=package/'lib/net8.0/Sdk.dll';asset.parent.mkdir(parents=True);asset.write_bytes(b'original')
            archive=package/'instrumentcomponents.scpi.0.4.0-alpha.3.nupkg'
            with zipfile.ZipFile(archive,'w') as packed:
                packed.writestr('lib/net8.0/Sdk.dll',b'original')
                packed.writestr('Sdk.nuspec','<package><metadata><id>InstrumentComponents.Scpi</id><version>0.4.0-alpha.3</version></metadata></package>')
            key='InstrumentComponents.Scpi/0.4.0-alpha.3';path=root/'project.assets.json';assets={'packageFolders':{str(cache)+'/':{}},'libraries':{key:{'type':'package','path':'instrumentcomponents.scpi/0.4.0-alpha.3'}},'targets':{'net8.0':{key:{'compile':{'lib/net8.0/Sdk.dll':{}}}}}}
            path.write_text(json.dumps(assets));expected={'InstrumentComponents.Scpi':consumer.sha(archive)}
            receipt=consumer.nuget_assets(path,cache,expected,'driver',False,{'InstrumentComponents.Scpi'});self.assertEqual(consumer.sha(path),receipt['assetsSha256'])
            with self.assertRaises(ValueError):consumer.nuget_assets(path,cache,expected,'driver',False,required={'InstrumentComponents.Drivers.Missing'})
            with self.assertRaises(ValueError):consumer.nuget_assets(path,cache,expected,'InstrumentComponents.Scpi',True,{'InstrumentComponents.Scpi'},root/'Own.csproj')
            asset.write_bytes(b'changed')
            with self.assertRaises(ValueError):consumer.nuget_assets(path,cache,expected,'driver',False,{'InstrumentComponents.Scpi'})
            asset.write_bytes(b'original');assets['packageFolders']={str(root/'other-cache')+'/':{}};path.write_text(json.dumps(assets))
            with self.assertRaises(ValueError):consumer.nuget_assets(path,cache,expected,'driver',False,{'InstrumentComponents.Scpi'})
    def test_modified_cargo_files_and_checksum_manifest_cannot_hide_original_archive(self):
        with tempfile.TemporaryDirectory() as temp:
            root=Path(temp);archive=root/'sdk-1.0.0.crate'
            with tarfile.open(archive,'w:gz') as packed:
                for name,data in [('Cargo.toml',b'[package]\nname="sdk"\nversion="1.0.0"\n'),('src/lib.rs',b'original')]:
                    row=tarfile.TarInfo('sdk-1.0.0/'+name);row.size=len(data);packed.addfile(row,io.BytesIO(data))
            digest=consumer.sha(archive);origin=consumer.original_crate(archive);registry=root/'registry';directory=registry/'sdk-1.0.0';(directory/'src').mkdir(parents=True)
            with tarfile.open(archive) as packed:
                for row in packed.getmembers():(directory/Path(*Path(row.name).parts[1:])).write_bytes(packed.extractfile(row).read())
            checksum=directory/'.cargo-checksum.json';checksum.write_text(json.dumps({'package':digest,'files':origin}));source='registry+https://github.com/rust-lang/crates.io-index'
            lock=root/'Cargo.lock';lock.write_text('version=3\n[[package]]\nname="sdk"\nversion="1.0.0"\nsource="'+source+'"\nchecksum="'+digest+'"\n')
            metadata={'packages':[{'name':'sdk','version':'1.0.0','source':source,'manifest_path':str(directory/'Cargo.toml')}]}
            args=(metadata,lock,registry,{'sdk':digest},'driver',False,{'sdk':origin})
            consumer.cargo_sources(*args)
            with self.assertRaisesRegex(ValueError,'Generated Cargo'):
                consumer.cargo_sources(metadata,lock,registry,{'sdk':digest},'sdk',True,{'sdk':origin},directory/'Cargo.toml')
            (directory/'src/lib.rs').write_bytes(b'changed');changed=dict(origin);changed['src/lib.rs']=consumer.sha(directory/'src/lib.rs');checksum.write_text(json.dumps({'package':digest,'files':changed}))
            with self.assertRaises(ValueError):consumer.cargo_sources(*args)

if __name__=='__main__':unittest.main()
