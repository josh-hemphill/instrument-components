#!/usr/bin/env python3
"""Cargo JSON stdout remains parseable while all diagnostics are retained."""
import hashlib,json,os
from pathlib import Path
import runpy,subprocess,sys,tempfile,unittest

ROOT=Path(__file__).resolve().parents[1]
sys.path.insert(0,str(ROOT/'tools/driver-tools/src'))
MODULE=runpy.run_path(str(ROOT/'tools/validate-root-packages.py'))
CAPTURE=MODULE['execute_logged']

class MetadataTests(unittest.TestCase):
    def test_consumed_helper_archive_has_independent_version_and_strict_byte_identity(self):
        validate = MODULE['validate_consumed_nuget']
        with tempfile.TemporaryDirectory() as directory:
            archive = Path(directory) / 'InstrumentComponents.Workflows.0.1.0-alpha.1.nupkg'
            archive.write_bytes(b'actual private archive bytes')
            expected = hashlib.sha256(archive.read_bytes()).hexdigest()
            self.assertEqual(validate('InstrumentComponents.Workflows', '0.1.0-alpha.1', archive, expected, False), expected)
            with self.assertRaisesRegex(ValueError, 'InstrumentComponents.Workflows'):
                validate('InstrumentComponents.Workflows', MODULE['VERSION'], archive, expected, False)
            archive.write_bytes(b'replaced bytes at the same package path')
            with self.assertRaisesRegex(ValueError, 'SHA256'):
                validate('InstrumentComponents.Workflows', '0.1.0-alpha.1', archive, expected, False)
            with self.assertRaises(ValueError):
                validate('InstrumentComponents.Unknown', MODULE['VERSION'], archive, None, True)

    def test_readme_policy_resolves_current_and_historical_payload_declarations(self):
        with tempfile.TemporaryDirectory() as directory:
            root=Path(directory)
            shared=root/'dotnet/README.md';shared.parent.mkdir(parents=True);shared.write_text('historical SDK')
            plugin=root/'dotnet/src/InstrumentComponents.OpenTap/README.md';plugin.parent.mkdir(parents=True);plugin.write_text('current plugin')
            for name,include,expected in [('InstrumentComponents.Visa','../../README.md',shared),('InstrumentComponents.OpenTap','README.md',plugin),('InstrumentComponents.OpenTap.Visa','../InstrumentComponents.OpenTap/README.md',plugin),('InstrumentComponents.OpenTap','../../README.md',shared),('InstrumentComponents.OpenTap.Visa','../../README.md',shared)]:
                project=root/'dotnet/src'/name/(name+'.csproj');project.parent.mkdir(parents=True,exist_ok=True)
                for attribute in ['Include','Update']:
                    project.write_text('<Project><PropertyGroup><PackageReadmeFile>README.md</PackageReadmeFile></PropertyGroup><ItemGroup><None '+attribute+'="'+include.replace('/','\\')+'" Pack="true" PackagePath="\\"/></ItemGroup></Project>')
                    self.assertEqual(MODULE['package_readme_source'](root,name),expected.resolve())
            project.write_text('<Project><PackageReadmeFile>README.md</PackageReadmeFile></Project>')
            with self.assertRaises(ValueError):MODULE['package_readme_source'](root,name)
    def test_readme_refuses_ambiguous_or_outside_payload_paths(self):
        with tempfile.TemporaryDirectory() as directory:
            root=Path(directory)/'payload';project=root/'dotnet/src/Example/Example.csproj';project.parent.mkdir(parents=True)
            source=project.parent/'README.md';source.write_text('source')
            prefix='<Project><PackageReadmeFile>README.md</PackageReadmeFile><ItemGroup>'
            entry='<None Include="README.md" Pack="true" PackagePath="/"/>'
            project.write_text(prefix+entry+entry+'</ItemGroup></Project>')
            with self.assertRaises(ValueError):MODULE['package_readme_source'](root,'Example')
            project.write_text(prefix+'<None Include="../../../../outside.md" Pack="true" PackagePath="README.md"/></ItemGroup></Project>')
            with self.assertRaises(ValueError):MODULE['package_readme_source'](root,'Example')
    def test_output_protects_checkouts_and_preserves_sdk_sidecar(self):
        with tempfile.TemporaryDirectory() as directory:
            base=Path(directory);source=base/'payload';helper=base/'helper';sdk=base/'sdk'
            for root in [source,helper]:
                for output in [root,root/'output',base]:
                    with self.subTest(root=root,output=output):
                        with self.assertRaises(ValueError):MODULE['validate_output_location'](output,source,helper,sdk)
            MODULE['validate_output_location'](base/'separate',source,helper,sdk)
            for output in [sdk,base]:
                with self.assertRaises(ValueError):MODULE['validate_output_location'](output,source,helper,sdk)
            MODULE['validate_output_location'](sdk/'root-packages',source,helper,sdk)
    def test_network_diagnostics_do_not_corrupt_json(self):
        with tempfile.TemporaryDirectory() as directory:
            out=Path(directory)
            command=[sys.executable,'-c','import sys,json;print("Updating crates.io index",file=sys.stderr,flush=True);print(json.dumps({"packages":[]}))']
            with (out/'old.log').open('w') as stream:subprocess.run(command,stdout=stream,stderr=subprocess.STDOUT,check=True)
            with self.assertRaises(json.JSONDecodeError):json.loads((out/'old.log').read_text())
            phase=CAPTURE('metadata',command,cwd=out,env=dict(os.environ),output=out,structured_output=True)
            self.assertEqual(phase['exitCode'],0)
            self.assertEqual(json.loads((out/phase['log']).read_text()),{'packages':[]})
            self.assertIn('Updating crates.io index',(out/phase['stderrLog']).read_text())
            for path,key in [('log','sha256'),('stderrLog','stderrSha256')]:self.assertEqual(hashlib.sha256((out/phase[path]).read_bytes()).hexdigest(),phase[key])
    def test_nonzero_status_and_both_streams_retained(self):
        with tempfile.TemporaryDirectory() as directory:
            out=Path(directory)
            phase=CAPTURE('failed',[sys.executable,'-c','import sys;print("{}");print("failed metadata",file=sys.stderr);sys.exit(7)'],cwd=out,env=dict(os.environ),output=out,structured_output=True)
            self.assertEqual(phase['exitCode'],7)
            self.assertEqual(json.loads((out/phase['log']).read_text()),{})
            self.assertIn('failed metadata',(out/phase['stderrLog']).read_text())

if __name__=='__main__':unittest.main()
