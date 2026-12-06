"""Strict source/receipt validation for append-only managed OpenTAP evidence.

Historical provenance roots stay stable. A compatible explicit successor must
supply its own complete current executable evidence; an edge is never proof.
"""
import hashlib
import json
from pathlib import Path
import re
import subprocess
import xml.etree.ElementTree as ET

HISTORY = 'spec/managed-evidence-history.json'
EXTRA_INPUTS = ['spec/driver-operations.json', 'spec/opentap-operations.json', 'spec/opentap-operations.schema.json',
    'spec/opentap-guidance-coverage.json', 'spec/procedure-feedback.md', 'spec/neutral-capability-additions.json',
    'tools/device-extraction-index.py', 'tools/gen-opentap-steps.ts', 'tools/validate-opentap-operations.ts',
    'tools/run-opentap-index-proof.py', 'tools/managed_opentap_evidence.py', HISTORY,
    'validation/root-packages/visa-driver-sdk/dotnet/FakeGpib.cs']
SUFFIXES = {'.cs', '.csproj', '.props', '.targets', '.json', '.xml', '.TapPlan'}


def read(path): return json.loads(path.read_text(encoding='utf-8'))
def sha(path): return hashlib.sha256(path.read_bytes()).hexdigest()
def value_sha(value): return hashlib.sha256(json.dumps(value, sort_keys=True, separators=(',', ':')).encode()).hexdigest()


def inputs(root):
    """Closed repository source recipe, including ignored/linked/imported inputs.

    Package/SDK imports remain the captured build environment, not source claims.
    Arbitrary external project imports and source properties are refused.
    """
    root=root.resolve()
    for parent in root.parents:
        assert not any((parent/name).exists() for name in ['Directory.Build.props','Directory.Build.targets','Directory.Packages.props','Directory.Build.rsp','MSBuild.rsp','global.json']), 'Closed managed proof refuses ambient ancestor build configuration'
    tracked=set(subprocess.check_output(['git','ls-files','--cached'],cwd=root,text=True).splitlines())
    paths=set(EXTRA_INPUTS)
    suffixes=SUFFIXES | {'.resx','.resources','.editorconfig','.globalconfig','.rsp','.ruleset','.runsettings','.config'}
    def add(path):
        assert not path.is_symlink() and path.resolve().is_relative_to(root), 'Managed source/import escapes checkout'
        if not path.is_file(): return
        relative=path.resolve().relative_to(root).as_posix()
        assert relative in tracked, 'Stage every build-visible input (including ignored files): '+relative
        paths.add(relative)
    def folder(directory):
        if not directory.exists(): return
        for path in directory.rglob('*'):
            if {'bin','obj'} & set(path.relative_to(directory).parts): continue
            assert not path.is_symlink(), 'Managed source tree cannot hide linked directories/files'
            if path.is_file() and (path.suffix.lower() in {value.lower() for value in suffixes} or path.name.lower() in {'.editorconfig','.globalconfig','nuget.config'}): add(path)
    for directory in [root/'dotnet',root/'validation/neutral']:folder(directory)
    for path in root.iterdir():
        if path.name.lower() in {'.editorconfig','.globalconfig','global.json','nuget.config','directory.build.props','directory.build.targets','directory.packages.props','directory.build.rsp','msbuild.rsp','directory.solution.props','directory.solution.targets'}:add(path)
    scanned=set()
    while True:
        pending={name for name in paths if Path(name).suffix in {'.csproj','.props','.targets'}}-scanned
        if not pending:break
        for name in pending:
            scanned.add(name);project=root/name
            for node in ET.parse(project).getroot().iter():
                tag=node.tag.rsplit('}',1)[-1]
                key='Project' if tag=='Import' else 'Include'
                if tag not in {'Import','ProjectReference','Compile','EmbeddedResource','AdditionalFiles','Analyzer','Content'} or key not in node.attrib:continue
                assert '$(MSBuildProjectDirectory)' not in node.attrib[key] or project.suffix=='.csproj','Imported project-relative properties require an evaluated recipe; this closed proof refuses them'
                assert tag=='Import' or project.suffix=='.csproj','Source items in imported props/targets require an evaluated recipe; this closed proof refuses them'
                value=node.attrib[key].replace('$(MSBuildThisFileDirectory)',str(project.parent)+'/').replace('$(MSBuildProjectDirectory)',str(project.parent))
                assert not any(token in value for token in ['$(','%(','@(']), 'Closed managed proof requires static source/import paths: '+name
                for item in value.split(';'):
                    item=item.strip()
                    if not item:continue
                    assert '%' not in item,'Escaped source paths require an evaluated recipe; this closed proof refuses them'
                    assert '**' not in item and not any(any(token in part for token in '*?[') for part in Path(item.replace('\\','/')).parts[:-1]),'Recursive/intermediate source globs require an evaluated recipe; this closed proof refuses them'
                    target=project.parent/item.replace('\\','/')
                    assert target.resolve().is_relative_to(root),'External project source/import is not part of closed proof: '+name
                    matches=list(target.parent.glob(target.name)) if any(token in item for token in '*?[') else [target]
                    for match in matches:
                        if tag in {'Import','ProjectReference'}:
                            assert match.suffix in {'.csproj','.props','.targets'}, 'Unsupported source/import XML extension requires an evaluated recipe; this closed proof refuses it'
                        add(match)
                        if tag=='ProjectReference':folder(match.parent)
    return {name:hashlib.sha256((root/name).read_bytes().replace(b'\r\n',b'\n')).hexdigest() for name in sorted(paths)}


def expected_markers(root):
    legacy = read(root / 'validation/neutral/opentap-oracle.json')['cases'] + read(root / 'validation/neutral/additional-opentap-oracle.json')['cases']
    guidance = read(root / 'spec/opentap-guidance-coverage.json')
    return {'opentap:' + row['id'] + ':' + mode for row in legacy for mode in ['nondefault', 'loaded-nondefault']} | {
        'extended-opentap:' + row['stepTypeName'] + ':' + lane + ':' + mode
        for row in guidance['openTapSteps'] for lane in ['direct', 'loaded'] for mode in ['sync', 'native']}


def artifact(root, name):
    path = Path(name)
    assert not path.is_absolute() and '..' not in path.parts and path.parts[:2] == ('validation', 'evidence'), 'Evidence path must stay within retained artifacts'
    actual = root / path
    assert actual.is_file() and not actual.is_symlink() and actual.resolve().is_relative_to((root / 'validation/evidence').resolve()), 'Unsafe/missing retained evidence'
    return actual


def validate_history(root, cells):
    history = read(root / HISTORY)
    assert history['schemaVersion'] == 1
    for identity, expected in history['cells'].items():
        assert identity in cells and value_sha(cells[identity]) == expected, 'Historical cell changed: ' + identity
    for name, expected in history['files'].items():
        assert sha(artifact(root, name)) == expected, 'Historical artifact changed: ' + name
    return history


def validate_graph(cells, history):
    successors = {}
    for new in cells.values():
        old_ids = new.get('supersedes', [])
        assert len(old_ids) == len(set(old_ids)), 'Duplicate supersession edge'
        for identity in old_ids:
            assert identity in cells and identity != new['id'], 'Unknown/self supersession'
            old = cells[identity]
            assert new['status'] == old['status'] == 'PASS'
            assert new['kind'] == old['kind'] == 'opentap-exact-and-loaded'
            assert (new['rid'], new['framework']) == (old['rid'], old['framework']), 'Incompatible supersession platform'
            edge = [identity, new['id']]
            assert new.get('frontends') == old.get('frontends') or edge == history['legacyFrontendEdge'] and identity in history['cells'] and new['id'] in history['cells'], 'Incompatible supersession frontend'
            assert set(old['caseIds']) <= set(new['caseIds']), 'Supersession loses executed cases'
            successors.setdefault(identity, []).append(new['id'])
    visiting = set(); resolved = {}
    def resolve(identity):
        assert identity in cells, 'Unknown provenance root'
        if identity in resolved: return resolved[identity]
        assert identity not in visiting, 'Supersession cycle'
        visiting.add(identity)
        children = successors.get(identity, [])
        assert len(children) <= 1, 'Ambiguous supersession'
        result = resolve(children[0]) if children else cells[identity]
        visiting.remove(identity); resolved[identity] = result
        return result
    for identity in cells: resolve(identity)
    return resolve


def validate_current(root, cell, proposed_artifacts=None):
    assert cell['kind'] == 'opentap-exact-and-loaded' and cell['status'] == 'PASS' and cell['exitCode'] == 0 and cell['expectedFailure'] is False
    assert cell['rid'] == 'linux-x64' and cell['framework'] == 'net8.0' and cell['frontends'] == ['Sync', 'NativeAsync']
    current = inputs(root)
    assert cell['sourceFileSha256'] == current, 'Current managed source roster/hash drift'
    assert cell['inputManifestSha256'] == hashlib.sha256(json.dumps(current, sort_keys=True).encode()).hexdigest()
    paths = {}
    for field in ['log', 'trx', 'runtime', 'execution']:
        paths[field] = (proposed_artifacts or {}).get(cell[field]) or artifact(root, cell[field])
        assert sha(paths[field]) == cell[field + 'Sha256'], 'Managed receipt digest mismatch: ' + field
    execution = read(paths['execution']); runtime = read(paths['runtime'])
    assert execution['command'] == cell['testCommand'] and execution['exitCode'] == 0 and execution['sourceFileSha256'] == current and execution['logSha256'] == cell['logSha256'], 'Contradictory execution receipt'
    command = execution['command']
    assert command[:3] == ['dotnet', 'test', 'dotnet/tests/InstrumentComponents.OpenTap.Tests/InstrumentComponents.OpenTap.Tests.csproj']
    assert len(command)==15 and command[3:6]==['-c','Release','--artifacts-path']
    assert command[7:]==['-p:OpenTapTestFramework=net8.0','-p:OpenTapSdkVersion=9.32.2','--logger','trx;LogFileName=plugin.trx','--logger','console;verbosity=normal','--results-directory',command[14]]
    assert Path(command[6])==Path(command[14])/'build'
    assert execution['workingDirectory']==cell['sourceRootAtExecution']
    assert execution['environmentOverrides']=={'INSTRUMENT_COMPONENTS_REPO_ROOT':cell['sourceRootAtExecution'],'INSTRUMENT_COMPONENTS_EXPECTED_RUNTIME_MAJOR':'8'}
    guidance = read(root / 'spec/opentap-guidance-coverage.json')
    assert runtime['actualRuntime'].split('.')[0] == '8' and runtime['architecture'] == 'X64' and runtime['openTapAssembly'].startswith('9.32.2.') and runtime['stepCount'] == guidance['currentStepCount']
    assert runtime.get('hardwareValidated') is False and runtime.get('nativeAotClaim') is False
    doc = ET.parse(paths['trx']).getroot(); counters = doc.find('.//{*}Counters').attrib
    assert int(counters['executed'])>0 and counters['total']==counters['executed']==counters['passed']
    assert all(counters.get(key)=='0' for key in ['failed','error','timeout','aborted','inconclusive','passedButRunAborted','notRunnable','notExecuted','disconnected','inProgress','pending'])
    results = doc.findall('.//{*}UnitTestResult')
    assert len(results) == int(counters['executed']) and all(row.attrib['outcome'] == 'Passed' for row in results)
    actual_names=[row.attrib['testName'] for row in results]
    required={'InstrumentComponents.OpenTap.Tests.OperationOracleTests.AllShippedStepsForwardExactArgumentsAndPublishExactValuesBeforeAndAfterRoundTrip(roundTrip: '+value+')' for value in ['True','False']}
    required|={'InstrumentComponents.OpenTap.Tests.ExtendedOperationOracleTests.NondefaultRequestsAndTypedResultsExecuteDirectlyAndSavedReloaded(roundTrip: '+loaded+', native: '+native+')' for loaded in ['True','False'] for native in ['True','False']}
    assert all(actual_names.count(name)==1 for name in required),'Missing/duplicated actual execution lane'
    text = '\n'.join(row.text or '' for row in doc.findall('.//{*}StdOut'))
    markers = re.findall(r'^PASS ((?:extended-opentap|opentap):[^\r\n]+)', text, re.M)
    expected = expected_markers(root)
    assert len(markers) == len(set(markers)) and set(markers) == set(cell['caseIds']) == expected, 'Missing/duplicated/foreign managed execution marker'


def validate_roots(history,index,additions,guidance):
    expected=history['provenanceRoots']
    assert {row['id']:row['executionCellIds'] for row in index['openTapSteps']}==expected['index'],'Historical OpenTAP provenance roots changed'
    assert additions['executionCellIds']==expected['additions'] and guidance['executionCellIds']==expected['guidance'],'Historical guidance provenance roots changed'
