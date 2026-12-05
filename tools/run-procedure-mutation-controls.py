#!/usr/bin/env python3
"""Run explicit behavioral negative controls in a disposable source copy.

Each identical selector must first pass on the unmodified copy. A mutation is
detected only after compilation and the specified runtime assertion fails.
Compiler errors, watchdogs and unrelated failures are not successful controls.
The live checkout is read-only to this tool; receipts retain hashes and diffs.
"""
import argparse
import difflib
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ['repository', 'plan', 'output', 'target']:
        parser.add_argument('--' + name, required=True, type=Path)
    parser.add_argument('--config', type=Path)
    args = parser.parse_args()
    repo, out = args.repository.resolve(), args.output.resolve()
    if out == repo or repo in out.parents or out in repo.parents:
        raise ValueError('Output must be outside the checkout')
    if out.exists() and any(out.iterdir()):
        raise ValueError('Empty output required')
    plan = json.loads(args.plan.read_text())
    target_cache = args.target.resolve()
    if target_cache == repo or repo in target_cache.parents or target_cache == out or target_cache in out.parents or out in target_cache.parents or (target_cache.exists() and any(target_cache.iterdir())):
        raise ValueError('A fresh empty mutation-only Cargo target outside the checkout is required')
    target_cache.mkdir(parents=True, exist_ok=True)
    out.mkdir(parents=True, exist_ok=True)
    source = out / 'source'; source.mkdir()
    names = subprocess.check_output(['git', 'ls-files', '-z'], cwd=repo).decode().split('\0')
    identity = {}
    for name in filter(None, names):
        path = repo / name
        if path.is_symlink() or not path.is_file():
            raise ValueError('Tracked ordinary source file required: ' + name)
        target = source / name; target.parent.mkdir(parents=True, exist_ok=True); shutil.copy2(path, target); os.utime(target, None)
        identity[name] = sha(path)
    env = dict(os.environ, CARGO_TARGET_DIR=str(args.target.resolve()), CARGO_TERM_COLOR='never', RUST_BACKTRACE='0')
    rows = []
    receipt = dict(sourceHead=subprocess.check_output(['git', 'rev-parse', 'HEAD'], cwd=repo, text=True).strip(),
                   sourceDirty=bool(subprocess.check_output(['git', 'status', '--porcelain'], cwd=repo, text=True).strip()),
                   sourceFiles=identity, planSha256=sha(args.plan), runnerSha256=sha(Path(__file__)), controls=rows,
                   freshIsolatedCargoTarget=True, physicalHardwareEvidence=False)
    def run(label, command):
        log = out / (label + '.log')
        command = command[:1] + (['--config', str(args.config.resolve())] if args.config else []) + command[1:]
        with log.open('w', encoding='utf-8') as stream:
            completed = subprocess.run(command, cwd=source, env=env, stdout=stream, stderr=subprocess.STDOUT, timeout=240)
        return dict(command=command, exitCode=completed.returncode, log=log.name, logSha256=sha(log)), log.read_text()
    try:
        for control in plan['controls']:
            label, file = control['id'], source / control['file']
            original_bytes = file.read_bytes()
            original = original_bytes.decode().replace("\r\n", "\n")
            if original.count(control['before']) != 1:
                raise ValueError('Mutation needs one exact site: ' + label)
            baseline, log = run(label + '-baseline', control['command'])
            if baseline['exitCode'] != 0 or any(w not in log for w in control['baselineWitnesses']):
                raise ValueError('Baseline not demonstrated: ' + label)
            mutated = original.replace(control['before'], control['after'], 1)
            patch = out / (label + '.patch')
            patch.write_text(''.join(difflib.unified_diff(original.splitlines(True), mutated.splitlines(True), fromfile='a/' + control['file'], tofile='b/' + control['file'])))
            file.write_text(mutated)
            try:
                mutant, log = run(label + '-mutant', control['command'])
                detected = mutant['exitCode'] != 0 and 'Finished `test`' in log and 'panicked at' in log and not re.search(r'error\[E\d+\]', log) and all(w in log for w in control['mutantWitnesses'])
                rows.append(dict(id=label, baseline=baseline, mutant=mutant, patch=patch.name, patchSha256=sha(patch), detected=detected))
                if not detected:
                    raise ValueError('Mutant lacks the required behavioral witness: ' + label)
            finally:
                file.write_bytes(original_bytes)
            print('PASS isolated mutation control: ' + label, flush=True)
        receipt['allDetected'] = len(rows) == len(plan['controls']) and all(r['detected'] for r in rows)
    finally:
        (out / 'execution.json').write_text(json.dumps(receipt, indent=2) + '\n')
        # Rebuildable source copy only. Retain the bound inputs, patch and logs.
        shutil.rmtree(source)
        shutil.rmtree(target_cache)


if __name__ == '__main__':
    main()
