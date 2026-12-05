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
import shutil
import subprocess
import xml.etree.ElementTree as ET

ROOT=Path(__file__).resolve().parents[1]
def read(path):return json.loads(path.read_text(encoding='utf-8'))
def sha(path):return hashlib.sha256(path.read_bytes()).hexdigest()
def write(path,data):path.write_text(json.dumps(data,indent=2,sort_keys=True)+'\n',encoding='utf-8')
def sources():
    paths=subprocess.check_output(['git','ls-files','dotnet','validation/neutral'],cwd=ROOT,text=True).splitlines()
    paths=[p for p in paths if Path(p).suffix in {'.cs','.csproj','.props','.targets','.json','.xml','.TapPlan'}]
    paths+=['spec/driver-operations.json','spec/opentap-operations.json','spec/opentap-operations.schema.json','spec/opentap-guidance-coverage.json','spec/procedure-feedback.md','spec/neutral-capability-additions.json','tools/device-extraction-index.py','tools/gen-opentap-steps.ts','tools/validate-opentap-operations.ts','tools/run-opentap-index-proof.py','validation/root-packages/visa-driver-sdk/dotnet/FakeGpib.cs']
    return {p:hashlib.sha256((ROOT/p).read_bytes().replace(b'\r\n',b'\n')).hexdigest()for p in sorted(set(paths))}
def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--cell-id',required=True)
    parser.add_argument('--output',type=Path,required=True)
    args=parser.parse_args()
    if platform.system()!='Linux' or platform.machine().lower() not in ['x86_64','amd64']:parser.error('This evidence recipe requires native Linux x64')
    output=args.output.resolve()
    if output==ROOT or ROOT in output.parents or output.exists() and any(output.iterdir()):parser.error('Fresh output outside source required')
    if not re.fullmatch(r'[A-Za-z0-9_.:-]+',args.cell_id):parser.error('Invalid evidence ID')
    output.mkdir(parents=True,exist_ok=True)
    evidence=read(ROOT/'spec/device-execution-evidence.json');guidance=read(ROOT/'spec/opentap-guidance-coverage.json');additions=read(ROOT/'spec/neutral-capability-additions.json');index=read(ROOT/'spec/device-extraction-index.json')
    assert not any(c['id']==args.cell_id for c in evidence['cells']),'Never overwrite evidence'
    assert guidance['executionCellIds']==additions['executionCellIds']==[args.cell_id]
    assert all(row['executionCellIds']==[args.cell_id]for row in index['openTapSteps'])
    assert sha(ROOT/guidance['oracle'])==guidance['oracleSha256']
    assert sha(ROOT/guidance['procedureOracle'])==guidance['procedureOracleSha256']
    before=sources()
    command=['dotnet','test','dotnet/tests/InstrumentComponents.OpenTap.Tests/InstrumentComponents.OpenTap.Tests.csproj','-c','Release','--artifacts-path',str(output/'build'),'-p:OpenTapTestFramework=net8.0','-p:OpenTapSdkVersion=9.32.2','--logger','trx;LogFileName=plugin.trx','--logger','console;verbosity=normal','--results-directory',str(output)]
    env=dict(os.environ,INSTRUMENT_COMPONENTS_EXPECTED_RUNTIME_MAJOR='8',INSTRUMENT_COMPONENTS_RUNTIME_RECEIPT=str(output/'runtime.json'))
    log=output/'plugin.log'
    with log.open('w',encoding='utf-8')as stream:result=subprocess.run(command,cwd=ROOT,env=env,stdout=stream,stderr=subprocess.STDOUT)
    execution=dict(command=command,exitCode=result.returncode,logSha256=sha(log),sourceFileSha256=before)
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
    destination=ROOT/'validation/evidence/opentap';destination.mkdir(parents=True,exist_ok=True)
    label=args.cell_id.rsplit(':',1)[-1]
    retained={}
    for source,suffix in [(log,'.log'),(trx,'.trx'),(output/'runtime.json','.runtime.json'),(output/'execution.json','.execution.json')]:
        target=destination/(label+suffix);assert not target.exists(),'Never overwrite retained evidence';shutil.copy2(source,target);retained[suffix]=(target.relative_to(ROOT).as_posix(),sha(target))
    cell=dict(id=args.cell_id,kind='opentap-exact-and-loaded',status='PASS',rid='linux-x64',framework='net8.0',frontends=['Sync','NativeAsync'],exitCode=0,expectedFailure=False,caseIds=sorted(markers),supersedes=prior,sourceRevision=subprocess.check_output(['git','rev-parse','HEAD'],cwd=ROOT,text=True).strip(),workingTreeInputs=True,sourceHashFormat='canonical LF text',sourceFileSha256=before,inputManifestSha256=hashlib.sha256(json.dumps(before,sort_keys=True).encode()).hexdigest(),testCommand=command,evidenceLevel=f"Actual managed .NET8/OpenTAP9.32: {counters['passed']}/{counters['executed']} tests and {len(markers)} marker-verified direct/loaded executions. Software only; no installed commercial VISA, hardware, publication or OpenTAP NativeAOT claim.",oracleSha256=sha(ROOT/'validation/neutral/opentap-oracle.json'),additionalOracle=additions['oracle'],additionalOracleSha256=sha(ROOT/additions['oracle']),pluginOracle=guidance['oracle'],pluginOracleSha256=sha(ROOT/guidance['oracle']),procedureOracle=guidance['procedureOracle'],procedureOracleSha256=sha(ROOT/guidance['procedureOracle']),log=retained['.log'][0],logSha256=retained['.log'][1],trx=retained['.trx'][0],trxSha256=retained['.trx'][1],runtime=retained['.runtime.json'][0],runtimeSha256=retained['.runtime.json'][1],execution=retained['.execution.json'][0],executionSha256=retained['.execution.json'][1])
    evidence['cells'].append(cell);write(ROOT/'spec/device-execution-evidence.json',evidence)
    index['executionEvidenceSha256']=sha(ROOT/'spec/device-execution-evidence.json');write(ROOT/'spec/device-extraction-index.json',index)
    print(f'PASS retained {len(evidence["cells"])-1} historical cells; appended {len(markers)} independently marked executions and {len(before)} source hashes')
if __name__=='__main__':main()
