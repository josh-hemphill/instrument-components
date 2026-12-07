#!/usr/bin/env python3
"""Execute managed plugin oracles and append source-bound evidence, retaining history.

Developer-only evidence production. Normal builds check committed evidence offline.
Prepare the explicit step/operation/oracle joins and intended active cell ID first.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import platform
import re
import runpy
import shutil
import subprocess
import xml.etree.ElementTree as ET
from managed_opentap_evidence import inputs, validate_history, validate_graph, validate_current

ROOT=Path(__file__).resolve().parents[1]
def read(path):return json.loads(path.read_text(encoding='utf-8'))
def sha(path):return hashlib.sha256(path.read_bytes()).hexdigest()
def write(path,data):path.write_text(json.dumps(data,indent=2,sort_keys=True)+'\n',encoding='utf-8')
def sources(): return inputs(ROOT)

def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--cell-id',required=True)
    parser.add_argument('--output',type=Path,required=True)
    parser.add_argument('--capture-only',action='store_true',help='Write a new outside-checkout proposal without changing specifications or retained history')
    args=parser.parse_args()
    if platform.system()!='Linux' or platform.machine().lower() not in ['x86_64','amd64']:parser.error('This evidence recipe requires native Linux x64')
    output=args.output.resolve()
    if output==ROOT or ROOT in output.parents or output.exists() and any(output.iterdir()):parser.error('Fresh output outside source required')
    if not re.fullmatch(r'[A-Za-z0-9_.:-]+',args.cell_id):parser.error('Invalid evidence ID')
    output.mkdir(parents=True,exist_ok=True)
    entry_evidence=(ROOT/'spec/device-execution-evidence.json').read_bytes();entry_index=(ROOT/'spec/device-extraction-index.json').read_bytes()
    evidence=json.loads(entry_evidence);index=json.loads(entry_index)
    assert hashlib.sha256(entry_evidence).hexdigest()==index['executionEvidenceSha256'],'Ledger changed during snapshot capture'
    guidance=read(ROOT/'spec/opentap-guidance-coverage.json');additions=read(ROOT/'spec/neutral-capability-additions.json')
    assert not any(c['id']==args.cell_id for c in evidence['cells']),'Never overwrite evidence'
    history=validate_history(ROOT,{cell['id']:cell for cell in evidence['cells']})
    assert guidance['executionCellIds'] and additions['executionCellIds']
    roots={row['id']:row['executionCellIds'] for row in index['openTapSteps']}
    assert sha(ROOT/guidance['oracle'])==guidance['oracleSha256']
    assert sha(ROOT/guidance['procedureOracle'])==guidance['procedureOracleSha256']
    # OpenTAP 9.32.2 writes generated imports to the project-relative obj
    # directory even when dotnet is given a separate artifacts path.
    (ROOT/'dotnet/src/InstrumentComponents.OpenTap/obj').mkdir(exist_ok=True)
    before=sources()
    command=['dotnet','test','dotnet/tests/InstrumentComponents.OpenTap.Tests/InstrumentComponents.OpenTap.Tests.csproj','-c','Release','--artifacts-path',str(output/'build'),'-p:OpenTapTestFramework=net8.0','-p:OpenTapSdkVersion=9.32.2','--logger','trx;LogFileName=plugin.trx','--logger','console;verbosity=normal','--results-directory',str(output)]
    env=dict(os.environ,INSTRUMENT_COMPONENTS_REPO_ROOT=str(ROOT),INSTRUMENT_COMPONENTS_EXPECTED_RUNTIME_MAJOR='8',INSTRUMENT_COMPONENTS_RUNTIME_RECEIPT=str(output/'runtime.json'))
    log=output/'plugin.log'
    with log.open('w',encoding='utf-8')as stream:result=subprocess.run(command,cwd=ROOT,env=env,stdout=stream,stderr=subprocess.STDOUT)
    execution=dict(command=command,workingDirectory=str(ROOT),environmentOverrides={'INSTRUMENT_COMPONENTS_REPO_ROOT':str(ROOT),'INSTRUMENT_COMPONENTS_EXPECTED_RUNTIME_MAJOR':'8'},exitCode=result.returncode,logSha256=sha(log),sourceFileSha256=before)
    write(output/'execution.json',execution)
    assert result.returncode==0,'Plugin tests failed; retained '+str(log)
    assert before==sources(),'Source changed during proof'
    runtime=read(output/'runtime.json');assert runtime['actualRuntime'].split('.')[0]=='8' and runtime['architecture']=='X64' and runtime['stepCount']==guidance['currentStepCount']
    trx=output/'plugin.trx';doc=ET.parse(trx).getroot();counters=doc.find('.//{*}Counters').attrib
    assert int(counters['executed'])>0 and counters['executed']==counters['passed'] and counters['failed']=='0'
    results=doc.findall('.//{*}UnitTestResult');assert all(row.attrib['outcome']=='Passed'for row in results)
    assert sum('AllShippedStepsForwardExactArgumentsAndPublishExactValuesBeforeAndAfterRoundTrip'in row.attrib['testName']for row in results)==2
    assert sum('NondefaultRequestsAndTypedResultsExecuteDirectlyAndSavedReloaded'in row.attrib['testName']for row in results)==4
    text='\n'.join(row.text or ''for row in doc.findall('.//{*}StdOut'))
    markers=re.findall(r'^PASS ((?:extended-opentap|opentap):[^\r\n]+)',text,re.M)
    legacy=read(ROOT/'validation/neutral/opentap-oracle.json')['cases']+read(ROOT/'validation/neutral/additional-opentap-oracle.json')['cases']
    expected={'opentap:'+row['id']+':'+mode for row in legacy for mode in ['nondefault','loaded-nondefault']}
    expected|={'extended-opentap:'+row['stepTypeName']+':'+lane+':'+mode for row in guidance['openTapSteps']for lane in ['direct','loaded']for mode in ['sync','native']}
    assert len(markers)==len(set(markers)) and set(markers)==expected,'Missing or duplicated actual execution markers'
    superseded={identity for cell in evidence['cells']for identity in cell.get('supersedes',[])}
    prior=[cell['id']for cell in evidence['cells']if cell['kind']=='opentap-exact-and-loaded'and cell['id']not in superseded]
    destination=ROOT/'validation/evidence/opentap'
    proposed_artifacts={}
    label=args.cell_id.rsplit(':',1)[-1]
    retained={}
    for source,suffix in [(log,'.log'),(trx,'.trx'),(output/'runtime.json','.runtime.json'),(output/'execution.json','.execution.json')]:
        target=destination/(label+suffix);assert not target.exists(),'Never overwrite retained evidence'
        proposed_artifacts[target.relative_to(ROOT).as_posix()]=source
        retained[suffix]=(target.relative_to(ROOT).as_posix(),sha(source))
    cell=dict(id=args.cell_id,sourceRootAtExecution=str(ROOT),kind='opentap-exact-and-loaded',status='PASS',rid='linux-x64',framework='net8.0',frontends=['Sync','NativeAsync'],exitCode=0,expectedFailure=False,caseIds=sorted(markers),supersedes=prior,sourceRevision=subprocess.check_output(['git','rev-parse','HEAD'],cwd=ROOT,text=True).strip(),workingTreeInputs=True,sourceHashFormat='canonical LF text',sourceFileSha256=before,inputManifestSha256=hashlib.sha256(json.dumps(before,sort_keys=True).encode()).hexdigest(),testCommand=command,evidenceLevel=f"Actual managed .NET8/OpenTAP9.32: {counters['passed']}/{counters['executed']} tests and {len(markers)} marker-verified direct/loaded executions. Software only; no installed commercial VISA, hardware, publication or OpenTAP NativeAOT claim.",oracleSha256=sha(ROOT/'validation/neutral/opentap-oracle.json'),additionalOracle=additions['oracle'],additionalOracleSha256=sha(ROOT/additions['oracle']),pluginOracle=guidance['oracle'],pluginOracleSha256=sha(ROOT/guidance['oracle']),procedureOracle=guidance['procedureOracle'],procedureOracleSha256=sha(ROOT/guidance['procedureOracle']),log=retained['.log'][0],logSha256=retained['.log'][1],trx=retained['.trx'][0],trxSha256=retained['.trx'][1],runtime=retained['.runtime.json'][0],runtimeSha256=retained['.runtime.json'][1],execution=retained['.execution.json'][0],executionSha256=retained['.execution.json'][1])
    write(output/'proposed-cell.json',cell)
    assert before==sources(),'Source changed before evidence append'
    evidence['cells'].append(cell)
    cells={value['id']:value for value in evidence['cells']}
    validate_history(ROOT,cells);validate_graph(cells,history);validate_current(ROOT,cell,proposed_artifacts)
    prospective=dict(index,executionEvidenceSha256=hashlib.sha256((json.dumps(evidence,indent=2,sort_keys=True)+'\n').encode()).hexdigest())
    check=runpy.run_path(str(ROOT/'tools/device-extraction-index.py'))['check']
    check(prospective,prospective_evidence=evidence,proposed_artifacts=proposed_artifacts)
    assert (ROOT/'spec/device-execution-evidence.json').read_bytes()==entry_evidence and (ROOT/'spec/device-extraction-index.json').read_bytes()==entry_index,'Ledger changed during capture; retry from the new snapshot'
    if args.capture_only:
        print('PASS captured and fully validated prospective managed execution outside checkout; no evidence/spec changes');return
    assert before==sources(),'Source changed after prospective validation'
    import fcntl
    descriptor=os.open(ROOT/'.managed-opentap-evidence.lock',os.O_CREAT|os.O_RDWR|os.O_NOFOLLOW,0o600)
    with os.fdopen(descriptor,'a+b') as lock:
        fcntl.flock(lock,fcntl.LOCK_EX)
        assert (ROOT/'spec/device-execution-evidence.json').read_bytes()==entry_evidence and (ROOT/'spec/device-extraction-index.json').read_bytes()==entry_index,'Refusing stale concurrent evidence append'
        original_evidence=entry_evidence
        original_index=entry_index
        created=[]
        try:
            destination.mkdir(parents=True,exist_ok=True)
            for name,source in proposed_artifacts.items():
                target=ROOT/name
                with target.open('xb') as stream:
                    created.append(target)
                    stream.write(source.read_bytes())
            write(ROOT/'spec/device-execution-evidence.json',evidence)
            write(ROOT/'spec/device-extraction-index.json',prospective)
            check(prospective)
        except BaseException:
            (ROOT/'spec/device-execution-evidence.json').write_bytes(original_evidence)
            (ROOT/'spec/device-extraction-index.json').write_bytes(original_index)
            for target in created:target.unlink()
            raise
    print(f'PASS retained {len(evidence["cells"])-1} historical cells; appended {len(markers)} independently marked executions and {len(before)} source hashes')
if __name__=='__main__':main()
