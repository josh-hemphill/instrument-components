#!/usr/bin/env python3
"""Reject capability-preflight drift in an isolated copy, never edit live source."""
import copy
import json
from pathlib import Path
import shutil
import subprocess
import tempfile

ROOT = Path(__file__).resolve().parents[1]
with tempfile.TemporaryDirectory(prefix='opentap-manifest-') as temp:
    root = Path(temp)
    (root / 'tools').mkdir()
    (root / 'spec').mkdir()
    shutil.copy2(ROOT / 'tools/validate-opentap-operations.ts', root / 'tools/validate-opentap-operations.ts')
    for name in ['opentap-operations.schema.json', 'driver-operations.json']:
        shutil.copy2(ROOT / 'spec' / name, root / 'spec' / name)
    original = json.loads((ROOT / 'spec/opentap-operations.json').read_text())

    def run(value):
        (root / 'spec/opentap-operations.json').write_text(json.dumps(value))
        return subprocess.run(['node', str(root / 'tools/validate-opentap-operations.ts')], capture_output=True, text=True)

    positive = run(original)
    assert positive.returncode == 0, positive.stderr
    for name, mutate in [
        ('empty unit', lambda v: next(o for o in v['operations'] if o.get('parameters'))['parameters'][0].update(unit='')),
        ('missing preflight', lambda v: v['operations'][0].pop('requiredOperations')),
        ('wrong preflight', lambda v: v['operations'][0].update(requiredOperations=['Reset'])),
        ('partial composite', lambda v: v['operations'][1].update(requiredOperations=['Shutdown'])),
        ('unknown operation', lambda v: v['operations'][0].update(requiredOperations=['Nonexistent'])),
        ('duplicate operation', lambda v: v['operations'][0].update(requiredOperations=['QueryIdentity', 'QueryIdentity'])),
    ]:
        changed = copy.deepcopy(original)
        mutate(changed)
        assert run(changed).returncode != 0, 'Accepted ' + name
print('PASS original manifest and six parameter/preflight mutations')
