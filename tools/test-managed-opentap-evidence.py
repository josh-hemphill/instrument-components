"""Synthetic adversarial receipts and real historical invariants; no qualification claim."""
import copy
import json
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import patch
import managed_opentap_evidence as m

ROOT=Path(__file__).resolve().parents[1]

class HistoryAndGraph(unittest.TestCase):
    def setUp(self):
        self.cells={cell['id']:cell for cell in m.read(ROOT/'spec/device-execution-evidence.json')['cells']}
        self.history=m.validate_history(ROOT,self.cells)
    def test_actual_immutable_history_and_explicit_frontend_transition(self):
        resolver=m.validate_graph(self.cells,self.history)
        for identity in self.cells: self.assertIn(resolver(identity)['id'],self.cells)
    def test_historical_cell_mutation_is_rejected(self):
        changed=copy.deepcopy(self.cells);next(iter(changed.values()))['status']='FAIL'
        with self.assertRaises(AssertionError):m.validate_history(ROOT,changed)
    def test_original_ordered_provenance_roots_are_immutable(self):
        index=m.read(ROOT/'spec/device-extraction-index.json');additions=m.read(ROOT/'spec/neutral-capability-additions.json');guidance=m.read(ROOT/'spec/opentap-guidance-coverage.json')
        m.validate_roots(self.history,index,additions,guidance)
        index['openTapSteps'][0]['executionCellIds'].append('new-proof')
        with self.assertRaises(AssertionError):m.validate_roots(self.history,index,additions,guidance)
    def edge(self):
        old={'id':'old','kind':'opentap-exact-and-loaded','status':'PASS','rid':'linux-x64','framework':'net8.0','frontends':['Sync','NativeAsync'],'caseIds':['a']}
        new=old|{'id':'new','supersedes':['old'],'caseIds':['a','b']}
        return {'old':old,'new':new}
    def test_valid_new_proof_graph_preserves_root_identity(self):
        cells=self.edge();self.assertEqual('new',m.validate_graph(cells,self.history)('old')['id']);self.assertEqual('old',cells['old']['id'])
    def test_incompatible_failed_lost_ambiguous_unknown_and_cyclic_proofs_are_rejected(self):
        changes=[lambda c:c['new'].update(status='FAIL'),lambda c:c['new'].update(rid='win-x64'),lambda c:c['new'].update(frontends=['Sync']),
            lambda c:c['new'].update(caseIds=['b']),lambda c:c.update(other=c['new']|{'id':'other'}),
            lambda c:c['new'].update(supersedes=['unknown']),lambda c:c['old'].update(supersedes=['new'],caseIds=['a','b'])]
        for change in changes:
            with self.subTest(change=change):
                cells=self.edge();change(cells)
                with self.assertRaises(AssertionError):m.validate_graph(cells,self.history)
    def test_root_build_props_are_captured_and_change_the_roster(self):
        with tempfile.TemporaryDirectory() as directory:
            root=Path(directory);(root/'dotnet').mkdir();(root/'dotnet/Tracked.cs').write_text('tracked')
            subprocess.run(['git','init','-q'],cwd=root,check=True);subprocess.run(['git','add','dotnet/Tracked.cs'],cwd=root,check=True)
            with patch.object(m,'EXTRA_INPUTS',[]):
                before=m.inputs(root);(root/'Directory.Build.props').write_text('<Project/>')
                with self.assertRaises(AssertionError):m.inputs(root)
                subprocess.run(['git','add','Directory.Build.props'],cwd=root,check=True)
                after=m.inputs(root);self.assertNotEqual(before,after);self.assertIn('Directory.Build.props',after)
    def test_unsupported_recursive_glob_or_imported_project_context_cannot_hide_inputs(self):
        for imported in [False,True]:
            with tempfile.TemporaryDirectory() as directory:
                root=Path(directory);project=root/'dotnet/Example';project.mkdir(parents=True)
                source='<Project><Import Project="nested.props"/></Project>' if imported else '<Project><ItemGroup><Compile Include="../../extras/**/*.cs"/></ItemGroup></Project>'
                (project/'Example.csproj').write_text(source)
                if imported:(project/'nested.props').write_text('<Project><ItemGroup><Compile Include="$(MSBuildProjectDirectory)/../../other/AbsoluteBase.cs"/></ItemGroup></Project>')
                subprocess.run(['git','init','-q'],cwd=root,check=True);subprocess.run(['git','add','.'],cwd=root,check=True)
                with patch.object(m,'EXTRA_INPUTS',[]):
                    with self.assertRaises(AssertionError):m.inputs(root)
    def test_literal_imported_source_is_refused_and_semicolon_whitespace_is_captured(self):
        with tempfile.TemporaryDirectory() as directory:
            root=Path(directory);project=root/'dotnet/Example';project.mkdir(parents=True);(root/'extras').mkdir()
            (root/'extras/A.cs').write_text('a');(root/'extras/B.cs').write_text('b')
            file=project/'Example.csproj';file.write_text('<Project><ItemGroup><Compile Include="../../extras/A.cs; ../../extras/B.cs"/></ItemGroup></Project>')
            subprocess.run(['git','init','-q'],cwd=root,check=True);subprocess.run(['git','add','.'],cwd=root,check=True)
            with patch.object(m,'EXTRA_INPUTS',[]):
                actual=m.inputs(root);self.assertIn('extras/A.cs',actual);self.assertIn('extras/B.cs',actual)
                file.write_text('<Project><Import Project="nested.props"/></Project>');(project/'nested.props').write_text('<Project><ItemGroup><Compile Include="../../extras/A.cs"/></ItemGroup></Project>')
                subprocess.run(['git','add','.'],cwd=root,check=True)
                with self.assertRaises(AssertionError):m.inputs(root)
    def test_unsupported_import_xml_cannot_hide_source_items(self):
        for suffix in ['.PROPS','.msbuild','.xml']:
            with self.subTest(suffix=suffix), tempfile.TemporaryDirectory() as directory:
                root=Path(directory);project=root/'dotnet/Example';project.mkdir(parents=True)
                name='Inner'+suffix
                (project/'Example.csproj').write_text('<Project><Import Project="'+name+'"/></Project>')
                (project/name).write_text('<Project><ItemGroup><Compile Include="../../extras/Linked.cs"/></ItemGroup></Project>')
                subprocess.run(['git','init','-q'],cwd=root,check=True);subprocess.run(['git','add','.'],cwd=root,check=True)
                with patch.object(m,'EXTRA_INPUTS',[]):
                    with self.assertRaisesRegex(AssertionError,'Unsupported source/import XML extension'):m.inputs(root)
    def test_untracked_build_visible_input_cannot_disappear_from_roster(self):
        with tempfile.TemporaryDirectory() as directory:
            root=Path(directory);(root/'dotnet').mkdir();(root/'dotnet/tracked.cs').write_text('tracked')
            subprocess.run(['git','init','-q'],cwd=root,check=True);subprocess.run(['git','add','dotnet/tracked.cs'],cwd=root,check=True)
            with patch.object(m,'EXTRA_INPUTS',[]):
                self.assertEqual({'dotnet/tracked.cs'},set(m.inputs(root)))
                (root/'.gitignore').write_text('untracked.cs\n')
                (root/'dotnet/untracked.cs').write_text('untracked')
                with self.assertRaises(AssertionError):m.inputs(root)

class SyntheticReceipt(unittest.TestCase):
    def setUp(self):
        self.home=tempfile.TemporaryDirectory();self.addCleanup(self.home.cleanup);self.root=Path(self.home.name)
        self.folder=self.root/'validation/evidence/unit';self.folder.mkdir(parents=True)
        (self.root/'spec').mkdir();self.write_json('spec/opentap-guidance-coverage.json',{'currentStepCount':186})
        self.sources={'synthetic.cs':'a'*64};self.markers={'opentap:synthetic:nondefault'}
        self.cell={'sourceRootAtExecution':str(self.root),'id':'synthetic-unit-only','kind':'opentap-exact-and-loaded','status':'PASS','exitCode':0,'expectedFailure':False,
            'rid':'linux-x64','framework':'net8.0','frontends':['Sync','NativeAsync'],'caseIds':list(self.markers),'sourceFileSha256':self.sources,
            'inputManifestSha256':__import__('hashlib').sha256(json.dumps(self.sources,sort_keys=True).encode()).hexdigest(),
            'testCommand':['dotnet','test','dotnet/tests/InstrumentComponents.OpenTap.Tests/InstrumentComponents.OpenTap.Tests.csproj','-c','Release','--artifacts-path',str(self.root/'build'),'-p:OpenTapTestFramework=net8.0','-p:OpenTapSdkVersion=9.32.2','--logger','trx;LogFileName=plugin.trx','--logger','console;verbosity=normal','--results-directory',str(self.root)]}
        log=self.folder/'test.log';log.write_text('synthetic unit fixture only')
        names=['InstrumentComponents.OpenTap.Tests.OperationOracleTests.AllShippedStepsForwardExactArgumentsAndPublishExactValuesBeforeAndAfterRoundTrip(roundTrip: '+value+')' for value in ['True','False']]
        names+=['InstrumentComponents.OpenTap.Tests.ExtendedOperationOracleTests.NondefaultRequestsAndTypedResultsExecuteDirectlyAndSavedReloaded(roundTrip: '+loaded+', native: '+native+')' for loaded in ['True','False'] for native in ['True','False']]
        xml='<TestRun><Counters total="6" executed="6" passed="6" failed="0" error="0" timeout="0" aborted="0" inconclusive="0" passedButRunAborted="0" notRunnable="0" notExecuted="0" disconnected="0" inProgress="0" pending="0"/>'+''.join('<UnitTestResult testName="'+name+'" outcome="Passed"/>' for name in names)+'<StdOut>PASS opentap:synthetic:nondefault</StdOut></TestRun>'
        (self.folder/'test.trx').write_text(xml)
        self.write_json('validation/evidence/unit/runtime.json',{'actualRuntime':'8.0.0','architecture':'X64','openTapAssembly':'9.32.2.0','stepCount':186,'hardwareValidated':False,'nativeAotClaim':False})
        self.write_json('validation/evidence/unit/execution.json',{'command':self.cell['testCommand'],'workingDirectory':str(self.root),'environmentOverrides':{'INSTRUMENT_COMPONENTS_REPO_ROOT':str(self.root),'INSTRUMENT_COMPONENTS_EXPECTED_RUNTIME_MAJOR':'8'},'exitCode':0,'sourceFileSha256':self.sources,'logSha256':m.sha(log)})
        for key,name in [('log','test.log'),('trx','test.trx'),('runtime','runtime.json'),('execution','execution.json')]:
            self.cell[key]='validation/evidence/unit/'+name;self.cell[key+'Sha256']=m.sha(self.folder/name)
    def write_json(self,name,value): (self.root/name).write_text(json.dumps(value))
    def validate(self):
        with patch.object(m,'inputs',return_value=self.sources),patch.object(m,'expected_markers',return_value=self.markers):m.validate_current(self.root,self.cell)
    def test_complete_synthetic_receipt_is_accepted(self):self.validate()
    def test_omitted_source_and_source_drift_are_rejected(self):
        for changed in [{},{'synthetic.cs':'b'*64}]:
            with self.subTest(source=changed):
                self.cell['sourceFileSha256']=changed
                with self.assertRaises(AssertionError):self.validate()
    def test_missing_or_changed_artifact_is_rejected(self):
        for key in ['log','trx','runtime','execution']:
            path=self.root/self.cell[key];original=path.read_bytes();path.unlink()
            with self.assertRaises(AssertionError):self.validate()
            path.write_bytes(original+b'changed')
            with self.assertRaises(AssertionError):self.validate()
            path.write_bytes(original)
    def test_hash_correct_but_contradictory_runtime_or_execution_is_rejected(self):
        for key,field,bad in [('runtime','actualRuntime','10.0.0'),('runtime','architecture','Arm64'),('runtime','stepCount',185),('runtime','nativeAotClaim',True),('execution','exitCode',1),('execution','sourceFileSha256',{})]:
            path=self.root/self.cell[key];original=path.read_bytes();value=json.loads(original);value[field]=bad;path.write_text(json.dumps(value));self.cell[key+'Sha256']=m.sha(path)
            with self.assertRaises(AssertionError):self.validate()
            path.write_bytes(original);self.cell[key+'Sha256']=m.sha(path)
    def test_conflicting_command_or_recorded_environment_is_rejected(self):
        path=self.root/self.cell['execution'];original=path.read_bytes()
        for extra in ['--no-build','--no-restore','-p:OpenTapSdkVersion=9.35.0']:
            value=json.loads(original);value['command']=[*value['command'],extra];self.cell['testCommand']=value['command'];path.write_text(json.dumps(value));self.cell['executionSha256']=m.sha(path)
            with self.assertRaises(AssertionError):self.validate()
        value=json.loads(original);self.cell['testCommand']=value['command'];value['environmentOverrides']['INSTRUMENT_COMPONENTS_EXPECTED_RUNTIME_MAJOR']='10';path.write_text(json.dumps(value));self.cell['executionSha256']=m.sha(path)
        with self.assertRaises(AssertionError):self.validate()
    def test_hash_correct_failed_or_foreign_marker_trx_is_rejected(self):
        path=self.root/self.cell['trx'];original=path.read_text()
        for changed in [original.replace('outcome="Passed"','outcome="Failed"',1),original.replace('passed="6"','passed="5"'),original.replace('notExecuted="0"','notExecuted="1"'),original.replace('roundTrip: False, native: False','roundTrip: True, native: True'),original.replace('PASS opentap:synthetic:nondefault','PASS opentap:foreign:nondefault'),original.replace('</StdOut>','\nPASS opentap:synthetic:nondefault</StdOut>')]:
            path.write_text(changed);self.cell['trxSha256']=m.sha(path)
            with self.assertRaises(AssertionError):self.validate()

if __name__=='__main__':unittest.main()
