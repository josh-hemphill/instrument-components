#!/usr/bin/env python3
"""Mutation checks for preserving historical proof while reconciling additions."""
import contextlib
import io
from pathlib import Path
import runpy

ROOT=Path(__file__).resolve().parents[1]
namespace=runpy.run_path(str(ROOT/'tools/device-extraction-index.py'))
check=namespace['check'];globals_=check.__globals__;original=globals_['read']
index=original(ROOT/'spec/device-extraction-index.json')

def rejects(label,file,mutate):
    def changed(path):
        value=original(path)
        if path==ROOT/file:mutate(value)
        return value
    globals_['read']=changed
    try:
        with contextlib.redirect_stdout(io.StringIO()):check(index)
    except AssertionError:
        return
    finally:
        globals_['read']=original
    raise AssertionError('Mutation was not rejected: '+label)

with contextlib.redirect_stdout(io.StringIO()):check(index)
rejects('lost historical step','spec/opentap-operations.json',lambda value:value['operations'].pop(0))
rejects('unindexed new step','spec/opentap-operations.json',lambda value:value['operations'].append(dict(value['operations'][-1],id='unindexed_step')))
rejects('lost new operation','spec/driver-operations.json',lambda value:value['operations'].pop())
rejects('unreconciled sdk-only scope','spec/neutral-capability-additions.json',lambda value:value['extendedSdkOperations'].pop())
rejects('missing sdk-only disposition','spec/neutral-capability-additions.json',lambda value:value.pop('extendedSdkDisposition'))
rejects('missing new oracle','validation/neutral/additional-opentap-oracle.json',lambda value:value['cases'].pop())

def remove_loaded_case(value):
    active=original(ROOT/'spec/neutral-capability-additions.json')['executionCellIds'][0]
    cell=next(c for c in value['cells'] if c['id']==active)
    cell['caseIds'].remove('opentap:rf_receiver_power:loaded-nondefault')
rejects('missing loaded execution','spec/device-execution-evidence.json',remove_loaded_case)

def drift_source(value):
    active=original(ROOT/'spec/neutral-capability-additions.json')['executionCellIds'][0]
    cell=next(c for c in value['cells'] if c['id']==active)
    cell['sourceFileSha256']['dotnet/src/InstrumentComponents.OpenTap/DeviceInstrument.cs']='0'*64
rejects('source drift despite old proof','spec/device-execution-evidence.json',drift_source)
print('PASS eight audit mutations: historical retention, exact added scope, oracle, loaded execution and source integrity')

rejects('lost plugin operation coverage','spec/opentap-guidance-coverage.json',lambda value:value['operations'].pop())
rejects('lost plugin oracle case','validation/neutral/extended-opentap-oracle.json',lambda value:value['cases'].pop())

def change_plugin_dispatch(value):
    value['openTapSteps'][0]['targetOperation']='Reset'
rejects('plugin manifest dispatch drift','spec/opentap-guidance-coverage.json',change_plugin_dispatch)

def remove_native_loaded_plugin_case(value):
    active=original(ROOT/'spec/opentap-guidance-coverage.json')['executionCellIds'][0]
    cell=next(c for c in value['cells']if c['id']==active)
    cell['caseIds'].remove('extended-opentap:OscilloscopeCaptureWaveformStep:loaded:native')
rejects('missing native loaded plugin execution','spec/device-execution-evidence.json',remove_native_loaded_plugin_case)
print('PASS four plugin audit mutations: complete SDK map, independent oracle, exact dispatch and native saved execution')

rejects('missing extended contract path','spec/neutral-capability-additions.json',lambda value:value['extendedSdkContractFiles'].pop())
rejects('duplicate extended contract path','spec/neutral-capability-additions.json',lambda value:value['extendedSdkContractFiles'].append(value['extendedSdkContractFiles'][0]))
rejects('unsafe extended contract path','spec/neutral-capability-additions.json',lambda value:value['extendedSdkContractFiles'].append('../outside.md'))
print('PASS three SDK contract provenance mutations')

rejects('lost procedure oracle case','validation/neutral/procedure-opentap-oracle.json',lambda value:value['cases'].pop())
rejects('changed procedure oracle digest','spec/opentap-guidance-coverage.json',lambda value:value.update(procedureOracleSha256='0'*64))
def remove_procedure_native(value):
    active=original(ROOT/'spec/opentap-guidance-coverage.json')['executionCellIds'][0]
    cell=next(c for c in value['cells'] if c['id']==active)
    cell['caseIds'].remove('extended-opentap:SpectrumAnalyzerFetchCompletedTimeTraceStep:loaded:native')
rejects('missing saved native time trace','spec/device-execution-evidence.json',remove_procedure_native)
print('PASS three procedure oracle and execution provenance mutations')
