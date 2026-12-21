#!/usr/bin/env python3
"""Root recovery source/job/artifact trust boundaries and offline tests; no remote writes."""
from contextlib import redirect_stderr
import copy
import hashlib
import io
import json
import os
from pathlib import Path
import runpy
import shutil
import stat
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch
from urllib.parse import parse_qs, urlsplit
import zipfile

ROOT = Path(__file__).resolve().parents[1]
HELPER = ROOT / 'tools/recover-root-release.py'
RELEASE_ASSETS = ROOT / 'tools/release-assets.py'
MODULE = runpy.run_path(str(HELPER))


def sha_bytes(data):
    return hashlib.sha256(data).hexdigest()


class RootRecoveryTests(unittest.TestCase):
    def setUp(self):
        self.repo = 'example/instrument-components'
        self.source = 'a' * 40
        self.tag = 'v0.4.0-alpha.4'
        self.run = dict(
            id=123,
            repository=dict(full_name=self.repo),
            event='push',
            path='.github/workflows/release.yml',
            head_sha=self.source,
            head_branch=self.tag,
            status='completed',
            conclusion='failure',
        )
        self.jobs = json.loads((ROOT / 'validation/root-packages/recovery-producer-jobs.json').read_text(encoding='utf-8'))['jobs']
        names = [
            'opentap-package',
            'opentap-release-proof',
            'driver-sdk-ubuntu-latest-net8.0',
            'driver-sdk-ubuntu-latest-net10.0',
            'driver-sdk-windows-latest-net8.0',
            'driver-sdk-windows-latest-net10.0',
        ]
        self.artifacts = [
            dict(id=i + 1, name=n, expired=False, digest='sha256:' + 'b' * 64, workflow_run=dict(id=123, head_sha=self.source))
            for i, n in enumerate(names)
        ]

    def validate(self, run_id=123):
        return MODULE['validate_producer'](self.run, self.jobs, self.artifacts, repository=self.repo, source=self.source, tag=self.tag, run_id=run_id)

    def test_actual_partial_failure_shape_is_recoverable(self):
        self.assertEqual(len(self.jobs), 40)
        self.assertEqual(len(self.validate()), 6)
        for job in self.jobs:
            if job['name'].startswith('Public root packages'):
                job['conclusion'] = 'timed_out'
        self.assertEqual(len(self.validate()), 6)

    def test_each_required_and_skipped_job_is_enforced(self):
        for job in self.jobs:
            if job['conclusion'] == 'success':
                with self.subTest(required=job['name']):
                    job['conclusion'] = 'failure'
                    with self.assertRaises(ValueError):
                        self.validate()
                    job['conclusion'] = 'success'
            elif job['name'] in {
                'CI gate / Sibling source SDK ${{ matrix.os }} / ${{ matrix.framework }}',
                'recovery-inputs',
                'Recover immutable SDK release assets',
                'Recover public root (${{ matrix.os }}, ${{ matrix.framework }})',
                'Recover original OpenTAP release asset',
            }:
                with self.subTest(skipped=job['name']):
                    job['conclusion'] = 'success'
                    with self.assertRaises(ValueError):
                        self.validate()
                    job['conclusion'] = 'skipped'
        # Missing job (< 40), duplicate job, running individual job, and invalid deferred conclusion each rejected.
        original = copy.deepcopy(self.jobs)
        for change in ['missing', 'duplicate', 'running', 'deferred-neutral']:
            with self.subTest(change=change):
                self.jobs = copy.deepcopy(original)
                if change == 'missing':
                    self.jobs.pop(0)
                elif change == 'duplicate':
                    self.jobs[0] = copy.deepcopy(self.jobs[1])
                elif change == 'deferred-neutral':
                    for job in self.jobs:
                        if job['name'] == 'GitHub Release':
                            job['conclusion'] = 'neutral'
                else:
                    self.jobs[0]['status'] = 'in_progress'
                with self.assertRaises(ValueError):
                    self.validate()
        self.jobs = original

    def test_wrong_source_event_and_repository_rejected(self):
        for key, value in [
            ('head_sha', 'c' * 40),
            ('head_branch', 'different-tag'),
            ('path', '.github/workflows/driver-sdk-preview.yml'),
            ('event', 'pull_request'),
            ('status', 'in_progress'),
            ('id', 999),
            ('id', True),
        ]:
            original = self.run[key]
            self.run[key] = value
            with self.subTest(key=key, value=value):
                with self.assertRaises(ValueError):
                    self.validate()
            self.run[key] = original
        self.run['repository']['full_name'] = 'different/repository'
        with self.assertRaises(ValueError):
            self.validate()
        self.run['repository'] = None
        with self.assertRaises(ValueError):
            self.validate()

    def test_missing_ambiguous_or_wrong_artifact_rejected(self):
        original = copy.deepcopy(self.artifacts)
        for change in ['missing', 'duplicate', 'source', 'run', 'digest', 'expired', 'expired-null', 'wf-non-dict', 'wf-id-bool', 'art-id-bool', 'art-id-str']:
            self.artifacts = copy.deepcopy(original)
            orig_run_id = self.run['id']
            if change == 'missing':
                self.artifacts.pop()
            elif change == 'duplicate':
                self.artifacts.append(copy.deepcopy(self.artifacts[0]))
            elif change == 'source':
                self.artifacts[0]['workflow_run']['head_sha'] = 'c' * 40
            elif change == 'run':
                self.artifacts[0]['workflow_run']['id'] = 999
            elif change == 'digest':
                self.artifacts[0]['digest'] = 'invalid'
            elif change == 'expired-null':
                self.artifacts[0]['expired'] = None
            elif change == 'wf-non-dict':
                self.artifacts[0]['workflow_run'] = 'not-a-dict'
            elif change == 'wf-id-bool':
                self.run['id'] = 1
                for art in self.artifacts:
                    art['workflow_run']['id'] = 1
                self.artifacts[0]['workflow_run']['id'] = True
            elif change == 'art-id-bool':
                self.artifacts[0]['id'] = True
            elif change == 'art-id-str':
                self.artifacts[0]['id'] = '1'
            else:
                self.artifacts[0]['expired'] = True
            with self.subTest(change=change):
                with self.assertRaises(ValueError):
                    self.validate(run_id=self.run['id'])
            self.run['id'] = orig_run_id

    def test_archive_path_escape_and_symlink_rejected_before_writes(self):
        with tempfile.TemporaryDirectory() as directory:
            base = Path(directory)
            archive = base / 'bad.zip'
            with zipfile.ZipFile(archive, 'w') as z:
                z.writestr('../escape', 'not a release artifact')
            with self.assertRaises(ValueError):
                MODULE['extract_checked'](archive, base / 'output')
            self.assertFalse((base / 'escape').exists())

            sym_archive = base / 'symlink.zip'
            with zipfile.ZipFile(sym_archive, 'w') as z:
                info = zipfile.ZipInfo('link')
                info.external_attr = (stat.S_IFLNK | 0o777) << 16
                z.writestr(info, b'/etc/passwd')
            with self.assertRaisesRegex(ValueError, 'Unsupported recovery archive member mode'):
                MODULE['extract_checked'](sym_archive, base / 'out-sym')

            dup_archive = base / 'dup-norm.zip'
            with zipfile.ZipFile(dup_archive, 'w') as z:
                z.writestr('proof.json', b'{"first":true}')
                z.writestr('./proof.json', b'{"second":true}')
            with self.assertRaisesRegex(ValueError, 'Duplicate recovery archive member'):
                MODULE['extract_checked'](dup_archive, base / 'out-dup')
            self.assertFalse((base / 'out-dup/proof.json').exists())

            case_archive = base / 'dup-case.zip'
            with zipfile.ZipFile(case_archive, 'w') as z:
                z.writestr('proof.json', b'{"first":true}')
                z.writestr('PROOF.JSON', b'{"second":true}')
            with self.assertRaisesRegex(ValueError, 'Duplicate recovery archive member'):
                MODULE['extract_checked'](case_archive, base / 'out-case')
            self.assertFalse((base / 'out-case/proof.json').exists())


class EndToEndRootRecoveryTests(unittest.TestCase):
    def setUp(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        self.base = Path(scratch.name)
        self.real_run = subprocess.run
        self.repo_name = 'example/instrument-components'
        self.git_env = dict(os.environ, GIT_CONFIG_NOSYSTEM='1', GIT_CONFIG_GLOBAL=os.devnull)
        self.jobs = json.loads((ROOT / 'validation/root-packages/recovery-producer-jobs.json').read_text(encoding='utf-8'))['jobs']

    def git(self, cwd, *args):
        return subprocess.check_output(
            ['git', '-c', 'commit.gpgsign=false', '-c', 'tag.gpgsign=false', *map(str, args)],
            cwd=cwd,
            env=self.git_env,
            text=True,
            stderr=subprocess.PIPE,
        ).strip()

    def setup_repo(self, *, tag, version, label=None):
        suffix = label or tag
        remote = self.base / f'remote-{suffix}.git'
        seed = self.base / f'seed-{suffix}'
        checkout = self.base / f'checkout-{suffix}'
        self.git(self.base, 'init', '--bare', remote)
        self.git(self.base, 'init', seed)
        self.git(seed, 'config', 'user.name', 'Recovery Test')
        self.git(seed, 'config', 'user.email', 'recovery@example.invalid')
        (seed / 'tools/driver-tools').mkdir(parents=True)
        shutil.copy2(HELPER, seed / 'tools/recover-root-release.py')
        shutil.copy2(RELEASE_ASSETS, seed / 'tools/release-assets.py')
        (seed / 'tools/validate-root-packages.py').write_text('# stub\n', encoding='utf-8')
        (seed / 'Cargo.toml').write_text(f'[workspace.package]\nversion = "{version}"\n', encoding='utf-8')
        self.git(seed, 'add', '.')
        self.git(seed, 'commit', '-m', 'seed')
        commit = self.git(seed, 'rev-parse', 'HEAD')
        self.git(seed, 'tag', '-a', tag, '-m', 'root tag')
        self.git(seed, 'push', remote, 'HEAD:refs/heads/latest', f'refs/tags/{tag}')
        self.git(remote, 'symbolic-ref', 'HEAD', 'refs/heads/latest')
        self.git(self.base, 'clone', '--no-tags', remote, checkout)
        self.last_remote = remote
        self.last_seed = seed
        return checkout, commit

    def build_artifacts(self, *, version, extra_tap_member=None, extra_tap_members=None, extra_proof_members=None, empty_phases=False, phases_override=None, nested_tap=False, missing_dll=False, drop_inventory_dll=False):
        tap_name = f'InstrumentComponents.OpenTap.{version}.TapPackage'
        required_dlls = {
            'InstrumentComponents.OpenTap.dll': b'opentap-plugin-dll-bytes',
            'InstrumentComponents.dll': b'facade-dll-bytes',
            'InstrumentComponents.Abstractions.dll': b'abstractions-dll-bytes',
            'InstrumentComponents.Runtime.dll': b'runtime-dll-bytes',
            'InstrumentComponents.Workflows.dll': b'workflows-dll-bytes',
        }
        tap_buf = io.BytesIO()
        with zipfile.ZipFile(tap_buf, 'w') as tz:
            tz.writestr('Packages/InstrumentComponents.OpenTap/package.xml', f'<Package Version="{version}"/>'.encode('utf-8'))
            for dll_name, dll_bytes in required_dlls.items():
                if (missing_dll or drop_inventory_dll) and dll_name == 'InstrumentComponents.OpenTap.dll':
                    continue
                tz.writestr(dll_name, dll_bytes)
            if extra_tap_member is not None:
                tz.writestr(*extra_tap_member)
            for member in extra_tap_members or []:
                tz.writestr(*member)
        tap_bytes = tap_buf.getvalue()
        tap_zip_buf = io.BytesIO()
        with zipfile.ZipFile(tap_zip_buf, 'w') as pz:
            pz.writestr(('sub/' + tap_name) if nested_tap else tap_name, tap_bytes)
        log_bytes = b'PASS tap install\n'
        inventory = {
            dll_name: sha_bytes(dll_bytes)
            for dll_name, dll_bytes in required_dlls.items()
            if not (drop_inventory_dll and dll_name == 'InstrumentComponents.OpenTap.dll')
        }
        proof_json = json.dumps(dict(
            packageSha256=sha_bytes(tap_bytes),
            hardwareValidated=False,
            nativeAotClaim=False,
            installedDllSha256=inventory,
        )).encode('utf-8')
        if phases_override is not None:
            phases = phases_override
        elif empty_phases:
            phases = []
        else:
            phases = [dict(name='install', exitCode=0, log='install.log', sha256=sha_bytes(log_bytes))]
        exec_json = json.dumps(phases).encode('utf-8')
        proof_zip_buf = io.BytesIO()
        with zipfile.ZipFile(proof_zip_buf, 'w') as iz:
            iz.writestr('proof.json', proof_json)
            iz.writestr('execution.json', exec_json)
            iz.writestr('install.log', log_bytes)
            for member in extra_proof_members or []:
                iz.writestr(*member)
        sdk_zip_buf = io.BytesIO()
        with zipfile.ZipFile(sdk_zip_buf, 'w') as sz:
            sz.writestr('packages.json', b'[]')
        zips = {
            'opentap-package': tap_zip_buf.getvalue(),
            'opentap-release-proof': proof_zip_buf.getvalue(),
        }
        for os_name in ['ubuntu-latest', 'windows-latest']:
            for tfm in ['net8.0', 'net10.0']:
                zips[f'driver-sdk-{os_name}-{tfm}'] = sdk_zip_buf.getvalue()
        return zips, tap_name, tap_bytes

    def run_recovery(
        self,
        *,
        checkout,
        commit,
        tag,
        mode,
        zips,
        out,
        framework=None,
        stable_candidate=False,
        manifest=None,
        remote_page_override=None,
        total_artifacts_override=None,
        download_override=None,
        default_branch='latest',
    ):
        run_obj = dict(
            id=601,
            repository=dict(full_name=self.repo_name),
            event='push',
            path='.github/workflows/release.yml',
            head_sha=commit,
            head_branch=tag,
            status='completed',
            conclusion='failure',
        )
        artifacts = [
            dict(id=800 + i, name=name, expired=False, digest='sha256:' + sha_bytes(data), workflow_run=dict(id=601, head_sha=commit))
            for i, (name, data) in enumerate(zips.items())
        ]
        by_id = {800 + i: data for i, data in enumerate(zips.values())}
        remote_releases = {}
        gh_calls = []
        self.last_gh_calls = gh_calls

        def fake_run(args, **kwargs):
            cmd = [str(x) for x in args]
            if cmd[0] == 'git':
                merged_env = dict(kwargs.get('env') or os.environ)
                merged_env.update(self.git_env)
                return self.real_run(cmd, **{**kwargs, 'env': merged_env})
            if cmd[0] == sys.executable and len(cmd) >= 3 and cmd[1:3] == ['-m', 'pip']:
                return subprocess.CompletedProcess(cmd, 0, '', '')
            if cmd[0] == sys.executable and len(cmd) >= 2 and Path(cmd[1]).name == 'validate-root-packages.py':
                pub_out = Path(cmd[cmd.index('--output') + 1])
                pub_out.mkdir(parents=True, exist_ok=True)
                pub_proof = dict(
                    sourceCommit=commit,
                    helperSourceCommit=commit,
                    sourceDirty=False,
                    helperSourceDirty=False,
                    mode='fresh-public-registry',
                    framework=cmd[cmd.index('--framework') + 1],
                    hardwareValidated=False,
                )
                (pub_out / 'proof.json').write_text(json.dumps(pub_proof), encoding='utf-8')
                if kwargs.get('stdout') is not None and hasattr(kwargs['stdout'], 'write'):
                    kwargs['stdout'].write('PASS simulated public root\n')
                return subprocess.CompletedProcess(cmd, 0, '', '')
            if cmd[0] == sys.executable and len(cmd) >= 2 and Path(cmd[1]).name == 'release-assets.py':
                old_cwd = Path.cwd()
                old_argv = sys.argv
                buf = io.StringIO()
                code = 0
                try:
                    os.chdir(kwargs['cwd'])
                    sys.argv = cmd[1:]
                    runpy.run_path(cmd[1], run_name='__main__')
                except SystemExit as exc:
                    code = exc.code if isinstance(exc.code, int) else 1
                except Exception as exc:
                    buf.write(f'{type(exc).__name__}: {exc}\n')
                    code = 1
                finally:
                    os.chdir(old_cwd)
                    sys.argv = old_argv
                if kwargs.get('stdout') is not None and hasattr(kwargs['stdout'], 'write'):
                    kwargs['stdout'].write(buf.getvalue())
                return subprocess.CompletedProcess(cmd, code, buf.getvalue(), '')
            self.assertEqual(cmd[0], 'gh')
            gh_calls.append(cmd)
            if cmd[1] == 'api':
                path = cmd[2]
                if path == f'repos/{self.repo_name}':
                    return subprocess.CompletedProcess(cmd, 0, json.dumps(dict(default_branch=default_branch)), '')
                if path == f'repos/{self.repo_name}/actions/runs/601':
                    return subprocess.CompletedProcess(cmd, 0, json.dumps(run_obj), '')
                if path.startswith(f'repos/{self.repo_name}/actions/runs/601/jobs'):
                    page_num = int(parse_qs(urlsplit(path).query)['page'][0])
                    mid = len(self.jobs) // 2
                    batch = self.jobs[:mid] if page_num == 1 else (self.jobs[mid:] if page_num == 2 else [])
                    return subprocess.CompletedProcess(cmd, 0, json.dumps(dict(total_count=len(self.jobs), jobs=batch)), '')
                if path.startswith(f'repos/{self.repo_name}/actions/runs/601/artifacts'):
                    total = total_artifacts_override if total_artifacts_override is not None else len(artifacts)
                    page_num = int(parse_qs(urlsplit(path).query)['page'][0])
                    mid = len(artifacts) // 2
                    batch = artifacts[:mid] if page_num == 1 else (artifacts[mid:] if page_num == 2 else [])
                    return subprocess.CompletedProcess(cmd, 0, json.dumps(dict(total_count=total, artifacts=batch)), '')
                if path.startswith(f'repos/{self.repo_name}/actions/artifacts/') and path.endswith('/zip'):
                    aid = int(path.split('/')[-2])
                    kwargs['stdout'].write(by_id[aid])
                    return subprocess.CompletedProcess(cmd, 0, b'', b'')
                if path == f'repos/{self.repo_name}/releases/tags/{tag}':
                    if tag not in remote_releases:
                        return subprocess.CompletedProcess(cmd, 1, '', 'gh: Not Found (HTTP 404)')
                    page = copy.deepcopy(remote_releases[tag])
                    page.pop('_bytes', None)
                    if remote_page_override is not None:
                        page.update(remote_page_override)
                    return subprocess.CompletedProcess(cmd, 0, json.dumps(page), '')
                raise AssertionError('Unexpected gh api path: ' + path)
            if cmd[1:3] == ['repo', 'view']:
                return subprocess.CompletedProcess(cmd, 0, self.repo_name + '\n', '')
            if cmd[1:3] == ['release', 'view']:
                if tag not in remote_releases:
                    return subprocess.CompletedProcess(cmd, 1, '', 'not found')
                rel = remote_releases[tag]
                return subprocess.CompletedProcess(
                    cmd,
                    0,
                    json.dumps(dict(tagName=rel['tag_name'], isPrerelease=rel['prerelease'], isDraft=rel['draft'], assets=[dict(name=a['name']) for a in rel['assets']])),
                    '',
                )
            if cmd[1:3] == ['release', 'create']:
                remote_releases[tag] = dict(
                    tag_name=tag,
                    prerelease='--prerelease' in cmd,
                    draft=False,
                    html_url=f'https://github.com/{self.repo_name}/releases/tag/{tag}',
                    assets=[],
                    _bytes={},
                )
                return subprocess.CompletedProcess(cmd, 0, '', '')
            if cmd[1:3] == ['release', 'upload']:
                upload_path = Path(cmd[4])
                rel = remote_releases[tag]
                rel['assets'].append(dict(name=upload_path.name))
                rel['_bytes'][upload_path.name] = upload_path.read_bytes()
                return subprocess.CompletedProcess(cmd, 0, '', '')
            if cmd[1:3] == ['release', 'download']:
                pattern = cmd[cmd.index('--pattern') + 1]
                target_dir = Path(cmd[cmd.index('--dir') + 1])
                data = download_override[pattern] if download_override and pattern in download_override else remote_releases[tag]['_bytes'][pattern]
                (target_dir / pattern).write_bytes(data)
                return subprocess.CompletedProcess(cmd, 0, '', '')
            raise AssertionError('Unexpected gh command: ' + str(cmd))

        argv = [
            str(checkout / 'tools/recover-root-release.py'),
            '--mode', mode,
            '--tag', tag,
            '--source', commit,
            '--producer-run-id', '601',
            '--output', str(out),
        ]
        if framework is not None:
            argv.extend(['--framework', framework])
        if stable_candidate:
            argv.append('--stable-candidate')
        if manifest is not None:
            argv.extend(['--stable-manifest', str(manifest)])
        with patch.dict(os.environ, {'GITHUB_REPOSITORY': self.repo_name, 'GITHUB_RUN_ID': '902', 'GITHUB_ACTOR': 'tester'}), \
             patch.object(subprocess, 'run', fake_run), \
             patch.object(sys, 'argv', argv):
            runpy.run_path(str(checkout / 'tools/recover-root-release.py'), run_name='__main__')

    def test_preview_and_stable_qualify_and_assets(self):
        for tag, version, stable, tfm in [
            ('v0.4.0-alpha.4', '0.4.0-alpha.4', False, 'net8.0'),
            ('v0.4.0-alpha.4', '0.4.0-alpha.4', False, 'net10.0'),
            ('v0.4.0', '0.4.0', True, 'net8.0'),
            ('v0.4.0', '0.4.0', True, 'net10.0'),
        ]:
            with self.subTest(tag=tag, stable=stable, framework=tfm):
                checkout, commit = self.setup_repo(tag=tag, version=version, label=f'{tag}-{tfm}')
                zips, tap_name, tap_bytes = self.build_artifacts(version=version)
                out_q = self.base / f'qualify-{tag}-{tfm}'
                if stable and tfm == 'net8.0':
                    out_q.mkdir()  # Existing empty output directory is accepted.
                self.run_recovery(checkout=checkout, commit=commit, tag=tag, mode='qualify', zips=zips, out=out_q, framework=tfm, stable_candidate=stable)
                q_proof = json.loads((out_q / 'root-recovery.json').read_text(encoding='utf-8'))
                self.assertEqual(q_proof['stage'], 'published-root-consumers-qualified')
                self.assertEqual(q_proof['channel'], 'stable' if stable else 'preview')
                self.assertEqual(q_proof['framework'], tfm)
                self.assertIs(q_proof['hardwareValidated'], False)
                self.assertNotIn('stableManifestSha256', q_proof)
                self.assertEqual(q_proof['publicProofSha256'], sha_bytes((out_q / 'public-root/proof.json').read_bytes()))
                expected_sdk_dir = f'driver-sdk-{"windows-latest" if os.name == "nt" else "ubuntu-latest"}-{tfm}'
                self.assertTrue((out_q / expected_sdk_dir).is_dir())
                self.assertFalse((out_q / 'payload').exists())

                if tfm == 'net8.0':
                    manifest = None
                    if stable:
                        manifest = self.base / f'root-approved-{tag}.json'
                        manifest.write_text(json.dumps(dict(tag=tag, sourceCommit=commit, assets={tap_name: sha_bytes(tap_bytes)})), encoding='utf-8')
                    out_a = self.base / f'assets-{tag}'
                    self.run_recovery(checkout=checkout, commit=commit, tag=tag, mode='assets', zips=zips, out=out_a, manifest=manifest)
                    a_proof = json.loads((out_a / 'root-recovery.json').read_text(encoding='utf-8'))
                    self.assertEqual(a_proof['stage'], 'original-tap-published-and-identity-verified')
                    self.assertEqual(a_proof['channel'], 'stable' if stable else 'preview')
                    self.assertIs(a_proof['hardwareValidated'], False)
                    if stable:
                        self.assertEqual(a_proof['stableManifestSha256'], sha_bytes(manifest.read_bytes()))
                    else:
                        self.assertNotIn('stableManifestSha256', a_proof)
                    self.assertEqual(a_proof['assetSha256'], sha_bytes(tap_bytes))
                    self.assertFalse((out_a / 'payload').exists())
                self.assertEqual(len(self.git(checkout, 'worktree', 'list').splitlines()), 1)

    def test_remote_default_branch_refreshed_for_ancestry(self):
        tag, version = 'v0.4.0', '0.4.0'
        checkout, commit1 = self.setup_repo(tag=tag, version=version, label='ancestry')
        remote, seed = self.last_remote, self.last_seed

        # Advance remote default branch with a newer commit unseen by checkout's stale origin/latest.
        tag2, version2 = 'v0.4.1', '0.4.1'
        (seed / 'Cargo.toml').write_text(f'[workspace.package]\nversion = "{version2}"\n', encoding='utf-8')
        self.git(seed, 'add', 'Cargo.toml')
        self.git(seed, 'commit', '-m', 'advance default branch')
        commit2 = self.git(seed, 'rev-parse', 'HEAD')
        self.git(seed, 'tag', '-a', tag2, '-m', 'newer root tag')
        self.git(seed, 'push', remote, 'HEAD:refs/heads/latest', f'refs/tags/{tag2}')
        zips2, tap2, tap_bytes2 = self.build_artifacts(version=version2)
        manifest2 = self.base / 'approved-root-adv.json'
        manifest2.write_text(json.dumps(dict(tag=tag2, sourceCommit=commit2, assets={tap2: sha_bytes(tap_bytes2)})), encoding='utf-8')
        out_adv = self.base / 'out-root-adv'
        self.run_recovery(checkout=checkout, commit=commit2, tag=tag2, mode='assets', zips=zips2, out=out_adv, manifest=manifest2)
        self.assertEqual(json.loads((out_adv / 'root-recovery.json').read_text(encoding='utf-8'))['sourceCommit'], commit2)
        self.assertEqual(len(self.git(checkout, 'worktree', 'list').splitlines()), 1)

        # Replace remote default branch with an unrelated history so commit1 (still in stale origin/latest) is rejected.
        orphan = self.base / 'orphan-root-seed'
        self.git(self.base, 'init', orphan)
        self.git(orphan, 'config', 'user.name', 'Recovery Test')
        self.git(orphan, 'config', 'user.email', 'recovery@example.invalid')
        (orphan / 'README.md').write_text('new root\n', encoding='utf-8')
        self.git(orphan, 'add', 'README.md')
        self.git(orphan, 'commit', '-m', 'unrelated default branch')
        self.git(orphan, 'push', '--force', remote, 'HEAD:refs/heads/latest')
        zips1, tap1, tap_bytes1 = self.build_artifacts(version=version)
        manifest1 = self.base / 'approved-root-stale.json'
        manifest1.write_text(json.dumps(dict(tag=tag, sourceCommit=commit1, assets={tap1: sha_bytes(tap_bytes1)})), encoding='utf-8')
        out_stale = self.base / 'out-root-stale'
        with self.assertRaises(subprocess.CalledProcessError):
            self.run_recovery(checkout=checkout, commit=commit1, tag=tag, mode='assets', zips=zips1, out=out_stale, manifest=manifest1)
        self.assertFalse((out_stale / 'publish-assets.log').exists())
        self.assertFalse(any(c[1:3] in (['release', 'create'], ['release', 'upload']) for c in self.last_gh_calls))
        self.assertEqual(len(self.git(checkout, 'worktree', 'list').splitlines()), 1)

    def test_mode_and_channel_negative_controls(self):
        tag, version = 'v0.4.0', '0.4.0'
        checkout, commit = self.setup_repo(tag=tag, version=version)
        zips, tap_name, tap_bytes = self.build_artifacts(version=version)
        manifest = self.base / 'approved-root.json'
        manifest.write_text(json.dumps(dict(tag=tag, sourceCommit=commit, assets={tap_name: sha_bytes(tap_bytes)})), encoding='utf-8')

        # Stable assets without manifest fails.
        with self.assertRaisesRegex(ValueError, 'Expected root preview tag'):
            self.run_recovery(checkout=checkout, commit=commit, tag=tag, mode='assets', zips=zips, out=self.base / 'neg-1')
        # Stable assets with --stable-candidate instead of --stable-manifest fails.
        with self.assertRaisesRegex(ValueError, 'requires --stable-manifest'):
            self.run_recovery(checkout=checkout, commit=commit, tag=tag, mode='assets', zips=zips, out=self.base / 'neg-2', stable_candidate=True)
        # Qualify with --stable-manifest fails.
        with self.assertRaisesRegex(ValueError, 'uses --stable-candidate'):
            self.run_recovery(checkout=checkout, commit=commit, tag=tag, mode='qualify', zips=zips, out=self.base / 'neg-3', framework='net8.0', manifest=manifest)
        # Assets with --framework fails.
        with self.assertRaisesRegex(ValueError, 'does not accept --framework'):
            self.run_recovery(checkout=checkout, commit=commit, tag=tag, mode='assets', zips=zips, out=self.base / 'neg-4', framework='net8.0', manifest=manifest)
        # Stable qualify without --stable-candidate fails.
        with self.assertRaisesRegex(ValueError, 'Expected root preview tag'):
            self.run_recovery(checkout=checkout, commit=commit, tag=tag, mode='qualify', zips=zips, out=self.base / 'neg-5', framework='net8.0')
        # Empty execution phases rejected.
        empty_zips, _, _ = self.build_artifacts(version=version, empty_phases=True)
        with self.assertRaisesRegex(ValueError, 'lifecycle proof missing'):
            self.run_recovery(checkout=checkout, commit=commit, tag=tag, mode='assets', zips=empty_zips, out=self.base / 'neg-empty', manifest=manifest)
        # VISA member in TapPackage rejected.
        visa_zips, _, _ = self.build_artifacts(version=version, extra_tap_member=('Packages/InstrumentComponents.Visa.dll', b'bad'))
        with self.assertRaisesRegex(ValueError, 'Unexpected TapPackage closure'):
            self.run_recovery(checkout=checkout, commit=commit, tag=tag, mode='assets', zips=visa_zips, out=self.base / 'neg-visa', manifest=manifest)
        # Wrong remote channel rejected.
        with self.assertRaisesRegex(ValueError, 'public root release'):
            self.run_recovery(checkout=checkout, commit=commit, tag=tag, mode='assets', zips=zips, out=self.base / 'neg-chan', manifest=manifest, remote_page_override=dict(prerelease=True))
        # Truncated artifacts pagination rejected.
        with self.assertRaisesRegex(ValueError, 'Incomplete paginated API response'):
            self.run_recovery(checkout=checkout, commit=commit, tag=tag, mode='assets', zips=zips, out=self.base / 'neg-page', manifest=manifest, total_artifacts_override=20)
        # Qualify without --framework fails.
        with self.assertRaisesRegex(ValueError, 'requires --framework'):
            self.run_recovery(checkout=checkout, commit=commit, tag=tag, mode='qualify', zips=zips, out=self.base / 'neg-no-tfm', stable_candidate=True)
        # Nested TapPackage directory rejected.
        nested_zips, _, _ = self.build_artifacts(version=version, nested_tap=True)
        with self.assertRaisesRegex(ValueError, 'TapPackage/install identity mismatch'):
            self.run_recovery(checkout=checkout, commit=commit, tag=tag, mode='assets', zips=nested_zips, out=self.base / 'neg-nested', manifest=manifest)
        # Boolean exitCode=False rejected.
        bool_zips, _, _ = self.build_artifacts(version=version, phases_override=[dict(name='install', exitCode=False, log='install.log', sha256=sha_bytes(b'PASS tap install\n'))])
        with self.assertRaisesRegex(ValueError, 'lifecycle proof mismatch'):
            self.run_recovery(checkout=checkout, commit=commit, tag=tag, mode='assets', zips=bool_zips, out=self.base / 'neg-bool', manifest=manifest)
        # Traversal log path pointing at an existing external file with matching digest is rejected solely by containment.
        outside_log = self.base / 'outside.log'
        outside_bytes = b'outside log content\n'
        outside_log.write_bytes(outside_bytes)
        trav_zips, _, _ = self.build_artifacts(
            version=version,
            phases_override=[dict(name='install', exitCode=0, log='../../outside.log', sha256=sha_bytes(outside_bytes))],
        )
        with self.assertRaisesRegex(ValueError, 'lifecycle proof mismatch'):
            self.run_recovery(checkout=checkout, commit=commit, tag=tag, mode='assets', zips=trav_zips, out=self.base / 'neg-trav', manifest=manifest)
        # Duplicate normalized and case-folded ZIP destinations in proof artifact rejected pre-publish with zero writes and cleanup.
        for label, extra_name in [('norm', './proof.json'), ('case', 'PROOF.JSON')]:
            dup_proof_zips, _, _ = self.build_artifacts(version=version, extra_proof_members=[(extra_name, b'{"shadow":true}')])
            out_dup_proof = self.base / f'neg-dup-proof-{label}'
            with self.assertRaisesRegex(ValueError, 'Duplicate recovery archive member'):
                self.run_recovery(checkout=checkout, commit=commit, tag=tag, mode='assets', zips=dup_proof_zips, out=out_dup_proof, manifest=manifest)
            self.assertFalse((out_dup_proof / 'opentap-release-proof/proof.json').exists())
            self.assertFalse((out_dup_proof / 'publish-assets.log').exists())
            self.assertFalse(any(c[1:3] in (['release', 'create'], ['release', 'upload']) for c in self.last_gh_calls))
            self.assertEqual(len(self.git(checkout, 'worktree', 'list').splitlines()), 1)
        # Duplicate normalized/case-folded entries and symlink inside TapPackage rejected pre-publish with zero writes and cleanup.
        for label, members, pattern in [
            ('norm', [('Packages/note.txt', b'a'), ('./Packages/note.txt', b'b')], 'Duplicate TapPackage member'),
            ('case', [('Packages/note.txt', b'a'), ('Packages/NOTE.TXT', b'b')], 'Duplicate TapPackage member'),
        ]:
            dup_tap_zips, dup_tap_name, dup_tap_bytes = self.build_artifacts(version=version, extra_tap_members=members)
            dup_tap_manifest = self.base / f'dup-tap-manifest-{label}.json'
            dup_tap_manifest.write_text(json.dumps(dict(tag=tag, sourceCommit=commit, assets={dup_tap_name: sha_bytes(dup_tap_bytes)})), encoding='utf-8')
            out_dup_tap = self.base / f'neg-dup-tap-{label}'
            with self.assertRaisesRegex(ValueError, pattern):
                self.run_recovery(checkout=checkout, commit=commit, tag=tag, mode='assets', zips=dup_tap_zips, out=out_dup_tap, manifest=dup_tap_manifest)
            self.assertFalse((out_dup_tap / 'publish-assets.log').exists())
            self.assertFalse(any(c[1:3] in (['release', 'create'], ['release', 'upload']) for c in self.last_gh_calls))
            self.assertEqual(len(self.git(checkout, 'worktree', 'list').splitlines()), 1)
        tap_sym_info = zipfile.ZipInfo('Packages/bad-link')
        tap_sym_info.external_attr = (stat.S_IFLNK | 0o777) << 16
        sym_tap_zips, sym_tap_name, sym_tap_bytes = self.build_artifacts(version=version, extra_tap_members=[(tap_sym_info, b'/etc/passwd')])
        sym_tap_manifest = self.base / 'sym-tap-manifest.json'
        sym_tap_manifest.write_text(json.dumps(dict(tag=tag, sourceCommit=commit, assets={sym_tap_name: sha_bytes(sym_tap_bytes)})), encoding='utf-8')
        out_sym_tap = self.base / 'neg-sym-tap'
        with self.assertRaisesRegex(ValueError, 'Unsupported TapPackage member mode'):
            self.run_recovery(checkout=checkout, commit=commit, tag=tag, mode='assets', zips=sym_tap_zips, out=out_sym_tap, manifest=sym_tap_manifest)
        self.assertFalse((out_sym_tap / 'publish-assets.log').exists())
        self.assertFalse(any(c[1:3] in (['release', 'create'], ['release', 'upload']) for c in self.last_gh_calls))
        self.assertEqual(len(self.git(checkout, 'worktree', 'list').splitlines()), 1)
        # Preview tag with --stable-manifest or --stable-candidate fails before creating output.
        out_prev_m = self.base / 'neg-prev-m'
        with self.assertRaisesRegex(ValueError, 'Expected stable root tag'):
            self.run_recovery(checkout=checkout, commit=commit, tag='v0.4.0-alpha.4', mode='assets', zips=zips, out=out_prev_m, manifest=manifest)
        self.assertFalse(out_prev_m.exists())
        out_prev_c = self.base / 'neg-prev-c'
        with self.assertRaisesRegex(ValueError, 'Expected stable root tag'):
            self.run_recovery(checkout=checkout, commit=commit, tag='v0.4.0-alpha.4', mode='qualify', zips=zips, out=out_prev_c, framework='net8.0', stable_candidate=True)
        self.assertFalse(out_prev_c.exists())
        # Output path containing '#' rejected before creation.
        out_hash = self.base / 'neg#bad'
        with self.assertRaisesRegex(ValueError, 'Separate empty recovery output'):
            self.run_recovery(checkout=checkout, commit=commit, tag=tag, mode='assets', zips=zips, out=out_hash, manifest=manifest)
        self.assertFalse(out_hash.exists())
        # Manifest inside recovery output directory rejected with dedicated error.
        nested_out = self.base / 'neg-nested-manifest'
        nested_out.mkdir()
        inner_manifest = nested_out / 'approved-root.json'
        inner_manifest.write_text(manifest.read_text(encoding='utf-8'), encoding='utf-8')
        with self.assertRaisesRegex(ValueError, 'Keep the stable manifest outside the recovery output directory'):
            self.run_recovery(checkout=checkout, commit=commit, tag=tag, mode='assets', zips=zips, out=nested_out, manifest=inner_manifest)
        # Tampered manifest asset hash rejected before invoking release-assets.py, zero writes, and worktree cleaned up.
        bad_manifest = self.base / 'bad-root-manifest.json'
        bad_manifest.write_text(json.dumps(dict(tag=tag, sourceCommit=commit, assets={tap_name: '0' * 64})), encoding='utf-8')
        out_bad_m = self.base / 'neg-bad-manifest'
        with self.assertRaisesRegex(ValueError, 'approved stable manifest'):
            self.run_recovery(checkout=checkout, commit=commit, tag=tag, mode='assets', zips=zips, out=out_bad_m, manifest=bad_manifest)
        self.assertFalse((out_bad_m / 'publish-assets.log').exists())
        self.assertFalse(any(c[1:3] in (['release', 'create'], ['release', 'upload']) for c in self.last_gh_calls))
        self.assertFalse((out_bad_m / 'payload').exists())
        self.assertEqual(len(self.git(checkout, 'worktree', 'list').splitlines()), 1)
        # Symlink manifest rejected on Linux.
        if sys.platform.startswith('linux'):
            link = self.base / 'root-manifest-link.json'
            link.symlink_to(manifest)
            with self.assertRaisesRegex(ValueError, 'regular stable manifest'):
                self.run_recovery(checkout=checkout, commit=commit, tag=tag, mode='assets', zips=zips, out=self.base / 'neg-sym-manifest', manifest=link)
        # Extra remote asset on stable release rejected.
        with self.assertRaisesRegex(ValueError, 'Unexpected remote asset set'):
            self.run_recovery(
                checkout=checkout,
                commit=commit,
                tag=tag,
                mode='assets',
                zips=zips,
                out=self.base / 'neg-extra-remote',
                manifest=manifest,
                remote_page_override=dict(assets=[dict(name=tap_name), dict(name='extra.bin')]),
            )
        # Tampered downloaded remote TapPackage rejected.
        with self.assertRaisesRegex(ValueError, 'Published TapPackage differs'):
            self.run_recovery(
                checkout=checkout,
                commit=commit,
                tag=tag,
                mode='assets',
                zips=zips,
                out=self.base / 'neg-tamper-dl',
                manifest=manifest,
                download_override={tap_name: b'tampered-tap'},
            )
        # Missing DLL in TapPackage rejected with ValueError before publication and worktree cleaned up.
        missing_dll_zips, _, _ = self.build_artifacts(version=version, missing_dll=True)
        out_dll = self.base / 'neg-dll'
        with self.assertRaisesRegex(ValueError, 'installed DLL differs'):
            self.run_recovery(checkout=checkout, commit=commit, tag=tag, mode='assets', zips=missing_dll_zips, out=out_dll, manifest=manifest)
        self.assertFalse((out_dll / 'publish-assets.log').exists())
        self.assertFalse(any(c[1:3] in (['release', 'create'], ['release', 'upload']) for c in self.last_gh_calls))
        self.assertEqual(len(self.git(checkout, 'worktree', 'list').splitlines()), 1)
        # Incomplete installedDllSha256 inventory (matching TapPackage and manifest) rejected pre-publish with zero writes and cleanup.
        drop_inv_zips, drop_tap_name, drop_tap_bytes = self.build_artifacts(version=version, drop_inventory_dll=True)
        drop_inv_manifest = self.base / 'drop-inv-manifest.json'
        drop_inv_manifest.write_text(json.dumps(dict(tag=tag, sourceCommit=commit, assets={drop_tap_name: sha_bytes(drop_tap_bytes)})), encoding='utf-8')
        out_drop_inv = self.base / 'neg-drop-inv'
        with self.assertRaisesRegex(ValueError, 'installed DLL inventory mismatch'):
            self.run_recovery(checkout=checkout, commit=commit, tag=tag, mode='assets', zips=drop_inv_zips, out=out_drop_inv, manifest=drop_inv_manifest)
        self.assertFalse((out_drop_inv / 'publish-assets.log').exists())
        self.assertFalse(any(c[1:3] in (['release', 'create'], ['release', 'upload']) for c in self.last_gh_calls))
        self.assertEqual(len(self.git(checkout, 'worktree', 'list').splitlines()), 1)
        # Mutually exclusive --stable-candidate and --stable-manifest rejected by CLI parser.
        err_xor = io.StringIO()
        with patch.object(sys, 'argv', [str(HELPER), '--mode', 'assets', '--tag', tag, '--source', commit, '--producer-run-id', '601', '--output', str(self.base / 'neg-xor'), '--stable-candidate', '--stable-manifest', str(manifest)]), redirect_stderr(err_xor):
            with self.assertRaises(SystemExit) as cm_xor:
                runpy.run_path(str(HELPER), run_name='__main__')
        self.assertEqual(cm_xor.exception.code, 2)
        # Duplicate JSON key in manifest rejected.
        dup_manifest = self.base / 'dup-root.json'
        dup_manifest.write_text('{"tag":"a","tag":"b"}', encoding='utf-8')
        with self.assertRaisesRegex(ValueError, 'Duplicate JSON key'):
            self.run_recovery(checkout=checkout, commit=commit, tag=tag, mode='assets', zips=zips, out=self.base / 'neg-dup', manifest=dup_manifest)
        # Invalid branch name rejected both directly and end-to-end in main().
        with self.assertRaisesRegex(ValueError, 'Invalid default branch'):
            MODULE['check_branch']('../bad')
        with self.assertRaisesRegex(ValueError, 'Invalid default branch'):
            self.run_recovery(checkout=checkout, commit=commit, tag=tag, mode='assets', zips=zips, out=self.base / 'neg-bad-branch', manifest=manifest, default_branch='../bad')
        # Repeated options rejected by Once and FlagOnce.
        for extra_args in [
            ['--mode', 'assets', '--tag', tag, '--tag', tag, '--stable-manifest', str(manifest)],
            ['--mode', 'qualify', '--tag', tag, '--framework', 'net8.0', '--stable-candidate', '--stable-candidate'],
        ]:
            err_rep = io.StringIO()
            with patch.object(sys, 'argv', [str(HELPER), '--source', commit, '--producer-run-id', '601', '--output', str(self.base / 'neg-rep'), *extra_args]), redirect_stderr(err_rep):
                with self.assertRaises(SystemExit) as cm_rep:
                    runpy.run_path(str(HELPER), run_name='__main__')
            self.assertEqual(cm_rep.exception.code, 2)
            self.assertIn('repeated option', err_rep.getvalue())
        # Missing GITHUB_REPOSITORY rejected cleanly before creating output.
        out_no_repo = self.base / 'neg-no-repo'
        clean_env = {k: v for k, v in os.environ.items() if k != 'GITHUB_REPOSITORY'}
        with patch.dict(os.environ, clean_env, clear=True), \
             patch.object(sys, 'argv', [str(HELPER), '--mode', 'assets', '--tag', tag, '--source', commit, '--producer-run-id', '601', '--output', str(out_no_repo), '--stable-manifest', str(manifest)]):
            with self.assertRaisesRegex(ValueError, 'Invalid or missing GITHUB_REPOSITORY'):
                runpy.run_path(str(HELPER), run_name='__main__')
        self.assertFalse(out_no_repo.exists())
        # Abbreviated flags (both ambiguous --stable and unique prefixes --stable-m / --frame) rejected by allow_abbrev=False.
        for extra_args in [
            ['--mode', 'assets', '--stable', str(manifest)],
            ['--mode', 'assets', '--stable-m', str(manifest)],
            ['--mode', 'qualify', '--frame', 'net8.0', '--stable-candidate'],
        ]:
            err = io.StringIO()
            with patch.object(sys, 'argv', [str(HELPER), '--tag', tag, '--source', commit, '--producer-run-id', '601', '--output', str(self.base / 'neg-abbr'), *extra_args]), redirect_stderr(err):
                with self.assertRaises(SystemExit) as cm:
                    runpy.run_path(str(HELPER), run_name='__main__')
            self.assertEqual(cm.exception.code, 2)
            if '--stable' not in extra_args:
                self.assertIn('unrecognized arguments', err.getvalue())


if __name__ == '__main__':
    unittest.main()
